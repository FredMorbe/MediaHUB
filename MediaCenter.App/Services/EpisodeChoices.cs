using System.IO;
using MediaCenter.App.Player;
using MediaCenter.Core;

namespace MediaCenter.App.Services;

/// <summary>Die Folgen einer Serie als Auswahlliste (Player und „Folge wählen“ auf der Startseite).</summary>
public static class EpisodeChoices
{
    /// <summary>Alle Folgen des Titels nach Staffel und Folge, je Folge die Version, die laufen würde; ohne Folgennummer steht der Dateiname.</summary>
    public static IReadOnlyList<EpisodeChoice> For(LibraryModel model, long titleId)
    {
        var ordered = model.VideosOf(titleId)
            .OrderBy(v => v.Season ?? int.MaxValue)
            .ThenBy(v => v.Episode ?? int.MaxValue)
            .ThenBy(v => v.RelPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return VideoVersions.Items(ordered)
            .Select(item =>
            {
                var v = model.BestVersion(item);
                return new EpisodeChoice(
                    v.VideoId, v.Season, v.Episode is { } n ? $"Folge {n}" : Path.GetFileNameWithoutExtension(v.RelPath),
                    item.Any(x => model.Db.GetPlayback(x.VideoId) is { Watched: true }), model.PathOf(v) is not null);
            })
            .ToList();
    }
}
