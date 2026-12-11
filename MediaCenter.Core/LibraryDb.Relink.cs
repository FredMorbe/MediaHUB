namespace MediaCenter.Core;

/// <summary>Die Datei hinter einem Video, wie die Bibliothek sie kennt.</summary>
public sealed record VideoFileInfo(long FileId, long VolumeId, string RelPath, long Size, string? Fingerprint, string? Container);

// Eine Videodatei von Hand an einen neuen Ort verknüpfen (verschoben, umbenannt, auf ein anderes Laufwerk gezogen).
public sealed partial class LibraryDb
{
    public VideoFileInfo? GetVideoFile(long videoId)
    {
        using var cmd = Command("""
            SELECT f.id, f.volume_id, f.rel_path, f.size, f.fingerprint, f.container
            FROM videos v JOIN files f ON f.id = v.file_id WHERE v.id = $id
            """, ("$id", videoId));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new VideoFileInfo(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetInt64(3), r.GetStringOrNull(4), r.GetStringOrNull(5)) : null;
    }

    /// <summary>Das Video, dessen Datei an diesem Ort steht (null: dort ist keine Datei bekannt oder sie gehört keinem Video, etwa einem Musiktitel).</summary>
    public long? FindVideoAt(long volumeId, string relPath) => Scalar<long?>(
        "SELECT v.id FROM files f JOIN videos v ON v.file_id = f.id WHERE f.volume_id = $vol AND f.rel_path = $rel",
        ("$vol", volumeId), ("$rel", relPath));

    /// <summary>
    /// Die Datei des Eintrags liegt jetzt dort: Ort, Größe, Zeit, Fingerabdruck und Streams werden neu gesetzt, Datei-, Video- und Titel-Zuordnung samt
    /// Nutzerdaten (Fortschritt, Untertitel, Farbe, Merkliste) bleiben. Titel und Staffel/Folge werden bewusst nicht neu gelesen. Der neue Ort wird, wenn
    /// noch keine Quelle ihn abdeckt, als Datei-Quelle eingetragen, damit ein Scan die Datei nicht wieder als fehlend meldet; eine Quelle, die die alte
    /// Datei einzeln war, zieht mit. Stand die neue Datei in der Liste „Entfernte Einträge“, kommt sie dort heraus.
    /// </summary>
    /// <exception cref="InvalidOperationException">Die Datei ist unbekannt oder der neue Ort gehört schon einer anderen Datei.</exception>
    public void RelinkFileTo(long fileId, long volumeId, string relPath, long size, DateTime mtimeUtc, ProbeResult probe, string fingerprint) => InTransaction(() =>
    {
        long oldVolume;
        string oldRel;
        using (var cmd = Command("SELECT volume_id, rel_path FROM files WHERE id = $id", ("$id", fileId)))
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read()) throw new InvalidOperationException($"Datei {fileId} ist nicht in der Bibliothek.");
            oldVolume = r.GetInt64(0);
            oldRel = r.GetString(1);
        }

        var taken = Scalar<long?>("SELECT id FROM files WHERE volume_id = $vol AND rel_path = $rel AND id <> $id",
            ("$vol", volumeId), ("$rel", relPath), ("$id", fileId));
        if (taken is not null) throw new InvalidOperationException($"Der Pfad {relPath} gehört schon einer anderen Datei der Bibliothek.");

        var video = probe.Video;
        Run("""
            UPDATE files SET volume_id = $vol, rel_path = $rel, size = $size, mtime_utc = $mtime, missing = 0, duration_sec = $duration,
                             container = $container, width = $width, height = $height, video_codec = $codec, is_hdr = $hdr, fingerprint = $fp
            WHERE id = $id
            """,
            ("$vol", volumeId), ("$rel", relPath), ("$size", size), ("$mtime", Utc(mtimeUtc)), ("$duration", probe.DurationSeconds),
            ("$container", probe.Container), ("$width", video?.Width), ("$height", video?.Height), ("$codec", video?.Codec),
            ("$hdr", (int)probe.Hdr), ("$fp", fingerprint), ("$id", fileId));

        Run("DELETE FROM streams WHERE file_id = $file", ("$file", fileId));
        foreach (var s in probe.Streams)
        {
            Run("""
                INSERT INTO streams (file_id, idx, type, codec, profile, channels, language, title, is_default, is_forced)
                VALUES ($file, $idx, $type, $codec, $profile, $channels, $lang, $title, $default, $forced)
                """,
                ("$file", fileId), ("$idx", s.Index), ("$type", s.Type), ("$codec", s.Codec), ("$profile", s.Profile),
                ("$channels", s.Channels), ("$lang", s.Language), ("$title", s.Title),
                ("$default", s.IsDefault ? 1 : 0), ("$forced", s.IsForced ? 1 : 0));
        }

        Run("DELETE FROM removed_files WHERE volume_id = $vol AND rel_path = $rel", ("$vol", volumeId), ("$rel", relPath));

        // Eine einzeln hinzugefügte alte Datei war selbst die Quelle: die Quelle zieht mit (gibt es am neuen Ort schon eine, fällt die alte weg).
        Run("UPDATE OR IGNORE sources SET volume_id = $vol, rel_path = $rel WHERE volume_id = $oldVol AND kind = 'file' AND rel_path = $oldRel",
            ("$vol", volumeId), ("$rel", relPath), ("$oldVol", oldVolume), ("$oldRel", oldRel));
        Run("DELETE FROM sources WHERE volume_id = $oldVol AND kind = 'file' AND rel_path = $oldRel", ("$oldVol", oldVolume), ("$oldRel", oldRel));

        var covered = GetSources().Any(s => s.VolumeId == volumeId
            && (s.Kind == SourceKind.Folder ? IsUnder(relPath, s.RelPath) : s.RelPath.Equals(relPath, StringComparison.OrdinalIgnoreCase)));
        if (!covered) AddSource(volumeId, SourceKind.File, relPath);
    });
}
