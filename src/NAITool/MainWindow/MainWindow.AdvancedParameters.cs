using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using NAITool.Controls;
using NAITool.Models;
using NAITool.Services;
using SkiaSharp;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;
using System.Runtime.InteropServices.WindowsRuntime;

namespace NAITool;

public sealed partial class MainWindow
{
    private bool _stretchI2IImage;
    private bool _syncingStretchSwitch;
    private ToggleSwitch? _advancedStretchSwitch;

    private void SyncStretchSwitches()
    {
        _syncingStretchSwitch = true;
        try
        {
            foreach (var toggle in new[] { StretchI2IImage, _advancedStretchSwitch })
            {
                if (toggle == null) continue;
                toggle.OnContent = toggle.OffContent = L("size.stretch");
                toggle.IsOn = _stretchI2IImage;
                ToolTipService.SetToolTip(toggle, L("size.stretch_hint"));
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, L("size.stretch"));
            }
        }
        finally { _syncingStretchSwitch = false; }
    }

    private bool CanChangeI2ISize()
    {
        if (_currentMode != AppMode.I2I || (MaskCanvas.CanMoveImage && !MaskCanvas.IsActivelyDrawing &&
            !_i2iResultApplying && !_inpaintResultExporting)) return true;
        TxtStatus.Text = L("size.stretch_busy");
        return false;
    }

    private void OnStretchI2IImageToggled(object sender, RoutedEventArgs e)
    {
        if (_syncingStretchSwitch || sender is not ToggleSwitch toggle || toggle.IsOn == _stretchI2IImage) return;
        try
        {
            if (_currentMode != AppMode.I2I || !CanChangeI2ISize()) return;
            bool enabled = toggle.IsOn;
            if (MaskCanvas.SetStretchLayout(MaskCanvas.CanvasW, MaskCanvas.CanvasH, enabled))
                _lastGeneratedImageBytes = null;
            _stretchI2IImage = enabled;
            TxtStatus.Text = L(enabled ? "size.stretch_on" : "size.stretch_off");
            SettingsService.SaveStretchPreference(enabled);
        }
        catch (Exception ex)
        {
            TxtStatus.Text = Lf("size.stretch_error", ex.Message);
        }
        finally { SyncStretchSwitches(); }
    }

    private void ResizeI2ICanvas(int width, int height)
    {
        if (_stretchI2IImage)
        {
            if (MaskCanvas.SetStretchLayout(width, height, stretch: true))
                _lastGeneratedImageBytes = null;
        }
        else
        {
            MaskCanvas.InitializeCanvas(width, height);
            MaskCanvas.FitToScreen();
        }
    }

    private async void OnPresetResolutionSelected(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem item && item.Tag is (int w, int h))
        {
            if (IsAssetProtectionSizeLimitEnabled() && (long)w * h > 1024L * 1024)
            {
                TxtStatus.Text = L("size.presets.protection_hint");
                return;
            }
            if (!CanChangeI2ISize()) return;
            if (_currentMode == AppMode.I2I && !_stretchI2IImage && MaskCanvas.HasMaskContent() &&
                (MaskCanvas.CanvasW != w || MaskCanvas.CanvasH != h))
            {
                var dialog = new ContentDialog
                {
                    Title = L("size.presets.resize_title"),
                    Content = L("size.presets.resize_mask_warning"),
                    PrimaryButtonText = L("common.apply"),
                    CloseButtonText = L("common.cancel"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = this.Content.XamlRoot,
                    RequestedTheme = ((FrameworkElement)this.Content).RequestedTheme,
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            }
            _isUpdatingMaxSize = true;
            try
            {
                _customWidth = w;
                _customHeight = h;
                NbMaxWidth.Value = w;
                NbMaxHeight.Value = h;
                int idx = Array.FindIndex(MaskCanvasControl.CanvasPresets, p => p.W == w && p.H == h);
                CboSize.SelectedIndex = idx;
                if (IsAdvancedWindowOpen)
                {
                    _advNbMaxWidth.Value = w;
                    _advNbMaxHeight.Value = h;
                    if (_advCboSize != null) _advCboSize.SelectedIndex = idx;
                }
                if (_currentMode == AppMode.I2I &&
                    (MaskCanvas.CanvasW != _customWidth || MaskCanvas.CanvasH != _customHeight))
                {
                    ResizeI2ICanvas(_customWidth, _customHeight);
                }
                TxtStatus.Text = Lf("size.preset_applied", w, h);
                UpdateSizeWarningVisuals();
            }
            finally
            {
                _isUpdatingMaxSize = false;
            }
        }
    }

    private void OnSwapSizeDimensions(object sender, RoutedEventArgs e)
    {
        if (!CanChangeI2ISize()) return;
        ApplyMaxSizeInput(_customHeight, _customWidth, fromAdvancedPanel: false, changedBox: NbMaxWidth);
        TxtStatus.Text = Lf("size.swapped", _customWidth, _customHeight);
    }

    private void OnAdvSwapSizeDimensions(object sender, RoutedEventArgs e)
    {
        if (!CanChangeI2ISize()) return;
        ApplyMaxSizeInput(_customHeight, _customWidth, fromAdvancedPanel: true, changedBox: _advNbMaxWidth);
        TxtStatus.Text = Lf("size.swapped", _customWidth, _customHeight);
    }

    private static int SnapToMultipleOf64(double rawValue)
    {
        var snapped = (int)Math.Round(rawValue / 64d) * 64;
        return Math.Max(64, snapped);
    }

    private void OnMaxSizeValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_isUpdatingMaxSize) return;
        if (NbMaxWidth == null || NbMaxHeight == null) return;
        if (double.IsNaN(NbMaxWidth.Value) || double.IsNaN(NbMaxHeight.Value)) return;
        ApplyMaxSizeInput((int)NbMaxWidth.Value, (int)NbMaxHeight.Value, fromAdvancedPanel: false, changedBox: sender);
    }

    private void OnAdvMaxSizeValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_isUpdatingMaxSize || !IsAdvancedWindowOpen) return;
        ApplyMaxSizeInput((int)_advNbMaxWidth.Value, (int)_advNbMaxHeight.Value, fromAdvancedPanel: true, changedBox: sender);
    }

    private void ApplyMaxSizeInput(int width, int height, bool fromAdvancedPanel, NumberBox? changedBox = null)
    {
        if (!CanChangeI2ISize())
        {
            SetSizeInputsSilently(_customWidth, _customHeight);
            return;
        }
        _isUpdatingMaxSize = true;
        try
        {
            _customWidth = SnapToMultipleOf64(width);
            _customHeight = SnapToMultipleOf64(height);

            if (IsAssetProtectionSizeLimitEnabled())
                AutoAdjustNonMaxSize(changedBox, fromAdvancedPanel);

            NbMaxWidth.Value = _customWidth;
            NbMaxHeight.Value = _customHeight;
            if (IsAdvancedWindowOpen)
            {
                _advNbMaxWidth.Value = _customWidth;
                _advNbMaxHeight.Value = _customHeight;
            }

            if (_currentMode == AppMode.I2I &&
                (MaskCanvas.CanvasW != _customWidth || MaskCanvas.CanvasH != _customHeight))
            {
                ResizeI2ICanvas(_customWidth, _customHeight);
                TxtStatus.Text = Lf("size.canvas_resized", _customWidth, _customHeight);
            }
            else if (fromAdvancedPanel)
            {
                TxtStatus.Text = Lf("size.updated", _customWidth, _customHeight);
            }

            UpdateSizeWarningVisuals();
        }
        finally
        {
            _isUpdatingMaxSize = false;
        }
    }

    private void AutoAdjustNonMaxSize(NumberBox? changedBox, bool fromAdvancedPanel)
    {
        const long maxPixels = 1024L * 1024;
        if ((long)_customWidth * _customHeight <= maxPixels) return;

        bool userChangedWidth = changedBox == NbMaxWidth ||
                                (fromAdvancedPanel && changedBox == _advNbMaxWidth);

        if (userChangedWidth)
        {
            while ((long)_customWidth * _customHeight > maxPixels && _customHeight > 64)
                _customHeight -= 64;
        }
        else
        {
            while ((long)_customWidth * _customHeight > maxPixels && _customWidth > 64)
                _customWidth -= 64;
        }
    }

    private (int W, int H) GetSelectedSize()
    {
        return (_customWidth, _customHeight);
    }

    // ═══════════════════════════════════════════════════════════
    //  高级参数 Flyout
    // ═══════════════════════════════════════════════════════════
}
