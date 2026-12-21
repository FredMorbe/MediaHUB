using System.IO;
using System.Windows;
using Microsoft.Win32;
using MediaCenter.Core;

namespace MediaCenter.App.Services;

/// <summary>Bibliothek erweitern und neu scannen, mit Rückmeldung an den Nutzer.</summary>
public static class LibraryActions
{
    private static bool _rescanning;

    public static async Task AddFolderAsync(IShell shell)
    {
        var dialog = new OpenFolderDialog { Title = "Ordner mit Filmen und Serien wählen" };
        if (dialog.ShowDialog() != true) return;
        await AddAsync(shell, "Ordner wird gescannt …", () => shell.Services.Model.Library.AddFolderAsync(dialog.FolderName));
    }

    public static async Task AddFileAsync(IShell shell)
    {
        var extensions = string.Join(";", MediaExtensions.Video.Append(DiscDetector.ImageExtension).Select(e => "*" + e));
        var dialog = new OpenFileDialog { Title = "Videodatei oder Disc-Abbild wählen", Filter = $"Videos und Disc-Abbilder|{extensions}|Alle Dateien|*.*" };
        if (dialog.ShowDialog() != true) return;
        await AddAsync(shell, "Datei wird gelesen …", () => shell.Services.Model.Library.AddFileAsync(dialog.FileName));
    }

    /// <summary>
    /// Aus dem Explorer auf das Fenster gezogene Ordner, Videos und Disc-Abbilder hinzufügen. Alles andere wird genannt und übergangen;
    /// scheitert ein Eintrag, kommen die übrigen trotzdem dran.
    /// </summary>
    public static async Task AddDroppedAsync(IShell shell, IReadOnlyList<string> paths)
    {
        var scans = new List<ScanResult>();
        var rejected = new List<string>();
        foreach (var path in paths)
        {
            var folder = Directory.Exists(path);
            if (!folder && !MediaExtensions.Video.Contains(Path.GetExtension(path)) && !DiscDetector.IsImage(path))
            {
                rejected.Add(Path.GetFileName(path));
                continue;
            }
            var library = shell.Services.Model.Library;
            await shell.RunBusyAsync(folder ? "Ordner wird gescannt …" : "Datei wird gelesen …",
                async () => scans.Add((folder ? await library.AddFolderAsync(path) : await library.AddFileAsync(path)).Scan));
        }

        if (rejected.Count > 0)
        {
            shell.ShowMessage(
                $"Nicht hinzugefügt, weil weder Video noch Disc-Abbild oder Ordner: {string.Join(", ", rejected.Take(3))}{(rejected.Count > 3 ? $" und {rejected.Count - 3} weitere" : "")}.",
                isError: true);
        }
        if (scans.Count == 0) return; // Fehler wurden bereits angezeigt

        shell.ReloadView();
        Report(shell, scans);
        await shell.RefreshArtworkAsync();
    }

    public static async Task RescanAsync(IShell shell)
    {
        if (_rescanning)
        {
            shell.ShowMessage("Die Bibliothek wird bereits aktualisiert.");
            return;
        }
        _rescanning = true;
        try
        {
            IReadOnlyList<(Source Source, ScanResult Result)>? results = null;
            await shell.RunBusyAsync("Bibliothek wird neu gescannt …", async () => results = await shell.Services.Model.Library.RescanAllAsync());
            if (results is null) return;

            shell.ReloadView();
            Report(shell, results.Select(r => r.Result).ToList());
            await shell.RefreshArtworkAsync();
        }
        finally { _rescanning = false; }
    }

    /// <summary>Papierkorb, wo es einen gibt; auf Laufwerken ohne Papierkorb (USB) wird endgültig gelöscht.</summary>
    public static void Recycle(string path) => Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
        path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);

    /// <summary>Öffnet den MKV-Editor für den Film eines Titels; sagt dem Nutzer, warum es nicht geht (offline, keine MKV).</summary>
    public static void EditMovie(IShell shell, long titleId)
    {
        var videos = shell.Services.Model.VideosOf(titleId);
        if (videos.Count == 0)
        {
            shell.ShowMessage("Zu diesem Titel gibt es keine Videodatei.", isError: true);
            return;
        }
        EditVideo(shell, shell.Services.Model.BestVersion(videos)); // liegt der Film mehrfach vor, nimmt der Editor eine erreichbare Datei
    }

    public static void EditVideo(IShell shell, VideoRow video)
    {
        if (shell.Services.Model.PathOf(video) is not { } path)
        {
            shell.ShowMessage($"Die Datei ist nicht erreichbar (Laufwerk abgesteckt oder Datei fehlt): {video.RelPath}", isError: true);
            return;
        }
        if (!MkvEditor.CanEdit(path))
        {
            shell.ShowMessage("Bearbeiten ist nur bei MKV-Dateien möglich.", isError: true);
            return;
        }
        Pages.MkvEditorPage.Show(shell, video, path);
    }

    /// <summary>Der Nutzer wählt eine Bilddatei als Poster oder Hintergrund des Titels; sie ersetzt das automatische Bild.</summary>
    public static async Task ReplaceArtworkAsync(IShell shell, long titleId, ArtworkKind kind)
    {
        var filter = string.Join(";", MediaExtensions.Image.Select(e => "*" + e));
        var dialog = new OpenFileDialog { Title = kind == ArtworkKind.Poster ? "Poster wählen" : "Hintergrundbild wählen", Filter = $"Bilder|{filter}" };
        if (dialog.ShowDialog() != true) return;

        await shell.RunBusyAsync("Bild wird übernommen …",
            () => shell.Services.Model.Artwork.SetUserArtworkAsync(ArtworkOwner.Title, titleId, kind, dialog.FileName));
        shell.ReloadView();
    }

    /// <summary>Öffnet den eingebetteten Browser auf der IMDb-Suche zum Titel; dort lässt sich ein Bild per Rechtsklick als Poster übernehmen.</summary>
    public static void SearchPosterOnline(IShell shell, long titleId)
    {
        if (shell.Services.Model.Titles.FirstOrDefault(t => t.Id == titleId) is not { } title)
        {
            shell.ShowMessage("Der Titel ist nicht mehr in der Bibliothek.", isError: true);
            return;
        }
        Pages.PosterBrowserPage.Show(shell, title);
    }

    /// <summary>Öffnet das Fenster zum Umbenennen von Hand (Anzeigename, bei Filmen auch der Dateiname).</summary>
    public static void RenameTitle(IShell shell, long titleId) => Pages.TitleRenamePage.Show(shell, titleId);

    /// <summary>Nimmt einen Film oder eine Serie nach Rückfrage aus der Bibliothek. Die Dateien auf der Festplatte bleiben unberührt.</summary>
    /// <returns>true, wenn entfernt wurde: der Titel ist dann weg, die Seite muss neu aufgebaut oder verlassen werden.</returns>
    public static bool RemoveTitle(IShell shell, long titleId)
    {
        var model = shell.Services.Model;
        if (model.FindTitle(titleId) is not { } title)
        {
            shell.ShowMessage("Der Titel ist nicht mehr in der Bibliothek.", isError: true);
            return false;
        }
        var count = model.VideosOf(titleId).Count;
        var what = title.Kind == TitleKind.Series
            ? $"Die Serie „{title.Name}“ mit {count} Folge{(count == 1 ? "" : "n")}"
            : $"Den Film „{title.Name}“";
        return Remove(shell, what, () => shell.Services.Db.RemoveTitle(titleId));
    }

    /// <summary>Nimmt ein einzelnes Video (Folge, Datei aus der Inbox) nach Rückfrage aus der Bibliothek; die Datei auf der Festplatte bleibt.</summary>
    /// <returns>true, wenn entfernt wurde; ein Titel ohne weitere Videos ist dann auch weg.</returns>
    public static bool RemoveVideo(IShell shell, VideoRow video) =>
        Remove(shell, $"Die Datei „{Path.GetFileName(video.RelPath)}“", () => shell.Services.Db.RemoveVideos(new[] { video.VideoId }));

    /// <summary>Macht eine Datei zur Standardversion ihres Films oder ihrer Folge (<paramref name="on"/>) oder nimmt die Markierung zurück.</summary>
    public static void SetPreferredVersion(IShell shell, VideoRow video, bool on)
    {
        var db = shell.Services.Db;
        try
        {
            if (on) db.SetPreferredVersion(video.VideoId);
            else db.ClearPreferredVersion(video.VideoId);
        }
        catch (InvalidOperationException ex)
        {
            shell.ShowMessage(ex.Message, isError: true);
            return;
        }
        shell.Services.Model.ReloadPreferredVersions();
    }

    /// <summary>
    /// Stellt einen Eintrag, dessen Datei nicht erreichbar ist (abgesteckte Platte, verschobene oder umbenannte Datei), auf eine erreichbare Datei um:
    /// <paramref name="stale"/> behält Titel, Fortschritt und Einstellungen und zeigt danach auf die Datei von <paramref name="reachable"/>, deren Eintrag verschwindet.
    /// Die Dateien auf der Festplatte bleiben unberührt.
    /// </summary>
    /// <returns>true, wenn zusammengelegt wurde.</returns>
    public static bool RelinkVersion(IShell shell, VideoRow stale, VideoRow reachable)
    {
        var model = shell.Services.Model;
        var fingerprints = model.Db.GetFingerprints();
        var sizes = model.Db.GetFileSizes();
        var identical = fingerprints.TryGetValue(stale.FileId, out var a) && fingerprints.TryGetValue(reachable.FileId, out var b) && a == b
                        && sizes.GetValueOrDefault(stale.FileId) == sizes.GetValueOrDefault(reachable.FileId);
        var loses = model.Db.GetPlayback(reachable.VideoId) is not null;

        var question = $"„{Path.GetFileName(stale.RelPath)}“ (nicht erreichbar) auf „{Path.GetFileName(reachable.RelPath)}“ umstellen?\n\n" +
                       "• Der Eintrag behält Titel, Fortschritt, Untertitel- und Bildeinstellungen und zeigt danach auf die erreichbare Datei.\n" +
                       $"• Der Eintrag der erreichbaren Datei verschwindet{(loses ? ", samt seinem eigenen Fortschritt" : "")}.\n" +
                       "• Dateien auf der Festplatte bleiben unberührt.\n" +
                       (identical ? "• Beide Dateien haben denselben Inhalt." : "• Achtung: Die Dateien sind nicht nachweislich identisch (anderer Inhalt oder noch nicht verglichen). Bei einer anderen Fassung passt der Fortschritt womöglich nicht.");
        if (!shell.Confirm("Einträge zusammenlegen?", question, "Zusammenlegen", danger: !identical)) return false;

        try
        {
            shell.Services.Db.RelinkVideo(stale.VideoId, reachable.VideoId);
        }
        catch (InvalidOperationException ex)
        {
            shell.ShowMessage(ex.Message, isError: true);
            model.Reload();
            return false;
        }
        model.Artwork.PruneOrphans();
        model.Reload();
        shell.ShowMessage($"„{Path.GetFileName(stale.RelPath)}“ zeigt jetzt auf die erreichbare Datei.");
        return true;
    }

    /// <summary>
    /// Der Nutzer wählt die neue Datei eines Videos (verschoben, umbenannt, auf ein anderes Laufwerk gezogen); der Eintrag behält Titel, Fortschritt
    /// und Einstellungen und zeigt danach dorthin. Liegt dort schon ein anderer Eintrag, wird stattdessen wie bei „Auf erreichbare Datei umstellen“ zusammengelegt.
    /// Die Dateien auf der Festplatte bleiben unberührt.
    /// </summary>
    /// <returns>true, wenn der Eintrag jetzt auf eine andere Datei zeigt: die Seite muss neu aufgebaut werden.</returns>
    public static async Task<bool> RelinkFileAsync(IShell shell, VideoRow video)
    {
        var model = shell.Services.Model;
        var name = Path.GetFileName(video.RelPath);
        var extensions = string.Join(";", MediaExtensions.Video.Select(e => "*" + e));
        var dialog = new OpenFileDialog { Title = $"Neue Datei für „{name}“ wählen", Filter = $"Videos|{extensions}|Alle Dateien|*.*" };
        // Dort beginnen, wo die Datei einmal lag (oder im nächsten Ordner darüber, den es noch gibt).
        if (model.Volumes.ResolvePath(video.VolumeId, video.RelPath) is { } oldPath)
        {
            var dir = Path.GetDirectoryName(oldPath);
            while (dir is not null && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
            if (dir is not null) dialog.InitialDirectory = dir;
        }
        if (dialog.ShowDialog() != true) return false;

        RelinkPlan? plan = null;
        await shell.RunBusyAsync("Datei wird geprüft …", async () => plan = await model.Library.PlanRelinkAsync(video.VideoId, dialog.FileName));
        if (plan is null) return false; // der Grund wurde angezeigt

        if (plan.ExistingVideoId is { } otherId)
        {
            if (model.Db.ListVideos().FirstOrDefault(v => v.VideoId == otherId) is { } other) return RelinkVersion(shell, video, other);
            shell.ShowMessage("Dort liegt schon ein anderer Eintrag, der sich aber nicht mehr finden lässt. Bitte neu scannen und noch einmal versuchen.", isError: true);
            return false;
        }

        var content = plan.SameContent switch
        {
            true => "• Die Datei hat denselben Inhalt wie die bisherige.",
            false => "• Achtung: Der Inhalt unterscheidet sich von der bisherigen Datei (andere Fassung oder neu kodiert). Fortschritt und Untertitel-Zeitversatz passen womöglich nicht.",
            null => "• Die bisherige Datei wurde nie geprüft; ob es dieselbe ist, lässt sich nicht feststellen.",
        };
        var question = $"„{name}“ auf diese Datei verknüpfen?\n\n{plan.FullPath}\n\n" +
                       "• Der Eintrag behält Titel, Fortschritt, Untertitel- und Bildeinstellungen.\n" +
                       "• Liegt die Datei in keinem Quellordner, wird sie zu den Quellen hinzugefügt, damit „Neu scannen“ sie nicht als fehlend meldet.\n" +
                       "• Dateien auf der Festplatte bleiben unberührt.\n" + content;
        if (!shell.Confirm("Datei neu verknüpfen?", question, "Neu verknüpfen", danger: plan.SameContent == false)) return false;

        try
        {
            model.Library.ApplyRelink(plan);
        }
        catch (InvalidOperationException ex)
        {
            shell.ShowMessage(ex.Message, isError: true);
            model.Reload();
            return false;
        }
        model.Reload();
        shell.ShowMessage($"„{name}“ zeigt jetzt auf {Path.GetFileName(plan.FullPath)}.");
        return true;
    }

    /// <summary>
    /// Nimmt Musiktitel (einen Titel oder ein ganzes Album) nach Rückfrage aus der Bibliothek; die Dateien auf der Festplatte bleiben unberührt.
    /// Läuft einer der Titel gerade, spielt er weiter. Die Musik wird neu gelesen und die offene Musik-Seite baut sich selbst neu auf.
    /// </summary>
    /// <param name="what">Wen die Rückfrage nennt, etwa „Den Titel „Lied““ oder „Das Album „Platte“ mit 12 Titeln“.</param>
    /// <returns>true, wenn entfernt wurde.</returns>
    public static bool RemoveTracks(IShell shell, IReadOnlyList<TrackRow> tracks, string what)
    {
        if (tracks.Count == 0) throw new ArgumentException("Es gibt keine Titel zum Entfernen.", nameof(tracks));

        var question = $"{what} aus Yunamii Cinema entfernen?\n\n" +
                       "• Die Dateien auf der Festplatte bleiben unverändert, es wird nichts gelöscht.\n" +
                       "• Eigene Namen und Künstler, Favoriten und Plätze in Playlists dazu gehen verloren.\n" +
                       "• „Neu scannen“ nimmt sie nicht wieder auf. Zurückholen: Laufwerke → „Entfernte Einträge wieder aufnehmen“.";
        if (!shell.Confirm("Aus Yunamii Cinema entfernen?", question, "Entfernen", danger: true)) return false;

        int removed;
        try
        {
            removed = shell.Services.Db.RemoveTracks(tracks.Select(t => t.TrackId));
        }
        catch (InvalidOperationException ex)
        {
            shell.Services.Model.ReloadMusic(); // die Anzeige war veraltet (der Titel ist schon weg); jetzt stimmt sie wieder
            shell.ShowMessage(ex.Message, isError: true);
            return false;
        }
        shell.Services.Model.ReloadMusic();
        shell.ShowMessage($"{removed} Titel aus Yunamii Cinema entfernt, auf der Festplatte unverändert.");
        return true;
    }

    private static bool Remove(IShell shell, string what, Func<int> remove)
    {
        var question = $"{what} aus Yunamii Cinema entfernen?\n\n" +
                       "• Die Dateien auf der Festplatte bleiben unverändert, es wird nichts gelöscht.\n" +
                       "• Fortschritt, Poster und Einstellungen dazu gehen verloren.\n" +
                       "• „Neu scannen“ nimmt sie nicht wieder auf. Zurückholen: Laufwerke → „Entfernte Einträge wieder aufnehmen“.";
        if (!shell.Confirm("Aus Yunamii Cinema entfernen?", question, "Entfernen", danger: true)) return false;

        int removed;
        try
        {
            removed = remove();
        }
        catch (InvalidOperationException ex)
        {
            shell.ShowMessage(ex.Message, isError: true);
            return false;
        }
        shell.Services.Model.Artwork.PruneOrphans();
        shell.Services.Model.Reload();
        shell.ShowMessage(removed > 0
            ? $"{removed} Datei{(removed == 1 ? "" : "en")} aus Yunamii Cinema entfernt, auf der Festplatte unverändert."
            : "Aus Yunamii Cinema entfernt.");
        return true;
    }

    /// <summary>Setzt den Titel auf „Meine Liste“ oder nimmt ihn herunter, je nachdem, wo er gerade steht, und sagt es dem Nutzer.</summary>
    /// <returns>true, wenn er danach auf der Liste steht.</returns>
    public static bool ToggleWatchlist(IShell shell, long titleId)
    {
        var model = shell.Services.Model;
        if (model.FindTitle(titleId) is not { } title)
        {
            shell.ShowMessage("Der Titel ist nicht mehr in der Bibliothek.", isError: true);
            return false;
        }
        var on = !model.IsOnWatchlist(titleId);
        model.SetOnWatchlist(titleId, on);
        shell.ShowMessage(on ? $"„{title.Name}“ steht jetzt auf „Meine Liste“." : $"„{title.Name}“ ist nicht mehr auf „Meine Liste“.");
        return on;
    }

    /// <summary>Markiert alle Videos eines Titels als gesehen oder ungesehen (die gemerkte Stelle wird dabei zurückgesetzt) und sagt es dem Nutzer.</summary>
    public static void SetTitleWatched(IShell shell, long titleId, bool watched)
    {
        var model = shell.Services.Model;
        if (model.FindTitle(titleId) is not { } title)
        {
            shell.ShowMessage("Der Titel ist nicht mehr in der Bibliothek.", isError: true);
            return;
        }
        model.Db.SetVideosWatched(model.VideosOf(titleId).Select(v => v.VideoId), watched);
        shell.ShowMessage(watched ? $"„{title.Name}“ ist als gesehen markiert." : $"„{title.Name}“ ist als ungesehen markiert.");
    }

    /// <summary>Gibt den Titel für Kinderprofile frei oder nimmt die Freigabe zurück und sagt es dem Nutzer.</summary>
    public static void ToggleKidsRelease(IShell shell, long titleId)
    {
        var model = shell.Services.Model;
        if (model.FindTitle(titleId) is not { } title)
        {
            shell.ShowMessage("Der Titel ist nicht mehr in der Bibliothek.", isError: true);
            return;
        }
        var on = !model.KidsTitleIds.Contains(titleId);
        model.SetKidsTitles(new[] { titleId }, on);
        shell.ShowMessage(on ? $"„{title.Name}“ ist für Kinderprofile freigegeben." : $"„{title.Name}“ ist für Kinderprofile nicht mehr freigegeben.");
    }

    /// <summary>Kontextmenü einer Titelkarte; leer für Karten ohne Titel in der Bibliothek (Alben, Podcasts, Sender).</summary>
    public static IReadOnlyList<(string Text, Action Click)> CardMenu(IShell shell, CardItem item)
    {
        if (item.TitleId <= 0 || item.Tag is not null) return Array.Empty<(string, Action)>();

        var kids = shell.Services.Model.Profile.Kids;
        var menu = new List<(string, Action)>
        {
            (shell.Services.Model.IsOnWatchlist(item.TitleId) ? "Von „Meine Liste“ entfernen" : "Zu „Meine Liste“ hinzufügen", () => ToggleWatchlist(shell, item.TitleId)),
            (shell.Services.Model.WatchStateOf(item.TitleId) == WatchState.Watched ? "Als ungesehen markieren" : "Als gesehen markieren", () =>
            {
                SetTitleWatched(shell, item.TitleId, shell.Services.Model.WatchStateOf(item.TitleId) != WatchState.Watched);
                shell.ReloadView();
            }),
        };
        if (item.Kind == TitleKind.Series) menu.Insert(0, ("Folge wählen …", (Action)(() => Pages.EpisodePickerPage.Show(shell, item.TitleId))));
        if (kids) return menu; // die Verwaltung (Poster, Umbenennen, Entfernen …) bleibt Erwachsenen-Profilen

        menu.AddRange(new (string, Action)[]
        {
            (shell.Services.Model.KidsTitleIds.Contains(item.TitleId) ? "Kinderfreigabe zurücknehmen" : "Für Kinderprofile freigeben", () => ToggleKidsRelease(shell, item.TitleId)),
            ("Poster wählen …",async () => await ReplaceArtworkAsync(shell, item.TitleId, ArtworkKind.Poster)),
            ("Poster auf IMDb suchen", () => SearchPosterOnline(shell, item.TitleId)),
            ("Umbenennen …", () => RenameTitle(shell, item.TitleId)),
        });
        if (item.Kind == TitleKind.Movie)
        {
            menu.Insert(1, ("Zu Sammlung hinzufügen …", () => Pages.CollectionPickerPage.Show(shell, item.TitleId)));
            menu.Add(("Bearbeiten …", () => EditMovie(shell, item.TitleId)));
            // Ist die Datei nicht erreichbar (verschoben, umbenannt, andere Platte), lässt sich der Eintrag von Hand auf ihren neuen Ort verknüpfen.
            if (!shell.Services.Model.IsOnline(item.TitleId) && shell.Services.Model.VideosOf(item.TitleId) is { Count: > 0 } files)
            {
                menu.Add(("Datei neu verknüpfen …", async () =>
                {
                    if (await RelinkFileAsync(shell, shell.Services.Model.BestVersion(files))) shell.ReloadView();
                }));
            }
        }
        menu.Add(("Aus Yunamii Cinema entfernen …", () =>
        {
            if (RemoveTitle(shell, item.TitleId)) shell.ReloadView();
        }));
        return menu;
    }

    private static async Task AddAsync(IShell shell, string busyText, Func<Task<(long SourceId, ScanResult Scan)>> add)
    {
        ScanResult? scan = null;
        await shell.RunBusyAsync(busyText, async () => scan = (await add()).Scan);
        if (scan is null) return; // Fehler wurde bereits angezeigt

        shell.ReloadView();
        Report(shell, new[] { scan });
        await shell.RefreshArtworkAsync();
    }

    private static void Report(IShell shell, IReadOnlyList<ScanResult> results)
    {
        var added = results.Sum(r => r.Added);
        var updated = results.Sum(r => r.Updated);
        var missing = results.Sum(r => r.MarkedMissing);
        var moved = results.Sum(r => r.Moved);
        var offline = results.Count(r => r.Offline);
        var parts = new List<string> { $"{added} neu", $"{updated} aktualisiert" };
        if (moved > 0) parts.Add($"{moved} verschoben (Fortschritt und Einstellungen bleiben)");
        if (missing > 0) parts.Add($"{missing} fehlen");
        if (offline > 0) parts.Add($"{offline} Quelle(n) offline");

        // Überlappen sich Quellen, zählt jede Datei nur einmal.
        var skipped = results.SelectMany(r => r.SkippedRemoved).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (skipped > 0) parts.Add($"{skipped} entfernte Datei{(skipped == 1 ? "" : "en")} übersprungen");
        var hint = skipped > 0 ? " Zurückholen: Laufwerke → „Entfernte Einträge wieder aufnehmen“." : "";

        var known = results.Select(r => r.AlreadyThere).OfType<AlreadyThere>().ToList();
        // War alles Hinzugefügte schon da, sagt „0 neu“ nichts; dann steht nur, wo es zu finden ist.
        if (known.Count < results.Count) shell.ShowMessage("Scan fertig: " + string.Join(", ", parts) + "." + hint);
        foreach (var file in known.Take(3))
        {
            shell.ShowMessage(file.Title is { } title
                ? $"„{file.FileName}“ ist schon in der Bibliothek als „{title}“."
                : $"„{file.FileName}“ ist schon in der Bibliothek, noch ohne Titel (unter „Inbox“).");
        }
        if (known.Count > 3) shell.ShowMessage($"{known.Count - 3} weitere Dateien sind ebenfalls schon in der Bibliothek.");

        var failures = results.SelectMany(r => r.Failures).ToList();
        if (failures.Count > 0)
        {
            shell.ShowMessage(
                $"{failures.Count} Datei(en) konnten nicht gelesen werden: " +
                string.Join("; ", failures.Take(3).Select(f => $"{System.IO.Path.GetFileName(f.Path)} ({f.Error})")),
                isError: true);
        }
    }
}
