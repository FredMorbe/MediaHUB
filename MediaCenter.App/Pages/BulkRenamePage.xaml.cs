using System.ComponentModel;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using MediaCenter.App.Services;
using MediaCenter.Core;
using Microsoft.Win32;

namespace MediaCenter.App.Pages;

/// <summary>
/// Eigener Bereich „Umbenennen“: viele Videodateien auf einmal nach Regeln umbenennen, wirklich auf dem Laufwerk. Links die Regeln, rechts
/// sofort die Vorschau; nichts geschieht ohne Bestätigung, und die letzte Umbenennung lässt sich zurücknehmen.
/// </summary>
public partial class BulkRenamePage : UserControl
{
    private static string JournalPath => Path.Combine(AppSettings.DataDirectory, "bulk-rename-journal.json");

    // Die Seite wird bei jedem Wechsel und nach jedem Scan neu gebaut: Dateien, Abwahl und Regeln bleiben, solange die App läuft.
    private static List<BulkFile> s_files = new();
    private static readonly HashSet<string> s_unchecked = new(StringComparer.OrdinalIgnoreCase);
    private static BulkRenameRules s_rules = new();
    private static bool s_recursive = true;

    private readonly IShell _shell;
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly TextBlock _summary = PageParts.Muted("", 13);
    private Button _apply = null!;
    private Button _undo = null!;
    private Button _all = null!;
    private Button _none = null!;
    private Button _clear = null!;
    private IReadOnlyList<BulkItem> _plan = Array.Empty<BulkItem>();
    private bool _busy;

    public BulkRenamePage(IShell shell)
    {
        _shell = shell;
        InitializeComponent();
        _debounce.Tick += (_, _) => Refresh();

        HeaderHost.Content = PageParts.Header("Werkzeuge", "Umbenennen",
            "Viele Videodateien auf einmal umbenennen, direkt auf dem Laufwerk. Untertitel, nfo und Bilder mit gleichem Namen ziehen mit. " +
            "In der Bibliothek bleiben Titel, Fortschritt und Einstellungen erhalten.", 40);
        BuildRules();
        BuildToolbar();
        Refresh();
    }

    // --- Aufbau ---------------------------------------------------------------------------------------------

    private void BuildRules()
    {
        RulesHost.Children.Clear();

        var recursive = new CheckBox { Content = "Unterordner einbeziehen", IsChecked = s_recursive, Margin = new Thickness(0, 12, 0, 0) };
        recursive.Click += (_, _) => s_recursive = recursive.IsChecked == true;
        AutomationProperties.SetName(recursive, "Unterordner einbeziehen");
        var addFolder = Named(PageParts.Compact(PageParts.Button("Ordner hinzufügen", "PrimaryButton", (_, _) => PickFolder(), new Thickness(0, 0, 10, 8))), "Ordner hinzufügen");
        var addFiles = Named(PageParts.Compact(PageParts.Button("Dateien hinzufügen", "GhostButton", (_, _) => PickFiles(), new Thickness(0, 0, 10, 8))), "Dateien hinzufügen");
        _clear = Named(PageParts.Compact(PageParts.Button("Liste leeren", "GhostButton", (_, _) =>
        {
            s_files = new();
            s_unchecked.Clear();
            Refresh();
        }, new Thickness(0, 0, 0, 8))), "Liste leeren");
        AddCard("Dateien", new WrapPanel { Children = { addFolder, addFiles, _clear } }, PageParts.Muted("Ordner und Dateien lassen sich auch aus dem Explorer hierher ziehen.", 12), recursive);

        AddCard("Zeichen löschen",
            Fields(
                ("Am Anfang", Number(s_rules.RemoveStart, 0, "Zeichen am Anfang löschen", n => s_rules = s_rules with { RemoveStart = n })),
                ("Am Ende", Number(s_rules.RemoveEnd, 0, "Zeichen am Ende löschen", n => s_rules = s_rules with { RemoveEnd = n }))),
            PageParts.Muted("Die Dateiendung zählt nicht mit und bleibt.", 12));

        var regex = Check("Regulärer Ausdruck", s_rules.UseRegex, v => s_rules = s_rules with { UseRegex = v });
        var matchCase = Check("Groß/Klein beachten", s_rules.MatchCase, v => s_rules = s_rules with { MatchCase = v });
        AddCard("Suchen und Ersetzen",
            Fields(
                ("Suchen", Text(s_rules.Find, "Suchen", v => s_rules = s_rules with { Find = v })),
                ("Ersetzen durch", Text(s_rules.Replace, "Ersetzen durch", v => s_rules = s_rules with { Replace = v }))),
            regex, matchCase);

        AddCard("Text anfügen",
            Fields(
                ("Davor", Text(s_rules.Prefix, "Text davor", v => s_rules = s_rules with { Prefix = v })),
                ("Dahinter", Text(s_rules.Suffix, "Text dahinter", v => s_rules = s_rules with { Suffix = v }))));

        var placement = PageParts.Segmented("bulk-number", new[]
        {
            Placement("Aus", NumberPlacement.None), Placement("Davor", NumberPlacement.Before),
            Placement("Dahinter", NumberPlacement.After), Placement("Als Name", NumberPlacement.Replace),
        }, "Nummer");
        placement.Margin = new Thickness(0, 0, 0, 10);
        AddCard("Nummerieren", placement,
            Fields(
                ("Muster", Text(s_rules.NumberPattern, "Nummernmuster", v => s_rules = s_rules with { NumberPattern = v })),
                ("Ab Zahl", Number(s_rules.NumberStart, 1, "Erste Nummer", n => s_rules = s_rules with { NumberStart = n })),
                ("Stellen", Number(s_rules.NumberDigits, 2, "Stellen der Nummer", n => s_rules = s_rules with { NumberDigits = n }))),
            PageParts.Muted("{n} ist die laufende Zahl, z. B. „ - {n}“ oder „S01E{n}“. Gezählt werden die angehakten Dateien in der Reihenfolge der Liste.", 12));
    }

    private (string, bool, Action) Placement(string text, NumberPlacement value) => (text, s_rules.Numbering == value, () =>
    {
        s_rules = s_rules with { Numbering = value };
        Changed();
    });

    private void AddCard(string title, params UIElement[] content)
    {
        var heading = PageParts.Semi(title, 15);
        heading.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        heading.Margin = new Thickness(0, 0, 0, 10);
        var stack = new StackPanel { Children = { heading } };
        foreach (var element in content) stack.Children.Add(element);
        RulesHost.Children.Add(PageParts.Card(stack));
    }

    private static UIElement Fields(params (string Label, TextBox Box)[] fields)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < fields.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = PageParts.Muted(fields[i].Label, 13);
            label.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(label, i);
            var box = fields[i].Box;
            box.Margin = new Thickness(0, 0, 0, 8);
            Grid.SetRow(box, i);
            Grid.SetColumn(box, 1);
            grid.Children.Add(label);
            grid.Children.Add(box);
        }
        return grid;
    }

    private TextBox Text(string value, string name, Action<string> apply)
    {
        var box = new TextBox { Text = value };
        AutomationProperties.SetName(box, name);
        box.TextChanged += (_, _) =>
        {
            apply(box.Text);
            Changed();
        };
        return box;
    }

    /// <summary>Nimmt nur Ziffern an; ein leeres Feld steht für <paramref name="whenEmpty"/>.</summary>
    private TextBox Number(int value, int whenEmpty, string name, Action<int> apply)
    {
        var box = new TextBox { Text = value == whenEmpty ? "" : value.ToString(), MaxLength = 4 };
        AutomationProperties.SetName(box, name);
        box.PreviewTextInput += (_, e) => e.Handled = !e.Text.All(char.IsAsciiDigit);
        box.TextChanged += (_, _) =>
        {
            // Eingefügtes kommt an PreviewTextInput vorbei.
            var digits = new string(box.Text.Where(char.IsAsciiDigit).ToArray());
            if (digits != box.Text)
            {
                box.Text = digits;
                return;
            }
            apply(digits.Length == 0 ? whenEmpty : int.Parse(digits));
            Changed();
        };
        return box;
    }

    private CheckBox Check(string text, bool value, Action<bool> apply)
    {
        var box = new CheckBox { Content = text, IsChecked = value, Margin = new Thickness(0, 4, 0, 4) };
        AutomationProperties.SetName(box, text);
        box.Click += (_, _) =>
        {
            apply(box.IsChecked == true);
            Changed();
        };
        return box;
    }

    private static Button Named(Button button, string name)
    {
        AutomationProperties.SetName(button, name);
        return button;
    }

    private void BuildToolbar()
    {
        _apply = Named(PageParts.Compact(PageParts.Button("Umbenennen", "PrimaryButton", async (_, _) => await ApplyAsync(), new Thickness(0, 0, 10, 8))), "Umbenennen");
        _all = Named(PageParts.Compact(PageParts.Button("Alle auswählen", "GhostButton", (_, _) => CheckAll(true), new Thickness(0, 0, 10, 8))), "Alle auswählen");
        _none = Named(PageParts.Compact(PageParts.Button("Keine auswählen", "GhostButton", (_, _) => CheckAll(false), new Thickness(0, 0, 10, 8))), "Keine auswählen");
        _undo = Named(PageParts.Compact(PageParts.Button("Letzte Umbenennung zurücknehmen", "GhostButton", async (_, _) => await UndoAsync(), new Thickness(0, 0, 0, 8))), "Letzte Umbenennung zurücknehmen");
        _summary.Margin = new Thickness(4, 4, 0, 10);
        ToolbarHost.Children.Add(new WrapPanel { Children = { _apply, _all, _none, _undo } });
        ToolbarHost.Children.Add(_summary);
    }

    // --- Dateien wählen -------------------------------------------------------------------------------------

    private void PickFolder()
    {
        var dialog = new OpenFolderDialog { Title = "Ordner mit Videos wählen", Multiselect = true };
        if (dialog.ShowDialog() == true) _ = AddAsync(dialog.FolderNames);
    }

    private void PickFiles()
    {
        var extensions = string.Join(";", MediaExtensions.Video.Select(e => "*" + e));
        var dialog = new OpenFileDialog { Title = "Videodateien wählen", Filter = $"Videos|{extensions}", Multiselect = true };
        if (dialog.ShowDialog() == true) _ = AddAsync(dialog.FileNames);
    }

    /// <summary>Nimmt Ordner und Dateien in die Liste auf (auch beim Ziehen aus dem Explorer).</summary>
    public async Task AddAsync(IReadOnlyList<string> paths)
    {
        if (_busy) return;
        var recursive = s_recursive;
        var known = s_files.Select(f => f.Path).ToList();
        await WorkAsync("Dateien werden gelesen …", async () =>
        {
            var (files, added) = await Task.Run(() =>
            {
                var found = BulkRename.Load(paths, recursive).Select(f => f.Path).ToList();
                return (BulkRename.Load(known.Where(File.Exists).Concat(found), false), found.Count);
            });
            s_files = files.ToList();
            if (added == 0) _shell.ShowMessage("Darin sind keine Videodateien.", isError: true);
        });
    }

    private async Task WorkAsync(string text, Func<Task> work)
    {
        _busy = true;
        IsEnabled = false;
        try
        {
            await _shell.RunBusyAsync(text, work);
        }
        finally
        {
            _busy = false;
            IsEnabled = true;
            Refresh();
        }
    }

    // --- Vorschau -------------------------------------------------------------------------------------------

    private void Changed()
    {
        _debounce.Stop();
        _debounce.Start();
    }

    private void Refresh()
    {
        _debounce.Stop();
        var selected = s_files.Where(f => !s_unchecked.Contains(f.Path)).ToList();
        string? ruleError = null;
        try
        {
            _plan = BulkRename.Plan(selected, s_rules);
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
        {
            _plan = Array.Empty<BulkItem>();
            ruleError = ex.Message;
        }

        var byPath = _plan.ToDictionary(i => i.File.Path, StringComparer.OrdinalIgnoreCase);
        var rows = s_files.Select(f => new Row(f, byPath.GetValueOrDefault(f.Path), !s_unchecked.Contains(f.Path))).ToList();
        foreach (var row in rows) row.PropertyChanged += OnRowChecked;
        List.ItemsSource = rows;

        List.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyHost.Content = rows.Count > 0 ? null : PageParts.EmptyState("\uE8AC", "Noch keine Dateien",
            "Wähle links einen Ordner oder einzelne Videos, oder zieh sie aus dem Explorer hierher.");

        var ready = _plan.Count(i => i.Status == BulkStatus.Ready);
        var problems = _plan.Count(i => i.Status is BulkStatus.Conflict or BulkStatus.Invalid);
        _summary.Text = ruleError ?? (s_files.Count == 0 ? "" :
            $"{s_files.Count} Video{(s_files.Count == 1 ? "" : "s")}, {selected.Count} angehakt, {ready} werden umbenannt" +
            (problems > 0 ? $", {problems} nicht möglich" : "") + ".");
        _summary.SetResourceReference(TextBlock.ForegroundProperty, ruleError is null && problems == 0 ? "MutedBrush" : "DangerInkBrush");

        _apply.Content = ready == 0 ? "Umbenennen" : $"{ready} umbenennen";
        _apply.IsEnabled = ready > 0;
        _all.IsEnabled = _none.IsEnabled = _clear.IsEnabled = s_files.Count > 0;
        _undo.IsEnabled = File.Exists(JournalPath);
    }

    private void OnRowChecked(object? sender, PropertyChangedEventArgs e)
    {
        var row = (Row)sender!;
        if (row.Checked) s_unchecked.Remove(row.Path);
        else s_unchecked.Add(row.Path);
        // Erst nach dem Klick neu bauen; die Liste behält dabei ihren Platz (Nummern und Konflikte hängen von der Auswahl ab).
        Dispatcher.BeginInvoke(() =>
        {
            var scroll = FindScroll(List)?.VerticalOffset;
            Refresh();
            if (scroll is { } offset) Dispatcher.BeginInvoke(() => FindScroll(List)?.ScrollToVerticalOffset(offset), DispatcherPriority.Loaded);
        });
    }

    private static ScrollViewer? FindScroll(DependencyObject parent)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer found) return found;
            if (FindScroll(child) is { } deeper) return deeper;
        }
        return null;
    }

    private void CheckAll(bool value)
    {
        s_unchecked.Clear();
        if (!value) s_unchecked.UnionWith(s_files.Select(f => f.Path));
        Refresh();
    }

    private sealed class Row(BulkFile file, BulkItem? item, bool isChecked) : INotifyPropertyChanged
    {
        private bool _checked = isChecked;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Path => file.Path;

        public string OldName => System.IO.Path.GetFileName(file.Path);

        public string NewName => item is { Status: not BulkStatus.Unchanged } ? "→  " + item.NewName : "";

        public bool Problem => item?.Status is BulkStatus.Conflict or BulkStatus.Invalid;

        public string Note
        {
            get
            {
                var folder = System.IO.Path.GetDirectoryName(file.Path);
                var note = item switch
                {
                    { Status: BulkStatus.Unchanged } => "bleibt gleich  ·  ",
                    { Detail: { } detail } => detail + "  ·  ",
                    { Moves.Count: > 1 } => $"+ {item.Moves.Count - 1} Begleitdatei{(item.Moves.Count == 2 ? "" : "en")}  ·  ",
                    _ => "",
                };
                return note + folder;
            }
        }

        public bool Checked
        {
            get => _checked;
            set
            {
                if (_checked == value) return;
                _checked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Checked)));
            }
        }
    }

    // --- Umbenennen -----------------------------------------------------------------------------------------

    private async Task ApplyAsync()
    {
        _debounce.Stop();
        Refresh(); // die Vorschau kann der letzten Eingabe noch hinterher sein, oder auf der Platte hat sich etwas geändert
        var plan = _plan;
        var ready = plan.Where(i => i.Status == BulkStatus.Ready).ToList();
        if (_busy || ready.Count == 0) return;

        var files = ready.Sum(i => i.Moves.Count);
        var question = $"{ready.Count} Video{(ready.Count == 1 ? "" : "s")} ({files} Dateien) auf dem Laufwerk umbenennen?\n\n" +
                       $"Zum Beispiel:\n{Path.GetFileName(ready[0].File.Path)}\n→ {ready[0].NewName}\n\n" +
                       "Mit „Letzte Umbenennung zurücknehmen“ geht alles wieder zurück.";
        if (!_shell.Confirm("Dateien umbenennen?", question, "Umbenennen")) return;

        var db = _shell.Services.Db;
        var status = _shell.Services.Model.Library.RefreshVolumes();
        await WorkAsync("Benenne um …", async () =>
        {
            BulkRecord record;
            try
            {
                record = await Task.Run(() => new BulkRenamer(db).Apply(ready, status));
            }
            catch (IOException ex)
            {
                _shell.ShowMessage(ex.Message, isError: true);
                return;
            }

            var renamed = record.Moves.ToDictionary(m => m.From, m => m.To, StringComparer.OrdinalIgnoreCase);
            await ReloadFilesAsync(renamed);
            s_rules = new(); // sonst zeigte die Vorschau gleich die nächste Kürzung der schon umbenannten Dateien
            BuildRules();
            BulkRenameJournal.Save(JournalPath, record);
            _shell.ShowMessage($"{record.VideoCount} Video{(record.VideoCount == 1 ? "" : "s")} umbenannt.");
            await RefreshLibraryAsync();
        });
    }

    private async Task ReloadFilesAsync(IReadOnlyDictionary<string, string> renamed)
    {
        var paths = s_files.Select(f => renamed.GetValueOrDefault(f.Path, f.Path)).ToList();
        var unchecked_ = s_unchecked.Select(p => renamed.GetValueOrDefault(p, p)).ToList();
        s_files = (await Task.Run(() => BulkRename.Load(paths.Where(File.Exists), false))).ToList();
        s_unchecked.Clear();
        s_unchecked.UnionWith(unchecked_);
    }

    /// <summary>Bilder neben den Videos haben neue Namen: die Bibliothek neu lesen und die Cover nachführen.</summary>
    private async Task RefreshLibraryAsync()
    {
        var model = _shell.Services.Model;
        model.Reload();
        var failures = (await model.Artwork.RefreshAsync(model.Volumes)).Failures.Count;
        model.Reload();
        if (failures > 0) _shell.ShowMessage($"Für {failures} Einträge konnte kein Cover geholt werden.", isError: true);
    }

    private async Task UndoAsync()
    {
        if (_busy) return;
        BulkRecord record;
        try
        {
            if (BulkRenameJournal.Load(JournalPath) is not { } loaded) return;
            record = loaded;
        }
        catch (InvalidDataException ex)
        {
            _shell.ShowMessage(ex.Message, isError: true);
            return;
        }

        var question = $"Die letzte Umbenennung ({record.VideoCount} Video{(record.VideoCount == 1 ? "" : "s")}) zurücknehmen? Die Dateien bekommen ihre alten Namen wieder.";
        if (!_shell.Confirm("Umbenennung zurücknehmen?", question, "Zurücknehmen")) return;

        var db = _shell.Services.Db;
        var status = _shell.Services.Model.Library.RefreshVolumes();
        await WorkAsync("Nehme zurück …", async () =>
        {
            BulkUndoResult result;
            try
            {
                result = await Task.Run(() => new BulkRenamer(db).Undo(record, status));
            }
            catch (IOException ex)
            {
                _shell.ShowMessage(ex.Message, isError: true);
                return;
            }

            // Fehlende Dateien können auf einem abgezogenen Laufwerk liegen: dann bleibt das Protokoll für einen späteren Versuch.
            if (result.Missing.Count == 0) File.Delete(JournalPath);
            await ReloadFilesAsync(record.Moves.ToDictionary(m => m.To, m => m.From, StringComparer.OrdinalIgnoreCase));
            var text = $"{result.Restored} von {record.VideoCount} Videos haben wieder ihren alten Namen." +
                       (result.Missing.Count > 0 ? $" {result.Missing.Count} Dateien sind nicht (mehr) da: {string.Join(", ", result.Missing.Take(3).Select(Path.GetFileName))}." : "");
            _shell.ShowMessage(text, isError: result.Missing.Count > 0);
            await RefreshLibraryAsync();
        });
    }
}
