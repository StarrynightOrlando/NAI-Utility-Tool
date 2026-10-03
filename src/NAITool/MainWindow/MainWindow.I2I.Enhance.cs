using Microsoft.UI.Xaml;

namespace NAITool;

public sealed partial class MainWindow
{
    private bool _i2iEnhancePreparing;

    private void UpdateI2IEnhanceButtons()
    {
        if (BtnEnhanceI2IImage == null || BtnEnhanceI2IResult == null || MaskCanvas == null) return;
        bool hasImage = MaskCanvas.Document.OriginalImage != null ||
            (MaskCanvas.IsInPreviewMode && _pendingResultBitmap != null);
        bool enabled = _currentMode == AppMode.I2I && hasImage && !_generateRequestRunning &&
            !_i2iResultApplying && !_i2iEnhancePreparing;
        foreach (var button in new[] { BtnEnhanceI2IImage, BtnEnhanceI2IResult })
        {
            button.IsEnabled = enabled;
            button.Content = CreateFontIconActionButtonContent("\uE771", L("button.enhance"));
            Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(button, L("i2i.enhance.hint"));
        }
    }

    private async void OnEnhanceI2IImage(object sender, RoutedEventArgs e)
    {
        if (_currentMode != AppMode.I2I || _generateRequestRunning || _i2iResultApplying || _i2iEnhancePreparing) return;
        _i2iEnhancePreparing = true;
        UpdateI2IEnhanceButtons();
        try
        {
            // Export the same full image as Save/Send: selected preview when present,
            // otherwise the current composite. Mask overlays are never part of this image.
            var imageBytes = await BuildI2ISaveBytesAsync(stripMetadata: false);
            if (imageBytes == null || imageBytes.Length == 0)
            {
                TxtStatus.Text = L("i2i.error.no_image_to_send");
                return;
            }
            if (_currentMode != AppMode.I2I) return;
            SyncPromptGenerationInputsToState();
            await BeginGenEnhanceAsync(imageBytes, null,
                sourceParameters: ImageRequestParameters,
                switchToGenerationOnSuccess: true);
        }
        catch (Exception ex)
        {
            TxtStatus.Text = Lf("generate.status.failed", ex.Message);
        }
        finally
        {
            _i2iEnhancePreparing = false;
            UpdateI2IEnhanceButtons();
        }
    }
}
