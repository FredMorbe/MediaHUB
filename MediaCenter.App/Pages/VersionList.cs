using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MediaCenter.App.Services;
using MediaCenter.Core;

namespace MediaCenter.App.Pages;

/// <summary>
/// Die Dateien, in denen ein Film oder eine Folge vorliegt (Sprachen, Qualitäten, Kopien auf mehreren Laufwerken): auf welchem Laufwerk sie liegen,
/// ob sie erreichbar sind, was sie enthalten, und was man damit tun kann (abspielen, zur Standardversion machen, auf eine erreichbare Datei
/// umstellen, aus der Bibliothek nehmen). Wird von der Detailseite und von „Duplikate“ benutzt.
/// </summary>
public static class VersionList
{
    /// <param name="versions">Die Dateien; die Liste zeigt sie nach Größe, die größte zuerst.</param>
    /// <param name="refresh">Die Seite baut sich nach einer Änderung neu auf.</param>
    /// <param name="withCleanup">Zusätzlich „Aus Yunamii Cinema“ und „In den Papierkorb“ je Datei.</param>
    /// <param name="allowStandard">„Als Standard“ anbieten; nur sinnvoll, wenn alle Dateien zum selben Film oder zur selben Folge gehören.</param>
    public static UIElement Build(IShell shell, IReadOnlyList<VideoRow> versions, Action refresh, bool withCleanup, bool allowStandard = true)
    {
        var model = shell.Services.Model;
        var sizes = model.Db.GetFileSizes();
        var fingerprints = model.Db.GetFingerprints();
        var streams = model.Db.GetStreams(versions.Select(v => v.FileId));
        var volumes = model.Db.GetVolumes().ToDictionary(v => v.Id);
        var online = versions.Where(v => model.PathOf(v) is not null).ToList();
        var kids = model.Profile.Kids;

        var panel = new StackPanel();
        foreach (var video in versions.OrderByDescending(v => sizes.GetValueOrDefault(v.FileId)))
        {
            var path = model.PathOf(video);
            var file = Path.GetFileName(video.RelPath);
            var preferred = model.PreferredVersions.Contains(video.VideoId);

            // Zeile 1: Dateiname (+ „Standard“), Zeile 2: Ort und Zustand, Zeile 3: Inhalt
            var name = PageParts.Semi(file, 14);
            name.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            var head = new DockPanel();
            if (preferred)
            {
                var badge = PageParts.Badge("Standard", highlighted: true);
                badge.Margin = new Thickness(10, 0, 0, 0);
                DockPanel.SetDock(badge, Dock.Right);
                head.Children.Add(badge);
            }
            head.Children.Add(name);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(head);
            text.Children.Add(PageParts.Cell(Where(model, video, path, volumes)));
            if (Contents(video, sizes.GetValueOrDefault(video.FileId), streams.GetValueOrDefault(video.FileId)) is { Length: > 0 } contents)
                text.Children.Add(PageParts.Cell(contents));
            if (path is null) text.Opacity = 0.65;

            var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            if (path is not null)
            {
                buttons.Children.Add(Named(PageParts.Compact(PageParts.Button("Abspielen", "GhostButton", async (_, _) => await shell.PlayAsync(video, resume: true), new Thickness(0, 0, 8, 6))),
                    $"Version abspielen: {file}"));
            }
            if (allowStandard && !kids && versions.Count > 1 && video.TitleId is not null)
            {
                buttons.Children.Add(Named(PageParts.Compact(PageParts.Button(preferred ? "Standard aufheben" : "Als Standard", "GhostButton", (_, _) =>
                {
                    LibraryActions.SetPreferredVersion(shell, video, on: !preferred);
                    refresh();
                }, new Thickness(0, 0, 8, 6))), $"{(preferred ? "Standard aufheben" : "Als Standard")}: {file}"));
            }
            if (!kids && path is null)
            {
                foreach (var target in online.Where(o => o.VideoId != video.VideoId).Take(1))
                {
                    var same = fingerprints.TryGetValue(video.FileId, out var a) && fingerprints.TryGetValue(target.FileId, out var b) && a == b;
                    var relink = PageParts.Compact(PageParts.Button("Auf erreichbare Datei umstellen", same ? "PrimaryButton" : "GhostButton", (_, _) =>
                    {
                        if (LibraryActions.RelinkVersion(shell, video, target)) refresh();
                    }, new Thickness(0, 0, 8, 6)));
                    relink.ToolTip = $"Der Eintrag behält Fortschritt und Einstellungen und zeigt auf „{Path.GetFileName(target.RelPath)}“";
                    buttons.Children.Add(Named(relink, $"Auf erreichbare Datei umstellen: {file}"));
                }
            }
            if (!kids && path is null)
            {
                var find = PageParts.Compact(PageParts.Button("Datei neu verknüpfen …", "GhostButton", async (_, _) =>
                {
                    if (await LibraryActions.RelinkFileAsync(shell, video)) refresh();
                }, new Thickness(0, 0, 8, 6)));
                find.ToolTip = "Du wählst, wo die Datei jetzt liegt; der Eintrag behält Fortschritt und Einstellungen";
                buttons.Children.Add(Named(find, $"Datei neu verknüpfen: {file}"));
            }
            if (withCleanup && !kids)
            {
                var remove = PageParts.Compact(PageParts.Button("Aus Yunamii Cinema", "GhostButton", (_, _) =>
                {
                    if (LibraryActions.RemoveVideo(shell, video)) refresh();
                }, new Thickness(0, 0, 8, 6)));
                remove.ToolTip = "Nimmt den Eintrag aus Yunamii Cinema; die Datei bleibt auf der Festplatte";
                buttons.Children.Add(Named(remove, $"Aus Yunamii Cinema entfernen: {file}"));

                var trash = PageParts.Compact(PageParts.Button("In den Papierkorb", "DangerButton", (_, _) => Recycle(shell, video, path, refresh), new Thickness(0, 0, 8, 6)));
                trash.IsEnabled = path is not null;
                buttons.Children.Add(Named(trash, $"In den Papierkorb: {file}"));
            }

            var row = new StackPanel { Margin = new Thickness(0, 6, 0, 2), Children = { text } };
            if (buttons.Children.Count > 0) row.Children.Add(buttons);
            panel.Children.Add(PageParts.Divider());
            panel.Children.Add(row);
        }
        return panel;
    }

    /// <summary>Wo die Datei liegt und warum sie gerade nicht läuft: Laufwerk abgesteckt oder Datei am Ort nicht mehr da (verschoben, umbenannt, gelöscht).</summary>
    private static string Where(LibraryModel model, VideoRow video, string? path, IReadOnlyDictionary<long, KnownVolume> volumes)
    {
        var drive = volumes.TryGetValue(video.VolumeId, out var known) && !string.IsNullOrWhiteSpace(known.Name) ? $"„{known.Name}“" : "Laufwerk";
        var folder = Path.GetDirectoryName(video.RelPath) is { Length: > 0 } dir ? dir : "";
        var place = folder.Length > 0 ? $"{drive}, {folder}" : drive;
        if (path is not null) return place;

        var connected = model.Volumes.Connected.ContainsKey(video.VolumeId);
        return connected
            ? $"{place} · Datei liegt dort nicht mehr (verschoben oder gelöscht?)"
            : $"{place} · Laufwerk nicht angeschlossen";
    }

    private static string Contents(VideoRow video, long size, IReadOnlyList<StoredStream>? streams)
    {
        var parts = new List<string>();
        if (video.Height is { } h) parts.Add($"{h}p");
        if (video.VideoCodec is { Length: > 0 } codec) parts.Add(codec.ToUpperInvariant());
        if (video.Hdr != HdrFormat.None) parts.Add(video.Hdr.Label());
        if (size > 0) parts.Add(FormatSize(size));
        if (streams is not null)
        {
            var audio = Languages(streams, "audio");
            if (audio.Count > 0) parts.Add("Ton: " + string.Join(", ", audio));
            var subtitles = Languages(streams, "subtitle");
            if (subtitles.Count > 0) parts.Add("Untertitel: " + string.Join(", ", subtitles));
        }
        return string.Join(" · ", parts);
    }

    private static List<string> Languages(IReadOnlyList<StoredStream> streams, string type) =>
        streams.Where(s => s.Type == type).Select(s => MediaCenter.Core.Languages.Display(s.Language)).Distinct().ToList();

    private static void Recycle(IShell shell, VideoRow video, string? path, Action refresh)
    {
        if (path is null) return;
        var question = $"Die Datei „{Path.GetFileName(path)}“ in den Papierkorb legen und aus Yunamii Cinema entfernen?\n\n{path}\n\n" +
                       "• Auf Laufwerken ohne Papierkorb (z. B. USB-Sticks) wird die Datei endgültig gelöscht.\n" +
                       "• Fortschritt und Einstellungen zu dieser Datei gehen verloren.";
        if (!shell.Confirm("Datei löschen?", question, "In den Papierkorb", danger: true)) return;
        try
        {
            LibraryActions.Recycle(path);
            shell.Services.Db.RemoveVideos(new[] { video.VideoId });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
        {
            shell.ShowMessage($"Die Datei ließ sich nicht entfernen: {ex.Message}", isError: true);
            shell.Services.Model.Reload();
            refresh();
            return;
        }
        shell.Services.Model.Artwork.PruneOrphans();
        shell.Services.Model.Reload();
        shell.ShowMessage($"„{Path.GetFileName(path)}“ ist im Papierkorb.");
        refresh();
    }

    private static Button Named(Button button, string name)
    {
        AutomationProperties.SetName(button, name);
        return button;
    }

    public static string FormatSize(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes / (double)(1L << 20):0} MB";
}
