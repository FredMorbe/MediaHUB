using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MediaCenter.App.Services;
using MediaCenter.Core;

namespace MediaCenter.App.Pages;

/// <summary>
/// Doppelte Einträge: Filme und Folgen in mehreren Dateien und gleichnamige Einträge. Die Seite zeigt nur; jede Änderung (aus dem Mediacenter entfernen,
/// in den Papierkorb legen, Einträge zusammenführen) braucht eine Bestätigung.
/// </summary>
public sealed class DuplicatesPage : UserControl
{
    private readonly IShell _shell;
    private readonly StackPanel _groups = new();
    private readonly TextBlock _summary = PageParts.Muted("", 14);

    public DuplicatesPage(IShell shell)
    {
        _shell = shell;
        var back = PageParts.Compact(PageParts.Button("Zurück", "GhostButton", (_, _) => shell.Back(), new Thickness(0, 0, 0, 18)));
        AutomationProperties.SetName(back, "Zurück");

        var stack = new StackPanel { Margin = new Thickness(48, PageParts.NavInset + 28, 48, 60), MaxWidth = 1100, HorizontalAlignment = HorizontalAlignment.Left };
        stack.Children.Add(back);
        stack.Children.Add(PageParts.Header("Bibliothek", "Duplikate", _summary));
        stack.Children.Add(_groups);
        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Content = stack,
        };
        Fill();
    }

    private void Fill()
    {
        _groups.Children.Clear();
        var model = _shell.Services.Model;
        var videos = model.VideosByTitle.Values.SelectMany(v => v).ToList();
        var sizes = model.Db.GetFileSizes();
        var found = DuplicateFinder.Find(videos, model.Titles, sizes, model.Db.GetFingerprints(), model.Inbox);

        var reclaimable = found.Sum(g => g.ReclaimableBytes);
        _summary.Text = found.Count == 0
            ? "Keine Duplikate gefunden."
            : $"{found.Count} {(found.Count == 1 ? "Gruppe" : "Gruppen")}" + (reclaimable > 0 ? $" · bis zu {VersionList.FormatSize(reclaimable)} frei, wenn jeweils nur die größte Datei bleibt" : "");
        if (found.Count == 0)
        {
            _groups.Children.Add(PageParts.EmptyState("", "Alles sauber",
                "Kein Film und keine Folge liegt in mehreren Dateien, und es gibt keine gleichnamigen Einträge."));
            return;
        }

        foreach (var kind in new[] { DuplicateKind.MovieFiles, DuplicateKind.EpisodeFiles, DuplicateKind.SameContent, DuplicateKind.SimilarTitles })
        {
            var ofKind = found.Where(g => g.Kind == kind).ToList();
            if (ofKind.Count == 0) continue;
            _groups.Children.Add(PageParts.SectionTitle(kind switch
            {
                DuplicateKind.MovieFiles => "Film in mehreren Dateien",
                DuplicateKind.EpisodeFiles => "Folge in mehreren Dateien",
                DuplicateKind.SameContent => "Dieselbe Datei unter verschiedenen Einträgen",
                _ => "Gleichnamige Einträge",
            }, new Thickness(0, 26, 0, 4)));
            if (kind == DuplicateKind.SameContent)
                _groups.Children.Add(PageParts.Muted("Gleicher Inhalt, aber die Dateinamen werden verschieden gelesen (oder die Datei steckt noch in der Inbox). Ist ein Eintrag nicht erreichbar, stellt „Auf erreichbare Datei umstellen“ ihn auf die andere Kopie um; Fortschritt und Einstellungen bleiben.", 13));
            if (kind == DuplicateKind.SimilarTitles)
                _groups.Children.Add(PageParts.Muted("Weichen die Jahre ab, sind es meist verschiedene Filme (Neuverfilmung). „Zusammenführen“ nimmt alle Videos in den gewählten Eintrag auf.", 13));
            foreach (var group in ofKind) _groups.Children.Add(kind == DuplicateKind.SimilarTitles ? TitleGroup(group) : FileGroup(group));
        }
    }

    private UIElement FileGroup(DuplicateGroup group)
    {
        var panel = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        if (group.ReclaimableBytes > 0)
        {
            var badge = PageParts.Badge($"bis zu {VersionList.FormatSize(group.ReclaimableBytes)} frei", highlighted: true);
            DockPanel.SetDock(badge, Dock.Right);
            head.Children.Add(badge);
        }
        head.Children.Add(PageParts.Semi(group.Label, 17));
        panel.Children.Add(head);

        panel.Children.Add(VersionList.Build(_shell, group.Files.Select(f => f.Video).ToList(), Refresh, withCleanup: true, allowStandard: group.Kind != DuplicateKind.SameContent));
        return PageParts.Card(panel);
    }

    private UIElement TitleGroup(DuplicateGroup group)
    {
        var model = _shell.Services.Model;
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Margin = new Thickness(0, 0, 0, 8), Text = group.Label, FontSize = 17 });
        ((TextBlock)panel.Children[0]).SetResourceReference(TextBlock.FontFamilyProperty, "BodySemiFont");
        ((TextBlock)panel.Children[0]).SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");

        foreach (var title in group.Titles)
        {
            var count = model.VideosOf(title.Id).Count;
            var line = PageParts.Cell($"{(title.Kind == TitleKind.Movie ? "Film" : "Serie")}{(title.Year is { } y ? $" · {y}" : " · ohne Jahr")} · {count} {(count == 1 ? "Datei" : "Dateien")}", 14);
            var open = PageParts.Compact(PageParts.Button("Öffnen", "GhostButton", (_, _) => _shell.OpenTitle(title.Id), new Thickness(8, 0, 0, 0)));
            var merge = PageParts.Compact(PageParts.Button("Hierhin zusammenführen", "GhostButton", (_, _) => Merge(group, title), new Thickness(8, 0, 0, 0)));
            AutomationProperties.SetName(open, $"Öffnen: {title.Name} {title.Year}");
            AutomationProperties.SetName(merge, $"Zusammenführen in: {title.Name} {title.Year}");

            var row = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { open, merge } };
            DockPanel.SetDock(buttons, Dock.Right);
            row.Children.Add(buttons);
            row.Children.Add(line);
            panel.Children.Add(PageParts.Divider());
            panel.Children.Add(row);
        }
        return PageParts.Card(panel);
    }

    private void Merge(DuplicateGroup group, TitleRow target)
    {
        var others = group.Titles.Where(t => t.Id != target.Id).ToList();
        var names = string.Join(", ", others.Select(t => t.Year is { } y ? $"„{t.Name}“ ({y})" : $"„{t.Name}“"));
        var question = $"{names} in „{target.Name}“{(target.Year is { } year ? $" ({year})" : "")} zusammenführen?\n\n" +
                       "• Alle Videos, Genres, Sammlungen und der Platz auf „Meine Liste“ wandern zum gewählten Eintrag.\n" +
                       "• Die anderen Einträge verschwinden; Dateien auf der Festplatte bleiben unberührt.\n" +
                       "• Weichen die Jahre ab, sind es womöglich zwei verschiedene Filme.";
        if (!_shell.Confirm("Einträge zusammenführen?", question, "Zusammenführen", danger: true)) return;
        try
        {
            foreach (var other in others) _shell.Services.Db.MergeTitles(other.Id, target.Id);
        }
        catch (InvalidOperationException ex)
        {
            _shell.ShowMessage(ex.Message, isError: true);
        }
        Refresh();
    }

    private void Refresh()
    {
        _shell.Services.Model.Reload();
        Fill();
    }
}
