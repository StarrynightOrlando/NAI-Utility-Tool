using System;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;

namespace NAITool.Models;

/// <summary>
/// 遮罩文档模型：管理原始图片和遮罩 RenderTarget。
/// 单线程设计（UI 线程），不含同步原语。
/// </summary>
public class MaskDocument : IDisposable
{
    private CanvasBitmap? _originalImage;
    private CanvasBitmap? _freeImage;
    private Vector2 _freeOffset;
    private CanvasRenderTarget? _maskTarget;

    public CanvasBitmap? OriginalImage => _originalImage;
    public CanvasRenderTarget? MaskTarget => _maskTarget;
    public Vector2 ImageOffset { get; set; } = Vector2.Zero;
    public Vector2 PixelAlignedImageOffset =>
        new(MathF.Round(ImageOffset.X), MathF.Round(ImageOffset.Y));
    public int CanvasWidth { get; private set; }
    public int CanvasHeight { get; private set; }

    /// <summary>初始化画布（创建空白遮罩 RenderTarget）。</summary>
    public void Initialize(CanvasDevice device, int width, int height)
    {
        CanvasWidth = width;
        CanvasHeight = height;

        _maskTarget?.Dispose();
        _maskTarget = new CanvasRenderTarget(device, width, height, 96f);
        ClearMask();
    }

    /// <summary>清空遮罩为全透明。</summary>
    public void ClearMask()
    {
        if (_maskTarget == null) return;
        using var ds = _maskTarget.CreateDrawingSession();
        ds.Clear(Windows.UI.Color.FromArgb(0, 0, 0, 0));
    }

    /// <summary>设置原始图片并自动居中。</summary>
    public void SetOriginalImage(CanvasBitmap? bitmap, bool preserveImageOffset = false)
    {
        var previousOffset = ImageOffset;
        ReleaseImages();
        _originalImage = bitmap;

        if (bitmap != null)
        {
            ImageOffset = preserveImageOffset
                ? previousOffset
                : new Vector2(
                    (CanvasWidth - (float)bitmap.SizeInPixels.Width) / 2f,
                    (CanvasHeight - (float)bitmap.SizeInPixels.Height) / 2f);
        }
        else
        {
            ImageOffset = Vector2.Zero;
        }
    }

    private void ReleaseImages()
    {
        if (!ReferenceEquals(_freeImage, _originalImage)) _freeImage?.Dispose();
        _freeImage = null;
        _originalImage?.Dispose();
        _originalImage = null;
    }

    // The caller owns the result. Always sample the free-canvas source, even
    // after a series of width / height edits or a landscape-portrait round trip.
    public static CanvasRenderTarget ScaleImage(CanvasBitmap source, int width, int height)
    {
        var target = new CanvasRenderTarget(source.Device, width, height, 96f);
        try
        {
            var pixels = source.SizeInPixels;
            using var scale = new ScaleEffect
            {
                Source = source,
                Scale = new Vector2((float)width / pixels.Width, (float)height / pixels.Height),
                BorderMode = EffectBorderMode.Hard,
                InterpolationMode = CanvasImageInterpolation.HighQualityCubic,
            };
            using var ds = target.CreateDrawingSession();
            ds.Clear(Windows.UI.Color.FromArgb(0, 0, 0, 0));
            ds.DrawImage(scale);
            return target;
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }

    public bool SetStretchLayout(CanvasDevice device, int width, int height, bool stretch)
    {
        if (!stretch && _freeImage == null) return false;
        var source = _freeImage ?? _originalImage;
        var offset = stretch ? Vector2.Zero : _freeOffset;
        int imageWidth = stretch ? width : (int)source!.SizeInPixels.Width;
        int imageHeight = stretch ? height : (int)source!.SizeInPixels.Height;
        var oldSize = _originalImage?.SizeInPixels;
        if (width == CanvasWidth && height == CanvasHeight &&
            (source == null || (oldSize?.Width == imageWidth && oldSize?.Height == imageHeight && ImageOffset == offset)))
        {
            if (!stretch) _freeImage = null;
            return false;
        }

        // Reproject the mask relative to the image, including a manually moved
        // source. Prepare both surfaces before replacing the previous document.
        var newMask = new CanvasRenderTarget(device, width, height, 96f);
        CanvasBitmap? image = source;
        try
        {
            using (var ds = newMask.CreateDrawingSession())
            {
                ds.Clear(Windows.UI.Color.FromArgb(0, 0, 0, 0));
                if (_maskTarget != null)
                {
                    double sx = (double)imageWidth / ((int?)oldSize?.Width ?? CanvasWidth);
                    double sy = (double)imageHeight / ((int?)oldSize?.Height ?? CanvasHeight);
                    var from = PixelAlignedImageOffset;
                    var dest = new Windows.Foundation.Rect(MathF.Round(offset.X) - from.X * sx,
                        MathF.Round(offset.Y) - from.Y * sy, CanvasWidth * sx, CanvasHeight * sy);
                    ds.DrawImage(_maskTarget, dest, _maskTarget.Bounds, 1f, CanvasImageInterpolation.NearestNeighbor);
                }
            }
            if (source != null && (source.SizeInPixels.Width != imageWidth || source.SizeInPixels.Height != imageHeight))
                image = ScaleImage(source, imageWidth, imageHeight);
        }
        catch
        {
            newMask.Dispose();
            throw;
        }
        if (_freeImage == null) _freeOffset = ImageOffset;
        if (!ReferenceEquals(_originalImage, source)) _originalImage?.Dispose();
        _freeImage = stretch ? source : null;
        _originalImage = image;
        _maskTarget?.Dispose();
        _maskTarget = newMask;
        CanvasWidth = width;
        CanvasHeight = height;
        ImageOffset = offset;
        return true;
    }

    /// <summary>获取遮罩快照（像素数据）。</summary>
    public byte[]? GetMaskSnapshot()
    {
        return _maskTarget?.GetPixelBytes();
    }

    /// <summary>恢复遮罩快照。</summary>
    public void RestoreMaskSnapshot(byte[] pixels)
    {
        _maskTarget?.SetPixelBytes(pixels);
    }

    /// <summary>创建合成导出图（原图 + 遮罩通道，API 提交用）。</summary>
    public CanvasRenderTarget? CreateCompositeForExport(CanvasDevice device)
    {
        if (_maskTarget == null) return null;

        var export = new CanvasRenderTarget(device, CanvasWidth, CanvasHeight, 96f);
        using var ds = export.CreateDrawingSession();
        ds.Clear(Windows.UI.Color.FromArgb(0, 0, 0, 0));

        if (_originalImage != null)
        {
            ds.DrawImage(_originalImage, PixelAlignedImageOffset);
        }

        return export;
    }

    public void Dispose()
    {
        _maskTarget?.Dispose();
        ReleaseImages();
    }
}
