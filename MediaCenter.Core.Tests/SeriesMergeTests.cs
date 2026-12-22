using MediaCenter.Core;
using Microsoft.Data.Sqlite;
using static MediaCenter.Core.Tests.TestSupport;

namespace MediaCenter.Core.Tests;

/// <summary>Serien mit gleichem Namen sind eine Serie, auch wenn Ordner und Dateinamen sich unterscheiden.</summary>
public sealed class SeriesMergeTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "mc-series-" + Guid.NewGuid().ToString("N"));
    private readonly string _drive;
    private readonly FakeVolumes _volumes = new();
    private readonly LibraryDb _db;
    private readonly LibraryService _service;

    public SeriesMergeTests()
    {
        Directory.CreateDirectory(_base);
        _db = new LibraryDb(Path.Combine(_base, "library.db"));
        _service = new LibraryService(_db, _volumes, new FakeProbe());
        _drive = Path.Combine(_base, "drive");
        _volumes.Mounted.Add(Vol("AAAA0001", _drive));
    }

    public void Dispose()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_base, recursive: true);
    }

    private async Task Scan(params string[] files)
    {
        foreach (var file in files) Touch(_drive, file);
        await _service.AddFolderAsync(_drive);
    }

    private TitleRow[] Series() => _db.GetTitles().Where(t => t.Kind == TitleKind.Series).ToArray();

    private long IdOf(string name) => Series().Single(t => t.Name == name).Id;

    [Fact]
    public async Task A_scan_merges_series_whose_names_differ_only_in_the_article()
    {
        await Scan(@"A\Mandalorian.S01E01.mkv", @"A\Mandalorian.S01E02.mkv", @"B\The.Mandalorian.S02E04.mkv");

        var series = Assert.Single(Series());
        Assert.Equal("Mandalorian", series.Name); // der Titel mit den meisten Folgen bleibt
        Assert.Equal(3, _db.ListVideos().Count(v => v.TitleId == series.Id));
    }

    [Fact]
    public async Task Renaming_to_the_name_of_another_series_merges_them_and_later_files_follow()
    {
        await Scan(@"A\Mandalorian.S01E01.mkv", @"B\ind-s01e03.mkv", @"B\ind-s01e04.mkv");
        var renamed = IdOf("ind");

        _db.RenameTitle(renamed, "The Mandalorian");
        Assert.Equal(1, _db.MergeSameNameSeries(renamed));

        var series = Assert.Single(Series());
        Assert.Equal("The Mandalorian", series.Name);
        Assert.NotEqual(renamed, series.Id); // es bleibt der Titel, der den Namen schon trug, obwohl er weniger Folgen hat
        Assert.Equal(series.Id, _db.CurrentTitleId(renamed));

        await Scan(@"B\ind-s01e05.mkv");
        Assert.Equal(4, _db.ListVideos().Count(v => v.TitleId == Assert.Single(Series()).Id));
    }

    [Fact]
    public async Task A_new_title_that_gets_the_number_of_a_merged_one_does_not_inherit_its_pictures()
    {
        await Scan(@"A\Mandalorian.S01E01.mkv");
        var gone = _db.CreateTitle(TitleKind.Series, "The Mandalorian");
        _db.SetArtwork(ArtworkOwner.Title, gone, ArtworkKind.Landscape, ArtworkSource.Online, $"title-{gone}-landscape.jpg");
        Assert.Equal(1, _db.MergeSameNameSeries());

        var movie = _db.CreateTitle(TitleKind.Movie, "Aladdin", 1992);

        Assert.Equal(gone, movie); // SQLite vergibt die Nummer des gelöschten Titels neu
        Assert.Null(_db.GetArtwork(ArtworkOwner.Title, movie, ArtworkKind.Landscape));
    }

    [Fact]
    public async Task Series_with_different_names_and_movies_stay_apart()
    {
        await Scan(@"A\Monk.S01E01.mkv", @"B\Reacher.S01E01.mkv", @"C\Heat (1995).mkv", @"D\The Heat (1995).mkv");

        Assert.Equal(0, _db.MergeSameNameSeries());
        Assert.Equal(2, Series().Length);
        Assert.Equal(2, _db.GetTitles().Count(t => t.Kind == TitleKind.Movie));
    }
}
