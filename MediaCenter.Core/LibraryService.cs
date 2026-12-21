namespace MediaCenter.Core;

public sealed record ScanFailure(string Path, string Error);

/// <param name="Offline">Das Laufwerk der Quelle ist nicht angeschlossen; es wurde nichts verändert.</param>
/// <param name="Moved">Dateien, die der Scan an einem neuen Ort wiedergefunden hat; ihre Nutzerdaten sind mitgewandert (zählt nicht zu <paramref name="Added"/>).</param>
/// <param name="Restored">Dateien, die als fehlend galten und unverändert wieder an ihrem Platz liegen (zählt zusätzlich zu <paramref name="Unchanged"/>).</param>
public sealed record ScanResult(
    int Added, int Updated, int Unchanged, int MarkedMissing, IReadOnlyList<ScanFailure> Failures, bool Offline = false, int Moved = 0, int Restored = 0)
{
    public static ScanResult OfflineResult { get; } = new(0, 0, 0, 0, Array.Empty<ScanFailure>(), Offline: true);

    /// <summary>Volle Pfade der Dateien, die der Scan ausgelassen hat, weil der Nutzer sie aus der Bibliothek entfernt hat.</summary>
    public IReadOnlyList<string> SkippedRemoved { get; init; } = Array.Empty<string>();

    /// <summary>Gesetzt, wenn eine ausdrücklich hinzugefügte Datei schon in der Bibliothek war.</summary>
    public AlreadyThere? AlreadyThere { get; init; }
}

/// <param name="Title">Unter welchem Namen die Datei in der Bibliothek steht (Folgen mit „S01E02“); null = noch ohne Titel (Inbox).</param>
public sealed record AlreadyThere(string FileName, string? Title);

public sealed record UnresolvedVolume(VolumeInfo Volume, VolumeMatch Match);

/// <summary>
/// Eine geprüfte Datei als neuer Ort eines Videos. <see cref="SameContent"/>: true = Fingerabdruck und Größe stimmen mit der alten Datei überein,
/// false = sie unterscheiden sich (andere Fassung oder neu kodiert), null = die alte Datei hat keinen Fingerabdruck (nicht vergleichbar).
/// </summary>
public sealed record RelinkPlan(
    long VideoId, long FileId, VolumeInfo Volume, long? VolumeId, string RelPath, string FullPath, long Size, DateTime WrittenUtc,
    ProbeResult Probe, string Fingerprint, bool? SameContent, long? ExistingVideoId, string OldRelPath);

/// <summary>Welche bekannten Laufwerke gerade angeschlossen sind und wo.</summary>
public sealed record VolumeStatus(IReadOnlyDictionary<long, VolumeInfo> Connected, IReadOnlyList<UnresolvedVolume> Unresolved)
{
    /// <summary>Absoluter Pfad aktuell, oder null, wenn das Laufwerk nicht angeschlossen ist.</summary>
    public string? ResolvePath(long volumeId, string relPath) =>
        Connected.TryGetValue(volumeId, out var volume) ? Path.Combine(volume.RootPath, relPath) : null;
}

/// <summary>Ein Laufwerk ist nicht eindeutig zuzuordnen; der Nutzer muss entscheiden.</summary>
public sealed class VolumeConfirmationRequiredException(VolumeInfo volume, VolumeMatch match)
    : Exception($"Laufwerk {volume.RootPath} ({volume.Label}, {volume.Serial}) nicht eindeutig: {match.Reason}")
{
    public VolumeInfo Volume { get; } = volume;

    public VolumeMatch Match { get; } = match;
}

/// <summary>Quellen hinzufügen, Laufwerke auflösen und Quellen scannen.</summary>
public sealed class LibraryService(LibraryDb db, IVolumeProvider volumes, IMediaProbe probe)
{
    private static HashSet<string> AudioExtensions => MediaExtensions.Audio;

    /// <summary>Gleicht angeschlossene Laufwerke mit den bekannten ab und merkt sich ihren aktuellen Einhängepunkt.</summary>
    public VolumeStatus RefreshVolumes()
    {
        var mounted = volumes.GetMountedVolumes();
        var known = db.GetVolumes();
        var connected = new Dictionary<long, VolumeInfo>();
        var unresolved = new List<UnresolvedVolume>();

        foreach (var volume in mounted)
        {
            var match = VolumeMatcher.Match(volume, known, mounted);
            switch (match.Kind)
            {
                case VolumeMatchKind.Matched:
                    db.TouchVolume(match.VolumeId!.Value, volume);
                    connected[match.VolumeId.Value] = volume;
                    break;
                case VolumeMatchKind.NeedsConfirmation when match.Candidates.Count > 0:
                    unresolved.Add(new UnresolvedVolume(volume, match));
                    break;
            }
        }
        return new VolumeStatus(connected, unresolved);
    }

    public async Task<(long SourceId, ScanResult Scan)> AddFolderAsync(string folder, CancellationToken ct = default)
    {
        var full = Path.GetFullPath(folder);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"Ordner existiert nicht: {full}");
        return await AddAndScanAsync(full, SourceKind.Folder, ct);
    }

    public async Task<(long SourceId, ScanResult Scan)> AddFileAsync(string file, CancellationToken ct = default)
    {
        var full = Path.GetFullPath(file);
        if (!File.Exists(full)) throw new FileNotFoundException($"Datei existiert nicht: {full}", full);
        return await AddAndScanAsync(full, SourceKind.File, ct);
    }

    private async Task<(long, ScanResult)> AddAndScanAsync(string fullPath, SourceKind kind, CancellationToken ct)
    {
        var mounted = volumes.GetMountedVolumes();
        var volume = FindVolume(fullPath, mounted)
            ?? throw new NotSupportedException(
                $"'{fullPath}' liegt auf keinem unterstützten lokalen Laufwerk (Netzlaufwerke werden noch nicht unterstützt).");

        var match = VolumeMatcher.Match(volume, db.GetVolumes(), mounted);
        var volumeId = match.Kind switch
        {
            VolumeMatchKind.Matched => match.VolumeId!.Value,
            VolumeMatchKind.New => db.AddVolume(volume),
            _ => throw new VolumeConfirmationRequiredException(volume, match),
        };

        var rel = Path.GetRelativePath(volume.RootPath, fullPath);
        if (rel == ".") rel = "";
        if (kind == SourceKind.File) db.UnremoveFile(volumeId, rel); // wer eine entfernte Datei ausdrücklich hinzufügt, will sie wieder
        var known = kind == SourceKind.File && db.GetFilesUnder(volumeId, rel).ContainsKey(rel);
        var sourceId = db.AddSource(volumeId, kind, rel);

        var status = RefreshVolumes();
        var source = db.GetSources().Single(s => s.Id == sourceId);
        var result = await ScanAsync(source, status, ct);
        if (known) result = result with { AlreadyThere = new AlreadyThere(Path.GetFileName(fullPath), LibraryNameOf(volumeId, rel)) };
        return (sourceId, result);
    }

    private string? LibraryNameOf(long volumeId, string relPath)
    {
        bool Here(long volume, string rel) => volume == volumeId && rel.Equals(relPath, StringComparison.OrdinalIgnoreCase);

        if (db.ListVideos().FirstOrDefault(v => Here(v.VolumeId, v.RelPath)) is { } video)
        {
            return video is { Season: { } season, Episode: { } episode, TitleName: { } series } ? $"{series} S{season:00}E{episode:00}" : video.TitleName;
        }
        return db.ListTracks().FirstOrDefault(t => Here(t.VolumeId, t.RelPath))?.Title;
    }

    /// <summary>
    /// Prüft eine vom Nutzer gewählte Datei als neuen Ort eines Videos, ohne die Bibliothek zu ändern: Laufwerk, Pfad, Videostream, Fingerabdruck.
    /// Gehört der Ort schon einem anderen Video der Bibliothek, steht es in <see cref="RelinkPlan.ExistingVideoId"/>; dann gibt es nichts zu verknüpfen,
    /// sondern beide Einträge ließen sich zusammenlegen (<see cref="LibraryDb.RelinkVideo"/>).
    /// </summary>
    /// <exception cref="FileNotFoundException">Die Datei gibt es nicht.</exception>
    /// <exception cref="NotSupportedException">Kein lokales Laufwerk, oder das Video ist eine Disc.</exception>
    /// <exception cref="VolumeConfirmationRequiredException">Das Laufwerk gleicht einem bekannten, ist aber nicht sicher dasselbe.</exception>
    /// <exception cref="InvalidDataException">Die Datei enthält kein Bild.</exception>
    /// <exception cref="ArgumentException">Das Video gibt es nicht.</exception>
    public async Task<RelinkPlan> PlanRelinkAsync(long videoId, string newPath, CancellationToken ct = default)
    {
        var old = db.GetVideoFile(videoId) ?? throw new ArgumentException($"Video {videoId} ist nicht in der Bibliothek.", nameof(videoId));
        if (DiscDetector.FromContainer(old.Container) != DiscKind.None)
            throw new NotSupportedException("Eine DVD oder Blu-ray lässt sich nicht von Hand neu verknüpfen; Ordner oder Abbild neu hinzufügen.");

        var full = Path.GetFullPath(newPath);
        if (!File.Exists(full)) throw new FileNotFoundException($"Datei existiert nicht: {full}", full);
        if (DiscDetector.IsImage(full)) throw new NotSupportedException("Ein Disc-Abbild lässt sich nicht von Hand neu verknüpfen; als Datei hinzufügen.");

        var mounted = volumes.GetMountedVolumes();
        var volume = FindVolume(full, mounted)
            ?? throw new NotSupportedException($"'{full}' liegt auf keinem unterstützten lokalen Laufwerk (Netzlaufwerke werden noch nicht unterstützt).");
        var match = VolumeMatcher.Match(volume, db.GetVolumes(), mounted);
        long? volumeId = match.Kind switch
        {
            VolumeMatchKind.Matched => match.VolumeId!.Value,
            VolumeMatchKind.New => null, // wird erst beim Übernehmen angelegt
            _ => throw new VolumeConfirmationRequiredException(volume, match),
        };
        var rel = Path.GetRelativePath(volume.RootPath, full);

        long? existing = volumeId is { } vol ? db.FindVideoAt(vol, rel) : null;
        if (existing == videoId) existing = null; // dieselbe Datei an derselben Stelle: ein erneutes Prüfen am alten Ort

        var result = await probe.ProbeAsync(full, ct);
        if (result.Video is null) throw new InvalidDataException("Datei enthält keinen Videostream.");

        var info = new FileInfo(full);
        var fingerprint = FileFingerprint.Compute(full);
        bool? same = old.Fingerprint is { } known ? known == fingerprint && old.Size == info.Length : null;
        return new RelinkPlan(videoId, old.FileId, volume, volumeId, rel, full, info.Length, info.LastWriteTimeUtc, result, fingerprint, same, existing, old.RelPath);
    }

    /// <summary>Übernimmt eine geprüfte Datei als neuen Ort des Videos; Fortschritt und Einstellungen bleiben.</summary>
    /// <exception cref="InvalidOperationException">Der Plan ist veraltet (der Ort gehört inzwischen einer anderen Datei).</exception>
    public void ApplyRelink(RelinkPlan plan)
    {
        if (plan.ExistingVideoId is not null) throw new InvalidOperationException("Dieser Ort gehört schon einem anderen Eintrag; die beiden lassen sich nur zusammenlegen.");
        var volumeId = plan.VolumeId ?? db.AddVolume(plan.Volume);
        db.RelinkFileTo(plan.FileId, volumeId, plan.RelPath, plan.Size, plan.WrittenUtc, plan.Probe, plan.Fingerprint);
    }

    /// <summary>Scannt alle Quellen; Quellen auf abgesteckten Laufwerken werden übersprungen.</summary>
    public async Task<IReadOnlyList<(Source Source, ScanResult Result)>> RescanAllAsync(CancellationToken ct = default)
    {
        var status = RefreshVolumes();
        var results = new List<(Source, ScanResult)>();
        foreach (var source in db.GetSources())
        {
            results.Add((source, await ScanAsync(source, status, ct)));
        }
        return results;
    }

    /// <summary>Nur ein Scan zur Zeit: die automatische Aktualisierung und der Knopf „Neu scannen“ dürfen sich nicht überlappen.</summary>
    private readonly SemaphoreSlim _scanLock = new(1, 1);

    public async Task<ScanResult> ScanAsync(Source source, VolumeStatus status, CancellationToken ct = default)
    {
        await _scanLock.WaitAsync(ct);
        try
        {
            return await ScanCoreAsync(source, status, ct);
        }
        finally
        {
            _scanLock.Release();
        }
    }

    private async Task<ScanResult> ScanCoreAsync(Source source, VolumeStatus status, CancellationToken ct)
    {
        if (!status.Connected.TryGetValue(source.VolumeId, out var volume)) return ScanResult.OfflineResult;

        var absolute = Path.Combine(volume.RootPath, source.RelPath);
        var known = db.GetFilesUnder(source.VolumeId, source.RelPath);
        var removed = db.GetRemovedFiles(source.VolumeId);
        var withoutFingerprint = db.GetFileIdsWithoutFingerprint();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var movedIds = new HashSet<long>();
        var failures = new List<ScanFailure>();
        var skippedRemoved = new List<string>();
        int added = 0, updated = 0, unchanged = 0, moved = 0, restored = 0;

        foreach (var entry in EnumerateEntries(source, absolute))
        {
            ct.ThrowIfCancellationRequested();

            var path = entry.Path;
            var rel = Path.GetRelativePath(volume.RootPath, path);
            if (removed.Contains(rel)) // vom Nutzer aus der Bibliothek entfernt, liegt aber noch auf der Platte
            {
                skippedRemoved.Add(path);
                continue;
            }
            seen.Add(rel);

            // Eine Disc als Ordner ist eine Einheit: Größe und Zeit stehen für alle ihre Dateien.
            long length;
            DateTime written;
            try
            {
                (length, written) = entry.Disc != DiscKind.None ? DiscDetector.Signature(path) : (new FileInfo(path).Length, new FileInfo(path).LastWriteTimeUtc);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add(new ScanFailure(path, ex.Message));
                continue;
            }

            if (known.TryGetValue(rel, out var existing) && existing.Size == length &&
                existing.MtimeUtc == written.ToString("O"))
            {
                if (existing.Missing)
                {
                    db.SetMissing(existing.Id, false);
                    restored++;
                }
                if (withoutFingerprint.Contains(existing.Id))
                {
                    try
                    {
                        db.SetFingerprint(existing.Id, entry.Disc != DiscKind.None ? DiscDetector.Fingerprint(path) : FileFingerprint.Compute(path));
                    }
                    catch (IOException ex)
                    {
                        failures.Add(new ScanFailure(path, ex.Message));
                    }
                }
                unchanged++;
                continue;
            }

            try
            {
                var fingerprint = entry.Disc != DiscKind.None ? DiscDetector.Fingerprint(path) : FileFingerprint.Compute(path);
                var wasKnown = known.ContainsKey(rel);
                if (!wasKnown && FindMovedFile(fingerprint, length, status) is { } before)
                {
                    db.MoveFile(before.FileId, source.VolumeId, rel);
                    movedIds.Add(before.FileId);
                    moved++;
                }

                ProbeResult result;
                if (entry.IsDisc)
                {
                    if (probe is not IDiscProbe discProbe) throw new NotSupportedException("Dieser Scan kann keine DVD und Blu-ray lesen.");
                    result = (await discProbe.ProbeDiscAsync(path, entry.Disc, ct)).Result;
                }
                else
                {
                    result = await probe.ProbeAsync(path, ct);
                }
                var isAudio = !entry.IsDisc && AudioExtensions.Contains(Path.GetExtension(path));
                if (isAudio && !result.HasAudio) throw new InvalidDataException("Datei enthält keinen Audiostream.");
                if (!isAudio && result.Video is null) throw new InvalidDataException("Datei enthält keinen Videostream.");
                var fileId = db.UpsertFile(source.VolumeId, rel, length, written, result, fingerprint);
                if (isAudio) db.ApplyTrack(fileId, TrackTags.From(result.Tags, path));
                else db.ApplyScanned(fileId, FileNameParser.Parse(path));
                if (wasKnown) updated++;
                else if (!movedIds.Contains(fileId)) added++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add(new ScanFailure(path, ex.Message));
            }
        }

        // Fehlt etwas auf einem angeschlossenen Laufwerk, wird es nur markiert, nie gelöscht.
        var missing = known.Where(k => !seen.Contains(k.Key) && !k.Value.Missing && !movedIds.Contains(k.Value.Id)).Select(k => k.Value.Id).ToList();
        foreach (var id in missing) db.SetMissing(id, true);
        db.MergeSameNameSeries(); // neue Folgen können unter einer anderen Schreibweise im Dateinamen gekommen sein

        return new ScanResult(added, updated, unchanged, missing.Count, failures, Moved: moved, Restored: restored) { SkippedRemoved = skippedRemoved };
    }

    /// <summary>
    /// Eine bekannte Datei mit gleichem Fingerabdruck, die an ihrem alten Ort nicht mehr liegt: dann wurde sie verschoben.
    /// Liegt das Laufwerk der alten Datei nicht an, bleibt es bei „unbekannt“ (die Datei könnte dort noch sein); Kopien, bei denen das
    /// Original noch liegt, bleiben eigene Einträge.
    /// </summary>
    private FileLocation? FindMovedFile(string fingerprint, long size, VolumeStatus status)
    {
        foreach (var candidate in db.FindFilesByFingerprint(fingerprint, size))
        {
            var oldPath = status.ResolvePath(candidate.VolumeId, candidate.RelPath);
            if (oldPath is not null && !File.Exists(oldPath)) return candidate;
        }
        return null;
    }

    private static IEnumerable<ScanEntry> EnumerateEntries(Source source, string absolute)
    {
        if (source.Kind == SourceKind.File)
            return File.Exists(absolute) ? new[] { new ScanEntry(absolute, DiscKind.None, DiscDetector.IsImage(absolute)) } : Array.Empty<ScanEntry>();
        if (!Directory.Exists(absolute)) return Array.Empty<ScanEntry>();

        return DiscDetector.Enumerate(absolute);
    }

    /// <summary>Das Laufwerk mit dem längsten passenden Einhängepunkt.</summary>
    private static VolumeInfo? FindVolume(string fullPath, IReadOnlyList<VolumeInfo> mounted)
    {
        var path = fullPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return mounted
            .Where(v => path.StartsWith(v.RootPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(v => v.RootPath.Length)
            .FirstOrDefault();
    }
}
