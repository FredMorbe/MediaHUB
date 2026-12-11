using MediaCenter.Core;
using Microsoft.Data.Sqlite;
using static MediaCenter.Core.Tests.TestSupport;

namespace MediaCenter.Core.Tests;

/// <summary>Ein Video von Hand auf eine neue Datei verknüpfen (verschoben, umbenannt, anderes Laufwerk).</summary>
public sealed class RelinkFileTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "mc-" + Guid.NewGuid().ToString("N"));
    private readonly FakeVolumes _volumes = new();
    private readonly FakeProbe _probe = new();
    private readonly LibraryDb _db;
    private readonly LibraryService _service;
    private readonly string _driveA, _driveB;
    private int _seed;

    public RelinkFileTests()
    {
        Directory.CreateDirectory(_base);
        _db = new LibraryDb(Path.Combine(_base, "library.db"));
        _service = new LibraryService(_db, _volumes, _probe);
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

    private static byte[] Bytes(int seed)
    {
        var data = new byte[200_000];
        new Random(seed).NextBytes(data);
        return data;
    }

    private string Write(string drive, string rel, byte[]? content = null)
    {
        var path = Path.Combine(drive, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content ?? Bytes(++_seed));
        return path;
    }

    /// <summary>Ein Film in einem Quellordner auf Laufwerk A, mit Fortschritt; danach wird die Datei samt Inhalt an einen anderen Ort gelegt.</summary>
    private async Task<(VideoRow Video, byte[] Content)> MovieThatWasMovedAsync(string movedTo, string? movedToDrive = null)
    {
        var content = Bytes(7);
        var oldPath = Write(_driveA, @"Filme\Heat (1995).mkv", content);
        await _service.AddFolderAsync(Path.Combine(_driveA, "Filme"));
        var video = _db.ListVideos().Single();
        _db.SavePlayback(video.VideoId, 1234, watched: false);

        File.Delete(oldPath);
        Write(movedToDrive ?? _driveA, movedTo, content);
        await _service.RescanAllAsync(); // der Scan markiert die alte Datei als fehlend
        return (_db.ListVideos().Single(), content);
    }

    [Fact]
    public async Task A_moved_file_is_relinked_by_hand_and_keeps_title_progress_and_id()
    {
        var (video, _) = await MovieThatWasMovedAsync(@"Archiv\Heat 1995 neu.mkv");
        Assert.True(video.Missing);

        var plan = await _service.PlanRelinkAsync(video.VideoId, Path.Combine(_driveA, @"Archiv\Heat 1995 neu.mkv"));
        Assert.True(plan.SameContent);
        Assert.Null(plan.ExistingVideoId);
        _service.ApplyRelink(plan);

        var after = Assert.Single(_db.ListVideos());
        Assert.Equal(video.VideoId, after.VideoId);
        Assert.Equal(video.FileId, after.FileId);
        Assert.Equal(@"Archiv\Heat 1995 neu.mkv", after.RelPath);
        Assert.False(after.Missing);
        Assert.Equal(video.TitleId, after.TitleId);
        Assert.Equal(1234, _db.GetPlayback(video.VideoId)!.PositionSeconds);
    }

    [Fact]
    public async Task A_folder_outside_every_source_becomes_a_file_source_so_a_scan_does_not_lose_the_file_again()
    {
        var (video, _) = await MovieThatWasMovedAsync(@"Archiv\Heat 1995 neu.mkv");
        _service.ApplyRelink(await _service.PlanRelinkAsync(video.VideoId, Path.Combine(_driveA, @"Archiv\Heat 1995 neu.mkv")));

        Assert.Contains(_db.GetSources(), s => s.Kind == SourceKind.File && s.RelPath == @"Archiv\Heat 1995 neu.mkv");
        var scans = await _service.RescanAllAsync();

        Assert.All(scans, s => Assert.Equal(0, s.Result.MarkedMissing));
        Assert.False(Assert.Single(_db.ListVideos()).Missing);
    }

    [Fact]
    public async Task A_file_inside_an_existing_source_adds_no_new_source()
    {
        var (video, _) = await MovieThatWasMovedAsync(@"Filme\Unterordner\Heat neu.mkv");
        var before = _db.GetSources().Count;

        _service.ApplyRelink(await _service.PlanRelinkAsync(video.VideoId, Path.Combine(_driveA, @"Filme\Unterordner\Heat neu.mkv")));

        Assert.Equal(before, _db.GetSources().Count);
        Assert.Single(_db.ListVideos());
    }

    [Fact]
    public async Task A_file_that_was_added_on_its_own_takes_its_source_along()
    {
        var content = Bytes(9);
        var oldPath = Write(_driveA, @"lose\Heat.mkv", content);
        await _service.AddFileAsync(oldPath);
        var video = _db.ListVideos().Single();
        File.Delete(oldPath);
        Write(_driveB, @"neu\Heat.mkv", content);

        _service.ApplyRelink(await _service.PlanRelinkAsync(video.VideoId, Path.Combine(_driveB, @"neu\Heat.mkv")));

        var source = Assert.Single(_db.GetSources());
        Assert.Equal(SourceKind.File, source.Kind);
        Assert.Equal(@"neu\Heat.mkv", source.RelPath);
        Assert.Equal(source.VolumeId, Assert.Single(_db.ListVideos()).VolumeId);
    }

    [Fact]
    public async Task The_file_can_move_to_another_drive_and_the_entry_follows()
    {
        var (video, _) = await MovieThatWasMovedAsync(@"Heat.mkv", _driveB);

        _service.ApplyRelink(await _service.PlanRelinkAsync(video.VideoId, Path.Combine(_driveB, "Heat.mkv")));

        var after = Assert.Single(_db.ListVideos());
        Assert.NotEqual(video.VolumeId, after.VolumeId);
        Assert.Equal("Heat.mkv", after.RelPath);
        Assert.Equal(video.VideoId, after.VideoId);
    }

    [Fact]
    public async Task A_file_with_other_content_is_reported_as_different()
    {
        var (video, _) = await MovieThatWasMovedAsync(@"Archiv\Heat.mkv");
        var other = Write(_driveA, @"Archiv\Andere Fassung.mkv", Bytes(99));

        var plan = await _service.PlanRelinkAsync(video.VideoId, other);

        Assert.False(plan.SameContent);
    }

    [Fact]
    public async Task Planning_changes_nothing()
    {
        var (video, _) = await MovieThatWasMovedAsync(@"Archiv\Heat.mkv");
        var sources = _db.GetSources().Count;

        await _service.PlanRelinkAsync(video.VideoId, Path.Combine(_driveA, @"Archiv\Heat.mkv"));

        Assert.Equal(video.RelPath, Assert.Single(_db.ListVideos()).RelPath);
        Assert.Equal(sources, _db.GetSources().Count);
    }

    [Fact]
    public async Task A_place_that_already_belongs_to_another_entry_is_not_relinked_but_pointed_out()
    {
        // Die alte Platte ist abgesteckt, deshalb kann der Scan die Kopie nicht als verschobene Datei erkennen: zwei Einträge.
        var content = Bytes(42);
        Write(_driveB, @"Filme\Heat (1995).mkv", content);
        await _service.AddFolderAsync(Path.Combine(_driveB, "Filme"));
        var old = _db.ListVideos().Single();
        _volumes.Mounted.RemoveAll(m => m.RootPath == _driveB);
        var copyPath = Write(_driveA, @"Filme\Heat (1995) kopie.mkv", content);
        await _service.AddFolderAsync(Path.Combine(_driveA, "Filme"));
        var copy = _db.ListVideos().Single(v => v.VideoId != old.VideoId);

        var plan = await _service.PlanRelinkAsync(old.VideoId, copyPath);

        Assert.Equal(copy.VideoId, plan.ExistingVideoId);
        Assert.Throws<InvalidOperationException>(() => _service.ApplyRelink(plan));
    }

    [Fact]
    public async Task A_missing_file_a_non_video_and_an_unknown_video_are_refused()
    {
        var (video, _) = await MovieThatWasMovedAsync(@"Archiv\Heat.mkv");

        await Assert.ThrowsAsync<FileNotFoundException>(() => _service.PlanRelinkAsync(video.VideoId, Path.Combine(_driveA, "gibt-es-nicht.mkv")));

        var audio = Write(_driveA, @"Archiv\Lied.mkv");
        _probe.Respond = _ => new ProbeResult(10, "matroska", new[] { new StreamInfo(0, "audio", "aac", null, null, null, 2, null, null, true, false, null) });
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.PlanRelinkAsync(video.VideoId, audio));

        await Assert.ThrowsAsync<ArgumentException>(() => _service.PlanRelinkAsync(9999, audio));
    }

    [Fact]
    public async Task A_file_from_the_removed_list_is_taken_off_it()
    {
        var (video, _) = await MovieThatWasMovedAsync(@"Archiv\Heat.mkv");
        var path = Write(_driveA, @"Archiv\Entfernt.mkv", Bytes(55));
        await _service.AddFileAsync(path);
        _db.RemoveVideos(new[] { _db.ListVideos().Single(v => v.RelPath == @"Archiv\Entfernt.mkv").VideoId });
        Assert.Contains(@"Archiv\Entfernt.mkv", _db.GetRemovedFiles(video.VolumeId));

        _service.ApplyRelink(await _service.PlanRelinkAsync(video.VideoId, path));

        Assert.DoesNotContain(@"Archiv\Entfernt.mkv", _db.GetRemovedFiles(video.VolumeId));
        Assert.Equal(@"Archiv\Entfernt.mkv", Assert.Single(_db.ListVideos()).RelPath);
    }
}
