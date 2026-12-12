using System.Text.RegularExpressions;

namespace MediaCenter.Core;

/// <summary>Ein Ordner einer Quelle, auf den der <see cref="FolderWatcher"/> achtet.</summary>
public sealed record WatchTarget(long SourceId, string Path);

/// <summary>
/// Beobachtet die Ordner der Quellen und meldet, bei welchen etwas hinzukam, wegfiel oder umbenannt wurde. Ereignisse werden gesammelt und erst
/// gemeldet, wenn <c>settle</c> lang nichts mehr kam. Stille heißt aber nicht fertig: Beim Kopieren meldet Windows oft nur den Anfang und das
/// Schließen der Datei. Was noch zum Schreiben offen ist, wird deshalb zurückgehalten. Der Watcher fasst die Datenbank nicht an: Er meldet
/// nur Quell-Ids, das Scannen macht der Aufrufer auf seinem Thread. <see cref="Changed"/> und <see cref="Faulted"/> kommen auf einem Thread-Pool-Thread.
/// </summary>
public sealed partial class FolderWatcher(TimeSpan settle) : IDisposable
{
    private readonly object _gate = new();
    private readonly List<FileSystemWatcher> _watchers = new();

    /// <summary>Noch nicht gemeldete Änderungen; der Wert sagt, ob die Datei beim letzten Nachsehen noch zum Schreiben offen war.</summary>
    private readonly Dictionary<(long SourceId, string Path), bool> _changes = new();

    /// <summary>Quellen, die auf jeden Fall zu melden sind, weil Windows bei ihnen Änderungen verpasst haben kann.</summary>
    private readonly HashSet<long> _missed = new();
    private Timer? _timer;
    private bool _disposed;

    /// <summary>Zählt die Beobachtungen: Ereignisse, die nach <see cref="Stop"/> oder einem neuen <see cref="Watch"/> noch eintreffen, gehören zur alten und zählen nicht.</summary>
    private int _generation;

    /// <summary>Quellen, bei denen sich etwas geändert hat; sie gehören neu gescannt.</summary>
    public event Action<IReadOnlyList<long>>? Changed;

    /// <summary>Windows hat die Beobachtung einer Quelle beendet oder konnte nicht alles melden (Ordner weg, Netzwerk, Puffer voll); die Quelle wird trotzdem zum Scannen gemeldet.</summary>
    public event Action<long, string>? Faulted;

    /// <summary>Anzahl der beobachteten Ordner.</summary>
    public int Count
    {
        get
        {
            lock (_gate) return _watchers.Count;
        }
    }

    /// <summary>
    /// Ersetzt die beobachteten Ordner. Ordner, die sich nicht beobachten lassen (verschwunden, kein Zugriff), kommen mit dem Grund zurück,
    /// die übrigen werden beobachtet.
    /// </summary>
    public IReadOnlyList<(WatchTarget Target, string Error)> Watch(IEnumerable<WatchTarget> targets)
    {
        var failures = new List<(WatchTarget, string)>();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopWatchers();
            var generation = ++_generation;
            foreach (var target in targets)
            {
                try
                {
                    var watcher = new FileSystemWatcher(target.Path)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                        InternalBufferSize = 64 * 1024,
                    };
                    var id = target.SourceId;
                    watcher.Created += (_, e) => OnEvent(id, e.FullPath, generation, created: true);
                    watcher.Changed += (_, e) => OnEvent(id, e.FullPath, generation);
                    watcher.Deleted += (_, e) => OnEvent(id, e.FullPath, generation);
                    watcher.Renamed += (_, e) =>
                    {
                        OnEvent(id, e.OldFullPath, generation);
                        OnEvent(id, e.FullPath, generation);
                    };
                    watcher.Error += (_, e) =>
                    {
                        if (generation != _generation) return;
                        Faulted?.Invoke(id, e.GetException().Message);
                        QueueMissed(id, generation); // gerade jetzt kann etwas verpasst worden sein
                    };
                    watcher.EnableRaisingEvents = true;
                    _watchers.Add(watcher);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                    failures.Add((target, ex.Message));
                }
            }
        }
        return failures;
    }

    /// <summary>Beendet die Beobachtung und verwirft, was noch nicht gemeldet wurde.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            StopWatchers();
            _generation++;
            _changes.Clear();
            _missed.Clear();
            _timer?.Dispose();
            _timer = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
    }

    /// <summary>
    /// Ob eine Änderung an diesem Pfad einen Scan wert ist: Medien-Dateien, und alles, was wie ein Ordner aussieht (keine oder keine übliche Endung:
    /// beim Löschen eines Ordners meldet Windows nur den Ordner, nicht die Dateien darin). Zwischendateien (.tmp, .part), Untertitel und Bilder zählen nicht.
    /// </summary>
    public static bool IsRelevant(string path)
    {
        var extension = Path.GetExtension(path);
        if (extension.Length == 0 || !PlainExtension().IsMatch(extension)) return true;
        return MediaExtensions.Video.Contains(extension) || MediaExtensions.Audio.Contains(extension) || DiscDetector.WatchedExtensions.Contains(extension);
    }

    [GeneratedRegex(@"^\.[A-Za-z0-9]{1,5}$")]
    private static partial Regex PlainExtension();

    private void OnEvent(long sourceId, string path, int generation, bool created = false)
    {
        if (!IsRelevant(path)) return;
        lock (_gate)
        {
            if (_disposed || generation != _generation) return;
            // Nur beim Anlegen sofort nachsehen: Das Ereignis zum Schließen kann noch unterwegs sein, wenn die Ruhepause endet.
            _changes[(sourceId, path)] = created && IsBeingWritten(path);
            Restart();
        }
    }

    private void QueueMissed(long sourceId, int generation)
    {
        lock (_gate)
        {
            if (_disposed || generation != _generation) return;
            _missed.Add(sourceId);
            Restart();
        }
    }

    /// <summary>Beginnt die Ruhepause von vorn. Nur unter <c>_gate</c> aufrufen.</summary>
    private void Restart()
    {
        _timer ??= new Timer(_ => Flush());
        _timer.Change(settle, Timeout.InfiniteTimeSpan);
    }

    private void Flush()
    {
        long[] ids;
        lock (_gate)
        {
            if (_disposed) return;

            var held = new List<(long SourceId, string Path)>();
            foreach (var (change, wasOpen) in _changes.ToArray())
            {
                var open = IsBeingWritten(change.Path);
                _changes[change] = open;
                // Gerade erst geschlossen: noch eine Ruhepause abwarten, damit das Ereignis dazu nicht zu einer zweiten Meldung führt.
                if (open || wasOpen) held.Add(change);
            }

            // Ein Ordner, in dem noch geschrieben wird, ist auch nicht fertig (Windows meldet ihn zusammen mit den Dateien darin).
            var ready = _changes.Keys.Where(change => !held.Any(h => h == change || IsInside(h.Path, change.Path))).ToList();
            foreach (var change in ready)
            {
                _changes.Remove(change);
                _missed.Add(change.SourceId);
            }
            ids = _missed.Order().ToArray();
            _missed.Clear();
            if (_changes.Count > 0) Restart();
        }
        if (ids.Length > 0) Changed?.Invoke(ids);
    }

    private static bool IsInside(string path, string folder) => path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>Ob jemand die Datei gerade zum Schreiben offen hat (dann verweigert Windows das Öffnen ohne Schreibfreigabe).</summary>
    private static bool IsBeingWritten(string path)
    {
        const int sharingViolation = unchecked((int)0x80070020), lockViolation = unchecked((int)0x80070021);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return false;
        }
        catch (IOException ex)
        {
            return ex.HResult is sharingViolation or lockViolation;
        }
        catch (UnauthorizedAccessException)
        {
            return false; // ein Ordner oder kein Zugriff: Letzteres meldet der Scan
        }
    }

    private void StopWatchers()
    {
        foreach (var watcher in _watchers)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }
        _watchers.Clear();
    }
}
