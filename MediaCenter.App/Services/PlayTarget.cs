using MediaCenter.Core;

namespace MediaCenter.App.Services;

/// <summary>Was "Abspielen" bei einem Titel starten soll.</summary>
public static class PlayTarget
{
    /// <summary>
    /// Angefangenes Video (mit Fortsetzen), sonst das erste ungesehene, sonst das erste überhaupt. Liegt ein Film oder eine Folge in mehreren Dateien,
    /// läuft eine erreichbare Version (<see cref="LibraryModel.BestVersion(IReadOnlyList{VideoRow})"/>), nie blind die erste. Null, wenn der Titel keine Videos hat.
    /// </summary>
    public static (VideoRow Video, bool Resume)? For(LibraryModel model, long titleId)
    {
        var videos = model.VideosOf(titleId);
        if (videos.Count == 0) return null;

        var items = VideoVersions.Items(videos);
        bool Watched(VideoRow v) => model.Db.GetPlayback(v.VideoId) is { Watched: true };

        if (model.Continue.FirstOrDefault(c => c.TitleId == titleId) is { } started
            && videos.FirstOrDefault(v => v.VideoId == started.VideoId) is { } resumable)
        {
            if (model.PathOf(resumable) is not null) return (resumable, true);

            // Die Datei mit dem Fortschritt ist nicht erreichbar (Laufwerk abgesteckt): dieselbe Folge aus einer anderen Datei, wenn es eine gibt.
            var other = model.BestVersion(items.First(item => item.Any(v => v.VideoId == resumable.VideoId)));
            if (model.PathOf(other) is null) return (resumable, true);
            return (other, model.Db.GetPlayback(other.VideoId) is { Watched: false, PositionSeconds: > 0 });
        }

        var next = items.FirstOrDefault(item => !item.Any(Watched)) ?? items[0];
        return (model.BestVersion(next), false);
    }
}
