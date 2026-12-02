namespace MediaCenter.Core;

/// <summary>Ein Stream einer Datei, wie ihn der Scan gespeichert hat.</summary>
public sealed record StoredStream(string Type, string? Codec, int? Channels, string? Language, string? Title, bool IsDefault, bool IsForced);

// Mehrere Dateien für denselben Film oder dieselbe Folge (Sprachen, Qualitäten, Kopien auf mehreren Laufwerken): die bevorzugte Version
// und das Zusammenlegen eines Eintrags, dessen Datei nicht mehr erreichbar ist, mit einer erreichbaren Kopie.
public sealed partial class LibraryDb
{
    /// <summary>Die Videos, die der Nutzer als bevorzugte Version markiert hat.</summary>
    public HashSet<long> GetPreferredVideoIds()
    {
        var ids = new HashSet<long>();
        using var cmd = Command("SELECT video_id FROM preferred_versions");
        using var r = cmd.ExecuteReader();
        while (r.Read()) ids.Add(r.GetInt64(0));
        return ids;
    }

    /// <summary>
    /// Macht dieses Video zur bevorzugten Version seines Films oder seiner Folge; eine andere Markierung am selben Film oder an derselben Folge fällt weg.
    /// </summary>
    /// <exception cref="InvalidOperationException">Das Video gibt es nicht oder es ist keinem Titel zugeordnet (Inbox).</exception>
    public void SetPreferredVersion(long videoId) => InTransaction(() =>
    {
        long? titleId;
        string? kind;
        int? season, episode;
        using (var cmd = Command("SELECT v.title_id, t.kind, v.season, v.episode FROM videos v LEFT JOIN titles t ON t.id = v.title_id WHERE v.id = $id", ("$id", videoId)))
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read()) throw new InvalidOperationException($"Video {videoId} ist nicht in der Bibliothek.");
            titleId = r.GetInt64OrNull(0);
            kind = r.GetStringOrNull(1);
            season = r.GetInt32OrNull(2);
            episode = r.GetInt32OrNull(3);
        }
        if (titleId is null) throw new InvalidOperationException("Ein Video aus der Inbox hat keine zweite Version; ordne es zuerst einem Titel zu.");

        // Bei einem Film zählen alle Dateien des Titels als Versionen, bei einer Serie die mit derselben Staffel und Folge.
        Run("""
            DELETE FROM preferred_versions WHERE video_id IN (
                SELECT id FROM videos WHERE id = $id OR (title_id = $title AND ($movie = 1 OR (season = $season AND episode = $episode))))
            """, ("$id", videoId), ("$title", titleId), ("$movie", kind == "movie" ? 1 : 0), ("$season", season), ("$episode", episode));
        Run("INSERT INTO preferred_versions (video_id) VALUES ($id)", ("$id", videoId));
    });

    public void ClearPreferredVersion(long videoId) => Run("DELETE FROM preferred_versions WHERE video_id = $id", ("$id", videoId));

    /// <summary>Die gespeicherten Streams (Ton, Untertitel …) der angegebenen Dateien, in Dateireihenfolge der Quelle.</summary>
    public Dictionary<long, List<StoredStream>> GetStreams(IEnumerable<long> fileIds)
    {
        var wanted = fileIds.ToHashSet();
        var result = new Dictionary<long, List<StoredStream>>();
        if (wanted.Count == 0) return result;

        using var cmd = Command("SELECT file_id, type, codec, channels, language, title, is_default, is_forced FROM streams ORDER BY file_id, idx");
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var fileId = r.GetInt64(0);
            if (!wanted.Contains(fileId)) continue;
            if (!result.TryGetValue(fileId, out var list)) result[fileId] = list = new List<StoredStream>();
            list.Add(new StoredStream(r.GetString(1), r.GetStringOrNull(2), r.GetInt32OrNull(3), r.GetStringOrNull(4), r.GetStringOrNull(5), r.GetInt32(6) == 1, r.GetInt32(7) == 1));
        }
        return result;
    }

    /// <summary>Fingerabdruck je Datei-Id (nur Dateien, für die einer berechnet wurde).</summary>
    public Dictionary<long, string> GetFingerprints()
    {
        var result = new Dictionary<long, string>();
        using var cmd = Command("SELECT id, fingerprint FROM files WHERE fingerprint IS NOT NULL");
        using var r = cmd.ExecuteReader();
        while (r.Read()) result[r.GetInt64(0)] = r.GetString(1);
        return result;
    }

    /// <summary>
    /// Legt zwei Einträge zu einem zusammen: <paramref name="keepVideoId"/> (meist der, dessen Datei nicht mehr erreichbar ist) zeigt danach auf die Datei
    /// von <paramref name="otherVideoId"/>; Titel, Fortschritt, Untertitel-, Farb- und Toneinstellungen, Cover und Sammlungen des behaltenen Eintrags
    /// bleiben. Der andere Eintrag verschwindet samt seinen eigenen Nutzerdaten; die Datei auf der Platte wird nie angefasst. Ein Titel, der dadurch
    /// ohne Video bleibt, wird mitgelöscht.
    /// </summary>
    /// <exception cref="InvalidOperationException">Ein Eintrag gibt es nicht, beide sind derselbe oder einer ist ein Musiktitel.</exception>
    public void RelinkVideo(long keepVideoId, long otherVideoId) => InTransaction(() =>
    {
        if (keepVideoId == otherVideoId) throw new InvalidOperationException("Ein Eintrag lässt sich nicht mit sich selbst zusammenlegen.");

        long keepFile = FileOfVideo(keepVideoId), otherFile = FileOfVideo(otherVideoId);
        long? otherTitle = Scalar<long?>("SELECT title_id FROM videos WHERE id = $id", ("$id", otherVideoId));

        long volumeId, size;
        string rel, mtime;
        double? duration;
        string? container, codec, fingerprint;
        int? width, height;
        int hdr;
        using (var cmd = Command("SELECT volume_id, rel_path, size, mtime_utc, duration_sec, container, width, height, video_codec, is_hdr, fingerprint FROM files WHERE id = $id", ("$id", otherFile)))
        using (var r = cmd.ExecuteReader())
        {
            r.Read();
            volumeId = r.GetInt64(0);
            rel = r.GetString(1);
            size = r.GetInt64(2);
            mtime = r.GetString(3);
            duration = r.IsDBNull(4) ? null : r.GetDouble(4);
            container = r.GetStringOrNull(5);
            width = r.GetInt32OrNull(6);
            height = r.GetInt32OrNull(7);
            codec = r.GetStringOrNull(8);
            hdr = r.GetInt32(9);
            fingerprint = r.GetStringOrNull(10);
        }

        Run("DELETE FROM streams WHERE file_id = $keep", ("$keep", keepFile));
        Run("UPDATE streams SET file_id = $keep WHERE file_id = $other", ("$keep", keepFile), ("$other", otherFile));
        Run("DELETE FROM files WHERE id = $other", ("$other", otherFile)); // Video und alle Nutzerdaten daran folgen; erst danach ist der Pfad frei
        Run("""
            UPDATE files SET volume_id = $vol, rel_path = $rel, size = $size, mtime_utc = $mtime, missing = 0, duration_sec = $duration,
                             container = $container, width = $width, height = $height, video_codec = $codec, is_hdr = $hdr, fingerprint = $fp
            WHERE id = $keep
            """,
            ("$vol", volumeId), ("$rel", rel), ("$size", size), ("$mtime", mtime), ("$duration", duration), ("$container", container),
            ("$width", width), ("$height", height), ("$codec", codec), ("$hdr", hdr), ("$fp", fingerprint), ("$keep", keepFile));

        if (otherTitle is { } title)
            Run("DELETE FROM titles WHERE id = $t AND id NOT IN (SELECT title_id FROM videos WHERE title_id IS NOT NULL)", ("$t", title));
    });

    private long FileOfVideo(long videoId) =>
        Scalar<long?>("SELECT file_id FROM videos WHERE id = $id", ("$id", videoId))
        ?? throw new InvalidOperationException($"Video {videoId} ist nicht in der Bibliothek.");
}
