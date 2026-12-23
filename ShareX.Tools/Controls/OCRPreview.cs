#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ShareX.OCR;
using ShareX.Tools.Infrastructure;
using SkiaSharp;
using System.Globalization;
using System.Text;

namespace ShareX.Tools.Controls;

// Shows the OCR source image fitted to the control, with the box of every recognized piece of text drawn over it.
// Hovering a box highlights it and shows its text, and clicking it raises RegionClicked. The mouse wheel zooms around
// the pointer, dragging moves a zoomed image and double-clicking fits it again.
public class OCRPreview : Control
{
    private const double OverlayBackgroundOpacity = 0.97;
    public static readonly StyledProperty<Bitmap?> SourceProperty =
        AvaloniaProperty.Register<OCRPreview, Bitmap?>(nameof(Source));

    public static readonly StyledProperty<IReadOnlyList<OCRTextRegion>?> RegionsProperty =
        AvaloniaProperty.Register<OCRPreview, IReadOnlyList<OCRTextRegion>?>(nameof(Regions));

    public static readonly StyledProperty<IReadOnlyList<OCRTranslatedOverlay>?> TranslatedOverlaysProperty =
        AvaloniaProperty.Register<OCRPreview, IReadOnlyList<OCRTranslatedOverlay>?>(nameof(TranslatedOverlays));

    public static readonly StyledProperty<bool> ShowTranslatedOverlayProperty =
        AvaloniaProperty.Register<OCRPreview, bool>(nameof(ShowTranslatedOverlay));

    public static readonly StyledProperty<IBrush?> HighlightBrushProperty =
        AvaloniaProperty.Register<OCRPreview, IBrush?>(nameof(HighlightBrush));

    public static readonly StyledProperty<IBrush?> ImageBorderBrushProperty =
        AvaloniaProperty.Register<OCRPreview, IBrush?>(nameof(ImageBorderBrush));

    // The fitted image keeps clear of this space, such as a toolbar over the bottom edge. A zoomed image can fill it.
    public static readonly StyledProperty<Thickness> PaddingProperty =
        AvaloniaProperty.Register<OCRPreview, Thickness>(nameof(Padding));

    // While recognition runs, a scan line sweeps over the image. ScanPosition (0 top, 1 bottom) is animated by a style.
    public static readonly StyledProperty<bool> IsScanningProperty =
        AvaloniaProperty.Register<OCRPreview, bool>(nameof(IsScanning));

    public static readonly StyledProperty<double> ScanPositionProperty =
        AvaloniaProperty.Register<OCRPreview, double>(nameof(ScanPosition));

    // Shown in the tooltip of a region after it is clicked; the region's text is shown when it is not set.
    public static readonly StyledProperty<string?> CopiedTextProperty =
        AvaloniaProperty.Register<OCRPreview, string?>(nameof(CopiedText));

    // Small captures such as a single button are enlarged so they are readable, but not so much they turn to blocks.
    private const double MaxFitZoom = 4;
    // Zooming in stops when one image pixel is this many units wide.
    private const double MaxZoomScale = 32;
    private const double WheelZoomFactor = 1.25;
    private const double ImageCornerRadius = 6;
    private static readonly BoxShadows ImageShadow = new(new BoxShadow { Blur = 24, OffsetY = 6, Color = Color.FromArgb(90, 0, 0, 0) });
    // A press that moves further than this is a drag, not a click.
    private const double ClickMoveTolerance = 4;
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor DragCursor = new(StandardCursorType.SizeAll);

    private readonly record struct CurvedSample(Point Center, Vector Tangent, double HalfWidth, double Distance);
    private sealed record CurvedTextPath(CurvedSample[] Samples, double Length, double GlyphHeight);

    private OCRTextRegion? _hoveredRegion;
    private OCRTranslatedOverlay? _hoveredOverlay;
    // Zoom relative to the fitted size, and how far the image is moved from the center of the content area.
    private double _zoom = 1;
    private Vector _pan;
    private Point? _dragStart;
    private Vector _dragStartPan;
    private Point? _pressPoint;
    private OCRTextRegion? _pressRegion;
    private OCRTextRegion? _copiedRegion;
    private OCRTranslatedOverlay? _pressOverlay;
    private OCRTranslatedOverlay? _copiedOverlay;
    private IReadOnlyList<OCRTranslatedOverlay>? _curvedPathCacheOverlays;
    private Rect _curvedPathCacheImageRect;
    private double _curvedPathCacheRegionScale = double.NaN;
    private CurvedTextPath?[] _curvedPathCache = [];

    static OCRPreview()
    {
        AffectsRender<OCRPreview>(SourceProperty, RegionsProperty, TranslatedOverlaysProperty, ShowTranslatedOverlayProperty,
            HighlightBrushProperty, ImageBorderBrushProperty, PaddingProperty, IsScanningProperty, ScanPositionProperty);
    }

    public OCRPreview()
    {
        ClipToBounds = true;
    }

    public Bitmap? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public IReadOnlyList<OCRTextRegion>? Regions
    {
        get => GetValue(RegionsProperty);
        set => SetValue(RegionsProperty, value);
    }

    public IReadOnlyList<OCRTranslatedOverlay>? TranslatedOverlays
    {
        get => GetValue(TranslatedOverlaysProperty);
        set => SetValue(TranslatedOverlaysProperty, value);
    }

    public bool ShowTranslatedOverlay
    {
        get => GetValue(ShowTranslatedOverlayProperty);
        set => SetValue(ShowTranslatedOverlayProperty, value);
    }

    public IBrush? HighlightBrush
    {
        get => GetValue(HighlightBrushProperty);
        set => SetValue(HighlightBrushProperty, value);
    }

    public IBrush? ImageBorderBrush
    {
        get => GetValue(ImageBorderBrushProperty);
        set => SetValue(ImageBorderBrushProperty, value);
    }

    public Thickness Padding
    {
        get => GetValue(PaddingProperty);
        set => SetValue(PaddingProperty, value);
    }

    public bool IsScanning
    {
        get => GetValue(IsScanningProperty);
        set => SetValue(IsScanningProperty, value);
    }

    public double ScanPosition
    {
        get => GetValue(ScanPositionProperty);
        set => SetValue(ScanPositionProperty, value);
    }

    public string? CopiedText
    {
        get => GetValue(CopiedTextProperty);
        set => SetValue(CopiedTextProperty, value);
    }

    // Raised when a region is clicked, so its text can be copied.
    public event EventHandler<OCRTextRegion>? RegionClicked;

    // Raised when an in-place translated overlay block is clicked, so its translated text can be copied.
    public event EventHandler<OCRTranslatedOverlay>? OverlayClicked;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SourceProperty)
        {
            ResetZoom();
        }

        if (change.Property == RegionsProperty || change.Property == SourceProperty ||
            change.Property == TranslatedOverlaysProperty || change.Property == ShowTranslatedOverlayProperty)
        {
            SetHovered(null, null);
        }
    }

    public override void Render(DrawingContext context)
    {
        Bitmap? source = Source;

        if (source == null || !TryGetImageRect(source, out Rect imageRect, out double scale))
        {
            return;
        }

        // A soft shadow separates the image from a background of the same color, such as a white page on a light theme.
        RoundedRect roundedImageRect = new(imageRect, ImageCornerRadius);
        context.DrawRectangle(Brushes.Black, null, roundedImageRect, ImageShadow);

        // Enlarged pixels stay sharp so the text looks like the capture; shrinking is smoothed.
        BitmapInterpolationMode interpolation = scale > 1 ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality;

        using (context.PushClip(roundedImageRect))
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = interpolation }))
        {
            context.DrawImage(source, new Rect(source.Size), imageRect);
        }

        if (ImageBorderBrush != null)
        {
            context.DrawRectangle(null, new Pen(ImageBorderBrush, 1), new RoundedRect(imageRect.Inflate(0.5), ImageCornerRadius));
        }

        Color color = HighlightBrush is ISolidColorBrush solid ? solid.Color : Colors.DodgerBlue;

        if (IsScanning)
        {
            DrawScanLine(context, imageRect, color);
        }

        double regionScale = scale / GetPixelScale(source);

        if (ShowTranslatedOverlay && TranslatedOverlays is { Count: > 0 } overlays)
        {
            try
            {
                DrawTranslatedOverlays(context, imageRect, regionScale, overlays, color);
            }
            catch (Exception ex)
            {
                ToolsDiagnostics.ReportWarning(nameof(OCRPreview), "Failed to draw OCR translation overlays.", ex);
            }
            return;
        }

        IReadOnlyList<OCRTextRegion>? regions = Regions;

        if (regions == null || regions.Count == 0)
        {
            return;
        }

        IBrush fill = new SolidColorBrush(color, 0.14);
        IBrush hoverFill = new SolidColorBrush(color, 0.32);
        IBrush copiedFill = new SolidColorBrush(color, 0.55);
        IPen pen = new Pen(new SolidColorBrush(color), 1.5);

        foreach (OCRTextRegion region in regions)
        {
            Geometry geometry = CreateRegionGeometry(region, imageRect, regionScale);
            IBrush regionFill = ReferenceEquals(region, _copiedRegion) ? copiedFill : ReferenceEquals(region, _hoveredRegion) ? hoverFill : fill;
            context.DrawGeometry(regionFill, pen, geometry);
        }
    }

    private void DrawTranslatedOverlays(
        DrawingContext context,
        Rect imageRect,
        double regionScale,
        IReadOnlyList<OCRTranslatedOverlay> overlays,
        Color accentColor)
    {
        // Skip only blocks that cannot be rendered safely. One curved or low-contrast
        // block must not suppress unrelated, readable translations in the same image.
        OCRTranslatedOverlay[] renderableOverlays = overlays.Where(overlay => !overlay.SkipOverlay).ToArray();
        if (renderableOverlays.Length == 0)
        {
            return;
        }

        IPen hoverPen = new Pen(new SolidColorBrush(accentColor), 1.5);
        IPen copiedPen = new Pen(new SolidColorBrush(accentColor), 2.5);
        List<(OCRTranslatedOverlay Overlay, Rect Rect, FormattedText Text, CurvedTextPath? CurvedPath, float RotationAngle, Point RotationCenter, double FittedFontSize)> items = new(renderableOverlays.Length);
        CurvedTextPath?[] curvedPaths = GetCachedCurvedTextPaths(renderableOverlays, imageRect, regionScale);

        for (int overlayIndex = 0; overlayIndex < renderableOverlays.Length; overlayIndex++)
        {
            OCRTranslatedOverlay overlay = renderableOverlays[overlayIndex];
            SolidColorBrush fgBrush = new(overlay.ForegroundColor);
            Rect verticalSafeRect = GetOverlayVerticalSafeRect(overlay, renderableOverlays, imageRect, regionScale);
            float rotationAngle = overlay.RotationAngle;
            OCRTranslatedOverlay fitOverlay = overlay;
            if (MathF.Abs(rotationAngle) >= 3f)
            {
                SKRect bounds = overlay.RotationFitBounds ?? overlay.Bounds;
                if (overlay.RotationFitBounds == null)
                {
                    float centerX = bounds.MidX;
                    float centerY = bounds.MidY;
                    const float rotatedBackgroundPadding = 5f;
                    float fitWidth = (MathF.Abs(rotationAngle) > 75f ? bounds.Height : bounds.Width) + (rotatedBackgroundPadding * 2);
                    float fitHeight = (MathF.Abs(rotationAngle) > 75f ? bounds.Width : bounds.Height) + (rotatedBackgroundPadding * 2);
                    bounds = new SKRect(centerX - fitWidth * 0.5f, centerY - fitHeight * 0.5f,
                        centerX + fitWidth * 0.5f, centerY + fitHeight * 0.5f);
                }

                fitOverlay = overlay with
                {
                    Bounds = bounds,
                    RotationAngle = 0,
                    IsSingleLine = true,
                    // AABB-derived safe ranges can span all neighboring rotated rows.
                    // Keep this translation within its own text-aligned source width.
                    SafeLeft = bounds.Left,
                    SafeRight = bounds.Right
                };
            }

            bool keepInsideRotatedRow = overlay.RotationFitBounds != null && MathF.Abs(rotationAngle) >= 3f;
            if (TryFitOverlayLayout(fitOverlay, imageRect, regionScale, verticalSafeRect, fgBrush,
                keepInsideRotatedRow, out Rect rect, out FormattedText ft, out double fittedFontSize))
            {
                CurvedTextPath? curvedPath = curvedPaths[overlayIndex];
                SKRect rotationBounds = overlay.RotationFitBounds ?? overlay.Bounds;
                Point rotationCenter = new(
                    imageRect.X + (rotationBounds.MidX * regionScale),
                    imageRect.Y + (rotationBounds.MidY * regionScale));
                items.Add((overlay, rect, ft, curvedPath, rotationAngle, rotationCenter, fittedFontSize));
            }
        }

        // Unify fitted font size across consecutive lines of the same paragraph when one long
        // translated line had to shrink horizontally, so sibling lines never look mismatched.
        for (int start = 0; start < items.Count;)
        {
            int end = start + 1;
            while (end < items.Count && AreSameParagraphLines(items[end - 1], items[end]))
            {
                end++;
            }

            if (end - start >= 2)
            {
                double minFs = double.MaxValue;
                double maxFs = 0;
                int boldCount = 0;
                for (int i = start; i < end; i++)
                {
                    minFs = Math.Min(minFs, items[i].FittedFontSize);
                    maxFs = Math.Max(maxFs, items[i].FittedFontSize);
                    if (items[i].Overlay.IsBold)
                    {
                        boldCount++;
                    }
                }

                bool unifySize = maxFs - minFs >= 0.75 && minFs >= 1;
                bool unifyWeight = end - start >= 3 && boldCount > 0 && boldCount < (end - start);
                FontWeight unifiedWeight = (boldCount * 2) > (end - start) ? FontWeight.Bold : FontWeight.Normal;

                if (unifySize || unifyWeight)
                {
                    for (int i = start; i < end; i++)
                    {
                        var it = items[i];
                        double targetFs = unifySize ? minFs : it.FittedFontSize;
                        FontWeight targetWeight = unifyWeight ? unifiedWeight : (it.Overlay.IsBold ? FontWeight.Bold : FontWeight.Normal);
                        bool needsRebuild = (unifySize && it.FittedFontSize > minFs + 0.25) ||
                            (unifyWeight && (it.Overlay.IsBold ? FontWeight.Bold : FontWeight.Normal) != targetWeight);
                        if (needsRebuild)
                        {
                            IBrush fgBrush = new SolidColorBrush(it.Overlay.ForegroundColor);
                            Typeface tf = new(FontFamily.Default, FontStyle.Normal, targetWeight);
                            FlowDirection flow = it.Overlay.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
                            double innerW = Math.Max(1, it.Rect.Width - 6);
                            FormattedText unifiedFt = CreateOverlayText(it.Overlay.TranslatedText, targetFs, innerW, fgBrush, tf, flow, it.Overlay.Alignment);
                            items[i] = (it.Overlay, it.Rect, unifiedFt, it.CurvedPath, it.RotationAngle, it.RotationCenter, targetFs);
                        }
                    }
                }
            }

            start = end;
        }

        using (context.PushClip(new RoundedRect(imageRect, ImageCornerRadius)))
        {
            // Draw all background patches first so a neighboring patch never clips adjacent text descenders.
            foreach (var item in items)
            {
                if (item.Overlay.BackgroundPatch is { } patch && TryDrawInpaintedPatch(context, patch, imageRect, regionScale))
                {
                    continue;
                }

                IBrush bgBrush = CreateOverlayBackgroundBrush(item.Overlay, imageRect, regionScale);
                if (item.Overlay.SelectionPolygons is { Count: > 0 } selectionPolygons)
                {
                    foreach (SKPoint[] polygon in selectionPolygons)
                    {
                        DrawSelectionBackground(context, bgBrush, polygon, imageRect, regionScale);
                    }
                }
                else if (item.CurvedPath is { } curvedPath)
                {
                    DrawCurvedTextPatch(context, bgBrush, curvedPath);
                }
                else
                {
                    double cornerRadius = Math.Min(8, Math.Min(item.Rect.Width, item.Rect.Height) * 0.35);
                    using (PushRotation(context, item.RotationAngle, item.RotationCenter))
                    {
                        context.DrawRectangle(bgBrush, null, new RoundedRect(item.Rect, cornerRadius));
                    }
                }
            }

            foreach (var item in items)
            {
                bool isAllCapsSingleLine = IsAllCapsDisplayText(item.Overlay.TranslatedText) &&
                    item.Text.Height > item.Rect.Height * 0.95;
                double textY;
                if (isAllCapsSingleLine)
                {
                    // Center the visible capital-letter band [capTop .. baseline] rather than the full
                    // ascender+descender line box so large ALL-CAPS titles match the original letter height.
                    double capHeight = item.Text.Baseline * 0.72;
                    double capTopInText = item.Text.Baseline - capHeight;
                    textY = item.Rect.Y + ((item.Rect.Height - capHeight) * 0.5) - capTopInText;
                }
                else
                {
                    // Avalonia's FormattedText includes extra top leading above cap-height, so centering
                    // the full line box places single-line glyphs noticeably below the original text.
                    // Center the visible glyph band [capTop .. baseline + partial descender] instead.
                    bool allowLeadingOverflow = item.Overlay.IsSingleLine && !item.Overlay.TranslatedText.Contains('\n');
                    if (allowLeadingOverflow && item.Text.Baseline > 0)
                    {
                        double capTopInText = item.Text.Baseline * 0.30;
                        double descenderSpace = Math.Max(0, item.Text.Height - item.Text.Baseline);
                        double visibleBottomInText = item.Text.Baseline + (descenderSpace * 0.35);
                        double visibleCenterInText = (capTopInText + visibleBottomInText) * 0.5;
                        textY = item.Rect.Y + (item.Rect.Height * 0.5) - visibleCenterInText;
                    }
                    else
                    {
                        double rawOffset = (item.Rect.Height - item.Text.Height) / 2.0;
                        textY = item.Rect.Y + Math.Max(0, rawOffset);
                    }
                }

                if (item.CurvedPath is { } curvedPath)
                {
                    DrawCurvedOverlayText(context, item.Overlay, curvedPath, regionScale);
                }
                else if (item.Overlay.IsVerticalText)
                {
                    DrawVerticalOverlayText(context, item.Overlay, item.Rect, regionScale);
                }
                else
                {
                    using (PushRotation(context, item.RotationAngle, item.RotationCenter))
                    using (context.PushClip(item.Rect))
                    {
                        Point origin = new(item.Rect.X + 3, textY);
                        if (item.Overlay.OutlineColor is Color outlineColor)
                        {
                            DrawOutlinedText(context, item.Text, origin, outlineColor);
                        }
                        context.DrawText(item.Text, origin);
                    }
                }

                IPen? border = ReferenceEquals(item.Overlay, _copiedOverlay) ? copiedPen :
                    ReferenceEquals(item.Overlay, _hoveredOverlay) ? hoverPen : null;
                if (border != null)
                {
                    double cornerRadius = Math.Min(8, Math.Min(item.Rect.Width, item.Rect.Height) * 0.35);
                    using (PushRotation(context, item.RotationAngle, item.RotationCenter))
                    {
                        context.DrawRectangle(null, border, new RoundedRect(item.Rect, cornerRadius));
                    }
                }
            }
        }
    }

    private static bool AreSameParagraphLines(
        (OCRTranslatedOverlay Overlay, Rect Rect, FormattedText Text, CurvedTextPath? CurvedPath, float RotationAngle, Point RotationCenter, double FittedFontSize) prev,
        (OCRTranslatedOverlay Overlay, Rect Rect, FormattedText Text, CurvedTextPath? CurvedPath, float RotationAngle, Point RotationCenter, double FittedFontSize) cur)
    {
        if (!prev.Overlay.IsSingleLine || !cur.Overlay.IsSingleLine ||
            prev.Overlay.IsVerticalText || cur.Overlay.IsVerticalText ||
            MathF.Abs(prev.RotationAngle - cur.RotationAngle) > 5f)
        {
            return false;
        }

        float minBase = Math.Min(prev.Overlay.BaseFontSize, cur.Overlay.BaseFontSize);
        float maxBase = Math.Max(prev.Overlay.BaseFontSize, cur.Overlay.BaseFontSize);
        if (minBase <= 0f || maxBase > minBase * 1.12f)
        {
            return false;
        }

        if (MathF.Abs(prev.RotationAngle) >= 3f)
        {
            double radians = prev.RotationAngle * Math.PI / 180.0;
            double cos = Math.Cos(radians);
            double sin = Math.Sin(radians);
            double dx = cur.RotationCenter.X - prev.RotationCenter.X;
            double dy = cur.RotationCenter.Y - prev.RotationCenter.Y;
            double normalDelta = (-sin * dx) + (cos * dy);
            double rotatedGap = normalDelta - ((prev.Rect.Height + cur.Rect.Height) * 0.5);
            double maxRotatedGap = Math.Max(prev.Rect.Height, cur.Rect.Height) * 1.2;

            // Compare left edges projected onto the shared baseline axis.
            double prevLeftAxis = (prev.RotationCenter.X * cos) + (prev.RotationCenter.Y * sin) - (prev.Rect.Width * 0.5);
            double curLeftAxis = (cur.RotationCenter.X * cos) + (cur.RotationCenter.Y * sin) - (cur.Rect.Width * 0.5);
            double rotatedLeftDiff = Math.Abs(curLeftAxis - prevLeftAxis);
            return rotatedGap >= -prev.Rect.Height * 0.35 && rotatedGap <= maxRotatedGap &&
                rotatedLeftDiff <= Math.Max(18, minBase * 1.5);
        }

        double verticalGap = cur.Rect.Top - prev.Rect.Bottom;
        double maxGap = Math.Max(prev.Rect.Height, cur.Rect.Height) * 1.1;
        double leftDiff = Math.Abs(cur.Rect.Left - prev.Rect.Left);
        return verticalGap >= -prev.Rect.Height * 0.35 && verticalGap <= maxGap &&
            leftDiff <= Math.Max(14, minBase * 1.2);
    }

    private static bool TryDrawInpaintedPatch(DrawingContext context, OCRBackgroundPatch patch, Rect imageRect, double regionScale)
    {
        if (patch.Width <= 0 || patch.Height <= 0 || patch.BgraPixels.Length < patch.Width * patch.Height * 4)
        {
            return false;
        }

        using WriteableBitmap wb = new(
            new PixelSize(patch.Width, patch.Height),
            new Vector(96, 96),
            Avalonia.Platform.PixelFormat.Bgra8888,
            Avalonia.Platform.AlphaFormat.Premul);
        using (Avalonia.Platform.ILockedFramebuffer fb = wb.Lock())
        {
            int srcStride = patch.Width * 4;
            int dstStride = fb.RowBytes;
            if (srcStride == dstStride)
            {
                System.Runtime.InteropServices.Marshal.Copy(patch.BgraPixels, 0, fb.Address, patch.BgraPixels.Length);
            }
            else
            {
                for (int y = 0; y < patch.Height; y++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(patch.BgraPixels, y * srcStride, fb.Address + (y * dstStride), srcStride);
                }
            }
        }

        Rect destRect = new(
            imageRect.X + (patch.SourceBounds.Left * regionScale),
            imageRect.Y + (patch.SourceBounds.Top * regionScale),
            patch.SourceBounds.Width * regionScale,
            patch.SourceBounds.Height * regionScale);
        context.DrawImage(wb, new Rect(0, 0, patch.Width, patch.Height), destRect);
        return true;
    }

    private static IDisposable PushRotation(DrawingContext context, double angleDegrees, Point center)
    {
        double radians = angleDegrees * Math.PI / 180;
        double cos = Math.Cos(radians);
        double sin = Math.Sin(radians);
        return context.PushTransform(new Matrix(cos, sin, -sin, cos,
            center.X - (cos * center.X) + (sin * center.Y),
            center.Y - (sin * center.X) - (cos * center.Y)));
    }

    private static Rect GetRotatedRectBounds(Rect rect, double angleDegrees, Point center)
    {
        double radians = angleDegrees * Math.PI / 180;
        double cos = Math.Cos(radians);
        double sin = Math.Sin(radians);
        Point Rotate(Point point)
        {
            double x = point.X - center.X;
            double y = point.Y - center.Y;
            return new Point(center.X + (cos * x) - (sin * y), center.Y + (sin * x) + (cos * y));
        }

        Point[] corners =
        [
            Rotate(rect.TopLeft), Rotate(rect.TopRight), Rotate(rect.BottomRight), Rotate(rect.BottomLeft)
        ];
        double left = corners.Min(point => point.X);
        double top = corners.Min(point => point.Y);
        double right = corners.Max(point => point.X);
        double bottom = corners.Max(point => point.Y);
        return new Rect(left, top, right - left, bottom - top);
    }

    private static void DrawSelectionBackground(
        DrawingContext context,
        IBrush brush,
        IReadOnlyList<SKPoint> sourcePoints,
        Rect imageRect,
        double regionScale)
    {
        if (sourcePoints.Count < 3)
        {
            return;
        }

        Point[] points = new Point[sourcePoints.Count];
        double centerX = 0;
        double centerY = 0;
        for (int i = 0; i < sourcePoints.Count; i++)
        {
            points[i] = new Point(imageRect.X + (sourcePoints[i].X * regionScale), imageRect.Y + (sourcePoints[i].Y * regionScale));
            centerX += points[i].X;
            centerY += points[i].Y;
        }
        centerX /= points.Length;
        centerY /= points.Length;

        Point[] expandedPoints = ExpandSelectionPolygon(points, centerX, centerY, 1.5, 2.5);

        Geometry geometry = expandedPoints.Length == 4
            ? CreateRoundedPolygonGeometry(expandedPoints, Math.Min(8, Math.Min(GetPolygonWidth(expandedPoints), GetPolygonHeight(expandedPoints)) * 0.35))
            : CreatePolygonGeometry(expandedPoints);

        context.DrawGeometry(brush, new Pen(brush, 2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
    }

    private static Point[] ExpandSelectionPolygon(
        IReadOnlyList<Point> points,
        double centerX,
        double centerY,
        double edgePadding,
        double normalPadding)
    {
        Point[] expanded = new Point[points.Count];
        Point center = new(centerX, centerY);
        Vector normal = default;

        if (points.Count == 4)
        {
            Point leftMid = new((points[0].X + points[3].X) * 0.5, (points[0].Y + points[3].Y) * 0.5);
            Point rightMid = new((points[1].X + points[2].X) * 0.5, (points[1].Y + points[2].Y) * 0.5);
            Vector axis = rightMid - leftMid;
            if (axis.Length > 1e-5)
            {
                axis = axis.Normalize();
                normal = new Vector(-axis.Y, axis.X);
            }
        }

        for (int i = 0; i < points.Count; i++)
        {
            Point point = ExpandPoint(points[i], centerX, centerY, edgePadding);
            if (normal.Length > 0)
            {
                double side = Vector.Dot(points[i] - center, normal) >= 0 ? 1 : -1;
                point += normal * (side * normalPadding);
            }
            expanded[i] = point;
        }

        return expanded;
    }

    private static StreamGeometry CreateRoundedPolygonGeometry(IReadOnlyList<Point> points, double maxRadius)
    {
        StreamGeometry geometry = new();
        Point[] beforeCorners = new Point[points.Count];
        Point[] afterCorners = new Point[points.Count];

        for (int i = 0; i < points.Count; i++)
        {
            Point previous = points[(i - 1 + points.Count) % points.Count];
            Point current = points[i];
            Point next = points[(i + 1) % points.Count];
            Vector toPrevious = previous - current;
            Vector toNext = next - current;
            double previousLength = toPrevious.Length;
            double nextLength = toNext.Length;
            double radius = Math.Min(maxRadius, Math.Min(previousLength, nextLength) * 0.35);

            beforeCorners[i] = previousLength > 0
                ? current + (toPrevious * (radius / previousLength))
                : current;
            afterCorners[i] = nextLength > 0
                ? current + (toNext * (radius / nextLength))
                : current;
        }

        using (StreamGeometryContext path = geometry.Open())
        {
            path.BeginFigure(beforeCorners[0], true);
            for (int i = 0; i < points.Count; i++)
            {
                path.QuadraticBezierTo(points[i], afterCorners[i], true);
                path.LineTo(beforeCorners[(i + 1) % points.Count], true);
            }
            path.EndFigure(true);
        }

        return geometry;
    }

    private static StreamGeometry CreatePolygonGeometry(IReadOnlyList<Point> points)
    {
        StreamGeometry geometry = new();
        using (StreamGeometryContext path = geometry.Open())
        {
            path.BeginFigure(points[0], true);
            for (int i = 1; i < points.Count; i++)
            {
                path.LineTo(points[i], true);
            }
            path.EndFigure(true);
        }
        return geometry;
    }

    private static double GetPolygonWidth(IReadOnlyList<Point> points) =>
        points.Max(point => point.X) - points.Min(point => point.X);

    private static double GetPolygonHeight(IReadOnlyList<Point> points) =>
        points.Max(point => point.Y) - points.Min(point => point.Y);

    private static Point ExpandPoint(Point point, double centerX, double centerY, double padding)
    {
        Vector direction = point - new Point(centerX, centerY);
        double length = direction.Length;
        return length > 1e-5
            ? point + (direction * (padding / length))
            : point;
    }

    private static IBrush CreateOverlayBackgroundBrush(OCRTranslatedOverlay overlay, Rect imageRect, double regionScale)
    {
        if (overlay.BackgroundGradient is not { Count: >= 2 } colors)
        {
            return new SolidColorBrush(overlay.BackgroundColor, OverlayBackgroundOpacity);
        }

        Point startPoint;
        Point endPoint;
        if (overlay.BackgroundGradientStart is SKPoint sourceStart && overlay.BackgroundGradientEnd is SKPoint sourceEnd)
        {
            startPoint = new Point(imageRect.X + (sourceStart.X * regionScale), imageRect.Y + (sourceStart.Y * regionScale));
            endPoint = new Point(imageRect.X + (sourceEnd.X * regionScale), imageRect.Y + (sourceEnd.Y * regionScale));
        }
        else if (overlay.BackgroundGradientBounds is SKRect gradientBounds && gradientBounds.Width > 1f)
        {
            startPoint = new Point(imageRect.X + (gradientBounds.Left * regionScale), imageRect.Y + (gradientBounds.MidY * regionScale));
            endPoint = new Point(imageRect.X + (gradientBounds.Right * regionScale), imageRect.Y + (gradientBounds.MidY * regionScale));
        }
        else
        {
            return new SolidColorBrush(overlay.BackgroundColor, OverlayBackgroundOpacity);
        }

        double gradientDx = endPoint.X - startPoint.X;
        double gradientDy = endPoint.Y - startPoint.Y;
        if ((gradientDx * gradientDx) + (gradientDy * gradientDy) <= 1)
        {
            return new SolidColorBrush(overlay.BackgroundColor, OverlayBackgroundOpacity);
        }

        GradientStops stops = new();
        for (int i = 0; i < colors.Count; i++)
        {
            stops.Add(new GradientStop(colors[i], i / (double)(colors.Count - 1)));
        }

        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(startPoint.X, startPoint.Y, RelativeUnit.Absolute),
            EndPoint = new RelativePoint(endPoint.X, endPoint.Y, RelativeUnit.Absolute),
            GradientStops = stops,
            Opacity = OverlayBackgroundOpacity
        };
    }

    private static bool TryFitOverlayLayout(
        OCRTranslatedOverlay overlay,
        Rect imageRect,
        double regionScale,
        Rect verticalSafeRect,
        IBrush fgBrush,
        bool keepInsideRotatedRow,
        out Rect fittedRect,
        out FormattedText formattedText,
        out double fittedFontSize)
    {
        // A rotated row can have valid text coordinates whose unrotated rectangle
        // crosses the image edge. Clipping before rotation collapses its line length.
        Rect origRect = GetOverlayScreenRect(overlay, imageRect, regionScale, clipToImageBounds: !keepInsideRotatedRow);
        if (origRect.Width < 4 || origRect.Height < 4)
        {
            fittedRect = default;
            formattedText = null!;
            fittedFontSize = 0;
            return false;
        }

        double baseFontSize = Math.Clamp(overlay.BaseFontSize * regionScale, 1, 256);
        Typeface typeface = new(FontFamily.Default, FontStyle.Normal, overlay.IsBold ? FontWeight.Bold : FontWeight.Normal);
        FlowDirection flow = overlay.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        TextAlignment alignment = overlay.Alignment;

        if (overlay.IsVerticalText)
        {
            int elementCount = CountTextElements(overlay.TranslatedText);
            double availableWidth = Math.Max(1, origRect.Width - 6);
            double availableHeight = Math.Max(1, origRect.Height - 4);
            double verticalFontSize = elementCount > 0
                ? Math.Max(1, Math.Min(baseFontSize, Math.Min(availableWidth, availableHeight / elementCount) * 0.9))
                : baseFontSize;
            fittedRect = origRect;
            formattedText = CreateOverlayText(" ", verticalFontSize, availableWidth, fgBrush, typeface, flow, alignment);
            fittedFontSize = verticalFontSize;
            return true;
        }

        double safeLeft = overlay.SafeRight > overlay.SafeLeft
            ? Math.Max(imageRect.Left, imageRect.X + (overlay.SafeLeft * regionScale))
            : imageRect.Left;
        double safeRight = overlay.SafeRight > overlay.SafeLeft
            ? Math.Min(imageRect.Right, imageRect.X + (overlay.SafeRight * regionScale))
            : imageRect.Right;

        safeLeft = Math.Min(safeLeft, origRect.Left);
        safeRight = Math.Max(safeRight, origRect.Right);

        double maxAvailWidth = alignment switch
        {
            TextAlignment.Center => Math.Max(origRect.Width, safeRight - safeLeft),
            TextAlignment.Right => Math.Max(origRect.Width, origRect.Right - safeLeft),
            _ => Math.Max(origRect.Width, safeRight - origRect.Left)
        };

        Rect rect = origRect;
        double fontSize = baseFontSize;
        double minFontSize = Math.Max(1, baseFontSize * (keepInsideRotatedRow ? 0.6 : 0.75));
        string translatedText = keepInsideRotatedRow
            ? string.Join(" ", overlay.TranslatedText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            : overlay.TranslatedText;

        if (keepInsideRotatedRow || (overlay.IsSingleLine && !translatedText.Contains('\n')))
        {
            double maxSingleLineWidth = Math.Max(1, maxAvailWidth - 6);
            FormattedText unwrapped = CreateOverlayText(translatedText, fontSize, double.PositiveInfinity, fgBrush, typeface, flow, TextAlignment.Left);

            // On ordinary rows, reduce modestly and allow wrapping when needed. A rotated row
            // uses a stricter fit below so it cannot spill into the neighboring source line.
            int widthFitAttempts = keepInsideRotatedRow ? 6 : 3;
            for (int attempt = 0; attempt < widthFitAttempts && unwrapped.Width > maxSingleLineWidth && fontSize > minFontSize; attempt++)
            {
                double fitScale = maxSingleLineWidth / unwrapped.Width;
                fontSize = Math.Max(minFontSize, fontSize * Math.Min(0.98, fitScale * 0.98));
                unwrapped = CreateOverlayText(translatedText, fontSize, double.PositiveInfinity, fgBrush, typeface, flow, TextAlignment.Left);
            }

            if (keepInsideRotatedRow && unwrapped.Width > maxSingleLineWidth + 0.5)
            {
                fittedRect = default;
                formattedText = null!;
                fittedFontSize = 0;
                return false;
            }

            double targetWidth = Math.Clamp(Math.Ceiling(unwrapped.Width) + 6, origRect.Width, maxAvailWidth);
            rect = AnchorRectWidth(origRect, targetWidth, alignment, safeLeft, safeRight);
            double innerWidth = Math.Max(1, rect.Width - 6);
            FormattedText singleFt = CreateOverlayText(translatedText, fontSize, innerWidth, fgBrush, typeface, flow, alignment);

            double maxAllowedHeight = keepInsideRotatedRow ? origRect.Height : Math.Max(origRect.Height, verticalSafeRect.Height);
            double maxWrappedTextHeight = Math.Max(1, maxAllowedHeight - 4);
            bool isUnwrappedSingleLine = unwrapped.Width <= maxSingleLineWidth + 0.5;
            bool unwrappedAllCaps = isUnwrappedSingleLine && IsAllCapsDisplayText(translatedText);
            // Avalonia's FormattedText.Height includes ~33% line-box leading beyond visible glyphs.
            // For an unwrapped single line, check visible ink height (~0.74 * Height, or 0.68 for ALL-CAPS)
            // so normal single-line translations are not shrunk ~15-20% smaller than the source text.
            double GetEffectiveHeight(FormattedText text) => unwrappedAllCaps ? text.Height * 0.68 :
                isUnwrappedSingleLine ? text.Height * 0.76 : text.Height;
            int heightFitAttempts = keepInsideRotatedRow ? 6 : 3;
            for (int attempt = 0; attempt < heightFitAttempts && GetEffectiveHeight(singleFt) > maxWrappedTextHeight && fontSize > minFontSize; attempt++)
            {
                double fitScale = maxWrappedTextHeight / GetEffectiveHeight(singleFt);
                fontSize = Math.Max(minFontSize, fontSize * Math.Min(0.98, fitScale * 0.98));
                singleFt = CreateOverlayText(translatedText, fontSize, innerWidth, fgBrush, typeface, flow, alignment);
            }

            if (keepInsideRotatedRow && GetEffectiveHeight(singleFt) > maxWrappedTextHeight + 0.5)
            {
                fittedRect = default;
                formattedText = null!;
                fittedFontSize = 0;
                return false;
            }

            if (keepInsideRotatedRow)
            {
                fittedRect = ShiftOverlayUp(origRect);
                formattedText = singleFt;
                fittedFontSize = fontSize;
                return true;
            }

            double targetHeight = isUnwrappedSingleLine
                ? origRect.Height
                : Math.Min(maxAllowedHeight, Math.Max(origRect.Height, GetEffectiveHeight(singleFt) + 4));
            rect = ExpandOverlayRectVertically(rect, origRect, verticalSafeRect, targetHeight);
            fittedRect = ShiftOverlayUp(rect);
            formattedText = singleFt;
            fittedFontSize = fontSize;
            return true;
        }

        double maxTextWidth = Math.Max(12, rect.Width - 6);
        FormattedText ft = CreateOverlayText(overlay.TranslatedText, fontSize, maxTextWidth, fgBrush, typeface, flow, alignment);

        if (!overlay.IsSingleLine && ft.Height + 4 > rect.Height && maxAvailWidth > rect.Width + 2)
        {
            Rect widerRect = AnchorRectWidth(origRect, maxAvailWidth, alignment, safeLeft, safeRight);
            double widerTextWidth = Math.Max(12, widerRect.Width - 6);
            FormattedText widerFt = CreateOverlayText(overlay.TranslatedText, fontSize, widerTextWidth, fgBrush, typeface, flow, alignment);
            if (widerFt.Height < ft.Height - 1)
            {
                rect = widerRect;
                maxTextWidth = widerTextWidth;
                ft = widerFt;
            }
        }

        // Fit multi-line translations inside their source block as well. Keep the original
        // vertical bounds so a wrapped translation cannot cover the next recognized line.
        double maxTextHeight = Math.Max(1, rect.Height - 4);
        for (int attempt = 0; attempt < 2 && ft.Height > maxTextHeight && fontSize > minFontSize; attempt++)
        {
            double fitScale = maxTextHeight / ft.Height;
            fontSize = Math.Max(minFontSize, fontSize * Math.Min(0.98, fitScale * 0.98));
            ft = CreateOverlayText(overlay.TranslatedText, fontSize, maxTextWidth, fgBrush, typeface, flow, alignment);
        }

        fittedRect = ShiftOverlayUp(rect);
        formattedText = ft;
        fittedFontSize = fontSize;
        return true;
    }

    private static bool IsAllCapsDisplayText(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Contains('\n'))
        {
            return false;
        }

        int letters = 0;
        int uppers = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (Rune.IsLetter(rune))
            {
                letters++;
                if (Rune.IsUpper(rune))
                {
                    uppers++;
                }
            }
        }

        return letters >= 2 && uppers == letters;
    }

    private static void DrawOutlinedText(DrawingContext context, FormattedText text, Point origin, Color outlineColor)
    {
        Geometry? geometry = text.BuildGeometry(origin);
        if (geometry == null)
        {
            return;
        }

        double thickness = Math.Clamp(text.Height * 0.08, 1.5, 4.0);
        Pen outlinePen = new(new SolidColorBrush(outlineColor), thickness, lineJoin: PenLineJoin.Round);
        context.DrawGeometry(null, outlinePen, geometry);
    }

    private static Rect ShiftOverlayUp(Rect rect)
    {
        double offset = Math.Min(2, rect.Height * 0.06);
        return new Rect(rect.X, rect.Y - offset, rect.Width, rect.Height);
    }

    private static int CountTextElements(string text)
    {
        int count = 0;
        TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            count++;
        }
        return count;
    }

    private static void DrawVerticalOverlayText(DrawingContext context, OCRTranslatedOverlay overlay, Rect rect, double regionScale)
    {
        List<string> elements = [];
        TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(overlay.TranslatedText);
        while (enumerator.MoveNext())
        {
            elements.Add(enumerator.GetTextElement());
        }

        if (elements.Count == 0)
        {
            return;
        }

        double availableWidth = Math.Max(1, rect.Width - 6);
        double availableHeight = Math.Max(1, rect.Height - 4);
        double fontSize = Math.Clamp(overlay.BaseFontSize * regionScale, 1, 256);
        fontSize = Math.Max(1, Math.Min(fontSize, Math.Min(availableWidth, availableHeight / elements.Count) * 0.9));
        double cellHeight = Math.Min(fontSize * 1.1, availableHeight / elements.Count);
        double totalHeight = cellHeight * elements.Count;
        double top = rect.Y + ((rect.Height - totalHeight) / 2);
        Typeface typeface = new(FontFamily.Default, FontStyle.Normal, overlay.IsBold ? FontWeight.Bold : FontWeight.Normal);
        FlowDirection flow = overlay.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        SolidColorBrush brush = new(overlay.ForegroundColor);

        using (context.PushClip(rect))
        {
            for (int i = 0; i < elements.Count; i++)
            {
                string element = elements[i];
                if (string.IsNullOrWhiteSpace(element))
                {
                    continue;
                }

                FormattedText glyph = CreateOverlayText(element, fontSize, availableWidth, brush, typeface, flow, TextAlignment.Center);
                double x = rect.X + ((rect.Width - glyph.Width) / 2);
                double y = top + (i * cellHeight) + ((cellHeight - glyph.Height) / 2);
                context.DrawText(glyph, new Point(x, y));
            }
        }
    }

    private static Rect ExpandOverlayRectVertically(Rect rect, Rect originalRect, Rect safeRect, double targetHeight)
    {
        double height = Math.Clamp(targetHeight, originalRect.Height, Math.Max(originalRect.Height, safeRect.Height));
        double extraHeight = height - originalRect.Height;
        if (extraHeight <= 0.5)
        {
            return rect;
        }

        double spaceAbove = Math.Max(0, originalRect.Top - safeRect.Top);
        double spaceBelow = Math.Max(0, safeRect.Bottom - originalRect.Bottom);
        double totalSpace = spaceAbove + spaceBelow;
        double expandAbove = totalSpace > 0
            ? extraHeight * Math.Clamp(spaceAbove / totalSpace, 0.5, 0.8)
            : extraHeight * 0.5;
        expandAbove = Math.Clamp(expandAbove, Math.Max(0, extraHeight - spaceBelow), Math.Min(extraHeight, spaceAbove));
        double top = originalRect.Top - expandAbove;
        top = Math.Clamp(top, safeRect.Top, Math.Max(safeRect.Top, safeRect.Bottom - height));
        return new Rect(rect.X, top, rect.Width, height);
    }

    private static Rect GetOverlayVerticalSafeRect(
        OCRTranslatedOverlay overlay,
        IReadOnlyList<OCRTranslatedOverlay> overlays,
        Rect imageRect,
        double regionScale)
    {
        Rect currentRect = GetOverlayFitScreenRect(overlay, imageRect, regionScale);
        double safeTop = imageRect.Top;
        double safeBottom = imageRect.Bottom;

        foreach (OCRTranslatedOverlay otherOverlay in overlays)
        {
            if (ReferenceEquals(overlay, otherOverlay))
            {
                continue;
            }

            Rect otherRect = GetOverlayFitScreenRect(otherOverlay, imageRect, regionScale);
            double horizontalOverlap = Math.Min(currentRect.Right, otherRect.Right) - Math.Max(currentRect.Left, otherRect.Left);
            if (horizontalOverlap < Math.Min(currentRect.Width, otherRect.Width) * 0.15)
            {
                continue;
            }

            if (otherRect.Bottom <= currentRect.Top + 1)
            {
                safeTop = Math.Max(safeTop, (otherRect.Bottom + currentRect.Top) / 2);
            }
            else if (otherRect.Top >= currentRect.Bottom - 1)
            {
                safeBottom = Math.Min(safeBottom, (currentRect.Bottom + otherRect.Top) / 2);
            }
        }

        safeTop = Math.Min(safeTop, currentRect.Top);
        safeBottom = Math.Max(safeBottom, currentRect.Bottom);
        return new Rect(currentRect.X, safeTop, currentRect.Width, Math.Max(0, safeBottom - safeTop));
    }

    private static Rect GetOverlayFitScreenRect(OCRTranslatedOverlay overlay, Rect imageRect, double regionScale)
    {
        // A rotated line's axis-aligned source bounds can overlap neighboring lines even when
        // the text itself does not. Use its text-aligned dimensions when reserving vertical room.
        if (overlay.RotationFitBounds is SKRect fitBounds)
        {
            double left = imageRect.X + (fitBounds.Left * regionScale);
            double top = imageRect.Y + (fitBounds.Top * regionScale);
            double right = imageRect.X + (fitBounds.Right * regionScale);
            double bottom = imageRect.Y + (fitBounds.Bottom * regionScale);
            return new Rect(
                Math.Max(imageRect.Left, left),
                Math.Max(imageRect.Top, top),
                Math.Max(0, Math.Min(imageRect.Right, right) - Math.Max(imageRect.Left, left)),
                Math.Max(0, Math.Min(imageRect.Bottom, bottom) - Math.Max(imageRect.Top, top)));
        }

        return GetOverlayScreenRect(overlay, imageRect, regionScale);
    }

    private static Rect AnchorRectWidth(Rect origRect, double targetWidth, TextAlignment alignment, double safeLeft, double safeRight)
    {
        if (targetWidth <= origRect.Width + 0.5)
        {
            return origRect;
        }

        double x = alignment switch
        {
            TextAlignment.Center => origRect.Center.X - (targetWidth / 2.0),
            TextAlignment.Right => origRect.Right - targetWidth,
            _ => origRect.X
        };

        x = Math.Clamp(x, safeLeft, Math.Max(safeLeft, safeRight - targetWidth));
        double clampedWidth = Math.Min(targetWidth, safeRight - x);
        return new Rect(x, origRect.Y, Math.Max(origRect.Width, clampedWidth), origRect.Height);
    }

    private static Rect GetOverlayScreenRect(OCRTranslatedOverlay overlay, Rect imageRect, double regionScale, bool clipToImageBounds = true)
    {
        double left = imageRect.X + (overlay.Bounds.Left * regionScale);
        double top = imageRect.Y + (overlay.Bounds.Top * regionScale);
        double width = overlay.Bounds.Width * regionScale;
        double height = overlay.Bounds.Height * regionScale;
        Rect rect = new Rect(left, top, width, height).Inflate(new Thickness(2.5, 1.5));

        if (!clipToImageBounds)
        {
            return rect;
        }

        double clampedLeft = Math.Max(imageRect.Left, rect.Left);
        double clampedTop = Math.Max(imageRect.Top, rect.Top);
        double clampedRight = Math.Min(imageRect.Right, rect.Right);
        double clampedBottom = Math.Min(imageRect.Bottom, rect.Bottom);

        return new Rect(clampedLeft, clampedTop, Math.Max(0, clampedRight - clampedLeft), Math.Max(0, clampedBottom - clampedTop));
    }

    private static CurvedTextPath? BuildCurvedTextPath(
        string sourceText,
        IReadOnlyList<SKPoint[]> contours,
        Rect imageRect,
        double scale)
    {
        int count = contours.Count;
        if (count < 4)
        {
            return null;
        }

        bool[] isWhitespace = new bool[count];
        TextElementEnumerator sourceElements = StringInfo.GetTextElementEnumerator(sourceText);
        for (int i = 0; i < count && sourceElements.MoveNext(); i++)
        {
            isWhitespace[i] = string.IsNullOrWhiteSpace(sourceElements.GetTextElement());
        }

        Point[] centers = new Point[count];
        for (int i = 0; i < count; i++)
        {
            if (contours[i].Length < 4)
            {
                return null;
            }

            centers[i] = new Point(
                imageRect.X + (contours[i].Average(point => point.X) * scale),
                imageRect.Y + (contours[i].Average(point => point.Y) * scale));
        }

        SmoothCenterlineNoise(centers);

        double[] halfWidths = new double[count];
        double[] halfLengths = new double[count];
        List<double> measuredHalfWidths = new(count);
        int glyphCount = 0;
        for (int i = 0; i < count; i++)
        {
            if (isWhitespace[i])
            {
                continue;
            }

            Vector tangent = GetCenterTangent(centers, i);
            Vector normal = new(-tangent.Y, tangent.X);
            double halfWidth = 0;
            double halfLength = 0;
            foreach (SKPoint point in contours[i])
            {
                double dx = point.X * scale - (centers[i].X - imageRect.X);
                double dy = point.Y * scale - (centers[i].Y - imageRect.Y);
                halfWidth = Math.Max(halfWidth, Math.Abs((dx * normal.X) + (dy * normal.Y)));
                halfLength = Math.Max(halfLength, Math.Abs((dx * tangent.X) + (dy * tangent.Y)));
            }

            // Letter contours include generous crop padding for hit testing. Remove its projected
            // contribution here so the ribbon follows the ink instead of becoming an oversized band.
            // The contour's horizontal padding follows the unwarped text direction (tangent),
            // while its vertical padding is across the glyph (normal), even on a curved arc.
            double normalPadding = 12 * scale;
            double tangentPadding = 20 * scale;
            halfWidths[i] = Math.Max(2, halfWidth - normalPadding + 2.5);
            halfLengths[i] = Math.Max(2, halfLength - tangentPadding + 2.0);
            measuredHalfWidths.Add(halfWidths[i]);
            glyphCount++;
        }

        if (glyphCount < 2)
        {
            return null;
        }

        // Per-character OCR masks can vary by a few pixels, which makes the ribbon bulge
        // around one word and pinch around the next. Use a high, robust line-wide estimate
        // so the background remains even while still covering the tallest ordinary glyphs.
        measuredHalfWidths.Sort();
        double medianHalfWidth = measuredHalfWidths[measuredHalfWidths.Count / 2];
        int upperIndex = Math.Clamp((int)Math.Ceiling(measuredHalfWidths.Count * 0.90) - 1, 0, measuredHalfWidths.Count - 1);
        double uniformHalfWidth = Math.Max(medianHalfWidth, measuredHalfWidths[upperIndex]) + 4.0;
        Array.Fill(halfWidths, uniformHalfWidth);

        for (int i = 0; i < count; i++)
        {
            if (!isWhitespace[i])
            {
                continue;
            }

            int left = i - 1;
            while (left >= 0 && isWhitespace[left]) left--;
            int right = i + 1;
            while (right < count && isWhitespace[right]) right++;

            if (left >= 0 && right < count)
            {
                double fraction = (i - left) / (double)(right - left);
                halfLengths[i] = Lerp(halfLengths[left], halfLengths[right], fraction);
            }
            else if (left >= 0 || right < count)
            {
                int neighbor = left >= 0 ? left : right;
                halfWidths[i] = halfWidths[neighbor];
                halfLengths[i] = halfLengths[neighbor];
            }
        }

        List<Point> curvePoints = [];
        List<double> curveWidths = [];
        for (int i = 0; i < count - 1; i++)
        {
            Point p0 = centers[Math.Max(0, i - 1)];
            Point p1 = centers[i];
            Point p2 = centers[i + 1];
            Point p3 = centers[Math.Min(count - 1, i + 2)];
            double segmentLength = Distance(p1, p2);
            int steps = Math.Clamp((int)Math.Ceiling(segmentLength / 4.0), 2, 16);

            for (int step = 0; step < steps; step++)
            {
                double t = step / (double)steps;
                curvePoints.Add(CatmullRom(p0, p1, p2, p3, t));
                curveWidths.Add(Lerp(halfWidths[i], halfWidths[i + 1], t));
            }
        }

        curvePoints.Add(centers[^1]);
        curveWidths.Add(halfWidths[^1]);
        if (curvePoints.Count < 2)
        {
            return null;
        }

        Vector startTangent = Normalize(curvePoints[1] - curvePoints[0]);
        Vector endTangent = Normalize(curvePoints[^1] - curvePoints[^2]);
        curvePoints[0] = new Point(curvePoints[0].X - (startTangent.X * halfLengths[0]), curvePoints[0].Y - (startTangent.Y * halfLengths[0]));
        curveWidths[0] = halfWidths[0];
        curvePoints.Add(new Point(curvePoints[^1].X + (endTangent.X * halfLengths[^1]), curvePoints[^1].Y + (endTangent.Y * halfLengths[^1])));
        curveWidths.Add(halfWidths[^1]);

        CurvedSample[] samples = new CurvedSample[curvePoints.Count];
        double totalLength = 0;
        for (int i = 0; i < curvePoints.Count; i++)
        {
            Vector tangent = i == 0
                ? Normalize(curvePoints[1] - curvePoints[0])
                : i == curvePoints.Count - 1
                    ? Normalize(curvePoints[^1] - curvePoints[^2])
                    : Normalize(curvePoints[i + 1] - curvePoints[i - 1]);
            if (i > 0)
            {
                totalLength += Distance(curvePoints[i - 1], curvePoints[i]);
            }
            samples[i] = new CurvedSample(curvePoints[i], tangent, curveWidths[i], totalLength);
        }

        return totalLength > 1 ? new CurvedTextPath(samples, totalLength, uniformHalfWidth * 2) : null;
    }

    private CurvedTextPath?[] GetCachedCurvedTextPaths(
        IReadOnlyList<OCRTranslatedOverlay> overlays,
        Rect imageRect,
        double regionScale)
    {
        if (ReferenceEquals(_curvedPathCacheOverlays, overlays) &&
            _curvedPathCacheImageRect == imageRect &&
            _curvedPathCacheRegionScale.Equals(regionScale) &&
            _curvedPathCache.Length == overlays.Count)
        {
            return _curvedPathCache;
        }

        CurvedTextPath?[] paths = new CurvedTextPath?[overlays.Count];
        for (int i = 0; i < overlays.Count; i++)
        {
            OCRTranslatedOverlay overlay = overlays[i];
            if (!overlay.IsVerticalText && overlay.LetterContours is { Count: >= 4 } contours && !overlay.TranslatedText.Contains('\n'))
            {
                paths[i] = BuildCurvedTextPath(overlay.OriginalText, contours, imageRect, regionScale);
            }
        }

        _curvedPathCacheOverlays = overlays;
        _curvedPathCacheImageRect = imageRect;
        _curvedPathCacheRegionScale = regionScale;
        _curvedPathCache = paths;
        return paths;
    }

    private static Vector GetCenterTangent(IReadOnlyList<Point> centers, int index)
    {
        Point previous = centers[Math.Max(0, index - 1)];
        Point next = centers[Math.Min(centers.Count - 1, index + 1)];
        return Normalize(next - previous);
    }

    private static void SmoothCenterlineNoise(Point[] centers)
    {
        if (centers.Length < 3)
        {
            return;
        }

        Point[] original = (Point[])centers.Clone();
        for (int i = 1; i < original.Length - 1; i++)
        {
            Point previous = original[i - 1];
            Point current = original[i];
            Point next = original[i + 1];
            Vector tangent = Normalize(next - previous);
            Vector normal = new(-tangent.Y, tangent.X);
            Point chordMidpoint = new((previous.X + next.X) * 0.5, (previous.Y + next.Y) * 0.5);
            Vector deviation = current - chordMidpoint;
            double normalOffset = (deviation.X * normal.X) + (deviation.Y * normal.Y);
            double adjacentSpacing = Math.Min(Distance(previous, current), Distance(current, next));

            // Only smooth short local bumps perpendicular to the detected path. Keep each
            // glyph's position along the path and cap the correction so real curvature stays.
            double correction = Math.Clamp(normalOffset * 0.35, -adjacentSpacing * 0.20, adjacentSpacing * 0.20);
            centers[i] = new Point(current.X - (normal.X * correction), current.Y - (normal.Y * correction));
        }
    }

    private static Vector Normalize(Vector value)
    {
        double length = Math.Sqrt((value.X * value.X) + (value.Y * value.Y));
        return length > 1e-6 ? new Vector(value.X / length, value.Y / length) : new Vector(1, 0);
    }

    private static Point CatmullRom(Point p0, Point p1, Point p2, Point p3, double t)
    {
        double t2 = t * t;
        double t3 = t2 * t;
        double x = 0.5 * ((2 * p1.X) + ((-p0.X + p2.X) * t) + ((2 * p0.X - 5 * p1.X + 4 * p2.X - p3.X) * t2) + ((-p0.X + 3 * p1.X - 3 * p2.X + p3.X) * t3));
        double y = 0.5 * ((2 * p1.Y) + ((-p0.Y + p2.Y) * t) + ((2 * p0.Y - 5 * p1.Y + 4 * p2.Y - p3.Y) * t2) + ((-p0.Y + 3 * p1.Y - 3 * p2.Y + p3.Y) * t3));
        return new Point(x, y);
    }

    private static double Distance(Point first, Point second)
    {
        double dx = second.X - first.X;
        double dy = second.Y - first.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    private static double Lerp(double first, double second, double fraction) => first + ((second - first) * fraction);

    private static CurvedSample SampleCurvedPath(CurvedTextPath path, double distance)
    {
        CurvedSample[] samples = path.Samples;
        distance = Math.Clamp(distance, 0, path.Length);
        int low = 1;
        int high = samples.Length - 1;
        while (low < high)
        {
            int middle = low + ((high - low) / 2);
            if (samples[middle].Distance < distance) low = middle + 1;
            else high = middle;
        }

        CurvedSample first = samples[low - 1];
        CurvedSample second = samples[low];
        double segmentLength = second.Distance - first.Distance;
        double fraction = segmentLength > 1e-6 ? (distance - first.Distance) / segmentLength : 0;
        Point center = new(
            Lerp(first.Center.X, second.Center.X, fraction),
            Lerp(first.Center.Y, second.Center.Y, fraction));
        Vector tangent = Normalize(new Vector(
            Lerp(first.Tangent.X, second.Tangent.X, fraction),
            Lerp(first.Tangent.Y, second.Tangent.Y, fraction)));
        double halfWidth = Lerp(first.HalfWidth, second.HalfWidth, fraction);
        return new CurvedSample(center, tangent, halfWidth, distance);
    }

    private static void DrawCurvedTextPatch(DrawingContext context, IBrush brush, CurvedTextPath path)
    {
        if (path.Samples.Length < 4)
        {
            return;
        }

        List<Point> upperEdge = new(path.Samples.Length);
        List<Point> lowerEdge = new(path.Samples.Length);
        foreach (CurvedSample sample in path.Samples)
        {
            Vector normal = new(-sample.Tangent.Y, sample.Tangent.X);
            upperEdge.Add(new Point(sample.Center.X + (normal.X * sample.HalfWidth), sample.Center.Y + (normal.Y * sample.HalfWidth)));
            lowerEdge.Add(new Point(sample.Center.X - (normal.X * sample.HalfWidth), sample.Center.Y - (normal.Y * sample.HalfWidth)));
        }

        StreamGeometry geometry = new();
        using (StreamGeometryContext outline = geometry.Open())
        {
            outline.BeginFigure(upperEdge[0], true);
            for (int i = 1; i < upperEdge.Count; i++) outline.LineTo(upperEdge[i]);
            for (int i = lowerEdge.Count - 1; i >= 0; i--) outline.LineTo(lowerEdge[i]);
            outline.EndFigure(true);
        }

        context.DrawGeometry(brush, new Pen(brush, 2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
    }

    private static void DrawCurvedOverlayText(DrawingContext context, OCRTranslatedOverlay overlay, CurvedTextPath path, double regionScale)
    {
        List<string> elements = [];
        TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(overlay.TranslatedText);
        while (enumerator.MoveNext()) elements.Add(enumerator.GetTextElement());
        if (elements.Count == 0 || path.Length <= 0)
        {
            return;
        }

        Typeface typeface = new(FontFamily.Default, FontStyle.Normal, overlay.IsBold ? FontWeight.Bold : FontWeight.Normal);
        FlowDirection flow = overlay.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        SolidColorBrush brush = new(overlay.ForegroundColor);
        double fontSize = Math.Clamp(Math.Min(overlay.BaseFontSize * regionScale, path.GlyphHeight * 1.05), 1, 256);
        List<FormattedText> formattedElements = elements
            .Select(element => CreateOverlayText(element, fontSize, double.PositiveInfinity, brush, typeface, flow, TextAlignment.Center))
            .ToList();
        double translatedWidth = formattedElements.Sum(element => element.WidthIncludingTrailingWhitespace);
        if (translatedWidth > path.Length)
        {
            fontSize = Math.Max(1, fontSize * (path.Length / translatedWidth));
            formattedElements = elements
                .Select(element => CreateOverlayText(element, fontSize, double.PositiveInfinity, brush, typeface, flow, TextAlignment.Center))
                .ToList();
        }

        double glyphRunWidth = formattedElements.Sum(element => element.WidthIncludingTrailingWhitespace);
        double availableTracking = Math.Max(0, path.Length - glyphRunWidth);
        double tracking = elements.Count > 1
            ? Math.Min(availableTracking / (elements.Count - 1), fontSize * 0.3)
            : 0;
        double laidOutWidth = glyphRunWidth + (tracking * Math.Max(0, elements.Count - 1));
        double startOffset = Math.Max(0, (path.Length - laidOutWidth) / 2);
        double position = 0;
        for (int i = 0; i < elements.Count; i++)
        {
            double advance = formattedElements[i].WidthIncludingTrailingWhitespace;
            double centerDistance = position + (i * tracking) + (advance / 2);
            position += advance;
            if (string.IsNullOrWhiteSpace(elements[i]))
            {
                continue;
            }

            double distance = startOffset + centerDistance;
            double fraction = path.Length <= 0 ? 0.5 : distance / path.Length;
            if (overlay.IsRightToLeft) fraction = 1 - fraction;
            CurvedSample sample = SampleCurvedPath(path, fraction * path.Length);
            double angle = Math.Atan2(sample.Tangent.Y, sample.Tangent.X) + (overlay.IsRightToLeft ? Math.PI : 0);
            FormattedText glyph = formattedElements[i];
            using (context.PushTransform(new Matrix(Math.Cos(angle), Math.Sin(angle), -Math.Sin(angle), Math.Cos(angle), sample.Center.X, sample.Center.Y)))
            {
                context.DrawText(glyph, new Point(-glyph.Width / 2, -glyph.Height / 2));
            }
        }
    }

    private static FormattedText CreateOverlayText(
        string text,
        double fontSize,
        double maxWidth,
        IBrush brush,
        Typeface typeface,
        FlowDirection flowDirection,
        TextAlignment alignment)
    {
        FormattedText ft = new(text, CultureInfo.CurrentCulture, flowDirection, typeface, fontSize, brush)
        {
            TextAlignment = alignment
        };

        if (!double.IsInfinity(maxWidth))
        {
            ft.MaxTextWidth = maxWidth;
        }

        return ft;
    }

    private void DrawScanLine(DrawingContext context, Rect imageRect, Color color)
    {
        double y = imageRect.Top + (Math.Clamp(ScanPosition, 0, 1) * imageRect.Height);
        double glow = Math.Clamp(imageRect.Height / 4, 8, 56);

        using (context.PushClip(new RoundedRect(imageRect, ImageCornerRadius)))
        {
            context.FillRectangle(new SolidColorBrush(Colors.Black, 0.2), imageRect);

            LinearGradientBrush glowBrush = new()
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 0),
                    new GradientStop(Color.FromArgb(110, color.R, color.G, color.B), 0.5),
                    new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1)
                }
            };

            context.FillRectangle(glowBrush, new Rect(imageRect.Left, y - glow, imageRect.Width, glow * 2));
            context.DrawLine(new Pen(new SolidColorBrush(color), 2), new Point(imageRect.Left, y), new Point(imageRect.Right, y));
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);

        if (Source != null && e.Delta.Y != 0)
        {
            ZoomAt(e.GetPosition(this), Math.Pow(WheelZoomFactor, e.Delta.Y));
            e.Handled = true;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        PointerPointProperties properties = e.GetCurrentPoint(this).Properties;

        if (!properties.IsLeftButtonPressed && !properties.IsMiddleButtonPressed)
        {
            return;
        }

        Point position = e.GetPosition(this);
        _pressPoint = null;
        _pressRegion = null;
        _pressOverlay = null;

        if (e.ClickCount == 2 && properties.IsLeftButtonPressed)
        {
            ResetZoom();
            e.Handled = true;
            return;
        }

        // A left click on a region is only known on release, since the same press may become a drag.
        if (properties.IsLeftButtonPressed)
        {
            _pressPoint = position;
            if (IsOverlayModeActive())
            {
                _pressOverlay = HitTestOverlay(position);
            }
            else
            {
                _pressRegion = HitTestRegion(position);
            }
        }

        if (_zoom > 1 && Source != null && TryGetLayout(Source, _zoom, _pan, out _, out _, out Vector pan))
        {
            _dragStart = position;
            _dragStartPan = pan;
            e.Pointer.Capture(this);
            UpdateCursor();
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Point position = e.GetPosition(this);

        if (_pressPoint is Point pressPoint && !IsClickDistance(pressPoint, position))
        {
            _pressPoint = null;
        }

        if (_dragStart is Point dragStart && Source != null)
        {
            if (_pressPoint == null)
            {
                SetHovered(null, null);
            }

            if (TryGetLayout(Source, _zoom, _dragStartPan + (position - dragStart), out _, out _, out Vector pan))
            {
                _pan = pan;
                InvalidateVisual();
            }

            return;
        }

        UpdateHoverAt(position);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        Point position = e.GetPosition(this);

        if (_dragStart != null)
        {
            e.Pointer.Capture(null);
            EndDrag();
        }

        if (e.InitialPressMouseButton == MouseButton.Left && _pressPoint is Point pressPoint && IsClickDistance(pressPoint, position))
        {
            if (IsOverlayModeActive() && _pressOverlay != null && ReferenceEquals(HitTestOverlay(position), _pressOverlay))
            {
                OCRTranslatedOverlay overlay = _pressOverlay;
                SetHovered(null, overlay);
                ShowCopiedOverlay(overlay);
                OverlayClicked?.Invoke(this, overlay);
                e.Handled = true;
            }
            else if (!IsOverlayModeActive() && _pressRegion != null && ReferenceEquals(HitTestRegion(position), _pressRegion))
            {
                OCRTextRegion region = _pressRegion;
                SetHovered(region, null);
                ShowCopied(region);
                RegionClicked?.Invoke(this, region);
                e.Handled = true;
            }
        }

        _pressPoint = null;
        _pressRegion = null;
        _pressOverlay = null;
    }

    private static bool IsClickDistance(Point a, Point b)
    {
        Vector distance = a - b;
        return Math.Abs(distance.X) <= ClickMoveTolerance && Math.Abs(distance.Y) <= ClickMoveTolerance;
    }

    // The clicked region flashes and its tooltip says the text was copied, until the pointer moves to another region.
    private void ShowCopied(OCRTextRegion region)
    {
        _copiedRegion = region;
        _copiedOverlay = null;
        ToolTip.SetIsOpen(this, false);
        ToolTip.SetTip(this, CopiedText ?? region.Text);
        ToolTip.SetIsOpen(this, true);
        InvalidateVisual();
    }

    private void ShowCopiedOverlay(OCRTranslatedOverlay overlay)
    {
        _copiedOverlay = overlay;
        _copiedRegion = null;
        ToolTip.SetIsOpen(this, false);
        ToolTip.SetTip(this, CopiedText ?? overlay.TranslatedText);
        ToolTip.SetIsOpen(this, true);
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetHovered(null, null);
    }

    private void EndDrag()
    {
        _dragStart = null;
        UpdateCursor();
    }

    // Zooms by the factor while the image point under the pointer stays where it is.
    private void ZoomAt(Point point, double factor)
    {
        Bitmap? source = Source;

        if (source == null || !TryGetLayout(source, _zoom, _pan, out Rect imageRect, out double scale, out _))
        {
            return;
        }

        double fitScale = scale / _zoom;
        double zoom = Math.Clamp(_zoom * factor, 1, Math.Max(1, MaxZoomScale / fitScale));

        if (zoom == _zoom)
        {
            return;
        }

        double newScale = fitScale * zoom;
        Point imagePoint = new((point.X - imageRect.X) / scale, (point.Y - imageRect.Y) / scale);
        Point topLeft = new(point.X - (imagePoint.X * newScale), point.Y - (imagePoint.Y * newScale));
        Vector pan = topLeft - GetCenteredTopLeft(source.Size * newScale);

        if (TryGetLayout(source, zoom, pan, out _, out _, out Vector clampedPan))
        {
            _zoom = zoom;
            _pan = clampedPan;
            UpdateCursor();
            UpdateHoverAt(point);
            InvalidateVisual();
        }
    }

    private void ResetZoom()
    {
        _zoom = 1;
        _pan = default;
        _dragStart = null;
        UpdateCursor();
        InvalidateVisual();
    }

    // A hand shows that the image can be dragged or that the region under the pointer can be clicked.
    private void UpdateCursor()
    {
        Cursor = _dragStart != null ? DragCursor : _zoom > 1 || _hoveredRegion != null || _hoveredOverlay != null ? HandCursor : null;
    }

    private bool IsOverlayModeActive() => ShowTranslatedOverlay && TranslatedOverlays is { Count: > 0 };

    private void UpdateHoverAt(Point position)
    {
        if (IsOverlayModeActive())
        {
            SetHovered(null, HitTestOverlay(position));
        }
        else
        {
            SetHovered(HitTestRegion(position), null);
        }
    }

    private void SetHovered(OCRTextRegion? region, OCRTranslatedOverlay? overlay)
    {
        if (ReferenceEquals(region, _hoveredRegion) && ReferenceEquals(overlay, _hoveredOverlay))
        {
            return;
        }

        _hoveredRegion = region;
        _hoveredOverlay = overlay;
        _copiedRegion = null;
        _copiedOverlay = null;

        string? tip = overlay != null
            ? $"{overlay.TranslatedText}{Environment.NewLine}({overlay.OriginalText})"
            : region?.Text;
        ToolTip.SetTip(this, tip);
        ToolTip.SetIsOpen(this, tip != null);
        UpdateCursor();
        InvalidateVisual();
    }

    private OCRTranslatedOverlay? HitTestOverlay(Point point)
    {
        Bitmap? source = Source;
        IReadOnlyList<OCRTranslatedOverlay>? overlays = TranslatedOverlays;

        if (source == null || overlays == null || !TryGetImageRect(source, out Rect imageRect, out double scale) || !imageRect.Contains(point))
        {
            return null;
        }

        double regionScale = scale / GetPixelScale(source);
        try
        {
            Point imagePoint = new((point.X - imageRect.X) / regionScale, (point.Y - imageRect.Y) / regionScale);
            foreach (OCRTranslatedOverlay overlay in overlays)
            {
                if (overlay.LetterContours is { Count: >= 4 } contours)
                {
                    if (contours.Any(contour => IsPointInsidePolygon(contour, (float)imagePoint.X, (float)imagePoint.Y)))
                    {
                        return overlay;
                    }
                    continue;
                }

                float rotationAngle = overlay.RotationAngle;
                bool keepInsideRotatedRow = overlay.RotationFitBounds != null && MathF.Abs(rotationAngle) >= 3f;
                OCRTranslatedOverlay fitOverlay = overlay;
                if (MathF.Abs(rotationAngle) >= 3f)
                {
                    SKRect bounds = overlay.RotationFitBounds ?? overlay.Bounds;
                    fitOverlay = overlay with
                    {
                        Bounds = bounds,
                        RotationAngle = 0,
                        IsSingleLine = true,
                        SafeLeft = bounds.Left,
                        SafeRight = bounds.Right
                    };
                }

                Rect verticalSafeRect = GetOverlayVerticalSafeRect(overlay, overlays, imageRect, regionScale);
                Rect rect = TryFitOverlayLayout(fitOverlay, imageRect, regionScale, verticalSafeRect, Brushes.Transparent,
                    keepInsideRotatedRow, out Rect fitted, out _, out _)
                    ? fitted
                    : GetOverlayScreenRect(fitOverlay, imageRect, regionScale);
                if (MathF.Abs(rotationAngle) >= 3f)
                {
                    SKRect rotationBounds = overlay.RotationFitBounds ?? overlay.Bounds;
                    Point rotationCenter = new(
                        imageRect.X + (rotationBounds.MidX * regionScale),
                        imageRect.Y + (rotationBounds.MidY * regionScale));
                    rect = GetRotatedRectBounds(rect, rotationAngle, rotationCenter);
                }
                if (rect.Contains(point))
                {
                    return overlay;
                }
            }
        }
        catch (Exception ex)
        {
            ToolsDiagnostics.ReportWarning(nameof(OCRPreview), "Failed to hit-test OCR translation overlays.", ex);
        }

        return null;
    }

    private static bool IsPointInsidePolygon(IReadOnlyList<SKPoint> points, float x, float y)
    {
        if (points.Count < 3) return false;
        bool inside = false;
        for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
        {
            SKPoint a = points[j];
            SKPoint b = points[i];
            if ((a.Y > y) != (b.Y > y) && x < (((b.X - a.X) * (y - a.Y) / (b.Y - a.Y)) + a.X))
            {
                inside = !inside;
            }
        }
        return inside;
    }

    private OCRTextRegion? HitTestRegion(Point point)
    {
        Bitmap? source = Source;
        IReadOnlyList<OCRTextRegion>? regions = Regions;

        if (source == null || regions == null || !TryGetImageRect(source, out Rect imageRect, out double scale) || !imageRect.Contains(point))
        {
            return null;
        }

        // Back to image pixels, where the region boxes are.
        Point imagePoint = new((point.X - imageRect.X) / scale * GetPixelScale(source), (point.Y - imageRect.Y) / scale * GetPixelScale(source));

        foreach (OCRTextRegion region in regions)
        {
            if (ContainsRegionPoint(region, (float)imagePoint.X, (float)imagePoint.Y))
            {
                return region;
            }
        }

        return null;
    }

    private static bool ContainsRegionPoint(OCRTextRegion region, float x, float y)
    {
        SKRect bounds = region.Bounds;
        const float edgeTolerance = 0.5f;
        if (x < bounds.Left - edgeTolerance || x > bounds.Right + edgeTolerance ||
            y < bounds.Top - edgeTolerance || y > bounds.Bottom + edgeTolerance)
        {
            return false;
        }

        SKPoint[] points = region.Points;
        if (points.Length < 3)
        {
            return true;
        }

        bool inside = false;
        for (int i = 0, j = points.Length - 1; i < points.Length; j = i++)
        {
            SKPoint a = points[j];
            SKPoint b = points[i];
            float dx = b.X - a.X;
            float dy = b.Y - a.Y;
            float lengthSquared = (dx * dx) + (dy * dy);

            if (lengthSquared > 0f)
            {
                float projection = (((x - a.X) * dx) + ((y - a.Y) * dy)) / lengthSquared;
                if (projection is >= 0f and <= 1f)
                {
                    float cross = ((x - a.X) * dy) - ((y - a.Y) * dx);
                    if ((cross * cross) <= (edgeTolerance * edgeTolerance * lengthSquared))
                    {
                        return true;
                    }
                }
            }

            if ((a.Y > y) != (b.Y > y) && x < (((b.X - a.X) * (y - a.Y) / (b.Y - a.Y)) + a.X))
            {
                inside = !inside;
            }
        }

        return inside;
    }

    private bool TryGetImageRect(Bitmap source, out Rect imageRect, out double scale)
    {
        return TryGetLayout(source, _zoom, _pan, out imageRect, out scale, out _);
    }

    // Places the image for a zoom and pan. An image smaller than the content area is centered in it; a larger one is
    // kept covering it, so dragging stops at the image edges. clampedPan is the pan that gives the returned position.
    private bool TryGetLayout(Bitmap source, double zoom, Vector pan, out Rect imageRect, out double scale, out Vector clampedPan)
    {
        Size imageSize = source.Size;
        Rect content = GetContentRect();
        imageRect = default;
        scale = 0;
        clampedPan = default;

        if (imageSize.Width <= 0 || imageSize.Height <= 0 || content.Width <= 0 || content.Height <= 0)
        {
            return false;
        }

        double fitScale = Math.Min(Math.Min(content.Width / imageSize.Width, content.Height / imageSize.Height), MaxFitZoom);
        scale = fitScale * zoom;
        Size size = imageSize * scale;
        Point centered = GetCenteredTopLeft(size);
        double x = ClampAxis(centered.X + pan.X, size.Width, content.Left, content.Right);
        double y = ClampAxis(centered.Y + pan.Y, size.Height, content.Top, content.Bottom);
        imageRect = new Rect(x, y, size.Width, size.Height);
        clampedPan = new Vector(x - centered.X, y - centered.Y);
        return true;
    }

    private Rect GetContentRect()
    {
        return new Rect(Bounds.Size).Deflate(Padding);
    }

    private Point GetCenteredTopLeft(Size size)
    {
        Rect content = GetContentRect();
        return new Point(content.X + ((content.Width - size.Width) / 2), content.Y + ((content.Height - size.Height) / 2));
    }

    private static double ClampAxis(double position, double length, double start, double end)
    {
        return length <= end - start ? start + ((end - start - length) / 2) : Math.Clamp(position, end - length, start);
    }

    // Region boxes are in pixels, while the bitmap size is in device-independent units when the image has a DPI.
    private static double GetPixelScale(Bitmap source)
    {
        return source.Size.Width > 0 ? source.PixelSize.Width / source.Size.Width : 1;
    }

    private static Geometry CreateRegionGeometry(OCRTextRegion region, Rect imageRect, double scale)
    {
        StreamGeometry geometry = new();

        using (StreamGeometryContext stream = geometry.Open())
        {
            for (int i = 0; i < region.Points.Length; i++)
            {
                Point point = new(imageRect.X + (region.Points[i].X * scale), imageRect.Y + (region.Points[i].Y * scale));

                if (i == 0)
                {
                    stream.BeginFigure(point, true);
                }
                else
                {
                    stream.LineTo(point);
                }
            }

            stream.EndFigure(true);
        }

        return geometry;
    }
}
