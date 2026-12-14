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
using System.Globalization;

namespace ShareX.Tools.Controls;

// Shows the OCR source image fitted to the control, with the box of every recognized piece of text drawn over it.
// Hovering a box highlights it and shows its text, and clicking it raises RegionClicked. The mouse wheel zooms around
// the pointer, dragging moves a zoomed image and double-clicking fits it again.
public class OCRPreview : Control
{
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
            DrawTranslatedOverlays(context, imageRect, regionScale, overlays, color);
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
        IPen hoverPen = new Pen(new SolidColorBrush(accentColor), 1.5);
        IPen copiedPen = new Pen(new SolidColorBrush(accentColor), 2.5);
        List<(OCRTranslatedOverlay Overlay, Rect Rect, FormattedText Text)> items = new(overlays.Count);

        foreach (OCRTranslatedOverlay overlay in overlays)
        {
            SolidColorBrush fgBrush = new(overlay.ForegroundColor);
            if (TryFitOverlayLayout(overlay, imageRect, regionScale, fgBrush, out Rect rect, out FormattedText ft))
            {
                items.Add((overlay, rect, ft));
            }
        }

        using (context.PushClip(new RoundedRect(imageRect, ImageCornerRadius)))
        {
            // Draw all background patches first so a neighboring patch never clips adjacent text descenders.
            foreach (var item in items)
            {
                SolidColorBrush bgBrush = new(item.Overlay.BackgroundColor);
                context.DrawRectangle(bgBrush, null, new RoundedRect(item.Rect, 3.5));
            }

            foreach (var item in items)
            {
                double textY = item.Rect.Y + ((item.Rect.Height - item.Text.Height) / 2.0);
                using (context.PushClip(item.Rect))
                {
                    context.DrawText(item.Text, new Point(item.Rect.X + 3, textY));
                }

                IPen? border = ReferenceEquals(item.Overlay, _copiedOverlay) ? copiedPen :
                    ReferenceEquals(item.Overlay, _hoveredOverlay) ? hoverPen : null;
                if (border != null)
                {
                    context.DrawRectangle(null, border, new RoundedRect(item.Rect, 3.5));
                }
            }
        }
    }

    private static bool TryFitOverlayLayout(
        OCRTranslatedOverlay overlay,
        Rect imageRect,
        double regionScale,
        IBrush fgBrush,
        out Rect fittedRect,
        out FormattedText formattedText)
    {
        Rect origRect = GetOverlayScreenRect(overlay, imageRect, regionScale);
        if (origRect.Width < 4 || origRect.Height < 4)
        {
            fittedRect = default;
            formattedText = null!;
            return false;
        }

        double baseFontSize = Math.Clamp(overlay.BaseFontSize * regionScale * 0.95, 8, 256);
        Typeface typeface = new(FontFamily.Default, FontStyle.Normal, overlay.IsBold ? FontWeight.SemiBold : FontWeight.Normal);
        FlowDirection flow = overlay.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        TextAlignment alignment = overlay.Alignment;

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

        if (overlay.IsSingleLine && !overlay.TranslatedText.Contains('\n'))
        {
            FormattedText unwrapped = CreateOverlayText(overlay.TranslatedText, fontSize, double.PositiveInfinity, fgBrush, typeface, flow, TextAlignment.Left);
            double neededWidth = Math.Ceiling(unwrapped.Width) + 8;

            if (neededWidth <= maxAvailWidth)
            {
                double targetWidth = Math.Max(origRect.Width, neededWidth);
                rect = AnchorRectWidth(origRect, targetWidth, alignment, safeLeft, safeRight);
                double innerWidth = Math.Max(12, rect.Width - 6);
                FormattedText singleFt = CreateOverlayText(overlay.TranslatedText, fontSize, innerWidth, fgBrush, typeface, flow, alignment);
                fittedRect = FitRectHeight(rect, origRect, imageRect, singleFt.Height + 2, centerVertically: true);
                formattedText = singleFt;
                return true;
            }

            // Expand to full safe width and let it wrap at original font size rather than shrinking the font.
            rect = AnchorRectWidth(origRect, maxAvailWidth, alignment, safeLeft, safeRight);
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

        // Only shrink if the text block cannot fit the entire image canvas vertically.
        while (ft.Height + 4 > imageRect.Height && fontSize > 8)
        {
            fontSize = Math.Max(8, fontSize * 0.92);
            ft = CreateOverlayText(overlay.TranslatedText, fontSize, maxTextWidth, fgBrush, typeface, flow, alignment);
        }

        bool singleVisualLine = overlay.IsSingleLine && ft.Height <= fontSize * 1.85;
        fittedRect = FitRectHeight(rect, origRect, imageRect, ft.Height + (singleVisualLine ? 2 : 4), centerVertically: singleVisualLine);
        formattedText = ft;
        return true;
    }

    private static Rect FitRectHeight(Rect rect, Rect origRect, Rect imageRect, double neededHeight, bool centerVertically)
    {
        double targetHeight = Math.Min(imageRect.Height, Math.Max(rect.Height, neededHeight));
        if (targetHeight <= rect.Height + 0.25)
        {
            return rect;
        }

        double y = centerVertically ? origRect.Center.Y - (targetHeight / 2.0) : rect.Y;
        y = Math.Clamp(y, imageRect.Top, Math.Max(imageRect.Top, imageRect.Bottom - targetHeight));
        return new Rect(rect.X, y, rect.Width, targetHeight);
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

    private static Rect GetOverlayScreenRect(OCRTranslatedOverlay overlay, Rect imageRect, double regionScale)
    {
        double left = imageRect.X + (overlay.Bounds.Left * regionScale);
        double top = imageRect.Y + (overlay.Bounds.Top * regionScale);
        double width = overlay.Bounds.Width * regionScale;
        double height = overlay.Bounds.Height * regionScale;
        Rect rect = new Rect(left, top, width, height).Inflate(new Thickness(2.5, 1.5));

        double clampedLeft = Math.Max(imageRect.Left, rect.Left);
        double clampedTop = Math.Max(imageRect.Top, rect.Top);
        double clampedRight = Math.Min(imageRect.Right, rect.Right);
        double clampedBottom = Math.Min(imageRect.Bottom, rect.Bottom);

        return new Rect(clampedLeft, clampedTop, Math.Max(0, clampedRight - clampedLeft), Math.Max(0, clampedBottom - clampedTop));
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
        foreach (OCRTranslatedOverlay overlay in overlays)
        {
            Rect rect = TryFitOverlayLayout(overlay, imageRect, regionScale, Brushes.Transparent, out Rect fitted, out _)
                ? fitted
                : GetOverlayScreenRect(overlay, imageRect, regionScale);
            if (rect.Contains(point))
            {
                return overlay;
            }
        }

        return null;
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
            if (region.Bounds.Contains((float)imagePoint.X, (float)imagePoint.Y))
            {
                return region;
            }
        }

        return null;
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
