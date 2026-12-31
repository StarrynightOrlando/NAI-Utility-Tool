using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml;
using NAITool.Services;
using SkiaSharp;
using Windows.Storage;

namespace NAITool;

// Test-only entry point in the isolated build produced by Run.ps1.
public partial class App : Application
{
    private MainWindow? _window;
    private static readonly string Root = AppPathResolver.AppRootDir;
    private static readonly bool Restart = File.Exists(Path.Combine(Root, "phase-1.log"));
    internal static void Log(string message) =>
        File.AppendAllText(Path.Combine(Root, Restart ? "phase-2.log" : "phase-1.log"), message + "\n");

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => { Log(e.Exception.ToString()); Environment.Exit(1); };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            if (File.Exists(Path.Combine(Root, "user", "config", "apiconfig.json")) && !Restart)
                throw new InvalidOperationException("Expected a fresh test directory.");
            _window = new MainWindow();
            _window.AppWindow.Move(new Windows.Graphics.PointInt32(-25000, -25000));
            _window.AppWindow.Show(false);
            await _window.CheckRedrawAsync(Restart);
            Log("PASS");
            Environment.Exit(0);
        }
        catch (Exception e) { Log(e.ToString()); Environment.Exit(1); }
    }
}

public sealed partial class MainWindow
{
    private static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
        App.Log(detail);
    }

    private static byte[] TestPng(int width, int height, bool transparent = false)
    {
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Red);
        using var paint = new SKPaint { Color = SKColors.Blue };
        canvas.DrawRect(0, height * 0.75f, width, height, paint);
        if (transparent)
        {
            paint.BlendMode = SKBlendMode.Clear;
            canvas.DrawRect(width / 4, height / 4, width / 2, height / 2, paint);
        }
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private void CheckFit(int width, int height, bool transparent = false)
    {
        var doc = MaskCanvas.Document;
        using var export = doc.CreateCompositeForExport(MaskCanvas.GetDevice()!)!;
        Check(doc.PixelAlignedImageOffset == Vector2.Zero &&
            doc.OriginalImage!.SizeInPixels.Width == width && doc.OriginalImage.SizeInPixels.Height == height &&
            export.SizeInPixels.Width == width && export.SizeInPixels.Height == height,
            $"Fitted source and export are {width}x{height} with zero offset");
        var pixels = export.GetPixelColors();
        Check(pixels.Take(width).All(c => c.R > 250) && pixels.TakeLast(width).All(c => c.B > 250),
            "Top and bottom colors retained");
        Check(transparent ? pixels[(height / 2) * width + width / 2].A == 0 : pixels.All(c => c.A == 255),
            transparent ? "Original transparency preserved" : "All exported pixels opaque");
    }

    internal async Task CheckRedrawAsync(bool restart)
    {
        Check(!_settings.HasApiTokens, "Isolated configuration without credentials");
        while (_historyLoadCts != null) await Task.Delay(20);
        if (restart)
        {
            Check(_historyFiles.Count == 1 && Path.GetFileName(_historyFiles[0]).StartsWith("inpaint_"),
                "Exactly one confirmed composite indexed after restart");
            await ShowHistoryImageAsync(_historyFiles[0]);
            using var saved = SKBitmap.Decode(_currentGenImageBytes);
            Check(saved.Width == 320 && saved.Height == 448 && saved.GetPixel(160, 224).Alpha == 0,
                "History reopens the selected result after restart");
            return;
        }
        _settings.Settings.PrivacyMode = false;
        _settings.Settings.AccountAssetProtectionBlockOversizedDimensions = false;
        MaskCanvas.UseAssetProtectionCanvasSizing = false;
        SwitchMode(AppMode.I2I);
        await Task.Delay(250);
        var path = Path.Combine(AppRootDir, "source.png");
        var source = TestPng(301, 401);
        await File.WriteAllBytesAsync(path, source);
        await MaskCanvas.LoadImageAsync(await StorageFile.GetFileFromPathAsync(path));
        CheckFit(320, 448);
        await ReloadCurrentWorkspaceImageAsync();
        CheckFit(320, 448);
        Check(await SendImageToI2IAsync(TestPng(1024, 1001), importMetadata: false), "Internal transfer");
        CheckFit(1024, 1024);
        Check(await SendImageToI2IAsync(TestPng(192, 256), importMetadata: false), "Exact canvas size");
        CheckFit(192, 256);
        MaskCanvas.UseAssetProtectionCanvasSizing = true;
        MaskCanvas.LoadImageFromBitmap(await DecodeAsync(TestPng(1800, 1600)));
        CheckFit(1088, 960);
        MaskCanvas.LoadImageFromBitmap(await DecodeAsync(TestPng(1600, 1800)));
        CheckFit(960, 1088);
        MaskCanvas.UseAssetProtectionCanvasSizing = false;
        Check(await SendImageToI2IAsync(TestPng(301, 401, true), path, false), "Transparent input");
        CheckFit(320, 448, true);
        Check(await SendImageToI2IAsync(source, path, false), "Use the opaque source for the redraw");

        async Task<CanvasBitmap> DecodeAsync(byte[] bytes)
        {
            using var stream = new MemoryStream(bytes);
            return await CanvasBitmap.LoadAsync(MaskCanvas.GetDevice()!, stream.AsRandomAccessStream(), 96f);
        }
        async Task CandidateAsync(bool transparent, bool reset)
        {
            var png = TestPng(320, 448, transparent);
            await RegisterI2IResultCandidateAsync(png, null, await DecodeAsync(png), I2IEditMode.Inpaint, reset);
        }
        async Task ApplyAsync()
        {
            OnApplyResult(this, new RoutedEventArgs());
            while (_i2iResultApplying) await Task.Delay(20);
            Check(_currentMode == AppMode.ImageGeneration && _currentGenImageBytes != null,
                "Apply returns a preview to Generation");
        }
        await CandidateAsync(true, true);
        await CandidateAsync(false, false);
        Check(await SelectI2IResultCandidateAsync(0) && _historyFiles.Count == 0,
            "Choosing an earlier candidate does not save previews");
        await ApplyAsync();
        string? result = _currentGenImagePath;
        Check(_historyFiles.Count == 1 && _historyFiles[0] == result && File.Exists(result),
            "One confirmed result in history");
        await Task.Delay(200);
        Check(HistoryListView.Visibility == Visibility.Visible &&
            _historyRows.OfType<HistoryRow>().Any(row => row.Items.Any(item => item.FilePath == result)),
            "Saved image appears in the Generation sidebar");
        Check(source.SequenceEqual(await File.ReadAllBytesAsync(path)), "Source file unchanged");
        SwitchMode(AppMode.Gallery);
        SwitchMode(AppMode.ImageGeneration);
        await ShowHistoryImageAsync(path);
        await ShowHistoryImageAsync(result!);
        Check(_currentGenImageBytes!.SequenceEqual(await File.ReadAllBytesAsync(result!)),
            "Switching images and workspaces retains the result");
        SwitchMode(AppMode.I2I);
        await ReloadCurrentWorkspaceImageAsync();
        Check(_lastGeneratedImageBytes == null, "Reload clears the previous result cache");
        CheckFit(320, 448);
        _settings.Settings.PrivacyMode = true;
        await CandidateAsync(false, true);
        await ApplyAsync();
        Check(_currentGenImagePath == null && _historyFiles.Count == 1 &&
            Directory.GetFiles(OutputBaseDir, "*.png", SearchOption.AllDirectories).Length == 1,
            "Privacy mode displays a preview without adding a file");
    }
}
