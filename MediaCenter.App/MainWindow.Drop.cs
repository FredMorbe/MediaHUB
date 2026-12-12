using System.Windows;
using MediaCenter.App.Services;

namespace MediaCenter.App;

/// <summary>Videos, Disc-Abbilder und Ordner aus dem Explorer auf das Fenster ziehen, um sie hinzuzufügen.</summary>
public partial class MainWindow
{
    private void InitFileDrop()
    {
        AllowDrop = true;
        // Preview: Textfelder behandeln das Ziehen sonst selbst und lehnen Dateien ab. Anderes als Dateien bleibt unberührt.
        PreviewDragEnter += OnFileDrag;
        PreviewDragOver += OnFileDrag;
        PreviewDrop += async (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
            e.Handled = true;
            if (!AcceptsFileDrop) return;
            // Auf der Seite „Umbenennen“ kommen die Dateien in deren Liste, nicht in die Bibliothek.
            if (PageHost.Content is Pages.BulkRenamePage rename) await rename.AddAsync(paths);
            else await LibraryActions.AddDroppedAsync(this, paths);
        };
    }

    // Im Player gehören gezogene Dateien den Untertiteln; unter einem Fenster darf die Seite nicht neu gebaut werden.
    private bool AcceptsFileDrop => !PlayerActive && !Modal.IsOpen && !Dialog.IsOpen && !Services.Profiles.Current.Kids;

    private void OnFileDrag(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = AcceptsFileDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }
}
