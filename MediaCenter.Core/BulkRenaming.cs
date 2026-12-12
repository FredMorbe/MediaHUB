using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaCenter.Core;

public enum NumberPlacement
{
    None,
    Before,
    After,

    /// <summary>Die Nummer ersetzt den ganzen Namen.</summary>
    Replace,
}

/// <summary>
/// Die Regeln für die Sammel-Umbenennung. Sie wirken auf den Namen ohne Endung, in dieser Reihenfolge: Suchen/Ersetzen, Zeichen vorne und
/// hinten löschen, Text davor und dahinter, Nummer. Am Ende fallen Leerzeichen an den Rändern weg.
/// </summary>
/// <param name="NumberPattern">Text der Nummer; <c>{n}</c> ist die laufende Zahl („S01E{n}“).</param>
public sealed record BulkRenameRules(
    string Find = "", string Replace = "", bool UseRegex = false, bool MatchCase = false,
    int RemoveStart = 0, int RemoveEnd = 0,
    string Prefix = "", string Suffix = "",
    NumberPlacement Numbering = NumberPlacement.None, string NumberPattern = "{n}", int NumberStart = 1, int NumberDigits = 2);

/// <summary>Ein Video auf der Platte samt den Dateien, die seinen Namen tragen (Untertitel, nfo, Bilder).</summary>
public sealed record BulkFile(string Path, IReadOnlyList<(string Path, string Suffix)> Sidecars);

public enum BulkStatus
{
    Ready,

    /// <summary>Die Regeln ändern an diesem Namen nichts.</summary>
    Unchanged,

    /// <summary>Der neue Name ist als Dateiname unbrauchbar.</summary>
    Invalid,

    /// <summary>Eine Datei mit dem neuen Namen gibt es schon, oder mehrere Dateien würden gleich heißen.</summary>
    Conflict,
}

public sealed record FileMove(string From, string To);

/// <param name="Moves">Video zuerst, danach die Begleitdateien; nur bei <see cref="BulkStatus.Ready"/> gefüllt.</param>
public sealed record BulkItem(BulkFile File, string NewName, BulkStatus Status, string? Detail, IReadOnlyList<FileMove> Moves);

public static class BulkRename
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Die Videos aus den gewählten Ordnern und Dateien, nach Pfad sortiert (Zahlen als Zahlen: „Folge 2“ vor „Folge 10“).
    /// Ordner von DVDs und Blu-rays werden ausgelassen: deren Dateinamen dürfen sich nicht ändern.
    /// </summary>
    public static IReadOnlyList<BulkFile> Load(IEnumerable<string> paths, bool recursive)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = recursive, IgnoreInaccessible = false };
        var videos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", options))
                {
                    if (MediaExtensions.Video.Contains(Path.GetExtension(file)) && !IsDiscFile(file)) videos.Add(Path.GetFullPath(file));
                }
            }
            else if (!File.Exists(path)) throw new FileNotFoundException($"Nicht gefunden: {path}", path);
            else if (MediaExtensions.Video.Contains(Path.GetExtension(path)) && !IsDiscFile(path)) videos.Add(Path.GetFullPath(path));
        }
        return videos.OrderBy(SortKey, StringComparer.OrdinalIgnoreCase).Select(v => new BulkFile(v, MovieSidecars.Find(v))).ToList();
    }

    private static bool IsDiscFile(string path) =>
        path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => part.Equals("BDMV", StringComparison.OrdinalIgnoreCase) || part.Equals("VIDEO_TS", StringComparison.OrdinalIgnoreCase));

    private static string SortKey(string path) => Regex.Replace(path, @"\d+", m => m.Value.PadLeft(12, '0'));

    /// <param name="index">Platz der Datei unter den ausgewählten, ab 0 (für die Nummerierung).</param>
    /// <exception cref="ArgumentException">Eine Regel selbst ist unbrauchbar (regulärer Ausdruck, Nummernmuster).</exception>
    public static string NewBaseName(string baseName, BulkRenameRules rules, int index)
    {
        var name = baseName;
        if (rules.Find.Length > 0)
        {
            var options = rules.MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
            var pattern = rules.UseRegex ? rules.Find : Regex.Escape(rules.Find);
            var replacement = rules.UseRegex ? rules.Replace : rules.Replace.Replace("$", "$$");
            name = Regex.Replace(name, pattern, replacement, options, TimeSpan.FromSeconds(1));
        }

        var start = Math.Clamp(rules.RemoveStart, 0, name.Length);
        name = name[start..];
        name = name[..(name.Length - Math.Clamp(rules.RemoveEnd, 0, name.Length))];

        name = rules.Prefix + name + rules.Suffix;

        if (rules.Numbering != NumberPlacement.None)
        {
            if (!rules.NumberPattern.Contains("{n}")) throw new ArgumentException("Im Nummernmuster fehlt {n}.");
            var number = rules.NumberPattern.Replace("{n}", (rules.NumberStart + index).ToString().PadLeft(Math.Clamp(rules.NumberDigits, 1, 9), '0'));
            name = rules.Numbering switch
            {
                NumberPlacement.Before => number + name,
                NumberPlacement.After => name + number,
                _ => number,
            };
        }

        return name.Trim();
    }

    /// <summary>Was mit den ausgewählten Dateien in dieser Reihenfolge geschähe. Ändert nichts.</summary>
    /// <exception cref="ArgumentException">Eine Regel selbst ist unbrauchbar.</exception>
    public static IReadOnlyList<BulkItem> Plan(IReadOnlyList<BulkFile> files, BulkRenameRules rules)
    {
        var items = new BulkItem[files.Count];
        var claimedSidecars = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // „Film.srt“ gehört zu „Film.mkv“ und „Film.mp4“: nur einmal bewegen
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            var directory = Path.GetDirectoryName(file.Path)!;
            var oldBase = Path.GetFileNameWithoutExtension(file.Path);
            var extension = Path.GetExtension(file.Path);
            var newBase = NewBaseName(oldBase, rules, i);
            var newName = newBase + extension;

            if (newBase == oldBase)
            {
                items[i] = new BulkItem(file, newName, BulkStatus.Unchanged, null, Array.Empty<FileMove>());
                continue;
            }
            if (Problem(newBase, newName) is { } problem)
            {
                items[i] = new BulkItem(file, newName, BulkStatus.Invalid, problem, Array.Empty<FileMove>());
                continue;
            }

            var moves = new List<FileMove> { new(file.Path, Path.Combine(directory, newName)) };
            foreach (var (sidecar, suffix) in file.Sidecars)
            {
                if (claimedSidecars.Add(sidecar)) moves.Add(new FileMove(sidecar, Path.Combine(Path.GetDirectoryName(sidecar)!, newBase + suffix)));
            }
            items[i] = new BulkItem(file, newName, BulkStatus.Ready, null, moves);
        }

        MarkConflicts(items);
        return items;
    }

    private static string? Problem(string newBase, string newName)
    {
        if (newBase.Length == 0) return "Vom Namen bliebe nichts übrig.";
        if (newBase.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "Die Zeichen \\ / : * ? \" < > | sind in Dateinamen nicht erlaubt.";
        if (newBase.EndsWith('.')) return "Der Name darf nicht mit einem Punkt enden.";
        if (Reserved.Contains(newBase.Split('.')[0].TrimEnd())) return "Diesen Namen verbietet Windows.";
        return newName.Length > 240 ? "Der Name ist zu lang." : null;
    }

    /// <summary>
    /// Ein Ziel darf nur belegt sein, wenn die Datei dort selbst umbenannt wird. Fällt eine Datei wegen eines Konflikts heraus, bleibt ihr Name
    /// belegt; darum wird wiederholt, bis sich nichts mehr ändert.
    /// </summary>
    private static void MarkConflicts(BulkItem[] items)
    {
        bool changed;
        do
        {
            changed = false;
            var ready = items.Where(i => i.Status == BulkStatus.Ready).ToList();
            var sources = ready.SelectMany(i => i.Moves).Select(m => m.From).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var targets = ready.SelectMany(i => i.Moves).GroupBy(m => m.To, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < items.Length; i++)
            {
                if (items[i].Status != BulkStatus.Ready) continue;
                string? detail = null;
                foreach (var move in items[i].Moves)
                {
                    if (targets.Contains(move.To)) detail = $"„{Path.GetFileName(move.To)}“ würde mehrfach vergeben.";
                    else if (!sources.Contains(move.To) && (System.IO.File.Exists(move.To) || Directory.Exists(move.To))) detail = $"„{Path.GetFileName(move.To)}“ gibt es schon.";
                    if (detail is not null) break;
                }
                if (detail is null) continue;

                items[i] = items[i] with { Status = BulkStatus.Conflict, Detail = detail, Moves = Array.Empty<FileMove>() };
                changed = true;
            }
        }
        while (changed);
    }
}

/// <summary>Eine ausgeführte Sammel-Umbenennung, wie sie zum Zurücknehmen gebraucht wird.</summary>
/// <param name="Videos">Alte Pfade der Videos unter <paramref name="Moves"/> (der Rest sind Begleitdateien).</param>
public sealed record BulkRecord(IReadOnlyList<FileMove> Moves, IReadOnlyList<string> Videos, IReadOnlyList<LibraryAssignment> Assignments)
{
    public int VideoCount => Videos.Count;
}

/// <param name="Missing">Dateien, die es unter dem neuen Namen nicht mehr gibt und die darum ausgelassen wurden.</param>
public sealed record BulkUndoResult(int Restored, IReadOnlyList<string> Missing);

/// <summary>
/// Benennt alle geplanten Dateien auf einmal um und führt die Bibliothek mit. Ganz oder gar nicht: scheitert eine Datei (zum Beispiel, weil sie
/// gerade abgespielt wird), bekommen alle ihre alten Namen wieder.
/// </summary>
public sealed class BulkRenamer(LibraryDb db)
{
    private const string TempSuffix = ".rn-tmp";

    /// <exception cref="IOException">Nichts wurde umbenannt (oder die Meldung sagt, was sich nicht zurücknehmen ließ).</exception>
    public BulkRecord Apply(IReadOnlyList<BulkItem> items, VolumeStatus status)
    {
        var ready = items.Where(i => i.Status == BulkStatus.Ready).ToList();
        var moves = ready.SelectMany(i => i.Moves).ToList();
        var videos = ready.Select(i => i.Moves[0]).ToList();

        IReadOnlyList<LibraryAssignment> assignments = Array.Empty<LibraryAssignment>();
        Execute(moves, () => assignments = db.RenameFilePaths(LibraryMoves(videos, status)));
        return new BulkRecord(moves, videos.Select(v => v.From).ToList(), assignments);
    }

    /// <exception cref="IOException">Nichts wurde zurückgenommen.</exception>
    public BulkUndoResult Undo(BulkRecord record, VolumeStatus status)
    {
        var missing = record.Moves.Where(m => !File.Exists(m.To)).Select(m => m.To).ToList();
        var present = record.Moves.Where(m => File.Exists(m.To)).ToList();
        var videos = record.Videos.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var videoMoves = present.Where(m => videos.Contains(m.From)).Select(m => new FileMove(m.To, m.From)).ToList();

        Execute(present.Select(m => new FileMove(m.To, m.From)).ToList(),
            () => db.RenameFilePaths(LibraryMoves(videoMoves, status), record.Assignments));
        return new BulkUndoResult(videoMoves.Count, missing);
    }

    private static List<LibraryPathMove> LibraryMoves(IEnumerable<FileMove> videos, VolumeStatus status)
    {
        var result = new List<LibraryPathMove>();
        foreach (var move in videos)
        {
            var volume = status.Connected
                .Where(v => move.From.StartsWith(Path.TrimEndingDirectorySeparator(v.Value.RootPath) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(v => v.Value.RootPath.Length)
                .ToList();
            if (volume.Count == 0) continue; // ein Laufwerk, das die Bibliothek nicht kennt
            var root = volume[0].Value.RootPath;
            result.Add(new LibraryPathMove(volume[0].Key, Path.GetRelativePath(root, move.From), Path.GetRelativePath(root, move.To), move.To));
        }
        return result;
    }

    /// <summary>Erst alles auf Zwischennamen, dann auf die neuen: so klappen auch Ketten und Tausche („E01“ wird „E02“, „E02“ wird „E03“).</summary>
    private static void Execute(IReadOnlyList<FileMove> moves, Action updateLibrary)
    {
        var done = new List<FileMove>();
        void Step(string from, string to)
        {
            File.Move(from, to);
            done.Add(new FileMove(from, to));
        }

        var current = "";
        try
        {
            foreach (var move in moves) Step(current = move.From, move.From + TempSuffix);
            foreach (var move in moves)
            {
                current = move.To;
                Step(move.From + TempSuffix, move.To);
            }
            current = "Bibliothek";
            updateLibrary();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            var problems = new List<string>();
            foreach (var step in Enumerable.Reverse(done))
            {
                try
                {
                    File.Move(step.To, step.From);
                }
                catch (Exception back) when (back is IOException or UnauthorizedAccessException)
                {
                    problems.Add($"{step.To} ließ sich nicht zurückbenennen: {back.Message}");
                }
            }
            var message = $"{Path.GetFileName(current)}: {ex.Message}";
            throw new IOException(problems.Count == 0 ? $"{message} Nichts wurde verändert." : $"{message} ACHTUNG, nicht alles ließ sich zurücknehmen: {string.Join(" ", problems)}", ex);
        }
    }
}

/// <summary>Merkt sich die zuletzt vorgenommene Sammel-Umbenennung in einer Datei.</summary>
public static class BulkRenameJournal
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static void Save(string path, BulkRecord record)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(record, Json));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Null, wenn es noch kein Protokoll gibt; eine kaputte Datei ist ein lauter Fehler.</summary>
    public static BulkRecord? Load(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<BulkRecord>(File.ReadAllText(path)) ?? throw new InvalidDataException($"Das Umbenennungs-Protokoll ist leer: {path}");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Das Umbenennungs-Protokoll ist fehlerhaft: {path}. ({ex.Message})", ex);
        }
    }
}
