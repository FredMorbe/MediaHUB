namespace MediaCenter.Core;

/// <summary>Ein Video, das auf dem Laufwerk einen anderen Namen bekommen hat.</summary>
public sealed record LibraryPathMove(long VolumeId, string OldRel, string NewRel, string NewFullPath);

/// <summary>Zuordnung eines Videos vor einer Sammel-Umbenennung, zum Zurücknehmen.</summary>
public sealed record LibraryAssignment(long FileId, bool Unassigned, int? Season, int? Episode);

public sealed partial class LibraryDb
{
    /// <summary>
    /// Führt die Pfade nach einer Sammel-Umbenennung mit (auch Ketten und Tausche). Titel, Fortschritt und Einstellungen bleiben am Eintrag.
    /// Nur ein noch nicht zugeordnetes Video wird mit dem neuen Namen neu erkannt, und bei einer Serienfolge folgt die Nummer einem eindeutig
    /// gelesenen „S01E02“. Dateien, die die Bibliothek nicht kennt, werden übergangen.
    /// </summary>
    /// <param name="restore">Beim Zurücknehmen: die Zuordnung von vorher.</param>
    /// <returns>Die Zuordnung vor der Umbenennung.</returns>
    /// <exception cref="Microsoft.Data.Sqlite.SqliteException">Ein neuer Pfad gehört schon einem anderen Eintrag.</exception>
    public IReadOnlyList<LibraryAssignment> RenameFilePaths(IReadOnlyList<LibraryPathMove> moves, IReadOnlyList<LibraryAssignment>? restore = null) => InTransaction(() =>
    {
        // Erst alle auf einen Zwischenpfad („|“ kommt in keinem Dateinamen vor), dann auf den neuen: so stören sich Ketten und Tausche nicht.
        var fileIds = new long?[moves.Count];
        for (var i = 0; i < moves.Count; i++)
        {
            var move = moves[i];
            fileIds[i] = Scalar<long?>("SELECT id FROM files WHERE volume_id = $vol AND rel_path = $rel", ("$vol", move.VolumeId), ("$rel", move.OldRel));
            MovePath(move.VolumeId, move.OldRel, $"|{i}");
        }

        var before = new List<LibraryAssignment>();
        for (var i = 0; i < moves.Count; i++)
        {
            var move = moves[i];
            MovePath(move.VolumeId, $"|{i}", move.NewRel);
            if (fileIds[i] is not { } fileId) continue;

            long? title;
            int? season, episode;
            bool locked;
            using (var cmd = Command("SELECT title_id, season, episode, locked FROM videos WHERE file_id = $id", ("$id", fileId)))
            using (var r = cmd.ExecuteReader())
            {
                if (!r.Read()) continue;
                (title, season, episode, locked) = (r.GetInt64OrNull(0), r.GetInt32OrNull(1), r.GetInt32OrNull(2), r.GetInt32(3) == 1);
            }
            before.Add(new LibraryAssignment(fileId, title is null, season, episode));
            if (locked) continue;

            var previous = restore?.FirstOrDefault(a => a.FileId == fileId);
            var parsed = FileNameParser.Parse(move.NewFullPath);
            if (previous is { Unassigned: true } || (restore is null && title is null)) ApplyScanned(fileId, parsed);
            else if (previous is not null) SetEpisodeNumber(fileId, previous.Season, previous.Episode);
            else if (restore is null && season is not null && parsed is { Certain: true, Kind: VideoKind.Episode }) SetEpisodeNumber(fileId, parsed.Season, parsed.Episode);
        }
        return before;
    });

    private void SetEpisodeNumber(long fileId, int? season, int? episode) =>
        Run("UPDATE videos SET season = $s, episode = $e WHERE file_id = $id", ("$s", season), ("$e", episode), ("$id", fileId));

    /// <summary>Der Pfad steht an bis zu drei Stellen: Datei, einzeln hinzugefügte Quelle und „aus dem Mediacenter entfernt“.</summary>
    private void MovePath(long volumeId, string from, string to)
    {
        var args = new (string, object?)[] { ("$vol", volumeId), ("$from", from), ("$to", to) };
        Run("UPDATE files SET rel_path = $to WHERE volume_id = $vol AND rel_path = $from", args);
        Run("UPDATE sources SET rel_path = $to WHERE volume_id = $vol AND kind = 'file' AND rel_path = $from", args);
        Run("UPDATE OR REPLACE removed_files SET rel_path = $to WHERE volume_id = $vol AND rel_path = $from", args);
    }
}
