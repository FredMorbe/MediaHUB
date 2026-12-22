using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MediaCenter.App.Services;
using MediaCenter.Core;

namespace MediaCenter.App.Pages;

/// <summary>
/// Eigener Bereich „Genres“: alle Filme und Serien als Tabelle, um vielen Titeln auf einmal Genres zu geben oder zu nehmen. Links je Genre
/// ein Schalter für die angehakten Titel, rechts die Tabelle. Angehakte Titel bleiben sichtbar, auch wenn sie nicht mehr zum Filter passen.
/// </summary>
public partial class GenrePage : UserControl
{
    private enum KindFilter { All, Movies, Series }

    // Die Seite wird bei jedem Wechsel und nach jedem Scan neu gebaut: Auswahl und Filter bleiben, solange die App läuft.
    private static readonly HashSet<long> s_checked = new();
    private static KindFilter s_kind = KindFilter.All;
    private static bool s_withoutGenre;
    private static string s_query = "";

    private readonly IShell _shell;
    private readonly LibraryModel _model;
    private readonly TextBlock _summary = PageParts.Muted("", 13);
    private List<Row> _rows = new();

    public GenrePage(IShell shell)
    {
        _shell = shell;
        _model = shell.Services.Model;
        InitializeComponent();
        s_checked.IntersectWith(_model.Titles.Select(t => t.Id)); // entfernte Titel fallen aus der Auswahl

        HeaderHost.Content = PageParts.Header("Werkzeuge", "Genres",
            "Titel anhaken und links die Genres zuweisen oder wegnehmen.", 40);
        BuildToolbar();
        BuildRows();
        BuildAssign();
    }

    // --- Tabelle --------------------------------------------------------------------------------------------

    private void BuildToolbar()
    {
        var search = new TextBox { Width = 240, Text = s_query, Margin = new Thickness(0, 0, 10, 8), ToolTip = "Nach Titel oder Genre suchen" };
        AutomationProperties.SetName(search, "Titel oder Genre suchen");
        var hint = PageParts.Muted("Titel oder Genre suchen …", 13);
        hint.Margin = new Thickness(14, 0, 0, 8);
        hint.VerticalAlignment = VerticalAlignment.Center;
        hint.IsHitTestVisible = false;
        hint.Visibility = s_query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var field = new Grid { Children = { search, hint } };
        search.TextChanged += (_, _) =>
        {
            hint.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            s_query = search.Text;
            BuildRows();
        };

        var kind = PageParts.Segmented("genre-kind", new[]
        {
            Choice("Alle", KindFilter.All), Choice("Filme", KindFilter.Movies), Choice("Serien", KindFilter.Series),
        }, "Art");
        kind.Margin = new Thickness(0, 0, 10, 8);

        var without = PageParts.Segmented("genre-without", new[]
        {
            ("Jedes Genre", !s_withoutGenre, (Action)(() => SetWithoutGenre(false))),
            ("Ohne Genre", s_withoutGenre, () => SetWithoutGenre(true)),
        }, "Filter");
        without.Margin = new Thickness(0, 0, 0, 8);

        var all = Named(PageParts.Compact(PageParts.Button("Alle auswählen", "GhostButton", (_, _) => CheckAll(true), new Thickness(0, 0, 10, 8))), "Alle auswählen");
        var none = Named(PageParts.Compact(PageParts.Button("Keine auswählen", "GhostButton", (_, _) => CheckAll(false), new Thickness(0, 0, 10, 8))), "Keine auswählen");

        _summary.Margin = new Thickness(4, 2, 0, 12);
        ToolbarHost.Children.Add(new WrapPanel { Children = { field, kind, without } });
        ToolbarHost.Children.Add(new WrapPanel { Children = { all, none } });
        ToolbarHost.Children.Add(_summary);
    }

    private (string, bool, Action) Choice(string text, KindFilter value) => (text, s_kind == value, () =>
    {
        s_kind = value;
        BuildRows();
    });

    private void SetWithoutGenre(bool value)
    {
        s_withoutGenre = value;
        BuildRows();
    }

    private bool Matches(TitleRow title)
    {
        if (s_kind == KindFilter.Movies && title.Kind != TitleKind.Movie) return false;
        if (s_kind == KindFilter.Series && title.Kind != TitleKind.Series) return false;
        var genres = _model.GenresOf(title.Id);
        if (s_withoutGenre && genres.Count > 0) return false;
        var query = s_query.Trim();
        return query.Length == 0 || title.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || genres.Any(g => g.Contains(query, StringComparison.CurrentCultureIgnoreCase));
    }

    private void BuildRows()
    {
        _rows = _model.Titles
            .Where(t => s_checked.Contains(t.Id) || Matches(t))
            .OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(t => t.Year)
            .Select(t => new Row(t, s_checked.Contains(t.Id), GenreText(t.Id), OnChecked))
            .ToList();
        List.ItemsSource = _rows;
        EmptyHost.Content = _rows.Count > 0 ? null
            : PageParts.Muted(_model.Titles.Count == 0 ? "Noch keine Filme oder Serien in der Bibliothek." : "Kein Titel passt zur Suche und zum Filter.");
        UpdateSummary();
    }

    private string GenreText(long titleId) => _model.GenresOf(titleId) is { Count: > 0 } genres ? string.Join(" · ", genres) : "—";

    private void UpdateSummary() => _summary.Text = $"{_rows.Count} Titel, {s_checked.Count} angehakt";

    private bool _checkingAll;

    private void OnChecked(long titleId, bool on)
    {
        if (on) s_checked.Add(titleId);
        else s_checked.Remove(titleId);
        if (_checkingAll) return;
        UpdateSummary();
        BuildAssign();
    }

    private void CheckAll(bool on)
    {
        _checkingAll = true;
        foreach (var row in _rows) row.Checked = on;
        _checkingAll = false;
        UpdateSummary();
        BuildAssign();
    }

    // --- Zuweisen -------------------------------------------------------------------------------------------

    /// <summary>Je Genre ein Schalter: an, wenn alle angehakten Titel es haben; haben es nur manche, steht die Anzahl dabei.</summary>
    private void BuildAssign()
    {
        AssignHost.Children.Clear();
        var selected = s_checked.Count;

        var chips = new WrapPanel();
        foreach (var genre in _model.AllGenres())
        {
            var having = s_checked.Count(id => _model.GenresOf(id).Contains(genre, StringComparer.OrdinalIgnoreCase));
            var all = selected > 0 && having == selected;
            var chip = new ToggleButton
            {
                Content = having > 0 && !all ? $"{genre} ({having}/{selected})" : genre,
                IsChecked = all,
                IsEnabled = selected > 0,
                ToolTip = all ? "Von allen angehakten Titeln entfernen" : "Allen angehakten Titeln geben",
            };
            chip.SetResourceReference(StyleProperty, "Chip");
            AutomationProperties.SetName(chip, $"Genre {genre}");
            chip.Checked += (_, _) => Add(genre);
            chip.Unchecked += (_, _) => Remove(genre);
            chips.Children.Add(chip);
        }

        var input = new TextBox { IsEnabled = selected > 0, ToolTip = "Neues Genre, mit Enter bestätigen" };
        AutomationProperties.SetName(input, "Neues Genre");
        input.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || string.IsNullOrWhiteSpace(input.Text)) return;
            e.Handled = true;
            Add(input.Text.Trim());
        };

        var heading = PageParts.Semi(selected == 0 ? "Genres" : selected == 1 ? "Genres für 1 Titel" : $"Genres für {selected} Titel", 15);
        heading.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        heading.Margin = new Thickness(0, 0, 0, 10);
        var stack = new StackPanel { Children = { heading } };
        if (selected == 0) stack.Children.Add(PageParts.Muted("Erst rechts Titel anhaken.", 12));
        stack.Children.Add(chips);
        var label = PageParts.Muted("Neues Genre (Enter)", 12);
        label.Margin = new Thickness(0, 8, 0, 6);
        stack.Children.Add(label);
        stack.Children.Add(input);
        AssignHost.Children.Add(PageParts.Card(stack));
    }

    private void Add(string genre)
    {
        _model.Db.AddGenreToTitles(genre, s_checked);
        Changed();
    }

    private void Remove(string genre)
    {
        // Bei mehreren Titeln erst nachfragen: ein Fehlklick nach „Alle auswählen“ nähme das Genre sonst der ganzen Bibliothek.
        if (s_checked.Count == 1 || _shell.Confirm("Genre entfernen", $"„{genre}“ von {s_checked.Count} Titeln entfernen?", "Entfernen", danger: true))
        {
            _model.Db.RemoveGenreFromTitles(genre, s_checked);
            Changed();
        }
        else
        {
            BuildAssign(); // der Schalter steht wieder an
        }
    }

    /// <summary>Nur die Genre-Spalte und die Schalter neu: die Tabelle behält Zeilen und Bildlauf.</summary>
    private void Changed()
    {
        _model.Reload();
        foreach (var row in _rows) row.Genres = GenreText(row.Id);
        BuildAssign();
    }

    private static Button Named(Button button, string name)
    {
        AutomationProperties.SetName(button, name);
        return button;
    }

    private sealed class Row : INotifyPropertyChanged
    {
        private readonly Action<long, bool> _onChecked;
        private bool _checked;
        private string _genres;

        public Row(TitleRow title, bool isChecked, string genres, Action<long, bool> onChecked)
        {
            Id = title.Id;
            Name = title.Name;
            Year = title.Year?.ToString() ?? "";
            Kind = title.Kind == TitleKind.Movie ? "Film" : "Serie";
            _checked = isChecked;
            _genres = genres;
            _onChecked = onChecked;
        }

        public long Id { get; }
        public string Name { get; }
        public string Year { get; }
        public string Kind { get; }

        public bool Checked
        {
            get => _checked;
            set
            {
                if (_checked == value) return;
                _checked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Checked)));
                _onChecked(Id, value);
            }
        }

        public string Genres
        {
            get => _genres;
            set
            {
                _genres = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Genres)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
