namespace MediaCenter.Core;

/// <summary>
/// Ein Film oder eine Folge kann in mehreren Dateien vorliegen (Sprachen, Qualitäten, Kopien auf mehreren Laufwerken). Das hier ordnet die Dateien zu
/// Einträgen und wählt, welche Datei beim Abspielen läuft. Reine Berechnung.
/// </summary>
public static class VideoVersions
{
    /// <summary>
    /// Fasst die Videos eines Titels zu Einträgen zusammen: bei einem Film sind alle Dateien Versionen desselben Films, bei einer Serie die mit
    /// gleicher Staffel und Folge; ein Video ohne Nummer steht für sich. Die Reihenfolge folgt dem ersten Auftreten.
    /// </summary>
    public static List<List<VideoRow>> Items(IEnumerable<VideoRow> videos)
    {
        var groups = new List<List<VideoRow>>();
        var index = new Dictionary<(int, int), List<VideoRow>>();
        List<VideoRow>? movie = null;
        foreach (var video in videos)
        {
            List<VideoRow>? group;
            if (video.TitleKind == TitleKind.Movie)
            {
                group = movie;
            }
            else if (video.Season is { } season && video.Episode is { } episode)
            {
                index.TryGetValue((season, episode), out group);
            }
            else
            {
                groups.Add(new List<VideoRow> { video });
                continue;
            }

            if (group is null)
            {
                group = new List<VideoRow>();
                groups.Add(group);
                if (video.TitleKind == TitleKind.Movie) movie = group;
                else index[(video.Season!.Value, video.Episode!.Value)] = group;
            }
            group.Add(video);
        }
        return groups;
    }

    /// <summary>
    /// Die Version, die laufen soll: eine erreichbare vor einer unerreichbaren, dann die vom Nutzer bevorzugte, dann die höher aufgelöste, zuletzt die
    /// ältere in der Bibliothek (stabil). Sind alle unerreichbar, kommt trotzdem eine zurück; die Meldung „nicht erreichbar“ gehört dem Aufrufer.
    /// </summary>
    public static VideoRow Best(IReadOnlyList<VideoRow> versions, Func<VideoRow, bool> isOnline, IReadOnlySet<long> preferred)
    {
        if (versions.Count == 0) throw new ArgumentException("Ein Eintrag braucht mindestens eine Version.", nameof(versions));

        return versions
            .OrderByDescending(isOnline)
            .ThenByDescending(v => preferred.Contains(v.VideoId))
            .ThenByDescending(v => v.Height ?? 0)
            .ThenBy(v => v.VideoId)
            .First();
    }
}
