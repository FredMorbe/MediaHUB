using MediaCenter.Core;
using Microsoft.Data.Sqlite;
using static MediaCenter.Core.Tests.TestSupport;

namespace MediaCenter.Core.Tests;

public sealed class VideoVersionPickerTests
{
    private static VideoRow Video(long id, TitleKind kind, int? season = null, int? episode = null, int? height = 1080, long titleId = 1) => new(
        id, id, 1, $"v{id}.mkv", false, titleId, kind, "Heat", 1995, season, episode, false, "Heat", VideoKind.Movie, 100, 1920, height, "h264", HdrFormat.None);

    private static readonly IReadOnlySet<long> NoPreference = new HashSet<long>();

    [Fact]
    public void All_files_of_a_movie_are_versions_of_one_item()
    {
        var items = VideoVersions.Items(new[] { Video(1, TitleKind.Movie), Video(2, TitleKind.Movie), Video(3, TitleKind.Movie) });

        Assert.Equal(new long[] { 1, 2, 3 }, Assert.Single(items).Select(v => v.VideoId));
    }

    [Fact]
    public void Episodes_are_grouped_by_season_and_number_and_numberless_files_stand_alone()
    {
        var items = VideoVersions.Items(new[]
        {
            Video(1, TitleKind.Series, 1, 1), Video(2, TitleKind.Series, 1, 2), Video(3, TitleKind.Series, 1, 1),
            Video(4, TitleKind.Series), Video(5, TitleKind.Series),
        });

        Assert.Equal(4, items.Count);
        Assert.Equal(new long[] { 1, 3 }, items[0].Select(v => v.VideoId));
        Assert.Equal(new long[] { 2 }, items[1].Select(v => v.VideoId));
        Assert.Equal(new long[] { 4 }, items[2].Select(v => v.VideoId));
        Assert.Equal(new long[] { 5 }, items[3].Select(v => v.VideoId));
    }

    [Fact]
    public void A_reachable_version_beats_an_unreachable_one_even_when_the_unreachable_one_is_preferred()
    {
        var versions = new[] { Video(1, TitleKind.Movie, height: 2160), Video(2, TitleKind.Movie, height: 720) };

        var best = VideoVersions.Best(versions, v => v.VideoId == 2, new HashSet<long> { 1 });

        Assert.Equal(2, best.VideoId);
    }

    [Fact]
    public void Among_reachable_versions_the_preferred_one_wins_then_the_higher_resolution()
    {
        var versions = new[] { Video(1, TitleKind.Movie, height: 720), Video(2, TitleKind.Movie, height: 2160), Video(3, TitleKind.Movie, height: 1080) };

        Assert.Equal(3, VideoVersions.Best(versions, _ => true, new HashSet<long> { 3 }).VideoId);
        Assert.Equal(2, VideoVersions.Best(versions, _ => true, NoPreference).VideoId);
    }

    [Fact]
    public void When_nothing_is_reachable_a_version_still_comes_back_for_the_caller_to_report()
    {
        var versions = new[] { Video(7, TitleKind.Movie), Video(8, TitleKind.Movie) };

        Assert.Equal(7, VideoVersions.Best(versions, _ => false, NoPreference).VideoId);
    }

    [Fact]
    public void An_item_without_versions_is_refused()
    {
        Assert.Throws<ArgumentException>(() => VideoVersions.Best(Array.Empty<VideoRow>(), _ => true, NoPreference));
    }
}

public sealed class VideoVersionDbTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "mc-" + Guid.NewGuid().ToString("N"));
    private readonly FakeVolumes _volumes = new();
    private readonly LibraryDb _db;
    private readonly LibraryService _service;
    private readonly string _driveA, _driveB;
    private int _seed;

    public VideoVersionDbTests()
    {
        Directory.CreateDirectory(_base);
        _db = new LibraryDb(Path.Combine(_base, "library.db"));
        _service = new LibraryService(_db, _volumes, new FakeProbe());
        _driveA = Path.Combine(_base, "A");
        _driveB = Path.Combine(_base, "B");
        Directory.CreateDirectory(_driveA);
        Directory.CreateDirectory(_driveB);
        _volumes.Mounted.Add(Vol("AAAA0001", _driveA));
        _volumes.Mounted.Add(Vol("BBBB0002", _driveB));
    }

    public void Dispose()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_base, recursive: true);
    }

    private string Movie(string drive, string rel, byte[]? content = null)
    {
        var path = Path.Combine(drive, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (content is null)
        {
            content = new byte[200_000];
            new Random(++_seed).NextBytes(content);
        }
        File.WriteAllBytes(path, content);
        return path;
    }

    private static byte[] Bytes(int seed)
    {
        var data = new byte[200_000];
        new Random(seed).NextBytes(data);
        return data;
    }

    [Fact]
    public void A_database_of_the_previous_schema_is_migrated()
    {
        var path = Path.Combine(_base, "old26.db");
        using (new LibraryDb(path)) { }
        SqliteConnection.ClearAllPools();
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DROP TABLE preferred_versions; PRAGMA user_version = 26;";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        using var migrated = new LibraryDb(path);

        Assert.Empty(migrated.GetPreferredVideoIds());
    }

    [Fact]
    public async Task One_preferred_version_per_movie_and_a_new_choice_replaces_the_old()
    {
        Movie(_driveA, @"Filme\Heat (1995) 1080p.mkv");
        Movie(_driveA, @"Filme\Heat (1995) 720p.mkv");
        await _service.AddFolderAsync(Path.Combine(_driveA, "Filme"));
        var videos = _db.ListVideos();
        Assert.Equal(2, videos.Count);
        Assert.Single(videos.Select(v => v.TitleId).Distinct());

        _db.SetPreferredVersion(videos[0].VideoId);
        _db.SetPreferredVersion(videos[1].VideoId);

        Assert.Equal(new[] { videos[1].VideoId }, _db.GetPreferredVideoIds());
        _db.ClearPreferredVersion(videos[1].VideoId);
        Assert.Empty(_db.GetPreferredVideoIds());
    }

    [Fact]
    public async Task Preferring_an_episode_leaves_other_episodes_alone()
    {
        Movie(_driveA, @"Serie\Show S01E01 de.mkv");
        Movie(_driveA, @"Serie\Show S01E01 en.mkv");
        Movie(_driveA, @"Serie\Show S01E02.mkv");
        await _service.AddFolderAsync(Path.Combine(_driveA, "Serie"));
        var videos = _db.ListVideos();
        var e1 = videos.Where(v => v.Episode == 1).ToList();
        var e2 = videos.Single(v => v.Episode == 2);

        _db.SetPreferredVersion(e1[0].VideoId);
        _db.SetPreferredVersion(e2.VideoId);
        _db.SetPreferredVersion(e1[1].VideoId);

        Assert.Equal(new[] { e1[1].VideoId, e2.VideoId }.OrderBy(x => x), _db.GetPreferredVideoIds().OrderBy(x => x));
    }

    [Fact]
    public void A_video_that_does_not_exist_cannot_be_preferred()
    {
        Assert.Throws<InvalidOperationException>(() => _db.SetPreferredVersion(999));
    }

    [Fact]
    public async Task Relinking_keeps_the_old_entry_with_all_its_data_and_points_it_at_the_reachable_copy()
    {
        var content = Bytes(42);
        Movie(_driveB, @"Filme\Heat (1995).mkv", content);
        await _service.AddFolderAsync(Path.Combine(_driveB, "Filme"));
        var old = _db.ListVideos().Single();
        _db.SavePlayback(old.VideoId, 1234, watched: false);
        _db.SaveSubtitleAdjustment(old.VideoId, new SubtitleAdjustment(2.5));

        // Laufwerk B wird abgesteckt, dieselbe Datei kommt von A dazu: ein zweiter Eintrag.
        _volumes.Mounted.RemoveAll(m => m.RootPath == _driveB);
        Movie(_driveA, @"Filme\Heat (1995) kopie.mkv", content);
        await _service.AddFolderAsync(Path.Combine(_driveA, "Filme"));
        Assert.Equal(2, _db.ListVideos().Count);
        var copy = _db.ListVideos().Single(v => v.VideoId != old.VideoId);

        _db.RelinkVideo(old.VideoId, copy.VideoId);

        var only = Assert.Single(_db.ListVideos());
        Assert.Equal(old.VideoId, only.VideoId);
        Assert.Equal(copy.VolumeId, only.VolumeId);
        Assert.Equal(copy.RelPath, only.RelPath);
        Assert.False(only.Missing);
        Assert.Equal(1234, _db.GetPlayback(old.VideoId)!.PositionSeconds);
        Assert.Equal(2.5, _db.GetSubtitleAdjustment(old.VideoId).DelaySeconds);
        Assert.Single(_db.GetFingerprints().Values.Distinct());
        Assert.NotEmpty(_db.GetStreams(new[] { only.FileId })[only.FileId]);
    }

    [Fact]
    public async Task Relinking_removes_the_title_of_the_other_entry_when_it_is_left_without_videos()
    {
        Movie(_driveB, @"Filme\Heat (1995).mkv");
        await _service.AddFolderAsync(Path.Combine(_driveB, "Filme"));
        _volumes.Mounted.RemoveAll(m => m.RootPath == _driveB);
        Movie(_driveA, @"Filme\Heat Der Film (1995).mkv");
        await _service.AddFolderAsync(Path.Combine(_driveA, "Filme"));
        var videos = _db.ListVideos();
        var old = videos.Single(v => v.RelPath.EndsWith("Heat (1995).mkv"));
        var other = videos.Single(v => v.VideoId != old.VideoId);
        Assert.NotEqual(old.TitleId, other.TitleId);
        var titlesBefore = _db.GetTitles().Count;

        _db.RelinkVideo(old.VideoId, other.VideoId);

        Assert.Equal(titlesBefore - 1, _db.GetTitles().Count);
        Assert.Equal(old.TitleId, Assert.Single(_db.ListVideos()).TitleId);
    }

    [Fact]
    public async Task The_next_scan_does_not_treat_a_relinked_file_as_new()
    {
        var content = Bytes(7);
        Movie(_driveB, @"Filme\Heat (1995).mkv", content);
        await _service.AddFolderAsync(Path.Combine(_driveB, "Filme"));
        var old = _db.ListVideos().Single();
        _volumes.Mounted.RemoveAll(m => m.RootPath == _driveB);
        Movie(_driveA, @"Filme\Heat (1995).mkv", content);
        await _service.AddFolderAsync(Path.Combine(_driveA, "Filme"));
        _db.RelinkVideo(old.VideoId, _db.ListVideos().Single(v => v.VideoId != old.VideoId).VideoId);

        var results = await _service.RescanAllAsync();

        Assert.All(results, r => Assert.Equal(0, r.Result.Added));
        Assert.Equal(old.VideoId, Assert.Single(_db.ListVideos()).VideoId);
    }

    [Fact]
    public void Relinking_with_oneself_or_an_unknown_entry_is_refused()
    {
        Movie(_driveA, @"Filme\A (2000).mkv");
        _service.AddFolderAsync(Path.Combine(_driveA, "Filme")).GetAwaiter().GetResult();
        var only = _db.ListVideos().Single();

        Assert.Throws<InvalidOperationException>(() => _db.RelinkVideo(only.VideoId, only.VideoId));
        Assert.Throws<InvalidOperationException>(() => _db.RelinkVideo(only.VideoId, 999));
        Assert.Throws<InvalidOperationException>(() => _db.RelinkVideo(999, only.VideoId));
        Assert.Single(_db.ListVideos());
    }

    [Fact]
    public async Task The_same_file_under_two_different_titles_is_found_as_same_content()
    {
        var content = Bytes(5);
        Movie(_driveA, @"Filme\Heat (1995).mkv", content);
        Movie(_driveA, @"Filme\Hitze.mkv", content);
        Movie(_driveA, @"Filme\Alien (1979).mkv");
        await _service.AddFolderAsync(Path.Combine(_driveA, "Filme"));
        var videos = _db.ListVideos();
        var titles = _db.GetTitles();
        var inbox = videos.Where(v => v.TitleId is null).ToList();

        var found = DuplicateFinder.Find(videos.Where(v => v.TitleId is not null).ToList(), titles, _db.GetFileSizes(), _db.GetFingerprints(), inbox);

        var group = Assert.Single(found, g => g.Kind == DuplicateKind.SameContent);
        Assert.Equal(2, group.Files.Count);
        Assert.True(group.Files[0].IsSameContent(group.Files[1]));
    }

    [Fact]
    public async Task Identical_files_under_one_movie_are_only_reported_as_files_of_that_movie()
    {
        var content = Bytes(6);
        Movie(_driveA, @"Filme\Heat (1995).mkv", content);
        Movie(_driveA, @"Filme\Zwei\Heat (1995).mkv", content);
        await _service.AddFolderAsync(Path.Combine(_driveA, "Filme"));
        var videos = _db.ListVideos();

        var found = DuplicateFinder.Find(videos, _db.GetTitles(), _db.GetFileSizes(), _db.GetFingerprints(), Array.Empty<VideoRow>());

        Assert.DoesNotContain(found, g => g.Kind == DuplicateKind.SameContent);
        var group = Assert.Single(found, g => g.Kind == DuplicateKind.MovieFiles);
        Assert.True(group.Files[0].IsSameContent(group.Files[1]));
    }
}
