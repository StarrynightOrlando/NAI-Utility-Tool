using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using NAITool.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace NAITool;

public sealed partial class MainWindow
{
    private const string HistoryImageDragFormat = "NAITool.HistoryImage";
    private bool _historyImageDragActive;
    private DateTimeOffset _historyDragSuppressClickUntil;

    private async void OnHistoryThumbnailDragStarting(UIElement sender, DragStartingEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string path } || !File.Exists(path))
        {
            e.Cancel = true;
            return;
        }
        _historyImageDragActive = true;
        var deferral = e.GetDeferral();
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            e.Data.SetStorageItems(new[] { file }, readOnly: true);
            e.Data.SetData(HistoryImageDragFormat, "true");
            e.Data.RequestedOperation = DataPackageOperation.Copy;
            e.Data.Properties.Title = file.Name;
        }
        catch
        {
            e.Cancel = true;
            _historyImageDragActive = false;
        }
        finally { deferral.Complete(); }
    }

    private void OnHistoryThumbnailDropCompleted(UIElement sender, DropCompletedEventArgs e)
    {
        _historyImageDragActive = false;
        _historyDragSuppressClickUntil = DateTimeOffset.UtcNow.AddMilliseconds(250);
    }

    private bool TryAcceptHistoryTagDrag(DragEventArgs e)
    {
        if (!e.DataView.Contains(HistoryImageDragFormat) || !e.DataView.Contains(StandardDataFormats.StorageItems))
            return false;
        HideSuperDropOverlay();
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = L("history.drag_import_tags");
        e.Handled = true;
        return true;
    }

    private async Task ImportHistoryDragAsync(DragEventArgs e)
    {
        StorageFile? file = null;
        ImageMetadata? metadata = null;
        var deferral = e.GetDeferral();
        try
        {
            file = await GetFirstSuperDropFileAsync(e);
            if (file == null) return;
            var bytes = await File.ReadAllBytesAsync(file.Path);
            metadata = await Task.Run(() => ImageMetadataService.ReadFromBytes(bytes));
            if (metadata == null || (!metadata.IsNaiParsed && !metadata.IsSdFormat && !metadata.IsModelInference))
            {
                TxtStatus.Text = Lf("metadata.no_usable_generation_metadata", file.Name);
                return;
            }
        }
        catch (Exception ex) { TxtStatus.Text = Lf("common.read_failed", ex.Message); }
        finally { deferral.Complete(); }
        // Finish the native drag transaction before presenting a confirmation dialog.
        if (metadata == null || file == null) return;
        if (!IsPromptMode(_currentMode)) SwitchMode(AppMode.ImageGeneration);
        // Tags/parameters only: never replace a redraw canvas through this drop.
        await ImportMetadataAsync(metadata, toI2I: _currentMode == AppMode.I2I, fileName: file.Name);
    }
}
