using MediaCenter.Core;
using Microsoft.Data.Sqlite;
using static MediaCenter.Core.Tests.TestSupport;

namespace MediaCenter.Core.Tests;

public sealed class BulkRenamingTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "mc-bulk-" + Guid.NewGuid().ToString("N"));
    private readonly string _drive;
    private readonly FakeVolumes _volumes = new();
    private readonly LibraryDb _db;
    private readonly LibraryService _library;

    public BulkRenamingTests()
    {
        _drive = Path.Combine(_base, "drive");
        Directory.CreateDirectory(_drive);
        _db = new LibraryDb(Path.Combine(_base, "library.db"));
        _volumes.Mounted.Add(Vol("AAAA0001", _drive));
        _library = new LibraryService(_db, _volumes, new FakeProbe());
    }

    public void Dispose()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_base, recursive: true);
    }

    private string Abs(string rel) => Path.Combine(_drive, rel);

    private IReadOnlyList<BulkItem> Plan(BulkRenameRules rules) => BulkRename.Plan(BulkRename.Load(new[] { _drive }, recursive: true), rules);

    private BulkRecord Apply(IReadOnlyList<BulkItem> items) => new BulkRenamer(_db).Apply(items, _library.RefreshVolumes());

    private string[] Names() => Directory.EnumerateFiles(_drive, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(_drive, f)).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();

    private VideoRow Video(string rel) => _db.ListVideos().Single(v => v.RelPath == rel);

    [Theory]
    [InlineData(0, 11, "Urlaub Tag 1")]
    [InlineData(7, 0, "Tag 1_1080p.x264")]
    [InlineData(100, 0, "")]
    public void Characters_are_removed_from_the_start_and_the_end(int start, int end, string expected) =>
        Assert.Equal(expected, BulkRename.NewBaseName("Urlaub Tag 1_1080p.x264", new BulkRenameRules(RemoveStart: start, RemoveEnd: end), 0));

    [Fact]
    public void Find_takes_the_text_literally_unless_regex_is_on()
    {
        Assert.Equal("a b.c", BulkRename.NewBaseName("a (x) b.c", new BulkRenameRules(Find: "(x) "), 0));
        Assert.Equal("Film$1", BulkRename.NewBaseName("Film.X", new BulkRenameRules(Find: ".x", Replace: "$1"), 0));
        Assert.Equal("Film.X", BulkRename.NewBaseName("Film.X", new BulkRenameRules(Find: ".x", MatchCase: true), 0));
        Assert.Equal("a b c", BulkRename.NewBaseName("a.b_c", new BulkRenameRules(Find: "[._]", Replace: " ", UseRegex: true), 0));
    }

    [Fact]
    public void Prefix_suffix_and_numbering_are_applied_in_that_order()
    {
        var rules = new BulkRenameRules(Prefix: "A ", Suffix: " Z", Numbering: NumberPlacement.After, NumberPattern: " E{n}", NumberStart: 3);
        Assert.Equal("A Name Z E04", BulkRename.NewBaseName("Name", rules, 1));
        Assert.Equal("Show S01E007", BulkRename.NewBaseName("x", new BulkRenameRules(Numbering: NumberPlacement.Replace, NumberPattern: "Show S01E{n}", NumberDigits: 3), 6));
        Assert.Throws<ArgumentException>(() => BulkRename.NewBaseName("x", new BulkRenameRules(Numbering: NumberPlacement.Before, NumberPattern: "E"), 0));
        Assert.ThrowsAny<ArgumentException>(() => BulkRename.NewBaseName("x", new BulkRenameRules(Find: "(", UseRegex: true), 0));
    }

    [Fact]
    public void Files_are_listed_in_natural_order_and_disc_folders_are_left_out()
    {
        Touch(_drive, "Folge 10.mkv");
        Touch(_drive, "Folge 2.mkv");
        Touch(_drive, @"Disc\BDMV\STREAM\00001.m2ts");
        Touch(_drive, "notiz.txt");

        var files = BulkRename.Load(new[] { _drive }, recursive: true);

        Assert.Equal(new[] { "Folge 2.mkv", "Folge 10.mkv" }, files.Select(f => Path.GetFileName(f.Path)));
    }

    [Fact]
    public void Names_that_collide_or_become_invalid_are_not_renamed()
    {
        Touch(_drive, "Film A1.mkv");
        Touch(_drive, "Film A2.mkv");
        Touch(_drive, "ab.mkv");

        var items = Plan(new BulkRenameRules(RemoveEnd: 2));

        Assert.Equal(BulkStatus.Invalid, items.Single(i => i.File.Path.EndsWith("ab.mkv")).Status);
        Assert.Equal(2, items.Count(i => i.Status == BulkStatus.Conflict));
    }

    [Fact]
    public void A_blocked_file_also_blocks_the_one_that_wanted_its_name()
    {
        Touch(_drive, "1.mkv");
        Touch(_drive, "2.mkv");
        Touch(_drive, "3.txt");
        Touch(_drive, "3.mkv");
        var files = BulkRename.Load(new[] { Abs("1.mkv"), Abs("2.mkv") }, recursive: false);

        // 1 → 2, 2 → 3; „3.mkv“ ist nicht ausgewählt, also darf 2 nicht dorthin und 1 damit auch nicht.
        var items = BulkRename.Plan(files, new BulkRenameRules(Numbering: NumberPlacement.Replace, NumberStart: 2, NumberDigits: 1));

        Assert.All(items, i => Assert.Equal(BulkStatus.Conflict, i.Status));
    }

    [Fact]
    public async Task Renaming_moves_companions_and_keeps_progress_and_title()
    {
        Touch(_drive, "The Matrix (1999) XXXX.mkv");
        Touch(_drive, "The Matrix (1999) XXXX.de.srt");
        await _library.AddFolderAsync(_drive);
        var before = Video("The Matrix (1999) XXXX.mkv");
        _db.SavePlayback(before.VideoId, 600, watched: false);

        var record = Apply(Plan(new BulkRenameRules(RemoveEnd: 12)));

        Assert.Equal(new[] { "The Matrix.de.srt", "The Matrix.mkv" }, Names());
        var after = Video("The Matrix.mkv");
        Assert.Equal((before.VideoId, before.TitleId), (after.VideoId, after.TitleId));
        Assert.Equal(600, _db.GetPlayback(after.VideoId)!.PositionSeconds);
        Assert.Equal(1, record.VideoCount);
    }

    [Fact]
    public async Task Renumbering_as_a_chain_works_and_can_be_undone()
    {
        Touch(_drive, "Show S01E01.mkv");
        Touch(_drive, "Show S01E02.mkv");
        await _library.AddFolderAsync(_drive);
        var first = Video("Show S01E01.mkv").VideoId;
        var rules = new BulkRenameRules(Numbering: NumberPlacement.Replace, NumberPattern: "Show S01E{n}", NumberStart: 2);

        var record = Apply(Plan(rules));

        Assert.Equal(new[] { "Show S01E02.mkv", "Show S01E03.mkv" }, Names());
        Assert.Equal((first, 2), (Video("Show S01E02.mkv").VideoId, Video("Show S01E02.mkv").Episode));

        var undo = new BulkRenamer(_db).Undo(record, _library.RefreshVolumes());

        Assert.Equal(2, undo.Restored);
        Assert.Equal(new[] { "Show S01E01.mkv", "Show S01E02.mkv" }, Names());
        Assert.Equal((first, 1), (Video("Show S01E01.mkv").VideoId, Video("Show S01E01.mkv").Episode));
    }

    [Fact]
    public async Task A_video_from_the_inbox_is_recognized_again_with_its_new_name()
    {
        Touch(_drive, "Arrival.mkv");
        await _library.AddFolderAsync(_drive);
        Assert.Null(Video("Arrival.mkv").TitleId);

        var record = Apply(Plan(new BulkRenameRules(Suffix: " (2016)")));
        Assert.NotNull(Video("Arrival (2016).mkv").TitleId);

        new BulkRenamer(_db).Undo(record, _library.RefreshVolumes());
        Assert.Null(Video("Arrival.mkv").TitleId);
    }

    [Fact]
    public async Task A_locked_file_leaves_everything_unchanged()
    {
        Touch(_drive, "a film.mkv");
        Touch(_drive, "b film.mkv");
        await _library.AddFolderAsync(_drive);
        var items = Plan(new BulkRenameRules(Suffix: " neu"));

        using (new FileStream(Abs("b film.mkv"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var ex = Assert.Throws<IOException>(() => Apply(items));
            Assert.Contains("Nichts wurde verändert", ex.Message);
        }

        Assert.Equal(new[] { "a film.mkv", "b film.mkv" }, Names());
        Assert.Equal(new[] { "a film.mkv", "b film.mkv" }, _db.ListVideos().Select(v => v.RelPath).OrderBy(p => p));
    }

    [Fact]
    public void The_journal_keeps_the_record()
    {
        var path = Path.Combine(_base, "journal.json");
        Assert.Null(BulkRenameJournal.Load(path));
        BulkRenameJournal.Save(path, new BulkRecord(new[] { new FileMove("a", "b") }, new[] { "a" }, new[] { new LibraryAssignment(1, false, 1, 2) }));

        var loaded = BulkRenameJournal.Load(path)!;

        Assert.Equal(new FileMove("a", "b"), Assert.Single(loaded.Moves));
        Assert.Equal(new LibraryAssignment(1, false, 1, 2), Assert.Single(loaded.Assignments));
    }
}
