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

using Avalonia.Media;
using ShareX.OCR;
using SkiaSharp;
using System.Globalization;
using System.Text;

namespace ShareX.Tools;

public sealed record OCRBackgroundPatch(byte[] BgraPixels, int Width, int Height, SKRect SourceBounds);

public sealed record OCRTranslatedOverlay(
    SKRect Bounds,
    string OriginalText,
    string TranslatedText,
    Color BackgroundColor,
    Color ForegroundColor,
    float BaseFontSize,
    TextAlignment Alignment = TextAlignment.Left,
    bool IsRightToLeft = false,
    bool IsBold = false,
    bool IsSingleLine = true,
    float SafeLeft = 0f,
    float SafeRight = 0f,
    IReadOnlyList<Color>? BackgroundGradient = null,
    SKRect? BackgroundGradientBounds = null,
    IReadOnlyList<SKPoint[]>? LetterContours = null,
    SKPoint? BackgroundGradientStart = null,
    SKPoint? BackgroundGradientEnd = null,
    bool SkipOverlay = false,
    float RotationAngle = 0f,
    IReadOnlyList<SKPoint[]>? SelectionPolygons = null,
    bool IsVerticalText = false,
    bool RotateImage = false,
    SKRect? RotationFitBounds = null,
    Color? OutlineColor = null,
    OCRBackgroundPatch? BackgroundPatch = null);

internal sealed record OCRTranslationBlock(
    SKRect Bounds,
    string OriginalText,
    float BaseFontSize,
    bool StartsParagraph,
    bool SameVisualRowAsPrevious,
    Color BackgroundColor,
    Color ForegroundColor,
    TextAlignment Alignment,
    bool IsRightToLeft,
    bool IsBold,
    bool IsSingleLine,
    float SafeLeft,
    float SafeRight,
    IReadOnlyList<Color>? BackgroundGradient,
    SKRect? BackgroundGradientBounds,
    IReadOnlyList<SKPoint[]>? LetterContours,
    SKPoint? BackgroundGradientStart = null,
    SKPoint? BackgroundGradientEnd = null,
    bool SkipOverlay = false,
    float RotationAngle = 0f,
    IReadOnlyList<SKPoint[]>? SelectionPolygons = null,
    bool IsVerticalText = false,
    bool RotateImage = false,
    bool IsMultiColumnRow = false,
    SKRect? RotationFitBounds = null,
    Color? OutlineColor = null,
    OCRBackgroundPatch? BackgroundPatch = null);

internal static class OCRTranslationOverlayBuilder
{
    // Preserve the sampled source color unless it is almost indistinguishable from the background.
    private const double MinimumVisibleContrastRatio = 1.25;
    private const int MaximumNearColorDistanceSquared = 32 * 32;

    private readonly record struct BackgroundPixelSample(Color Color, double TextureVariance);

    private readonly record struct TextRegionAxis(SKPoint Start, SKPoint End, SKPoint Normal, float HalfThickness);

    private sealed class MutableBlock
    {
        public SKRect Bounds;
        public IReadOnlyList<SKPoint[]>? LetterContours;
        public string Text = string.Empty;
        public float FontSize;
        public float GeometryFontSize;
        public bool StartsParagraph;
        public bool SameRow;
        public bool IsMultiColumnRow;
        public bool IsVerticalSource;
        public bool IsVerticalText;
        public bool RotateImage;
        public SKRect? RotationFitBounds;
        public Color Background;
        public Color Foreground;
        public Color? OutlineColor;
        public float InkDensity;
        public IReadOnlyList<Color>? ContrastBackgroundSamples;
        public IReadOnlyList<Color>? BackgroundGradient;
        public SKRect? BackgroundGradientBounds;
        public SKPoint? BackgroundGradientStart;
        public SKPoint? BackgroundGradientEnd;
        public bool SkipOverlay;
        public float RotationAngle;
        public IReadOnlyList<SKPoint[]>? SelectionPolygons;
        public List<SKRect> LineBounds = [];
    }

    public static IReadOnlyList<OCRTranslationBlock> BuildBlocks(
        OCRResult result,
        SKBitmap? sourceBitmap,
        string? targetLanguage = null)
    {
        if (result.Lines.Count == 0)
        {
            return [];
        }

        bool isRtlTarget = IsRightToLeftLanguage(targetLanguage);
        bool isVerticalWritingTarget = IsVerticalWritingLanguage(targetLanguage);
        float imageWidth = sourceBitmap?.Width > 0
            ? sourceBitmap.Width
            : result.Regions.Max(r => r.Bounds.Right) + 16f;

        int verticalCount = result.Lines.Count(line => line.Bounds.Height > line.Bounds.Width * 1.5f && line.Text.Length >= 2);
        bool hasVerticalGeometry = verticalCount * 2 >= result.Lines.Count;
        string verticalSourceText = string.Join(' ', result.Lines
            .Where(line => line.Bounds.Height > line.Bounds.Width * 1.5f && line.Text.Length >= 2)
            .Select(line => line.Text));
        bool hasVerticalWritingScript = verticalCount >= 2 && GetFullHeightGlyphRatio(verticalSourceText) >= 0.5f;
        bool isVertical = hasVerticalGeometry && hasVerticalWritingScript;
        bool rotateImage = isVertical && !isVerticalWritingTarget;

        List<(SKRect Bounds, string Text, float FontSize, bool StartsParagraph, bool SameRow, bool MultiCol, IReadOnlyList<OCRTextRegion> Regions)> rawBlocks =
            isVertical ? BuildVerticalRawBlocks(result) : BuildHorizontalRawBlocks(result, sourceBitmap);

        // Keep each OCR row as its own translation block. Joining nearby rows can change the
        // recognized line count and place a translation over the wrong source row.
        List<MutableBlock> overlayBlocks = new(rawBlocks.Count);
        foreach (var cur in rawBlocks)
        {
            OCRTextRegion[] sourceRegions = cur.Regions
                .OrderByDescending(region => region.Bounds.Width * region.Bounds.Height)
                .ToArray();
            IReadOnlyList<SKPoint[]>? letterContours = sourceRegions
                .Select(region => region.LetterContours)
                .FirstOrDefault(contours => contours is { Count: >= 4 });
            (float rotationAngle, SKRect? rotationFitBounds, bool perspectiveDistortion) = isVertical
                ? (0f, null, false)
                : GetTextRotationGeometry(sourceRegions);
            (Color curBg, Color curFg, Color? curOutline) = SampleColors(sourceBitmap, cur.Bounds, sourceRegions, rotationAngle);
            Color[]? regionGradient = SampleTextRegionBackgroundGradient(sourceBitmap, sourceRegions, letterContours,
                out SKPoint? gradientStart, out SKPoint? gradientEnd);
            bool useRegionGradient = regionGradient is { Length: >= 2 } && HasVisibleColorVariation(regionGradient);
            if (useRegionGradient)
            {
                curBg = AverageColor(regionGradient!);
            }
            float inkDensity;
            float fontSize;
            if (!isVertical && rotationFitBounds != null && MathF.Abs(rotationAngle) >= 3f)
            {
                (fontSize, inkDensity) = EstimateRotatedTextMetrics(sourceBitmap, sourceRegions, rotationAngle,
                    cur.FontSize, curBg, curFg, curOutline, cur.Text);
            }
            else
            {
                inkDensity = MeasureInkDensity(sourceBitmap, cur.Bounds, curBg, curFg);
                fontSize = isVertical
                    ? Math.Max(cur.FontSize, EstimateCurvedOrRotatedFontSize(letterContours, cur.Text, cur.FontSize))
                    : EstimateHorizontalFontSize(sourceBitmap, cur.Bounds, cur.FontSize, curBg, curFg, curOutline, cur.Text);
            }

            overlayBlocks.Add(new MutableBlock
            {
                Bounds = cur.Bounds,
                LetterContours = letterContours,
                Text = cur.Text,
                FontSize = fontSize,
                GeometryFontSize = cur.FontSize,
                StartsParagraph = cur.StartsParagraph,
                SameRow = cur.SameRow,
                IsMultiColumnRow = cur.MultiCol,
                IsVerticalSource = isVertical,
                IsVerticalText = isVertical && isVerticalWritingTarget,
                RotateImage = rotateImage,
                RotationFitBounds = rotationFitBounds,
                Background = curBg,
                Foreground = curFg,
                OutlineColor = curOutline,
                InkDensity = inkDensity,
                ContrastBackgroundSamples = regionGradient,
                BackgroundGradient = useRegionGradient ? regionGradient : null,
                BackgroundGradientBounds = useRegionGradient ? cur.Bounds : null,
                BackgroundGradientStart = useRegionGradient ? gradientStart : null,
                BackgroundGradientEnd = useRegionGradient ? gradientEnd : null,
                SkipOverlay = perspectiveDistortion || sourceRegions.Any(region => region.IsCurved),
                RotationAngle = rotationAngle,
                SelectionPolygons = sourceRegions.Select(region => region.Points).ToArray(),
                LineBounds = [cur.Bounds]
            });
        }

        if (!isVertical)
        {
            SetParagraphBackgrounds(overlayBlocks, sourceBitmap);
        }

        foreach (MutableBlock block in overlayBlocks)
        {
            if (block.OutlineColor.HasValue)
            {
                // Outlined text (e.g. white fill with dark stroke on a light background) derives
                // legibility from its outline; do not override the fill color to dark.
                continue;
            }

            var foregroundCheck = EnsureReadableForeground(block.Foreground, block.Background,
                block.ContrastBackgroundSamples, block.BackgroundGradient);
            block.Foreground = foregroundCheck.Foreground;
            block.SkipOverlay |= foregroundCheck.SkipOverlay;
        }

        MarkVisualParagraphBoundaries(overlayBlocks);
        NormalizeAdjacentLineFontSizes(overlayBlocks);
        NormalizeParagraphFontSizes(overlayBlocks);

        // Compute median font size for heading boldness detection.
        List<float> sizes = [.. overlayBlocks.Select(b => b.FontSize).OrderBy(s => s)];
        float medianFontSize = sizes.Count > 0 ? sizes[sizes.Count / 2] : 16f;

        TextAlignment[] alignments = DetectAlignments(overlayBlocks, imageWidth, isRtlTarget);
        List<OCRTranslationBlock> finalBlocks = new(overlayBlocks.Count);

        for (int i = 0; i < overlayBlocks.Count; i++)
        {
            MutableBlock b = overlayBlocks[i];
            (float safeLeft, float safeRight) = ComputeSafeHorizontalRange(overlayBlocks, i, imageWidth);
            bool isSingleLine = (!b.IsVerticalSource || b.RotateImage) && b.LineBounds.Count == 1;
            bool isBold = (sizes.Count >= 3 && b.FontSize >= medianFontSize * 1.18f &&
                HasBoldGlyphStrokes(b.Text, b.InkDensity, GetVisualBounds(b).Height)) ||
                IsVisuallyBold(b, overlayBlocks);

            OCRBackgroundPatch? bgPatch = !b.SkipOverlay && !b.RotateImage && !b.IsVerticalSource
                ? BuildInpaintedBackgroundPatch(sourceBitmap, b)
                : null;

            finalBlocks.Add(new OCRTranslationBlock(
                b.Bounds,
                b.Text,
                b.FontSize,
                b.StartsParagraph,
                b.SameRow,
                b.Background,
                b.Foreground,
                alignments[i],
                isRtlTarget,
                isBold,
                isSingleLine,
                safeLeft,
                safeRight,
                b.BackgroundGradient,
                b.BackgroundGradientBounds,
                b.LetterContours,
                b.BackgroundGradientStart,
                b.BackgroundGradientEnd,
                b.SkipOverlay,
                b.RotationAngle,
                b.SelectionPolygons,
                b.IsVerticalText,
                b.RotateImage,
                b.IsMultiColumnRow,
                b.RotationFitBounds,
                b.OutlineColor,
                bgPatch));
        }

        return finalBlocks;
    }

    private static (float Angle, SKRect? FitBounds, bool SkipOverlay) GetTextRotationGeometry(IReadOnlyList<OCRTextRegion> regions)
    {
        List<(float Angle, OCRTextRegion Region)> orientedRegions = [];
        bool hasReadingDirection = regions.Any(region => region.ReadingAngleDegrees.HasValue);
        foreach (OCRTextRegion region in regions)
        {
            if (!TryGetTextRegionAxis(region.Points, out TextRegionAxis axis))
            {
                continue;
            }

            float angle = region.ReadingAngleDegrees ??
                MathF.Atan2(axis.End.Y - axis.Start.Y, axis.End.X - axis.Start.X) * (180f / MathF.PI);
            orientedRegions.Add((hasReadingDirection ? NormalizeReadingAngle(angle) : NormalizeTextAngle(angle), region));
        }

        if (orientedRegions.Count == 0)
        {
            return (0f, null, false);
        }

        float referenceAngle = orientedRegions[0].Angle;
        List<float> sortedAngles = hasReadingDirection
            ? [.. orientedRegions.Select(item => referenceAngle + NormalizeReadingAngle(item.Angle - referenceAngle)).Order()]
            : [.. orientedRegions.Select(item => item.Angle).Order()];
        float angleMedian = sortedAngles[sortedAngles.Count / 2];
        if (hasReadingDirection)
        {
            angleMedian = NormalizeReadingAngle(angleMedian);
        }
        float maxAngleDeviation = orientedRegions.Max(item => MathF.Abs(hasReadingDirection
            ? NormalizeReadingAngle(item.Angle - angleMedian)
            : NormalizeTextAngle(item.Angle - angleMedian)));
        if (maxAngleDeviation > 6f)
        {
            return (0f, null, true);
        }

        foreach (var item in orientedRegions)
        {
            SKPoint[] points = item.Region.Points;
            float topAngle = NormalizeTextAngle(MathF.Atan2(points[1].Y - points[0].Y, points[1].X - points[0].X) * (180f / MathF.PI));
            float bottomAngle = NormalizeTextAngle(MathF.Atan2(points[2].Y - points[3].Y, points[2].X - points[3].X) * (180f / MathF.PI));
            if (MathF.Abs(NormalizeTextAngle(topAngle - bottomAngle)) > 6f)
            {
                return (0f, null, true);
            }
        }

        if (MathF.Abs(angleMedian) < 3f)
        {
            return (0f, null, false);
        }

        float radians = angleMedian * (MathF.PI / 180f);
        SKPoint tangent = new(MathF.Cos(radians), MathF.Sin(radians));
        SKPoint normal = new(-tangent.Y, tangent.X);
        float minAlong = float.PositiveInfinity;
        float maxAlong = float.NegativeInfinity;
        float minAcross = float.PositiveInfinity;
        float maxAcross = float.NegativeInfinity;

        foreach (var item in orientedRegions)
        {
            foreach (SKPoint point in item.Region.Points)
            {
                float along = (point.X * tangent.X) + (point.Y * tangent.Y);
                float across = (point.X * normal.X) + (point.Y * normal.Y);
                minAlong = Math.Min(minAlong, along);
                maxAlong = Math.Max(maxAlong, along);
                minAcross = Math.Min(minAcross, across);
                maxAcross = Math.Max(maxAcross, across);
            }
        }

        float centerAlong = (minAlong + maxAlong) * 0.5f;
        float centerAcross = (minAcross + maxAcross) * 0.5f;
        float centerX = (tangent.X * centerAlong) + (normal.X * centerAcross);
        float centerY = (tangent.Y * centerAlong) + (normal.Y * centerAcross);
        float fitWidth = maxAlong - minAlong;
        float fitHeight = maxAcross - minAcross;
        SKRect fitBounds = new(centerX - (fitWidth * 0.5f), centerY - (fitHeight * 0.5f),
            centerX + (fitWidth * 0.5f), centerY + (fitHeight * 0.5f));
        return (angleMedian, fitBounds, false);
    }

    private static float NormalizeTextAngle(float angle)
    {
        while (angle > 90f) angle -= 180f;
        while (angle < -90f) angle += 180f;
        return angle;
    }

    private static float NormalizeReadingAngle(float angle)
    {
        while (angle > 180f) angle -= 360f;
        while (angle <= -180f) angle += 360f;
        return angle;
    }

    private static bool IsVisuallyBold(MutableBlock block, List<MutableBlock> blocks)
    {
        if (block.RotationFitBounds != null)
        {
            return IsRotatedTextVisuallyBold(block);
        }

        SKRect blockVisualBounds = GetVisualBounds(block);
        List<MutableBlock> colorStyledPeers = [block];
        foreach (MutableBlock candidate in blocks)
        {
            if (ReferenceEquals(block, candidate))
            {
                continue;
            }

            SKRect candidateVisualBounds = GetVisualBounds(candidate);
            float verticalOverlap = Math.Min(blockVisualBounds.Bottom, candidateVisualBounds.Bottom) -
                Math.Max(blockVisualBounds.Top, candidateVisualBounds.Top);
            float minHeight = Math.Max(1f, Math.Min(blockVisualBounds.Height, candidateVisualBounds.Height));
            bool sameVisualRow = verticalOverlap >= minHeight * 0.55f;
            bool hasDistinctColor = ColorDistanceSquared(block.Foreground, candidate.Foreground) >= 55 * 55;
            if (sameVisualRow && hasDistinctColor)
            {
                colorStyledPeers.Add(candidate);
            }
        }

        if (colorStyledPeers.Count > 1)
        {
            float minDensity = colorStyledPeers.Min(peer => peer.InkDensity);
            float maxDensity = colorStyledPeers.Max(peer => peer.InkDensity);
            if (minDensity > 0f && maxDensity / minDensity >= 1.15f)
            {
                return block.InkDensity >= maxDensity * 0.92f &&
                    HasBoldGlyphStrokes(block.Text, block.InkDensity, blockVisualBounds.Height);
            }

            // When distinctly colored parts have similar stroke density, don't make the whole
            // line bold simply because its font or background has a high ink coverage.
            return block.InkDensity >= 0.205f &&
                HasBoldGlyphStrokes(block.Text, block.InkDensity, blockVisualBounds.Height);
        }

        return HasBoldGlyphStrokes(block.Text, block.InkDensity, blockVisualBounds.Height);
    }

    private static bool IsRotatedTextVisuallyBold(MutableBlock block)
    {
        if (block.InkDensity <= 0f || block.RotationFitBounds is not SKRect fitBounds || fitBounds.Width <= 0f)
        {
            return false;
        }

        int glyphCount = block.Text.EnumerateRunes().Count(Rune.IsLetterOrDigit);
        if (glyphCount == 0)
        {
            return false;
        }

        // Text length accounts for the whitespace in a row: a short title has a smaller
        // polygon fill ratio than an equally bold row without gaps between words.
        float estimatedGlyphCoverage = glyphCount * fitBounds.Height * 0.42f / fitBounds.Width;
        float textCoverage = Math.Clamp(estimatedGlyphCoverage, 0.5f, 1f);
        float normalizedInkDensity = block.InkDensity / textCoverage;
        return normalizedInkDensity >= 0.21f;
    }

    private static void NormalizeAdjacentLineFontSizes(List<MutableBlock> blocks)
    {
        for (int i = 0; i < blocks.Count; i++)
        {
            MutableBlock current = blocks[i];
            SKRect currentVisualBounds = GetVisualBounds(current);
            List<float> peerSizes = [];
            foreach (int neighborIndex in new[] { i - 1, i + 1 })
            {
                if ((uint)neighborIndex >= (uint)blocks.Count)
                {
                    continue;
                }

                MutableBlock neighbor = blocks[neighborIndex];
                if (MathF.Abs(current.RotationAngle - neighbor.RotationAngle) > 5f)
                {
                    continue;
                }

                SKRect neighborVisualBounds = GetVisualBounds(neighbor);
                float heightRatio = currentVisualBounds.Height / Math.Max(1f, neighborVisualBounds.Height);
                float verticalGap;
                bool neighborIsBelow;
                if (MathF.Abs(current.RotationAngle) >= 3f)
                {
                    float radians = current.RotationAngle * (MathF.PI / 180f);
                    float dx = neighborVisualBounds.MidX - currentVisualBounds.MidX;
                    float dy = neighborVisualBounds.MidY - currentVisualBounds.MidY;
                    float normalDelta = (-MathF.Sin(radians) * dx) + (MathF.Cos(radians) * dy);
                    neighborIsBelow = normalDelta > 0f;
                    verticalGap = MathF.Abs(normalDelta) - ((currentVisualBounds.Height + neighborVisualBounds.Height) * 0.5f);
                }
                else
                {
                    neighborIsBelow = neighborVisualBounds.Top > currentVisualBounds.Top;
                    verticalGap = neighborVisualBounds.Top >= currentVisualBounds.Top
                        ? neighborVisualBounds.Top - currentVisualBounds.Bottom
                        : currentVisualBounds.Top - neighborVisualBounds.Bottom;
                }

                bool crossesParagraphBoundary =
                    (current.StartsParagraph && !neighborIsBelow) ||
                    (neighbor.StartsParagraph && neighborIsBelow) ||
                    ColorDistanceSquared(current.Foreground, neighbor.Foreground) >= 55 * 55;
                float maxGap = Math.Max(currentVisualBounds.Height, neighborVisualBounds.Height) * 1.6f;
                if (current.IsMultiColumnRow || neighbor.IsMultiColumnRow || heightRatio is < 0.67f or > 1.5f ||
                    verticalGap > maxGap || crossesParagraphBoundary)
                {
                    continue;
                }

                peerSizes.Add(neighbor.FontSize);
            }

            if (peerSizes.Count > 0)
            {
                float peerSize = MedianFloat(peerSizes);
                bool shortContinuation = current.Text.EnumerateRunes().Count() <= 8;
                if (current.FontSize < peerSize * (shortContinuation ? 0.95f : 0.72f))
                {
                    current.FontSize = peerSize;
                }
            }
        }
    }

    private static void NormalizeParagraphFontSizes(List<MutableBlock> blocks)
    {
        int start = 0;
        while (start < blocks.Count)
        {
            int end = start + 1;
            while (end < blocks.Count && CanShareFontSizeParagraph(blocks[end - 1], blocks[end]))
            {
                end++;
            }

            int count = end - start;
            if (count >= 2)
            {
                List<MutableBlock> paragraph = blocks.Skip(start).Take(count).ToList();
                bool isRotatedParagraph = paragraph.Any(block => block.RotationFitBounds != null && MathF.Abs(block.RotationAngle) >= 3f);
                float medianHeight = MedianFloat([.. paragraph.Select(block => GetVisualBounds(block).Height)]);
                float minHeight = paragraph.Min(block => GetVisualBounds(block).Height);
                float maxHeight = paragraph.Max(block => GetVisualBounds(block).Height);
                float minEstimatedSize = paragraph.Min(block => block.FontSize);
                float maxEstimatedSize = paragraph.Max(block => block.FontSize);

                // Only normalize rows when their source boxes indicate one consistent text size.
                // OCR ink sampling can overestimate a line with more outlined/antialiased pixels;
                // do not let that make the translated line visibly larger than its peers.
                // Rotated boxes from DBNet can have slightly looser perpendicular padding (~0.75..1.30x)
                // between long and short lines of the same paragraph.
                float heightMinFactor = isRotatedParagraph ? 0.72f : 0.72f;
                float heightMaxFactor = isRotatedParagraph ? 1.28f : 1.28f;
                bool consistentLineHeight = medianHeight > 0f && minHeight >= medianHeight * heightMinFactor &&
                    maxHeight <= medianHeight * heightMaxFactor && minEstimatedSize > 0f &&
                    maxEstimatedSize <= minEstimatedSize * 1.35f;
                if (consistentLineHeight)
                {
                    // Normalize consistent-height paragraph rows to the median ink-calibrated font size
                    // rather than overwriting them down to the smaller GeometryFontSize (0.85 * boxHeight).
                    List<float> fontSizes = [.. paragraph.Select(block => block.FontSize).OrderBy(size => size)];
                    int middle = fontSizes.Count / 2;
                    float medianFontSize = fontSizes.Count % 2 == 0
                        ? (fontSizes[middle - 1] + fontSizes[middle]) * 0.5f
                        : fontSizes[middle];

                    for (int i = start; i < end; i++)
                    {
                        MutableBlock block = blocks[i];
                        float visualHeight = GetVisualBounds(block).Height;
                        if (visualHeight >= medianHeight * heightMinFactor &&
                            visualHeight <= medianHeight * heightMaxFactor)
                        {
                            // Estimate one text size for rows with matching source line heights.
                            block.FontSize = medianFontSize;
                        }
                    }
                }

                if (isRotatedParagraph)
                {
                    // Align all rotated rows in the same paragraph to the longest row's angle
                    // since longer baselines have much lower angular quantization error.
                    MutableBlock anchor = paragraph.OrderByDescending(block => GetVisualBounds(block).Width).First();
                    for (int i = start; i < end; i++)
                    {
                        if (MathF.Abs(blocks[i].RotationAngle - anchor.RotationAngle) <= 5f)
                        {
                            blocks[i].RotationAngle = anchor.RotationAngle;
                        }
                    }
                }
            }

            start = end;
        }
    }

    private static bool CanShareFontSizeParagraph(MutableBlock previous, MutableBlock current)
    {
        if (MathF.Abs(previous.RotationAngle - current.RotationAngle) > 5f)
        {
            return false;
        }

        if (MathF.Abs(previous.RotationAngle) < 3f)
        {
            return CanShareParagraphBackground(previous, current);
        }

        if (previous.IsMultiColumnRow || current.IsMultiColumnRow)
        {
            return false;
        }

        float minFontSize = Math.Min(previous.FontSize, current.FontSize);
        if (minFontSize > 0f && Math.Max(previous.FontSize, current.FontSize) / minFontSize >= 1.6f)
        {
            return false;
        }

        SKRect prevVisual = GetVisualBounds(previous);
        SKRect curVisual = GetVisualBounds(current);
        float radians = previous.RotationAngle * (MathF.PI / 180f);
        float dx = curVisual.MidX - prevVisual.MidX;
        float dy = curVisual.MidY - prevVisual.MidY;
        float normalDelta = (-MathF.Sin(radians) * dx) + (MathF.Cos(radians) * dy);
        float lineHeight = Math.Max(1f, Math.Min(prevVisual.Height, curVisual.Height));
        float verticalGap = normalDelta - ((prevVisual.Height + curVisual.Height) * 0.5f);
        return verticalGap >= -lineHeight * 0.4f && verticalGap <= lineHeight * 1.8f;
    }

    private static void MarkVisualParagraphBoundaries(List<MutableBlock> blocks)
    {
        // Compute a reference right edge per left-aligned column so we can tell when a line
        // ended well before the right margin (i.e. it was NOT soft-wrapped into the next line).
        float[] columnRight = new float[blocks.Count];
        for (int i = 0; i < blocks.Count; i++)
        {
            float maxR = blocks[i].Bounds.Right;
            float leftI = blocks[i].Bounds.Left;
            float tol = Math.Max(14f, blocks[i].FontSize * 1.0f);
            for (int j = 0; j < blocks.Count; j++)
            {
                if (!blocks[j].IsMultiColumnRow && MathF.Abs(blocks[j].Bounds.Left - leftI) <= tol)
                {
                    maxR = Math.Max(maxR, blocks[j].Bounds.Right);
                }
            }
            columnRight[i] = maxR;
        }

        for (int i = 1; i < blocks.Count; i++)
        {
            MutableBlock prev = blocks[i - 1];
            MutableBlock cur = blocks[i];
            if (cur.StartsParagraph || cur.SameRow || prev.IsMultiColumnRow || cur.IsMultiColumnRow)
            {
                continue;
            }

            // 1. Distinct text color (e.g. colored heading or subheading before white body text).
            bool colorChanged = ColorDistanceSquared(prev.Foreground, cur.Foreground) >= 55 * 55;

            // 2. Numbered or bulleted list item starts a new logical line (e.g. "1. Llama 4...", "• Item").
            bool startsListItem = StartsWithListMarker(cur.Text);

            // 3. Significant left-margin shift (indent/outdent) or a short standalone heading above a much wider line.
            float indentTol = Math.Max(10f, Math.Min(prev.FontSize, cur.FontSize) * 0.65f);
            bool marginShifted = MathF.Abs(cur.Bounds.Left - prev.Bounds.Left) >= indentTol;
            string prevTrimmed = prev.Text.TrimEnd();
            string curTrimmed = cur.Text.TrimStart();
            bool prevEndsOpen = prevTrimmed.Length > 0 &&
                (prevTrimmed[^1] is ',' or ';' or ':' or '-' or '–' or '—' or '(' or '«');
            bool shortHeadingAboveWideBody = prev.Bounds.Width < cur.Bounds.Width * 0.60f && !prevEndsOpen;

            // 4. Separate metadata/stats line starting with a digit or icon (e.g. "10 млн 3 дн. тому"
            // under a channel name "Дима Масленников", or a capitalized badge like "Автоматичний дубляж"
            // under "591 5 год тому") when the previous line does not end mid-phrase.
            bool prevStartsDigitOrSymbol = prevTrimmed.Length > 0 &&
                (char.IsDigit(prevTrimmed[0]) || prevTrimmed[0] is '▷' or '▶' or '★' or '☆');
            bool curStartsDigitOrSymbol = curTrimmed.Length > 0 &&
                (char.IsDigit(curTrimmed[0]) || curTrimmed[0] is '▷' or '▶' or '★' or '☆');
            int prevLastWordLen = GetLastWordLength(prevTrimmed);
            bool startsNumericMetadata = (curStartsDigitOrSymbol && !prevEndsOpen && prevLastWordLen > 3) ||
                (prevStartsDigitOrSymbol && !prevEndsOpen && curTrimmed.Length > 0 && char.IsUpper(curTrimmed[0]));

            // 5. Previous line ended well before the column right margin (next line's first word
            // would easily have fit on prev), indicating a hard line break rather than soft wrapping.
            bool hardLineBreak = false;
            if (!prevEndsOpen && curTrimmed.Length > 0 && prev.Bounds.Width > 0f && cur.Bounds.Width > 0f)
            {
                int firstWordLen = GetFirstWordLength(curTrimmed);
                float avgCharW = cur.Bounds.Width / Math.Max(1, curTrimmed.Length);
                float firstWordW = avgCharW * (firstWordLen + 1.5f);
                float spareRight = columnRight[i] - prev.Bounds.Right;
                bool prevEndsSentence = prevTrimmed.Length > 0 && prevTrimmed[^1] is '.' or '!' or '?' or '"' or '»' or '”';
                bool curStartsNewSentenceOrQuote = char.IsUpper(curTrimmed[0]) || curTrimmed[0] is '"' or '«' or '“';
                hardLineBreak = spareRight > firstWordW + (prev.FontSize * 0.6f) &&
                    (prevEndsSentence || curStartsDigitOrSymbol || (curStartsNewSentenceOrQuote && prevLastWordLen > 3));
            }

            if (colorChanged || startsListItem || marginShifted || shortHeadingAboveWideBody ||
                startsNumericMetadata || hardLineBreak)
            {
                cur.StartsParagraph = true;
            }
        }
    }

    private static int GetFirstWordLength(string trimmed)
    {
        int len = 0;
        while (len < trimmed.Length && !char.IsWhiteSpace(trimmed[len]))
        {
            len++;
        }
        return len;
    }

    private static int GetLastWordLength(string trimmed)
    {
        int end = trimmed.Length;
        while (end > 0 && char.IsPunctuation(trimmed[end - 1]))
        {
            end--;
        }
        int start = end;
        while (start > 0 && !char.IsWhiteSpace(trimmed[start - 1]))
        {
            start--;
        }
        return end - start;
    }

    private static bool StartsWithListMarker(string text)
    {
        ReadOnlySpan<char> trimmed = text.AsSpan().TrimStart();
        if (trimmed.Length < 2)
        {
            return false;
        }

        if (trimmed[0] is '•' or '▪' or '◦' or '‣' or '⁃' or '*' && (trimmed.Length == 1 || char.IsWhiteSpace(trimmed[1])))
        {
            return true;
        }

        if (trimmed[0] is '-' or '–' or '—' && char.IsWhiteSpace(trimmed[1]))
        {
            return true;
        }

        int digits = 0;
        while (digits < trimmed.Length && digits < 3 && char.IsAsciiDigit(trimmed[digits]))
        {
            digits++;
        }

        return digits > 0 && digits < trimmed.Length && trimmed[digits] is '.' or ')' &&
            (digits + 1 >= trimmed.Length || char.IsWhiteSpace(trimmed[digits + 1]));
    }

    private static bool IsAllCapsDisplayBlock(string text)
    {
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

        return letters >= 2 && (uppers / (float)letters) >= 0.85f;
    }

    private static void SetParagraphBackgrounds(List<MutableBlock> blocks, SKBitmap? bitmap)
    {
        int start = 0;
        while (start < blocks.Count)
        {
            int end = start + 1;
            while (end < blocks.Count && CanShareParagraphBackground(blocks[end - 1], blocks[end]))
            {
                end++;
            }

            SKRect paragraphBounds = blocks[start].Bounds;
            for (int i = start + 1; i < end; i++)
            {
                paragraphBounds.Union(blocks[i].Bounds);
            }

            Color[]? gradient = SampleParagraphBackgroundGradient(bitmap, blocks, start, end, paragraphBounds);
            if (gradient != null)
            {
                if (blocks.Skip(start).Take(end - start).Any(block => block.BackgroundGradient is not null))
                {
                    start = end;
                    continue;
                }

                Color sharedColor = AverageColor(gradient);
                bool useGradient = HasVisibleColorVariation(gradient);

                for (int i = start; i < end; i++)
                {
                    blocks[i].Background = sharedColor;
                    if (useGradient)
                    {
                        blocks[i].BackgroundGradient = gradient;
                        blocks[i].BackgroundGradientBounds = paragraphBounds;
                    }
                }
            }

            start = end;
        }
    }

    private static Color[]? SampleParagraphBackgroundGradient(
        SKBitmap? bitmap,
        List<MutableBlock> blocks,
        int start,
        int end,
        SKRect paragraphBounds)
    {
        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return null;
        }

        const int stopCount = 13;
        int x0 = Math.Clamp((int)MathF.Floor(paragraphBounds.Left) - 3, 0, bitmap.Width - 1);
        int x1 = Math.Clamp((int)MathF.Ceiling(paragraphBounds.Right) + 3, x0, bitmap.Width - 1);
        List<int> sampleRows = [];

        for (int i = start; i < end; i++)
        {
            SKRect bounds = blocks[i].Bounds;
            bool touchesAbove = i > start && bounds.Top <= blocks[i - 1].Bounds.Bottom + 6f;
            bool touchesBelow = i + 1 < end && blocks[i + 1].Bounds.Top <= bounds.Bottom + 6f;
            int top = Math.Clamp((int)MathF.Floor(bounds.Top) - 3, 0, bitmap.Height - 1);
            int bottom = Math.Clamp((int)MathF.Ceiling(bounds.Bottom) + 3, top, bitmap.Height - 1);
            for (int offset = 0; offset < 3; offset++)
            {
                if (!touchesAbove)
                {
                    sampleRows.Add(Math.Clamp(top + offset, 0, bitmap.Height - 1));
                }
                if (!touchesBelow)
                {
                    sampleRows.Add(Math.Clamp(bottom - offset, 0, bitmap.Height - 1));
                }
            }
        }

        if (sampleRows.Count == 0)
        {
            sampleRows.Add(Math.Clamp((int)MathF.Floor(paragraphBounds.Top), 0, bitmap.Height - 1));
            sampleRows.Add(Math.Clamp((int)MathF.Ceiling(paragraphBounds.Bottom), 0, bitmap.Height - 1));
        }

        int stopRadius = Math.Max(0, (x1 - x0) / (stopCount * 12));
        Color[] colors = new Color[stopCount];
        for (int stop = 0; stop < stopCount; stop++)
        {
            float t = stop / (float)(stopCount - 1);
            int centerX = (int)MathF.Round(x0 + ((x1 - x0) * t));
            List<byte> reds = [];
            List<byte> greens = [];
            List<byte> blues = [];

            for (int x = Math.Max(x0, centerX - stopRadius); x <= Math.Min(x1, centerX + stopRadius); x++)
            {
                foreach (int y in sampleRows)
                {
                    SKColor pixel = bitmap.GetPixel(x, y);
                    if (pixel.Alpha >= 200)
                    {
                        reds.Add(pixel.Red);
                        greens.Add(pixel.Green);
                        blues.Add(pixel.Blue);
                    }
                }
            }

            colors[stop] = reds.Count > 0
                ? Color.FromRgb(MedianByte(reds), MedianByte(greens), MedianByte(blues))
                : stop > 0 ? colors[stop - 1] : blocks[start].Background;
        }

        return colors;
    }

    private static Color[]? SampleTextRegionBackgroundGradient(
        SKBitmap? bitmap,
        IReadOnlyList<OCRTextRegion> regions,
        IReadOnlyList<SKPoint[]>? letterContours,
        out SKPoint? gradientStart,
        out SKPoint? gradientEnd)
    {
        gradientStart = null;
        gradientEnd = null;
        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return null;
        }

        if (letterContours is { Count: >= 4 })
        {
            SKPoint[] centers = letterContours.Select(contour =>
                new SKPoint(contour.Average(point => point.X), contour.Average(point => point.Y))).ToArray();
            if (centers.Length >= 4)
            {
                gradientStart = centers[0];
                gradientEnd = centers[^1];
                BackgroundPixelSample?[] positiveSide = new BackgroundPixelSample?[13];
                BackgroundPixelSample?[] negativeSide = new BackgroundPixelSample?[13];

                for (int stop = 0; stop < positiveSide.Length; stop++)
                {
                    double position = (stop / (double)(positiveSide.Length - 1)) * (centers.Length - 1);
                    int index = Math.Clamp((int)Math.Round(position), 0, centers.Length - 1);
                    int previous = Math.Max(0, index - 1);
                    int next = Math.Min(centers.Length - 1, index + 1);
                    SKPoint center = centers[index];
                    SKPoint tangent = NormalizePoint(new SKPoint(centers[next].X - centers[previous].X, centers[next].Y - centers[previous].Y));
                    SKPoint normal = new(-tangent.Y, tangent.X);
                    float halfThickness = GetContourHalfThickness(letterContours[index], center, normal);
                    float offset = Math.Max(4f, halfThickness + 2f);
                    positiveSide[stop] = SampleBackgroundPixel(bitmap,
                        new SKPoint(center.X + (normal.X * offset), center.Y + (normal.Y * offset)), tangent, normal);
                    negativeSide[stop] = SampleBackgroundPixel(bitmap,
                        new SKPoint(center.X - (normal.X * offset), center.Y - (normal.Y * offset)), tangent, normal);
                }

                return SelectSmootherBackgroundSide(positiveSide, negativeSide);
            }
        }

        if (regions.Count == 0 || regions[0].Points.Length < 4 || !TryGetTextRegionAxis(regions[0].Points, out TextRegionAxis axis))
        {
            return null;
        }

        gradientStart = axis.Start;
        gradientEnd = axis.End;
        BackgroundPixelSample?[] positive = new BackgroundPixelSample?[13];
        BackgroundPixelSample?[] negative = new BackgroundPixelSample?[13];
        SKPoint axisVector = NormalizePoint(new SKPoint(axis.End.X - axis.Start.X, axis.End.Y - axis.Start.Y));
        for (int stop = 0; stop < positive.Length; stop++)
        {
            float fraction = stop / (float)(positive.Length - 1);
            SKPoint center = new(
                axis.Start.X + ((axis.End.X - axis.Start.X) * fraction),
                axis.Start.Y + ((axis.End.Y - axis.Start.Y) * fraction));
            float offset = Math.Max(4f, axis.HalfThickness + 3f);
            positive[stop] = SampleBackgroundPixel(bitmap,
                new SKPoint(center.X + (axis.Normal.X * offset), center.Y + (axis.Normal.Y * offset)), axisVector, axis.Normal);
            negative[stop] = SampleBackgroundPixel(bitmap,
                new SKPoint(center.X - (axis.Normal.X * offset), center.Y - (axis.Normal.Y * offset)), axisVector, axis.Normal);
        }

        return SelectSmootherBackgroundSide(positive, negative);
    }

    private static float GetContourHalfThickness(IReadOnlyList<SKPoint> contour, SKPoint center, SKPoint normal)
    {
        float halfThickness = 0;
        foreach (SKPoint point in contour)
        {
            float dx = point.X - center.X;
            float dy = point.Y - center.Y;
            halfThickness = Math.Max(halfThickness, Math.Abs((dx * normal.X) + (dy * normal.Y)));
        }
        return halfThickness;
    }

    private static bool TryGetTextRegionAxis(IReadOnlyList<SKPoint> points, out TextRegionAxis axis)
    {
        axis = default;
        if (points.Count != 4)
        {
            return false;
        }

        SKPoint p0 = points[0], p1 = points[1], p2 = points[2], p3 = points[3];
        float topLength = PointDistance(p0, p1);
        float bottomLength = PointDistance(p3, p2);
        float leftLength = PointDistance(p0, p3);
        float rightLength = PointDistance(p1, p2);
        SKPoint start;
        SKPoint end;
        float halfThickness;

        if ((topLength + bottomLength) >= (leftLength + rightLength))
        {
            start = new SKPoint((p0.X + p3.X) * 0.5f, (p0.Y + p3.Y) * 0.5f);
            end = new SKPoint((p1.X + p2.X) * 0.5f, (p1.Y + p2.Y) * 0.5f);
            halfThickness = (leftLength + rightLength) * 0.25f;
        }
        else
        {
            start = new SKPoint((p0.X + p1.X) * 0.5f, (p0.Y + p1.Y) * 0.5f);
            end = new SKPoint((p3.X + p2.X) * 0.5f, (p3.Y + p2.Y) * 0.5f);
            halfThickness = (topLength + bottomLength) * 0.25f;
        }

        SKPoint tangent = NormalizePoint(new SKPoint(end.X - start.X, end.Y - start.Y));
        if (PointDistance(start, end) < 4f)
        {
            return false;
        }

        axis = new TextRegionAxis(start, end, new SKPoint(-tangent.Y, tangent.X), halfThickness);
        return true;
    }

    private static BackgroundPixelSample? SampleBackgroundPixel(SKBitmap bitmap, SKPoint center, SKPoint tangent, SKPoint normal)
    {
        List<Color> colors = new(25);
        for (int along = -2; along <= 2; along++)
        {
            for (int across = -2; across <= 2; across++)
            {
                int x = (int)MathF.Round(center.X + (tangent.X * along) + (normal.X * across));
                int y = (int)MathF.Round(center.Y + (tangent.Y * along) + (normal.Y * across));
                if ((uint)x >= (uint)bitmap.Width || (uint)y >= (uint)bitmap.Height)
                {
                    continue;
                }

                SKColor pixel = bitmap.GetPixel(x, y);
                if (pixel.Alpha >= 200)
                {
                    colors.Add(Color.FromRgb(pixel.Red, pixel.Green, pixel.Blue));
                }
            }
        }

        if (colors.Count == 0)
        {
            return null;
        }

        Color median = Color.FromRgb(
            MedianByte(colors.Select(color => color.R).ToList()),
            MedianByte(colors.Select(color => color.G).ToList()),
            MedianByte(colors.Select(color => color.B).ToList()));
        double variance = colors.Average(color => ColorDistanceSquared(color, median));
        return new BackgroundPixelSample(median, variance);
    }

    private static Color[]? SelectSmootherBackgroundSide(BackgroundPixelSample?[] positive, BackgroundPixelSample?[] negative)
    {
        Color[] colors = new Color[positive.Length];
        Color? previous = null;
        int valid = 0;
        for (int i = 0; i < colors.Length; i++)
        {
            BackgroundPixelSample? first = positive[i];
            BackgroundPixelSample? second = negative[i];
            if (first is BackgroundPixelSample firstSample && second is BackgroundPixelSample secondSample)
            {
                double firstScore = firstSample.TextureVariance + (previous is Color priorFirst
                    ? Math.Sqrt(ColorDistanceSquared(priorFirst, firstSample.Color)) * 4
                    : 0);
                double secondScore = secondSample.TextureVariance + (previous is Color priorSecond
                    ? Math.Sqrt(ColorDistanceSquared(priorSecond, secondSample.Color)) * 4
                    : 0);
                colors[i] = firstScore <= secondScore ? firstSample.Color : secondSample.Color;
            }
            else if (first is BackgroundPixelSample availablePositive)
            {
                colors[i] = availablePositive.Color;
            }
            else if (second is BackgroundPixelSample availableNegative)
            {
                colors[i] = availableNegative.Color;
            }
            else
            {
                colors[i] = i > 0 ? colors[i - 1] : default;
                continue;
            }

            previous = colors[i];
            valid++;
        }

        return valid >= 3 ? colors : null;
    }

    private static SKPoint NormalizePoint(SKPoint point)
    {
        float length = MathF.Sqrt((point.X * point.X) + (point.Y * point.Y));
        return length > 1e-5f ? new SKPoint(point.X / length, point.Y / length) : new SKPoint(1, 0);
    }

    private static float PointDistance(SKPoint first, SKPoint second)
    {
        float dx = second.X - first.X;
        float dy = second.Y - first.Y;
        return MathF.Sqrt((dx * dx) + (dy * dy));
    }

    private static OCRBackgroundPatch? BuildInpaintedBackgroundPatch(SKBitmap? bitmap, MutableBlock block)
    {
        if (bitmap == null || bitmap.Width < 8 || bitmap.Height < 8)
        {
            return null;
        }

        // Only use 2D pixel inpainting when the background actually varies (e.g. photo, anime art,
        // complex texture, or gradient). Flat solid UI backgrounds are already seamless with a solid brush.
        if (block.BackgroundGradient == null)
        {
            return null;
        }

        const int pad = 3;
        int x0 = Math.Clamp((int)MathF.Floor(block.Bounds.Left) - pad, 0, bitmap.Width - 1);
        int y0 = Math.Clamp((int)MathF.Floor(block.Bounds.Top) - pad, 0, bitmap.Height - 1);
        int x1 = Math.Clamp((int)MathF.Ceiling(block.Bounds.Right) + pad, x0, bitmap.Width - 1);
        int y1 = Math.Clamp((int)MathF.Ceiling(block.Bounds.Bottom) + pad, y0, bitmap.Height - 1);
        int w = x1 - x0 + 1;
        int h = y1 - y0 + 1;
        if (w < 6 || h < 6 || (long)w * h > 450_000)
        {
            return null;
        }

        bool isRotated = MathF.Abs(block.RotationAngle) >= 3f && block.SelectionPolygons is { Count: > 0 };
        SKColor[] src = new SKColor[w * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                src[row + x] = bitmap.GetPixel(x0 + x, y0 + y);
            }
        }

        Color fg = block.Foreground;
        Color? outline = block.OutlineColor;
        Color fallbackBg = block.Background;

        // Per-column local background estimate from the top and bottom border rows of the patch
        // so skin next to hair uses skin as localBg over skin, and hair as localBg over hair.
        SKColor[] colTopBg = new SKColor[w];
        SKColor[] colBotBg = new SKColor[w];
        for (int x = 0; x < w; x++)
        {
            colTopBg[x] = src[x];
            colBotBg[x] = src[((h - 1) * w) + x];
        }

        static int DistSq(SKColor a, Color b)
        {
            int dr = a.Red - b.R;
            int dg = a.Green - b.G;
            int db = a.Blue - b.B;
            return (dr * dr) + (dg * dg) + (db * db);
        }

        static int DistSqSk(SKColor a, SKColor b)
        {
            int dr = a.Red - b.Red;
            int dg = a.Green - b.Green;
            int db = a.Blue - b.Blue;
            return (dr * dr) + (dg * dg) + (db * db);
        }

        // Check whether the outer border of the patch is fairly uniform (e.g. a solid or smooth
        // gradient background like NOTEBOOK's lavender cover). When it is uniform, any high-contrast
        // pixel inside the text polygon (such as a 3D drop shadow or thick colored extrusion) is
        // part of the text effect and should also be erased.
        double borderVarSum = 0;
        int borderCount = 0;
        for (int x = 0; x < w; x += Math.Max(1, w / 32))
        {
            borderVarSum += DistSq(src[x], fallbackBg);
            borderVarSum += DistSq(src[((h - 1) * w) + x], fallbackBg);
            borderCount += 2;
        }
        bool hasUniformBorder = borderCount > 0 && (borderVarSum / borderCount) <= 35 * 35;

        bool[] mask = new bool[w * h];
        bool[] outlineMask = outline.HasValue ? new bool[w * h] : [];
        int maskedCount = 0;
        int innerLeft = Math.Max(0, (int)MathF.Floor(block.Bounds.Left) - x0);
        int innerTop = Math.Max(0, (int)MathF.Floor(block.Bounds.Top) - y0);
        int innerRight = Math.Min(w - 1, (int)MathF.Ceiling(block.Bounds.Right) - x0);
        int innerBottom = Math.Min(h - 1, (int)MathF.Ceiling(block.Bounds.Bottom) - y0);

        for (int y = innerTop; y <= innerBottom; y++)
        {
            int row = y * w;
            float vy = h > 1 ? y / (float)(h - 1) : 0.5f;
            for (int x = innerLeft; x <= innerRight; x++)
            {
                if (isRotated)
                {
                    SKPoint pt = new(x0 + x + 0.5f, y0 + y + 0.5f);
                    bool inside = false;
                    foreach (SKPoint[] poly in block.SelectionPolygons!)
                    {
                        if (poly.Length >= 3 && IsPointInsidePolygon(pt, poly))
                        {
                            inside = true;
                            break;
                        }
                    }
                    if (!inside)
                    {
                        continue;
                    }
                }

                SKColor px = src[row + x];
                SKColor localBg;
                if (isRotated)
                {
                    localBg = new SKColor(fallbackBg.R, fallbackBg.G, fallbackBg.B, 255);
                }
                else
                {
                    SKColor topC = colTopBg[x];
                    SKColor botC = colBotBg[x];
                    localBg = new(
                        (byte)Math.Round(topC.Red + ((botC.Red - topC.Red) * vy)),
                        (byte)Math.Round(topC.Green + ((botC.Green - topC.Green) * vy)),
                        (byte)Math.Round(topC.Blue + ((botC.Blue - topC.Blue) * vy)),
                        255);
                }

                int dFg = DistSq(px, fg);
                int dLocalBg = DistSqSk(px, localBg);
                int dFallbackBg = DistSq(px, fallbackBg);

                bool isText = (dLocalBg >= 24 * 24 && dFg <= dLocalBg * 1.10) ||
                    (dFallbackBg >= 36 * 36 && dFg <= 55 * 55) ||
                    (hasUniformBorder && dLocalBg >= 48 * 48 && dFallbackBg >= 48 * 48);

                if (outline is Color outCol)
                {
                    int dOut = DistSq(px, outCol);
                    bool isOutlinePx = (dLocalBg >= 24 * 24 && dOut <= Math.Min(36 * 36, (int)(dLocalBg * 0.65))) || dOut <= 34 * 34;
                    if (isOutlinePx)
                    {
                        outlineMask[row + x] = true;
                        isText = true;
                    }
                }

                if (isText)
                {
                    mask[row + x] = true;
                    maskedCount++;
                }
            }
        }

        // For outlined text, ignore foreground-colored pixels that have no outline pixel nearby
        // (e.g. a bright checkerboard or border outside a tilted banner that touches the text polygon).
        if (outline.HasValue && maskedCount > 0)
        {
            int reach = Math.Clamp((int)MathF.Ceiling(block.FontSize * 0.35f), 4, 14);
            int[] outlineRowPrefix = new int[(w + 1) * h];
            for (int y = 0; y < h; y++)
            {
                int mRow = y * w;
                int pRow = y * (w + 1);
                int run = 0;
                for (int x = 0; x < w; x++)
                {
                    if (outlineMask[mRow + x])
                    {
                        run++;
                    }
                    outlineRowPrefix[pRow + x + 1] = run;
                }
            }

            for (int y = innerTop; y <= innerBottom; y++)
            {
                int row = y * w;
                int yMin = Math.Max(0, y - reach);
                int yMax = Math.Min(h - 1, y + reach);
                for (int x = innerLeft; x <= innerRight; x++)
                {
                    int idx = row + x;
                    if (!mask[idx] || outlineMask[idx])
                    {
                        continue;
                    }

                    int xMin = Math.Max(0, x - reach);
                    int xMax = Math.Min(w - 1, x + reach);
                    bool nearOutline = false;
                    for (int ny = yMin; ny <= yMax; ny++)
                    {
                        int pRow = ny * (w + 1);
                        if (outlineRowPrefix[pRow + xMax + 1] - outlineRowPrefix[pRow + xMin] > 0)
                        {
                            nearOutline = true;
                            break;
                        }
                    }

                    if (!nearOutline)
                    {
                        mask[idx] = false;
                        maskedCount--;
                    }
                }
            }
        }

        // For non-outlined small/medium text with a drop shadow (e.g. white button labels with a gray
        // shadow where the shadow won fg), also mask adjacent high-contrast glyph fill pixels that
        // sit directly next to the detected stroke/shadow pixels.
        if (!isRotated && !outline.HasValue && block.FontSize < 34f && maskedCount > 0)
        {
            bool[] baseMask = (bool[])mask.Clone();
            int adjReach = 3;
            for (int y = innerTop; y <= innerBottom; y++)
            {
                int row = y * w;
                float vy = h > 1 ? y / (float)(h - 1) : 0.5f;
                int yMin = Math.Max(0, y - adjReach);
                int yMax = Math.Min(h - 1, y + adjReach);
                for (int x = innerLeft; x <= innerRight; x++)
                {
                    int idx = row + x;
                    if (mask[idx])
                    {
                        continue;
                    }

                    SKColor topC = colTopBg[x];
                    SKColor botC = colBotBg[x];
                    SKColor localBg = new(
                        (byte)Math.Round(topC.Red + ((botC.Red - topC.Red) * vy)),
                        (byte)Math.Round(topC.Green + ((botC.Green - topC.Green) * vy)),
                        (byte)Math.Round(topC.Blue + ((botC.Blue - topC.Blue) * vy)),
                        255);
                    if (DistSqSk(src[idx], localBg) < 28 * 28)
                    {
                        continue;
                    }

                    int xMin = Math.Max(0, x - adjReach);
                    int xMax = Math.Min(w - 1, x + adjReach);
                    bool nearMask = false;
                    for (int ny = yMin; ny <= yMax && !nearMask; ny++)
                    {
                        int nRow = ny * w;
                        for (int nx = xMin; nx <= xMax; nx++)
                        {
                            if (baseMask[nRow + nx])
                            {
                                nearMask = true;
                                break;
                            }
                        }
                    }

                    if (nearMask)
                    {
                        mask[idx] = true;
                        maskedCount++;
                    }
                }
            }
        }

        if (maskedCount == 0)
        {
            return null;
        }

        // Dilate the text mask by 2px (1px for small text) to cleanly erase anti-aliased fringe and thin shadows.
        int dilateRadius = Math.Min(w, h) < 28 ? 1 : 2;
        bool[] dilated = new bool[w * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                if (!mask[row + x]) continue;
                int dy0 = Math.Max(0, y - dilateRadius);
                int dy1 = Math.Min(h - 1, y + dilateRadius);
                int dx0 = Math.Max(0, x - dilateRadius);
                int dx1 = Math.Min(w - 1, x + dilateRadius);
                for (int ny = dy0; ny <= dy1; ny++)
                {
                    int nrow = ny * w;
                    for (int nx = dx0; nx <= dx1; nx++)
                    {
                        dilated[nrow + nx] = true;
                    }
                }
            }
        }

        int unmaskedTotal = 0;
        for (int i = 0; i < dilated.Length; i++)
        {
            if (!dilated[i]) unmaskedTotal++;
        }

        // 2D pixel inpainting works best when enough clean background surrounds the letter strokes.
        // Giant bold display titles with thick 3D shadows/outlines on busy photos (e.g. >45% covered)
        // leave colored shadows behind if inpainted; fall back to the smooth gradient brush for those.
        int minUnmaskedPercent = block.FontSize < 26f ? 28 : 45;
        if (unmaskedTotal < Math.Max(16, (w * h * minUnmaskedPercent) / 100) ||
            (!hasUniformBorder && block.FontSize >= 34f && block.OutlineColor == null))
        {
            return null;
        }

        // Pass 1: Initialize each masked pixel via inverse-square distance-weighted search in 8 directions.
        // Vertical neighbors (up/down) get higher weight so vertical details (hair strands, edges)
        // continue cleanly straight through the erased text line without smearing horizontally.
        float[] outR = new float[w * h];
        float[] outG = new float[w * h];
        float[] outB = new float[w * h];
        for (int i = 0; i < src.Length; i++)
        {
            outR[i] = src[i].Red;
            outG[i] = src[i].Green;
            outB[i] = src[i].Blue;
        }

        ReadOnlySpan<(int Dx, int Dy, float DirWeight)> dirs =
        [
            (0, -1, 1.8f), (0, 1, 1.8f),
            (-1, 0, 1.0f), (1, 0, 1.0f),
            (-1, -1, 0.9f), (1, -1, 0.9f),
            (-1, 1, 0.9f), (1, 1, 0.9f)
        ];
        int maxReach = Math.Clamp(Math.Max(h, 24), 16, 80);

        // Never use a border pixel that belongs to an adjacent line's text or outline
        // (e.g. a tall 'l' ascender from the line below) as a background anchor.
        bool IsCleanBackgroundAnchor(int nIdx)
        {
            if (dilated[nIdx])
            {
                return false;
            }

            SKColor c = src[nIdx];
            if (outline is Color outCol && DistSq(c, outCol) < 60 * 60 && DistSq(c, fallbackBg) >= 30 * 30)
            {
                return false;
            }

            if (DistSq(c, fg) < 45 * 45 && DistSq(c, fallbackBg) >= 45 * 45)
            {
                return false;
            }

            return true;
        }

        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int idx = row + x;
                if (!dilated[idx])
                {
                    continue;
                }

                float sumW = 0f, sumR = 0f, sumG = 0f, sumB = 0f;
                for (int d = 0; d < dirs.Length; d++)
                {
                    (int dx, int dy, float dirW) = dirs[d];
                    int nx = x + dx;
                    int ny = y + dy;
                    for (int step = 1; step <= maxReach && (uint)nx < (uint)w && (uint)ny < (uint)h; step++)
                    {
                        int nIdx = (ny * w) + nx;
                        if (IsCleanBackgroundAnchor(nIdx))
                        {
                            float dist = step * (dx != 0 && dy != 0 ? 1.414f : 1.0f);
                            float weight = dirW / (dist * dist);
                            sumW += weight;
                            sumR += src[nIdx].Red * weight;
                            sumG += src[nIdx].Green * weight;
                            sumB += src[nIdx].Blue * weight;
                            break;
                        }
                        nx += dx;
                        ny += dy;
                    }
                }

                if (sumW > 0f)
                {
                    outR[idx] = sumR / sumW;
                    outG[idx] = sumG / sumW;
                    outB[idx] = sumB / sumW;
                }
                else
                {
                    outR[idx] = fallbackBg.R;
                    outG[idx] = fallbackBg.G;
                    outB[idx] = fallbackBg.B;
                }
            }
        }

        // Pass 2: 3 iterations of 3x3 masked diffusion over ONLY the erased pixels for seamless blending.
        float[] tmpR = new float[w * h];
        float[] tmpG = new float[w * h];
        float[] tmpB = new float[w * h];
        for (int iter = 0; iter < 3; iter++)
        {
            Array.Copy(outR, tmpR, outR.Length);
            Array.Copy(outG, tmpG, outG.Length);
            Array.Copy(outB, tmpB, outB.Length);
            for (int y = 1; y < h - 1; y++)
            {
                int row = y * w;
                for (int x = 1; x < w - 1; x++)
                {
                    int idx = row + x;
                    if (!dilated[idx])
                    {
                        continue;
                    }

                    tmpR[idx] = (outR[idx - w] + outR[idx + w] + outR[idx - 1] + outR[idx + 1] + (outR[idx] * 2f)) / 6f;
                    tmpG[idx] = (outG[idx - w] + outG[idx + w] + outG[idx - 1] + outG[idx + 1] + (outG[idx] * 2f)) / 6f;
                    tmpB[idx] = (outB[idx - w] + outB[idx + w] + outB[idx - 1] + outB[idx + 1] + (outB[idx] * 2f)) / 6f;
                }
            }
            (outR, tmpR) = (tmpR, outR);
            (outG, tmpG) = (tmpG, outG);
            (outB, tmpB) = (tmpB, outB);
        }

        byte[] bgra = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            if (dilated[i])
            {
                bgra[o] = (byte)Math.Clamp((int)MathF.Round(outB[i]), 0, 255);
                bgra[o + 1] = (byte)Math.Clamp((int)MathF.Round(outG[i]), 0, 255);
                bgra[o + 2] = (byte)Math.Clamp((int)MathF.Round(outR[i]), 0, 255);
                bgra[o + 3] = 255;
            }
        }

        return new OCRBackgroundPatch(bgra, w, h, new SKRect(x0, y0, x1 + 1, y1 + 1));
    }

    private static Color AverageColor(IReadOnlyList<Color> colors)
    {
        long red = 0;
        long green = 0;
        long blue = 0;
        foreach (Color color in colors)
        {
            red += color.R;
            green += color.G;
            blue += color.B;
        }

        int count = Math.Max(1, colors.Count);
        return Color.FromRgb((byte)(red / count), (byte)(green / count), (byte)(blue / count));
    }

    private static bool HasVisibleColorVariation(IReadOnlyList<Color> colors)
    {
        if (colors.Count < 2)
        {
            return false;
        }

        Color first = colors[0];
        foreach (Color color in colors.Skip(1))
        {
            int red = color.R - first.R;
            int green = color.G - first.G;
            int blue = color.B - first.B;
            if ((red * red) + (green * green) + (blue * blue) >= 8 * 8)
            {
                return true;
            }
        }

        return false;
    }

    private static bool CanShareParagraphBackground(MutableBlock previous, MutableBlock current)
    {
        if (previous.IsMultiColumnRow || current.IsMultiColumnRow)
        {
            return false;
        }

        if (current.StartsParagraph && !current.SameRow)
        {
            return false;
        }

        float minFontSize = Math.Min(previous.FontSize, current.FontSize);
        if (minFontSize > 0f && Math.Max(previous.FontSize, current.FontSize) / minFontSize >= 1.6f)
        {
            return false;
        }

        float lineHeight = Math.Max(1f, Math.Min(previous.Bounds.Height, current.Bounds.Height));
        float verticalGap = current.Bounds.Top - previous.Bounds.Bottom;
        return verticalGap >= -lineHeight * 0.35f && verticalGap <= lineHeight * 2f;
    }

    public static string BuildTextFromBlocks(
        IReadOnlyList<OCRTranslationBlock> blocks,
        IReadOnlyList<string> translatedSegments,
        bool singleLine,
        bool separateParagraphs)
    {
        if (blocks.Count == 0)
        {
            return string.Empty;
        }

        if (singleLine)
        {
            StringBuilder single = new();
            for (int i = 0; i < blocks.Count; i++)
            {
                string seg = NormalizeRepeatedDashes((i < translatedSegments.Count ? translatedSegments[i] : blocks[i].OriginalText).Trim());
                if (seg.Length == 0)
                {
                    continue;
                }

                if (single.Length > 0 && !IsCjkOrFullwidth(single[^1]) && !IsCjkOrFullwidth(seg[0]))
                {
                    single.Append(' ');
                }
                single.Append(seg);
            }
            return single.ToString();
        }

        StringBuilder sb = new();
        int previousBlockIndex = -1;
        for (int i = 0; i < blocks.Count; i++)
        {
            string seg = NormalizeRepeatedDashes((i < translatedSegments.Count ? translatedSegments[i] : blocks[i].OriginalText).Trim());
            if (seg.Length == 0)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                if (IsSameVisualRowForTextOutput(blocks[previousBlockIndex], blocks[i]))
                {
                    sb.Append(' ');
                }
                else
                {
                    sb.Append(Environment.NewLine);
                    if (separateParagraphs && blocks[i].StartsParagraph)
                    {
                        sb.Append(Environment.NewLine);
                    }
                }
            }

            sb.Append(seg);
            previousBlockIndex = i;
        }

        return sb.ToString();
    }

    private static bool IsSameVisualRowForTextOutput(OCRTranslationBlock previous, OCRTranslationBlock current)
    {
        if (!current.SameVisualRowAsPrevious)
        {
            return false;
        }

        if (previous.RotationFitBounds is not SKRect previousBounds || current.RotationFitBounds is not SKRect currentBounds)
        {
            return true;
        }

        float angle = previous.RotationAngle +
            (NormalizeTextAngle(current.RotationAngle - previous.RotationAngle) * 0.5f);
        if (MathF.Abs(NormalizeTextAngle(current.RotationAngle - previous.RotationAngle)) > 6f)
        {
            return false;
        }

        float radians = angle * (MathF.PI / 180f);
        SKPoint normal = new(-MathF.Sin(radians), MathF.Cos(radians));
        float centerDistance = MathF.Abs(
            ((currentBounds.MidX - previousBounds.MidX) * normal.X) +
            ((currentBounds.MidY - previousBounds.MidY) * normal.Y));
        float sameRowTolerance = Math.Max(3f, Math.Min(previousBounds.Height, currentBounds.Height) * 0.45f);
        return centerDistance <= sameRowTolerance;
    }

    public static string NormalizeRepeatedDashes(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        StringBuilder normalized = new(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char current = text[i];
            if (current is not ('—' or '–'))
            {
                normalized.Append(current);
                continue;
            }

            normalized.Append(current);
            while (true)
            {
                int next = i + 1;
                while (next < text.Length && text[next] is ' ' or '\t')
                {
                    next++;
                }

                if (next >= text.Length || text[next] is not ('—' or '–'))
                {
                    break;
                }

                i = next;
            }
        }

        return normalized.ToString();
    }

    private static bool IsLastContinuationAfterDash(OCRResult result, int lineIndex)
    {
        if (lineIndex != result.Lines.Count - 1 || lineIndex <= 0)
        {
            return false;
        }

        string previousText = result.Lines[lineIndex - 1].Text.TrimEnd();
        return previousText.EndsWith('—') || previousText.EndsWith('–') || previousText.EndsWith('-');
    }

    public static bool IsRightToLeftLanguage(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        string norm = code.Trim().ToLowerInvariant();
        return norm is "ar" or "he" or "fa" or "ur" or "yi" or "ps";
    }

    public static bool IsVerticalWritingLanguage(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        string language = code.Trim().Split('-', '_')[0].ToLowerInvariant();
        return language is "ja" or "zh";
    }

    public static float GetTranslationFontScale(string sourceText, string translatedText)
    {
        float sourceFullHeightRatio = GetFullHeightGlyphRatio(sourceText);
        float translatedFullHeightRatio = GetFullHeightGlyphRatio(translatedText);

        // Full-height CJK glyphs occupy more of their em square than alphabetic glyphs.
        // Shrink cross-script replacements regardless of whether the source was vertical.
        return sourceFullHeightRatio >= 0.5f && translatedFullHeightRatio < 0.5f ? 0.75f : 1f;
    }

    private static float GetFullHeightGlyphRatio(string text)
    {
        int glyphCount = 0;
        int fullHeightGlyphCount = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (!Rune.IsLetterOrDigit(rune))
            {
                continue;
            }

            glyphCount++;
            if (IsFullHeightGlyph(rune.Value))
            {
                fullHeightGlyphCount++;
            }
        }

        return glyphCount > 0 ? fullHeightGlyphCount / (float)glyphCount : 0f;
    }

    private static List<(SKRect Bounds, string Text, float FontSize, bool StartsParagraph, bool SameRow, bool MultiCol, IReadOnlyList<OCRTextRegion> Regions)> BuildVerticalRawBlocks(OCRResult result)
    {
        List<(SKRect, string, float, bool, bool, bool, IReadOnlyList<OCRTextRegion>)> blocks = new(result.Lines.Count);
        foreach (OCRTextLine line in result.Lines)
        {
            // Keep each OCR column as its own translation segment so it stays aligned after page rotation.
            blocks.Add((line.Bounds, line.Text, Math.Max(1f, line.Height * 0.72f), line.StartsParagraph, false, false,
                line.Regions ?? []));
        }
        return blocks;
    }
    private static List<(SKRect Bounds, string Text, float FontSize, bool StartsParagraph, bool SameRow, bool MultiCol, IReadOnlyList<OCRTextRegion> Regions)> MergeWrappedRows(
        List<(SKRect Bounds, string Text, float FontSize, bool StartsParagraph, bool SameRow, bool MultiCol, IReadOnlyList<OCRTextRegion> Regions)> rows)
    {
        if (rows.Count < 2)
        {
            return rows;
        }

        List<(SKRect Bounds, string Text, float FontSize, bool StartsParagraph, bool SameRow, bool MultiCol, IReadOnlyList<OCRTextRegion> Regions)> merged = new(rows.Count);
        foreach (var row in rows)
        {
            if (merged.Count == 0)
            {
                merged.Add(row);
                continue;
            }

            var previous = merged[^1];
            float lineHeight = Math.Max(1f, Math.Min(previous.Bounds.Height, row.Bounds.Height));
            float verticalGap = row.Bounds.Top - previous.Bounds.Bottom;
            bool sameIndent = MathF.Abs(row.Bounds.Left - previous.Bounds.Left) <= Math.Max(14f, lineHeight * 1.2f);
            bool similarSize = Math.Max(previous.FontSize, row.FontSize) <= Math.Min(previous.FontSize, row.FontSize) * 1.45f;
            bool isWrappedContinuation = !row.StartsParagraph && !previous.MultiCol && !row.MultiCol && sameIndent && similarSize &&
                verticalGap >= -lineHeight * 0.25f && verticalGap <= lineHeight * 0.75f;
            if (!isWrappedContinuation)
            {
                merged.Add(row);
                continue;
            }

            SKRect bounds = previous.Bounds;
            bounds.Union(row.Bounds);
            string separator = previous.Text.Length > 0 && row.Text.Length > 0 &&
                !IsCjkOrFullwidth(previous.Text[^1]) && !IsCjkOrFullwidth(row.Text[0]) ? " " : string.Empty;
            IReadOnlyList<OCRTextRegion> regions = [.. previous.Regions, .. row.Regions];
            merged[^1] = (bounds, previous.Text + separator + row.Text, Math.Min(previous.FontSize, row.FontSize),
                previous.StartsParagraph, previous.SameRow, false, regions);
        }

        return merged;
    }

    private static List<(SKRect Bounds, string Text, float FontSize, bool StartsParagraph, bool SameRow, bool MultiCol, IReadOnlyList<OCRTextRegion> Regions)> BuildHorizontalRawBlocks(
        OCRResult result,
        SKBitmap? sourceBitmap)
    {
        List<List<OCRTextRegion>> regionsPerLine = new(result.Lines.Count);
        List<float> lineHeights = new(result.Lines.Count);

        foreach (OCRTextLine line in result.Lines)
        {
            List<OCRTextRegion> lineRegions = line.Regions is { Count: > 0 }
                ? [.. line.Regions.OrderBy(r => r.Bounds.Left)]
                : [
                    .. result.Regions
                        .Where(r => r.Bounds.MidY >= line.Bounds.Top - 2f && r.Bounds.MidY <= line.Bounds.Bottom + 2f &&
                                    r.Bounds.Left >= line.Bounds.Left - 4f && r.Bounds.Right <= line.Bounds.Right + 4f)
                        .OrderBy(r => r.Bounds.Left)
                ];

            regionsPerLine.Add(lineRegions);
            bool isCurved = line.Regions?.Any(region => region.IsCurved) == true;
            lineHeights.Add(isCurved
                ? EstimateVisualLineHeight(line.Bounds, line.Text, true)
                : Math.Max(1f, line.Height));
        }

        float medianH = lineHeights.Count > 0 ? MedianFloat(lineHeights) : 16f;
        List<float> columnLefts = DiscoverMultiLineColumnLefts(regionsPerLine, medianH);

        List<(SKRect, string, float, bool, bool, bool, IReadOnlyList<OCRTextRegion>)> blocks = [];

        for (int lineIdx = 0; lineIdx < result.Lines.Count; lineIdx++)
        {
            OCRTextLine line = result.Lines[lineIdx];
            List<OCRTextRegion> lineRegions = regionsPerLine[lineIdx];
            float fallbackH = lineHeights[lineIdx];
            if (lineRegions.Count <= 1)
            {
                SKRect bounds = ExpandRightEdgeToIncludeTrailingInk(sourceBitmap, line.Bounds, fallbackH);
                bounds = ExtendForTrailingDash(sourceBitmap, bounds, fallbackH, line.Text);
                bool startsParagraph = line.StartsParagraph || IsLastContinuationAfterDash(result, lineIdx);
                blocks.Add((bounds, line.Text, Math.Max(1f, fallbackH * 0.85f), startsParagraph, false, false, lineRegions));
                continue;
            }

            List<List<OCRTextRegion>> columnSlices = [[lineRegions[0]]];
            // Adjacent regions already separated by the detector or column splitter only need a modest gutter
            // (or alignment with a discovered table column edge) to stay distinct columns in the overlay.
            float gapThreshold = Math.Max(4f, line.Height * 0.28f);
            float colTol = Math.Max(8f, line.Height * 0.55f);

            for (int i = 1; i < lineRegions.Count; i++)
            {
                OCRTextRegion prev = columnSlices[^1][^1];
                OCRTextRegion curr = lineRegions[i];
                float gap = curr.Bounds.Left - prev.Bounds.Right;
                bool alignedColumnEdge = gap >= 2f && IsNearAnyColumnLeft(curr.Bounds.Left, columnLefts, colTol);

                if (gap > gapThreshold || alignedColumnEdge)
                {
                    columnSlices.Add([curr]);
                }
                else
                {
                    columnSlices[^1].Add(curr);
                }
            }

            bool multiColumn = columnSlices.Count > 1;
            for (int c = 0; c < columnSlices.Count; c++)
            {
                List<OCRTextRegion> slice = columnSlices[c];
                List<List<OCRTextRegion>> styleSlices = SplitByForegroundColor(slice, sourceBitmap);
                for (int styleIndex = 0; styleIndex < styleSlices.Count; styleIndex++)
                {
                    List<OCRTextRegion> styleSlice = styleSlices[styleIndex];
                    SKRect sliceBounds = styleSlice[0].Bounds;
                    for (int j = 1; j < styleSlice.Count; j++)
                    {
                        sliceBounds.Union(styleSlice[j].Bounds);
                    }

                    bool isTrailingSlice = c == columnSlices.Count - 1 && styleIndex == styleSlices.Count - 1 &&
                        MathF.Abs(sliceBounds.Right - line.Bounds.Right) <= Math.Max(1f, fallbackH * 0.15f);
                    if (isTrailingSlice)
                    {
                        sliceBounds = ExpandRightEdgeToIncludeTrailingInk(sourceBitmap, sliceBounds, fallbackH);
                        sliceBounds = ExtendForTrailingDash(sourceBitmap, sliceBounds, fallbackH, line.Text);
                    }

                    string sliceText = string.Join(" ", styleSlice.Select(r => r.Text));
                    bool isFirstSliceInRow = c == 0 && styleIndex == 0;
                    blocks.Add((
                        sliceBounds,
                        sliceText,
                        Math.Max(1f, fallbackH * 0.85f),
                        isFirstSliceInRow && (line.StartsParagraph || IsLastContinuationAfterDash(result, lineIdx)),
                        !isFirstSliceInRow,
                        multiColumn,
                        styleSlice));
                }
            }
        }

        return blocks;
    }

    private static float EstimateVisualLineHeight(SKRect bounds, string text, bool isCurved)
    {
        float detectedHeight = Math.Max(1f, bounds.Height);
        if (!isCurved || text.Length < 8 || bounds.Width < detectedHeight * 1.3f || detectedHeight < bounds.Width * 0.28f)
        {
            return detectedHeight;
        }

        // Curved OCR crops are unwarped for recognition, but their source-space box spans
        // the whole arc. Estimate glyph size from the arc width and character count so it
        // does not turn into an oversized overlay based on the empty space inside the arc.
        int glyphCount = text.EnumerateRunes().Count(rune => !Rune.IsWhiteSpace(rune));
        float estimatedGlyphWidth = bounds.Width / Math.Max(1f, glyphCount * 0.62f);
        return Math.Clamp(estimatedGlyphWidth, 8f, detectedHeight * 0.35f);
    }

    private static float EstimateCurvedOrRotatedFontSize(
        IReadOnlyList<SKPoint[]>? letterContours,
        string text,
        float fallbackFontSize)
    {
        if (letterContours is not { Count: >= 4 } || letterContours.Any(contour => contour.Length < 4))
        {
            return Math.Max(1f, fallbackFontSize);
        }

        bool[] isWhitespace = new bool[letterContours.Count];
        TextElementEnumerator elements = StringInfo.GetTextElementEnumerator(text);
        for (int i = 0; i < isWhitespace.Length && elements.MoveNext(); i++)
        {
            isWhitespace[i] = string.IsNullOrWhiteSpace(elements.GetTextElement());
        }

        SKPoint[] centers = letterContours
            .Select(contour => new SKPoint(contour.Average(point => point.X), contour.Average(point => point.Y)))
            .ToArray();
        List<float> halfHeights = new(centers.Length);
        for (int i = 0; i < centers.Length; i++)
        {
            if (isWhitespace[i])
            {
                continue;
            }

            SKPoint previous = centers[Math.Max(0, i - 1)];
            SKPoint next = centers[Math.Min(centers.Length - 1, i + 1)];
            SKPoint tangent = NormalizePoint(new SKPoint(next.X - previous.X, next.Y - previous.Y));
            SKPoint normal = new(-tangent.Y, tangent.X);
            float halfHeight = GetContourHalfThickness(letterContours[i], centers[i], normal);

            // The OCR letter masks include padding used for hit testing. Match the curved
            // overlay ribbon's correction so the inferred font tracks the source glyphs.
            halfHeights.Add(Math.Max(2f, halfHeight - 12f + 2.5f));
        }

        if (halfHeights.Count < 2)
        {
            return Math.Max(1f, fallbackFontSize);
        }

        halfHeights.Sort();
        int upperIndex = Math.Clamp((int)Math.Ceiling(halfHeights.Count * 0.90) - 1, 0, halfHeights.Count - 1);
        float uniformHalfHeight = Math.Max(halfHeights[halfHeights.Count / 2], halfHeights[upperIndex]) + 4f;
        return Math.Clamp(uniformHalfHeight * 2f, 8f, 256f);
    }

    private static float EstimateHorizontalFontSize(
        SKBitmap? bitmap,
        SKRect bounds,
        float fallbackFontSize,
        Color background,
        Color foreground,
        Color? outline,
        string text)
    {
        bool hasFgContrast = ColorDistanceSquared(background, foreground) >= 80 * 80;
        bool hasOutlineContrast = outline.HasValue && ColorDistanceSquared(background, outline.Value) >= 80 * 80;
        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0 || bounds.Width < 4f || bounds.Height < 4f ||
            (!hasFgContrast && !hasOutlineContrast))
        {
            return Math.Max(1f, fallbackFontSize * 0.85f);
        }

        bool measureByOutlineOnly = !hasFgContrast && hasOutlineContrast;
        Color inkTarget = measureByOutlineOnly ? outline!.Value : foreground;

        int x0 = Math.Clamp((int)MathF.Floor(bounds.Left), 0, bitmap.Width - 1);
        int y0 = Math.Clamp((int)MathF.Floor(bounds.Top), 0, bitmap.Height - 1);
        int x1 = Math.Clamp((int)MathF.Ceiling(bounds.Right), x0, bitmap.Width - 1);
        int y1 = Math.Clamp((int)MathF.Ceiling(bounds.Bottom), y0, bitmap.Height - 1);
        int width = x1 - x0 + 1;
        int height = y1 - y0 + 1;
        int stepX = Math.Max(1, (width + 511) / 512);
        int[] rowInkCounts = new int[height];
        int maxRowInk = 0;

        for (int y = y0; y <= y1; y++)
        {
            int rowInk = 0;
            for (int x = x0; x <= x1; x += stepX)
            {
                SKColor pixel = bitmap.GetPixel(x, y);
                if (pixel.Alpha < 200)
                {
                    continue;
                }
                int bgR = pixel.Red - background.R;
                int bgG = pixel.Green - background.G;
                int bgB = pixel.Blue - background.B;
                int bgDistance = (bgR * bgR) + (bgG * bgG) + (bgB * bgB);
                int fgR = pixel.Red - inkTarget.R;
                int fgG = pixel.Green - inkTarget.G;
                int fgB = pixel.Blue - inkTarget.B;
                int fgDistance = (fgR * fgR) + (fgG * fgG) + (fgB * fgB);

                if (bgDistance >= 80 * 80 && fgDistance * 100 <= bgDistance * 60)
                {
                    rowInk++;
                }
            }

            rowInkCounts[y - y0] = rowInk;
            maxRowInk = Math.Max(maxRowInk, rowInk);
        }

        if (maxRowInk < 2)
        {
            return Math.Max(1f, fallbackFontSize * 0.85f);
        }

        int glyphCount = 0;
        int fullHeightGlyphCount = 0;
        int uppercaseCount = 0;
        int letterCount = 0;
        int digitCount = 0;
        int tallGlyphCount = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (!Rune.IsLetterOrDigit(rune))
            {
                continue;
            }

            glyphCount++;
            if (IsFullHeightGlyph(rune.Value))
            {
                fullHeightGlyphCount++;
            }
            if (Rune.IsDigit(rune))
            {
                digitCount++;
            }
            if (Rune.IsUpper(rune) || Rune.IsDigit(rune) || IsTallAscenderGlyph(rune.Value))
            {
                tallGlyphCount++;
            }
            if (Rune.IsLetter(rune))
            {
                letterCount++;
                if (Rune.IsUpper(rune))
                {
                    uppercaseCount++;
                }
            }
        }

        float fullHeightRatio = glyphCount > 0 ? fullHeightGlyphCount / (float)glyphCount : 0f;
        bool isAllCapsText = fullHeightRatio < 0.5f && letterCount >= 2 && (uppercaseCount / (float)letterCount) >= 0.85f;
        bool isTallDominant = fullHeightRatio < 0.5f && !isAllCapsText && glyphCount >= 3 &&
            ((tallGlyphCount / (float)glyphCount) >= 0.45f ||
             (digitCount >= 3 && (tallGlyphCount / (float)glyphCount) >= 0.35f));
        // For mixed-case / lowercase text, ascenders and descenders occupy ~20-35% of the line width,
        // whereas the x-height body spans ~70-100%. Using a 0.50 peak threshold isolates the consistent
        // x-height band regardless of stroke thickness or how many tall letters appear on the line.
        float thresholdRatio = (fullHeightRatio >= 0.5f || isAllCapsText) ? 0.2f : (outline.HasValue ? 0.5f : 0.38f);
        int rowThreshold = Math.Max(2, (int)MathF.Ceiling(maxRowInk * thresholdRatio));
        int firstInkRow = -1;
        int lastInkRow = -1;
        for (int row = 0; row < rowInkCounts.Length; row++)
        {
            if (rowInkCounts[row] >= rowThreshold)
            {
                firstInkRow = firstInkRow < 0 ? row : firstInkRow;
                lastInkRow = row;
            }
        }

        if (firstInkRow < 0)
        {
            return Math.Max(1f, fallbackFontSize * 0.85f);
        }

        float glyphInkHeight = lastInkRow - firstInkRow + 1;
        if (glyphInkHeight < bounds.Height * 0.25f)
        {
            return Math.Max(1f, fallbackFontSize * 0.85f);
        }
        if (measureByOutlineOnly)
        {
            // Outline pixels wrap the outside of each glyph stroke proportionally to glyph scale.
            glyphInkHeight = MathF.Max(1f, glyphInkHeight * 0.72f);
        }

        bool isAllCapsDisplay = isAllCapsText && glyphInkHeight >= bounds.Height * 0.65f;
        bool isAllLowercase = fullHeightRatio < 0.5f && letterCount >= 3 && uppercaseCount == 0 && digitCount == 0;
        // Avalonia's font size is not the same as the visible glyph height. Calibrate the
        // estimate against the source ink height: ALL-CAPS display titles have cap height
        // ~0.72 * FontSize, while all-lowercase words have x-height ~0.50 * FontSize.
        float fontScale = fullHeightRatio >= 0.5f ? 1.1f :
            isAllCapsDisplay ? 1.22f :
            isTallDominant ? 1.38f :
            isAllLowercase ? 1.90f : 1.75f;
        float sourceFontSize = fallbackFontSize / 0.85f;
        float minFontSize = Math.Max(1f, sourceFontSize * 0.4f);
        float maxFontSize = Math.Max(minFontSize, sourceFontSize * (fullHeightRatio >= 0.5f ? 1.05f :
            isAllCapsDisplay ? 1.03f :
            isAllLowercase ? 1.28f : 1.02f));
        return Math.Clamp(glyphInkHeight * fontScale, minFontSize, maxFontSize);
    }

    private static SKRect ExpandRightEdgeToIncludeTrailingInk(SKBitmap? bitmap, SKRect bounds, float lineHeight)
    {
        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0 || bounds.IsEmpty)
        {
            return bounds;
        }

        int startX = Math.Clamp((int)MathF.Ceiling(bounds.Right), 0, bitmap.Width - 1);
        int scanTop = Math.Clamp((int)MathF.Floor(bounds.Top) - 1, 0, bitmap.Height - 1);
        int scanBottom = Math.Clamp((int)MathF.Ceiling(bounds.Bottom) + 1, scanTop, bitmap.Height - 1);
        if (startX >= bitmap.Width - 1 || scanBottom <= scanTop)
        {
            return bounds;
        }

        int backgroundTop = Math.Clamp((int)MathF.Floor(bounds.Top) - 2, 0, bitmap.Height - 1);
        int backgroundTopInner = Math.Clamp(backgroundTop + 1, 0, bitmap.Height - 1);
        int backgroundBottom = Math.Clamp((int)MathF.Ceiling(bounds.Bottom) + 2, 0, bitmap.Height - 1);
        int backgroundBottomInner = Math.Clamp(backgroundBottom - 1, 0, bitmap.Height - 1);
        int maxExtension = Math.Max(4, (int)MathF.Ceiling(lineHeight * 1.25f));
        int maxX = Math.Min(bitmap.Width - 1, startX + maxExtension - 1);
        // OCR can stop before a separated trailing dash. Allow a punctuation-sized gap,
        // while keeping the scan bounded to the immediate end of this text row.
        int maxBlankColumns = Math.Max(3, (int)MathF.Ceiling(lineHeight * 0.8f));
        int minInkPixels = Math.Max(2, (int)MathF.Ceiling(lineHeight * 0.06f));
        int lastInkX = -1;
        int blankColumns = 0;

        for (int x = startX; x <= maxX; x++)
        {
            SKColor bgTop = bitmap.GetPixel(x, backgroundTop);
            SKColor bgTopInner = bitmap.GetPixel(x, backgroundTopInner);
            SKColor bgBottomInner = bitmap.GetPixel(x, backgroundBottomInner);
            SKColor bgBottom = bitmap.GetPixel(x, backgroundBottom);
            Color background = Color.FromRgb(
                (byte)((bgTop.Red + bgTopInner.Red + bgBottomInner.Red + bgBottom.Red) / 4),
                (byte)((bgTop.Green + bgTopInner.Green + bgBottomInner.Green + bgBottom.Green) / 4),
                (byte)((bgTop.Blue + bgTopInner.Blue + bgBottomInner.Blue + bgBottom.Blue) / 4));

            int inkPixels = 0;
            for (int y = scanTop; y <= scanBottom; y++)
            {
                SKColor pixel = bitmap.GetPixel(x, y);
                Color color = Color.FromRgb(pixel.Red, pixel.Green, pixel.Blue);
                int red = pixel.Red - background.R;
                int green = pixel.Green - background.G;
                int blue = pixel.Blue - background.B;
                if ((red * red) + (green * green) + (blue * blue) >= 24 * 24 && ContrastRatio(background, color) >= 1.6)
                {
                    inkPixels++;
                }
            }

            if (inkPixels >= minInkPixels)
            {
                lastInkX = x;
                blankColumns = 0;
            }
            else if (++blankColumns > maxBlankColumns)
            {
                break;
            }
        }

        if (lastInkX < startX)
        {
            return bounds;
        }

        return new SKRect(bounds.Left, bounds.Top, Math.Max(bounds.Right, lastInkX + 1), bounds.Bottom);
    }

    private static SKRect ExtendForTrailingDash(SKBitmap? bitmap, SKRect bounds, float lineHeight, string text)
    {
        if (bitmap == null || bitmap.Width <= 0 || bounds.IsEmpty)
        {
            return bounds;
        }

        string trimmedText = text.TrimEnd();
        if (trimmedText.Length == 0 || trimmedText[^1] is not ('—' or '–' or '-'))
        {
            return bounds;
        }

        float maxRight = Math.Min(bitmap.Width, bounds.Right + Math.Max(3f, lineHeight * 0.9f));
        return new SKRect(bounds.Left, bounds.Top, Math.Max(bounds.Right, maxRight), bounds.Bottom);
    }

    private static List<List<OCRTextRegion>> SplitByForegroundColor(List<OCRTextRegion> regions, SKBitmap? bitmap)
    {
        if (regions.Count < 2 || bitmap == null)
        {
            return [regions];
        }

        List<(OCRTextRegion Region, Color Foreground, bool Reliable)> samples = new(regions.Count);
        foreach (OCRTextRegion region in regions)
        {
            (Color background, Color foreground, _) = SampleColors(bitmap, region.Bounds);
            samples.Add((region, foreground, ContrastRatio(background, foreground) >= 1.8));
        }

        List<List<OCRTextRegion>> slices = [[samples[0].Region]];
        long red = samples[0].Foreground.R;
        long green = samples[0].Foreground.G;
        long blue = samples[0].Foreground.B;
        int colorCount = 1;
        Color currentColor = samples[0].Foreground;

        for (int i = 1; i < samples.Count; i++)
        {
            var current = samples[i];
            bool hasText = current.Region.Text.EnumerateRunes().Any(Rune.IsLetterOrDigit);
            bool colorChanged = samples[i - 1].Reliable && current.Reliable &&
                ColorDistanceSquared(currentColor, current.Foreground) >= 55 * 55;
            bool nextConfirmsChange = i + 1 < samples.Count && samples[i + 1].Reliable && current.Reliable &&
                ColorDistanceSquared(current.Foreground, samples[i + 1].Foreground) <= 38 * 38;

            if (hasText && colorChanged && (nextConfirmsChange || i == samples.Count - 1))
            {
                slices.Add([current.Region]);
                red = current.Foreground.R;
                green = current.Foreground.G;
                blue = current.Foreground.B;
                colorCount = 1;
                currentColor = current.Foreground;
                continue;
            }

            slices[^1].Add(current.Region);
            red += current.Foreground.R;
            green += current.Foreground.G;
            blue += current.Foreground.B;
            colorCount++;
            currentColor = Color.FromRgb((byte)(red / colorCount), (byte)(green / colorCount), (byte)(blue / colorCount));
        }

        return slices;
    }

    private static List<float> DiscoverMultiLineColumnLefts(List<List<OCRTextRegion>> regionsPerLine, float medianH)
    {
        float minGap = Math.Max(4f, medianH * 0.28f);
        List<float> candidates = [];

        foreach (List<OCRTextRegion> lineRegions in regionsPerLine)
        {
            if (lineRegions.Count < 2)
            {
                continue;
            }

            for (int i = 1; i < lineRegions.Count; i++)
            {
                if (lineRegions[i].Bounds.Left - lineRegions[i - 1].Bounds.Right >= minGap)
                {
                    candidates.Add(lineRegions[i].Bounds.Left);
                }
            }
        }

        if (candidates.Count < 2)
        {
            return [];
        }

        candidates.Sort();
        float clusterTol = Math.Max(8f, medianH * 0.55f);
        List<float> confirmed = [];
        int start = 0;
        while (start < candidates.Count)
        {
            int end = start + 1;
            while (end < candidates.Count && candidates[end] - candidates[start] <= clusterTol)
            {
                end++;
            }

            if (end - start >= 2)
            {
                confirmed.Add(candidates[start + ((end - start) / 2)]);
            }

            start = end;
        }

        return confirmed;
    }

    private static bool IsNearAnyColumnLeft(float x, List<float> columnLefts, float tol)
    {
        foreach (float colLeft in columnLefts)
        {
            if (MathF.Abs(x - colLeft) <= tol)
            {
                return true;
            }
        }

        return false;
    }

    private static float MedianFloat(List<float> values)
    {
        if (values.Count == 0)
        {
            return 0f;
        }
        List<float> sorted = [.. values];
        sorted.Sort();
        return sorted[sorted.Count / 2];
    }

    private static TextAlignment[] DetectAlignments(List<MutableBlock> blocks, float imageWidth, bool isRtlTarget)
    {
        TextAlignment defaultAlign = isRtlTarget ? TextAlignment.Right : TextAlignment.Left;
        TextAlignment[] alignments = new TextAlignment[blocks.Count];
        Array.Fill(alignments, defaultAlign);

        for (int i = 0; i < blocks.Count; i++)
        {
            MutableBlock b = blocks[i];
            if (b.IsVerticalSource)
            {
                alignments[i] = defaultAlign;
                continue;
            }

            if (b.LineBounds.Count >= 2)
            {
                float leftSpread = b.LineBounds.Max(r => r.Left) - b.LineBounds.Min(r => r.Left);
                float midSpread = b.LineBounds.Max(r => r.MidX) - b.LineBounds.Min(r => r.MidX);
                float rightSpread = b.LineBounds.Max(r => r.Right) - b.LineBounds.Min(r => r.Right);
                float tol = Math.Max(10f, b.FontSize * 0.65f);

                if (midSpread <= tol && leftSpread > midSpread * 1.6f && rightSpread > midSpread * 1.6f)
                {
                    alignments[i] = TextAlignment.Center;
                }
                else if (rightSpread <= tol && leftSpread > rightSpread * 1.6f)
                {
                    alignments[i] = TextAlignment.Right;
                }
                else
                {
                    alignments[i] = defaultAlign;
                }
                continue;
            }

            if (b.IsMultiColumnRow)
            {
                alignments[i] = defaultAlign;
                continue;
            }

            if (IsCenteredSingleLine(blocks, i, imageWidth))
            {
                alignments[i] = TextAlignment.Center;
            }
        }

        return alignments;
    }

    private static bool IsCenteredSingleLine(List<MutableBlock> blocks, int index, float imageWidth)
    {
        MutableBlock b = blocks[index];
        float tol = Math.Max(10f, b.FontSize * 0.65f);

        // If this block shares an exact left margin with another non-centered single-line block, it's left-aligned.
        for (int j = 0; j < blocks.Count; j++)
        {
            if (j == index || blocks[j].IsMultiColumnRow)
            {
                continue;
            }

            MutableBlock other = blocks[j];
            if (!IsCenteredOnPage(other.Bounds, imageWidth) &&
                MathF.Abs(other.Bounds.Left - b.Bounds.Left) <= tol &&
                MathF.Abs(other.Bounds.MidX - b.Bounds.MidX) > tol * 1.5f)
            {
                return false;
            }
        }

        if (IsCenteredOnPage(b.Bounds, imageWidth))
        {
            // Verify it's not a full-width left-aligned line that happens to span almost the entire image.
            float marginLeft = b.Bounds.Left;
            float marginRight = imageWidth - b.Bounds.Right;
            if (marginLeft >= 14f && marginRight >= 14f)
            {
                return true;
            }
        }

        // Also treat as centered if stacked right next to another centered block with the same MidX and different Left.
        for (int j = 0; j < blocks.Count; j++)
        {
            if (j == index || blocks[j].IsMultiColumnRow)
            {
                continue;
            }

            MutableBlock other = blocks[j];
            float verticalDist = Math.Max(0f, Math.Max(b.Bounds.Top - other.Bounds.Bottom, other.Bounds.Top - b.Bounds.Bottom));
            if (verticalDist <= Math.Max(b.FontSize, other.FontSize) * 3.0f &&
                MathF.Abs(b.Bounds.MidX - other.Bounds.MidX) <= tol &&
                MathF.Abs(b.Bounds.Left - other.Bounds.Left) > Math.Max(12f, b.FontSize * 0.8f) &&
                MathF.Abs(b.Bounds.Right - other.Bounds.Right) > Math.Max(12f, b.FontSize * 0.8f))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCenteredOnPage(SKRect bounds, float imageWidth)
    {
        if (imageWidth <= 0f)
        {
            return false;
        }

        float centerTol = Math.Max(14f, imageWidth * 0.045f);
        float marginLeft = bounds.Left;
        float marginRight = imageWidth - bounds.Right;
        float minCenteredMargin = Math.Max(14f, imageWidth * 0.08f);
        return marginLeft >= minCenteredMargin && marginRight >= minCenteredMargin &&
            MathF.Abs(bounds.MidX - (imageWidth * 0.5f)) <= centerTol;
    }

    private static (float SafeLeft, float SafeRight) ComputeSafeHorizontalRange(List<MutableBlock> blocks, int index, float imageWidth)
    {
        SKRect b = blocks[index].Bounds;
        float safeLeft = Math.Min(b.Left, 4f);
        float safeRight = Math.Max(b.Right, imageWidth - 4f);

        for (int j = 0; j < blocks.Count; j++)
        {
            if (j == index)
            {
                continue;
            }

            SKRect other = blocks[j].Bounds;
            if (other.Top >= b.Bottom + 3f || other.Bottom <= b.Top - 3f)
            {
                continue;
            }

            if (other.Right <= b.Left + 2f)
            {
                safeLeft = Math.Max(safeLeft, other.Right + 6f);
            }
            else if (other.Left >= b.Right - 2f)
            {
                safeRight = Math.Min(safeRight, other.Left - 6f);
            }
        }

        safeLeft = Math.Min(safeLeft, b.Left);
        safeRight = Math.Max(safeRight, b.Right);
        return (safeLeft, safeRight);
    }

    private static float MeasureInkDensity(SKBitmap? bitmap, SKRect bounds, Color background, Color foreground)
    {
        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0 || bounds.Width < 8f || bounds.Height < 6f)
        {
            return 0f;
        }

        int contrastR = background.R - foreground.R;
        int contrastG = background.G - foreground.G;
        int contrastB = background.B - foreground.B;
        int contrastSquared = (contrastR * contrastR) + (contrastG * contrastG) + (contrastB * contrastB);
        if (contrastSquared < 45 * 45)
        {
            return 0f;
        }

        int x0 = Math.Clamp((int)MathF.Floor(bounds.Left), 0, bitmap.Width - 1);
        int y0 = Math.Clamp((int)MathF.Floor(bounds.Top), 0, bitmap.Height - 1);
        int x1 = Math.Clamp((int)MathF.Ceiling(bounds.Right), x0, bitmap.Width - 1);
        int y1 = Math.Clamp((int)MathF.Ceiling(bounds.Bottom), y0, bitmap.Height - 1);
        int width = x1 - x0 + 1;
        int height = y1 - y0 + 1;
        // Bound work per OCR row while retaining enough samples to estimate ink coverage.
        int stepX = Math.Max(1, (width + 255) / 256);
        int stepY = Math.Max(1, (height + 47) / 48);
        int sampledPixels = 0;
        int inkPixels = 0;

        for (int y = y0; y <= y1; y += stepY)
        {
            for (int x = x0; x <= x1; x += stepX)
            {
                SKColor pixel = bitmap.GetPixel(x, y);
                if (pixel.Alpha < 200)
                {
                    continue;
                }
                int bgR = pixel.Red - background.R;
                int bgG = pixel.Green - background.G;
                int bgB = pixel.Blue - background.B;
                int bgDistance = (bgR * bgR) + (bgG * bgG) + (bgB * bgB);
                int fgR = pixel.Red - foreground.R;
                int fgG = pixel.Green - foreground.G;
                int fgB = pixel.Blue - foreground.B;
                int fgDistance = (fgR * fgR) + (fgG * fgG) + (fgB * fgB);

                sampledPixels++;
                if (bgDistance >= 80 * 80 && fgDistance * 100 <= bgDistance * 60)
                {
                    inkPixels++;
                }
            }
        }

        return sampledPixels > 0 ? inkPixels / (float)sampledPixels : 0f;
    }

    private static (float FontSize, float InkDensity) EstimateRotatedTextMetrics(
        SKBitmap? bitmap,
        IReadOnlyList<OCRTextRegion> regions,
        float angle,
        float fallbackFontSize,
        Color background,
        Color foreground,
        Color? outline,
        string text)
    {
        bool hasFgContrast = ColorDistanceSquared(background, foreground) >= 80 * 80;
        bool hasOutlineContrast = outline.HasValue && ColorDistanceSquared(background, outline.Value) >= 80 * 80;
        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0 || regions.Count == 0 ||
            (!hasFgContrast && !hasOutlineContrast))
        {
            return (Math.Max(1f, fallbackFontSize * 0.85f), 0f);
        }

        bool measureByOutlineOnly = !hasFgContrast && hasOutlineContrast;
        Color inkTarget = measureByOutlineOnly ? outline!.Value : foreground;

        float radians = angle * (MathF.PI / 180f);
        SKPoint normal = new(-MathF.Sin(radians), MathF.Cos(radians));
        List<float> inkPositions = [];
        int sampledPixels = 0;
        int inkPixels = 0;
        float minProj = float.MaxValue;
        float maxProj = float.MinValue;

        foreach (OCRTextRegion region in regions)
        {
            SKRect bounds = region.Bounds;
            int x0 = Math.Clamp((int)MathF.Floor(bounds.Left), 0, bitmap.Width - 1);
            int y0 = Math.Clamp((int)MathF.Floor(bounds.Top), 0, bitmap.Height - 1);
            int x1 = Math.Clamp((int)MathF.Ceiling(bounds.Right), x0, bitmap.Width - 1);
            int y1 = Math.Clamp((int)MathF.Ceiling(bounds.Bottom), y0, bitmap.Height - 1);
            int step = Math.Clamp((Math.Max(x1 - x0 + 1, y1 - y0 + 1) + 767) / 768, 1, 3);
            int stepX = step;
            int stepY = step;

            for (int y = y0; y <= y1; y += stepY)
            {
                for (int x = x0; x <= x1; x += stepX)
                {
                    SKPoint samplePoint = new(x + 0.5f, y + 0.5f);
                    if (!IsPointInsidePolygon(samplePoint, region.Points))
                    {
                        continue;
                    }

                    SKColor pixel = bitmap.GetPixel(x, y);
                    if (pixel.Alpha < 200)
                    {
                        continue;
                    }

                    int bgR = pixel.Red - background.R;
                    int bgG = pixel.Green - background.G;
                    int bgB = pixel.Blue - background.B;
                    int bgDistance = (bgR * bgR) + (bgG * bgG) + (bgB * bgB);
                    int fgR = pixel.Red - inkTarget.R;
                    int fgG = pixel.Green - inkTarget.G;
                    int fgB = pixel.Blue - inkTarget.B;
                    int fgDistance = (fgR * fgR) + (fgG * fgG) + (fgB * fgB);

                    sampledPixels++;
                    if (bgDistance >= 80 * 80 && fgDistance * 100 <= bgDistance * 60)
                    {
                        inkPixels++;
                        float proj = (samplePoint.X * normal.X) + (samplePoint.Y * normal.Y);
                        inkPositions.Add(proj);
                        if (proj < minProj)
                        {
                            minProj = proj;
                        }
                        if (proj > maxProj)
                        {
                            maxProj = proj;
                        }
                    }
                }
            }
        }

        float inkDensity = (sampledPixels > 0 && !measureByOutlineOnly) ? inkPixels / (float)sampledPixels : 0f;
        if (inkPositions.Count < 2 || maxProj <= minProj)
        {
            return (Math.Max(1f, fallbackFontSize * 0.85f), inkDensity);
        }

        // Project ink pixels onto 1px perpendicular bins (matching EstimateHorizontalFontSize)
        // so sparse ascenders/descenders and single-pixel outliers do not inflate ink height.
        int binOrigin = (int)MathF.Floor(minProj);
        int binCount = Math.Clamp((int)MathF.Ceiling(maxProj) - binOrigin + 1, 1, 2048);
        int[] binInkCounts = new int[binCount];
        int maxBinInk = 0;
        foreach (float proj in inkPositions)
        {
            int bin = Math.Clamp((int)MathF.Floor(proj) - binOrigin, 0, binCount - 1);
            int count = ++binInkCounts[bin];
            if (count > maxBinInk)
            {
                maxBinInk = count;
            }
        }

        if (maxBinInk < 2)
        {
            return (Math.Max(1f, fallbackFontSize * 0.85f), inkDensity);
        }

        int glyphCount = 0;
        int fullHeightGlyphCount = 0;
        int uppercaseCount = 0;
        int letterCount = 0;
        int digitCount = 0;
        int tallGlyphCount = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (!Rune.IsLetterOrDigit(rune))
            {
                continue;
            }

            glyphCount++;
            if (IsFullHeightGlyph(rune.Value))
            {
                fullHeightGlyphCount++;
            }
            if (Rune.IsDigit(rune))
            {
                digitCount++;
            }
            if (Rune.IsUpper(rune) || Rune.IsDigit(rune) || IsTallAscenderGlyph(rune.Value))
            {
                tallGlyphCount++;
            }
            if (Rune.IsLetter(rune))
            {
                letterCount++;
                if (Rune.IsUpper(rune))
                {
                    uppercaseCount++;
                }
            }
        }

        float fullHeightRatio = glyphCount > 0 ? fullHeightGlyphCount / (float)glyphCount : 0f;
        bool isAllCapsText = fullHeightRatio < 0.5f && letterCount >= 2 && (uppercaseCount / (float)letterCount) >= 0.85f;
        bool isTallDominant = fullHeightRatio < 0.5f && !isAllCapsText && glyphCount >= 3 &&
            ((tallGlyphCount / (float)glyphCount) >= 0.45f ||
             (digitCount >= 3 && (tallGlyphCount / (float)glyphCount) >= 0.35f));
        float thresholdRatio = (fullHeightRatio >= 0.5f || isAllCapsText) ? 0.2f : (outline.HasValue ? 0.5f : 0.38f);
        int binThreshold = Math.Max(2, (int)MathF.Ceiling(maxBinInk * thresholdRatio));
        int firstInkBin = -1;
        int lastInkBin = -1;
        for (int bin = 0; bin < binCount; bin++)
        {
            if (binInkCounts[bin] >= binThreshold)
            {
                firstInkBin = firstInkBin < 0 ? bin : firstInkBin;
                lastInkBin = bin;
            }
        }

        if (firstInkBin < 0)
        {
            return (Math.Max(1f, fallbackFontSize * 0.85f), inkDensity);
        }

        float glyphInkHeight = lastInkBin - firstInkBin + 1;
        if (measureByOutlineOnly)
        {
            glyphInkHeight = MathF.Max(1f, glyphInkHeight * 0.72f);
        }

        float sourceFontSize = fallbackFontSize / 0.85f;
        bool isAllCapsDisplay = isAllCapsText && glyphInkHeight >= sourceFontSize * 0.65f;
        bool isAllLowercase = fullHeightRatio < 0.5f && letterCount >= 3 && uppercaseCount == 0 && digitCount == 0;
        float fontScale = fullHeightRatio >= 0.5f ? 1.1f :
            isAllCapsDisplay ? 1.22f :
            isTallDominant ? 1.38f :
            isAllLowercase ? 1.90f : 1.75f;
        float minFontSize = Math.Max(1f, sourceFontSize * 0.4f);
        float maxFontSize = Math.Max(minFontSize, sourceFontSize * (fullHeightRatio >= 0.5f ? 1.05f :
            isAllCapsDisplay ? 1.03f :
            isAllLowercase ? 1.28f : 1.02f));
        float fontSize = Math.Clamp(glyphInkHeight * fontScale, minFontSize, maxFontSize);
        return (fontSize, inkDensity);
    }

    private static bool IsTallAscenderGlyph(int codePoint) =>
        codePoint is 'b' or 'd' or 'f' or 'h' or 'k' or 'l' or 't' or 'б' or 'ї' or 'й';

    private static bool IsPointInsidePolygon(SKPoint point, IReadOnlyList<SKPoint> polygon)
    {
        bool inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            SKPoint current = polygon[i];
            SKPoint previous = polygon[j];
            if ((current.Y > point.Y) != (previous.Y > point.Y) &&
                point.X < ((previous.X - current.X) * (point.Y - current.Y) / (previous.Y - current.Y)) + current.X)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    private static SKRect GetVisualBounds(MutableBlock block) => block.RotationFitBounds ?? block.Bounds;

    private static bool HasBoldGlyphStrokes(string text, float inkDensity, float regionHeight)
    {
        if (inkDensity <= 0f || regionHeight < 8f)
        {
            return false;
        }

        int glyphCount = 0;
        int fullHeightGlyphCount = 0;
        int uppercaseCount = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (!Rune.IsLetterOrDigit(rune))
            {
                continue;
            }

            glyphCount++;
            if (IsFullHeightGlyph(rune.Value))
            {
                fullHeightGlyphCount++;
            }
            if (Rune.IsUpper(rune))
            {
                uppercaseCount++;
            }
        }

        if (glyphCount == 0)
        {
            return false;
        }

        float fullHeightRatio = fullHeightGlyphCount / (float)glyphCount;
        float uppercaseRatio = uppercaseCount / (float)glyphCount;
        bool hasArabicScript = text.EnumerateRunes().Any(rune => IsArabicScript(rune.Value));
        float threshold = fullHeightRatio >= 0.5f ? 0.29f :
            hasArabicScript ? 0.23f :
            uppercaseRatio >= 0.8f ? 0.20f : 0.29f;

        // Small text has fewer fully covered pixels after antialiasing, so avoid an aggressive cutoff.
        if (regionHeight < 14f)
        {
            threshold -= 0.01f;
        }

        return inkDensity >= threshold;
    }

    private static bool IsFullHeightGlyph(int value) =>
        value is (>= 0x2E80 and <= 0xA4CF) or
            (>= 0xAC00 and <= 0xD7AF) or
            (>= 0xF900 and <= 0xFAFF) or
            (>= 0xFF01 and <= 0xFF60) or
            (>= 0xFFE0 and <= 0xFFE6) or
            (>= 0x1B000 and <= 0x1B16F) or
            (>= 0x20000 and <= 0x323AF);

    private static bool IsArabicScript(int value) =>
        value is (>= 0x0600 and <= 0x06FF) or
            (>= 0x0750 and <= 0x077F) or
            (>= 0x08A0 and <= 0x08FF) or
            (>= 0xFB50 and <= 0xFDFF) or
            (>= 0xFE70 and <= 0xFEFF) or
            (>= 0x1EE00 and <= 0x1EEFF);

    private static int ColorDistanceSquared(Color first, Color second)
    {
        int red = first.R - second.R;
        int green = first.G - second.G;
        int blue = first.B - second.B;
        return (red * red) + (green * green) + (blue * blue);
    }

    private static (Color Background, Color Foreground, Color? OutlineColor) SampleColors(
        SKBitmap? bitmap,
        SKRect bounds,
        IReadOnlyList<OCRTextRegion>? sourceRegions = null,
        float rotationAngle = 0f)
    {
        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return (Color.FromRgb(255, 255, 255), Color.FromRgb(20, 20, 20), null);
        }

        bool useRotatedPolygons = sourceRegions is { Count: > 0 } && MathF.Abs(rotationAngle) >= 3f &&
            sourceRegions.Any(r => r.Points.Length >= 4);

        List<byte> bgR = [];
        List<byte> bgG = [];
        List<byte> bgB = [];

        if (useRotatedPolygons)
        {
            // Sample background strictly outside the rotated text polygon edges (never the AABB,
            // which for tilted text is mostly unrelated background or transparency checkerboard).
            foreach (OCRTextRegion region in sourceRegions!)
            {
                if (region.Points.Length < 4)
                {
                    continue;
                }

                SKPoint center = new(region.Points.Average(p => p.X), region.Points.Average(p => p.Y));
                for (int e = 0; e < region.Points.Length; e++)
                {
                    SKPoint a = region.Points[e];
                    SKPoint b = region.Points[(e + 1) % region.Points.Length];
                    float edgeLen = PointDistance(a, b);
                    if (edgeLen < 2f)
                    {
                        continue;
                    }

                    SKPoint tangent = new((b.X - a.X) / edgeLen, (b.Y - a.Y) / edgeLen);
                    SKPoint normal = new(-tangent.Y, tangent.X);
                    SKPoint mid = new((a.X + b.X) * 0.5f, (a.Y + b.Y) * 0.5f);
                    if (((mid.X - center.X) * normal.X) + ((mid.Y - center.Y) * normal.Y) < 0f)
                    {
                        normal = new SKPoint(-normal.X, -normal.Y);
                    }

                    int samples = Math.Clamp((int)(edgeLen / 4f), 4, 48);
                    for (int s = 0; s <= samples; s++)
                    {
                        float t = s / (float)samples;
                        float sx = a.X + ((b.X - a.X) * t) + (normal.X * 4f);
                        float sy = a.Y + ((b.Y - a.Y) * t) + (normal.Y * 4f);
                        int px = (int)MathF.Round(sx);
                        int py = (int)MathF.Round(sy);
                        if ((uint)px < (uint)bitmap.Width && (uint)py < (uint)bitmap.Height)
                        {
                            SKColor c = bitmap.GetPixel(px, py);
                            if (c.Alpha >= 200)
                            {
                                bgR.Add(c.Red); bgG.Add(c.Green); bgB.Add(c.Blue);
                            }
                        }
                    }
                }
            }
        }

        if (bgR.Count == 0)
        {
            int x0 = Math.Clamp((int)MathF.Floor(bounds.Left) - 3, 0, bitmap.Width - 1);
            int y0 = Math.Clamp((int)MathF.Floor(bounds.Top) - 3, 0, bitmap.Height - 1);
            int x1 = Math.Clamp((int)MathF.Ceiling(bounds.Right) + 3, x0, bitmap.Width - 1);
            int y1 = Math.Clamp((int)MathF.Ceiling(bounds.Bottom) + 3, y0, bitmap.Height - 1);

            int stepX = Math.Max(1, (x1 - x0) / 48);
            int stepY = Math.Max(1, (y1 - y0) / 24);

            for (int x = x0; x <= x1; x += stepX)
            {
                SKColor topPx = bitmap.GetPixel(x, y0);
                SKColor botPx = bitmap.GetPixel(x, y1);
                if (topPx.Alpha >= 200)
                {
                    bgR.Add(topPx.Red); bgG.Add(topPx.Green); bgB.Add(topPx.Blue);
                }
                if (botPx.Alpha >= 200)
                {
                    bgR.Add(botPx.Red); bgG.Add(botPx.Green); bgB.Add(botPx.Blue);
                }
            }

            for (int y = y0; y <= y1; y += stepY)
            {
                SKColor leftPx = bitmap.GetPixel(x0, y);
                SKColor rightPx = bitmap.GetPixel(x1, y);
                if (leftPx.Alpha >= 200)
                {
                    bgR.Add(leftPx.Red); bgG.Add(leftPx.Green); bgB.Add(leftPx.Blue);
                }
                if (rightPx.Alpha >= 200)
                {
                    bgR.Add(rightPx.Red); bgG.Add(rightPx.Green); bgB.Add(rightPx.Blue);
                }
            }
        }

        byte medR = MedianByte(bgR);
        byte medG = MedianByte(bgG);
        byte medB = MedianByte(bgB);
        Color bg = Color.FromRgb(medR, medG, medB);

        int ix0 = Math.Clamp((int)MathF.Floor(bounds.Left), 0, bitmap.Width - 1);
        int iy0 = Math.Clamp((int)MathF.Floor(bounds.Top), 0, bitmap.Height - 1);
        int ix1 = Math.Clamp((int)MathF.Ceiling(bounds.Right), ix0, bitmap.Width - 1);
        int iy1 = Math.Clamp((int)MathF.Ceiling(bounds.Bottom), iy0, bitmap.Height - 1);

        int iStepX = useRotatedPolygons
            ? Math.Clamp((ix1 - ix0) / 240, 1, 3)
            : Math.Max(1, (ix1 - ix0) / 96);
        int iStepY = useRotatedPolygons
            ? Math.Clamp((iy1 - iy0) / 240, 1, 3)
            : Math.Max(1, (iy1 - iy0) / 48);

        List<(int Dist, SKColor Color)> fgSamples = [];
        int maxDist = 0;

        for (int y = iy0; y <= iy1; y += iStepY)
        {
            for (int x = ix0; x <= ix1; x += iStepX)
            {
                if (useRotatedPolygons)
                {
                    SKPoint pt = new(x + 0.5f, y + 0.5f);
                    bool inside = false;
                    foreach (OCRTextRegion r in sourceRegions!)
                    {
                        if (r.Points.Length >= 3 && IsPointInsidePolygon(pt, r.Points))
                        {
                            inside = true;
                            break;
                        }
                    }
                    if (!inside)
                    {
                        continue;
                    }
                }

                SKColor px = bitmap.GetPixel(x, y);
                if (px.Alpha < 200)
                {
                    continue;
                }
                int dr = px.Red - medR;
                int dg = px.Green - medG;
                int db = px.Blue - medB;
                int dist = (dr * dr) + (dg * dg) + (db * db);
                if (dist > 0)
                {
                    fgSamples.Add((dist, px));
                    if (dist > maxDist)
                    {
                        maxDist = dist;
                    }
                }
            }
        }

        Color fg;
        Color? outlineColor = null;
        if (fgSamples.Count > 0 && maxDist > 0)
        {
            // Use the 96th percentile of non-background distances so neither a single border outlier
            // nor a large low-contrast background patch (like art behind a semi-transparent dialog box)
            // pulls the threshold off the actual glyph stroke color.
            int minNonBgDist = Math.Min(maxDist, 24 * 24);
            List<int> nonBgDists = [];
            foreach (var sample in fgSamples)
            {
                if (sample.Dist >= minNonBgDist)
                {
                    nonBgDists.Add(sample.Dist);
                }
            }

            nonBgDists.Sort();
            int refDist = nonBgDists.Count > 0
                ? nonBgDists[Math.Clamp((int)Math.Floor((nonBgDists.Count - 1) * 0.96), 0, nonBgDists.Count - 1)]
                : maxDist;
            int cut = Math.Max(minNonBgDist, (int)(refDist * 0.45));
            Dictionary<int, (int Count, long Red, long Green, long Blue, long Contrast)> colorBuckets = [];
            int totalPass = 0;
            foreach (var sample in fgSamples)
            {
                if (sample.Dist < cut)
                {
                    continue;
                }

                totalPass++;
                int key = ((sample.Color.Red >> 4) << 8) | ((sample.Color.Green >> 4) << 4) | (sample.Color.Blue >> 4);
                if (colorBuckets.TryGetValue(key, out var bucket))
                {
                    colorBuckets[key] = (
                        bucket.Count + 1,
                        bucket.Red + sample.Color.Red,
                        bucket.Green + sample.Color.Green,
                        bucket.Blue + sample.Color.Blue,
                        bucket.Contrast + sample.Dist);
                }
                else
                {
                    colorBuckets[key] = (1, sample.Color.Red, sample.Color.Green, sample.Color.Blue, sample.Dist);
                }
            }

            // If there is a strong high-contrast core cluster (e.g. crisp white strokes over a busy
            // semi-transparent background where mid-gray/skin pixels outnumber stroke centers), prefer
            // the dominant high-contrast core bucket over lower-contrast background/fringe buckets.
            int highCut = (int)(refDist * 0.72);
            var highContrastBuckets = colorBuckets.Values
                .Where(b => b.Count > 0 && (b.Contrast / b.Count) >= highCut)
                .ToList();
            int highContrastCount = highContrastBuckets.Sum(b => b.Count);

            var dominant = (highContrastCount >= Math.Max(8, totalPass / 8) && highContrastCount > 0
                    ? highContrastBuckets
                    : colorBuckets.Values.ToList())
                .OrderByDescending(bucket => bucket.Contrast)
                .ThenByDescending(bucket => bucket.Count)
                .FirstOrDefault();

            fg = dominant.Count > 0
                ? Color.FromRgb((byte)(dominant.Red / dominant.Count), (byte)(dominant.Green / dominant.Count), (byte)(dominant.Blue / dominant.Count))
                : BestContrastForeground(bg);

            // Detect outlined text where the stroke/outline won the distance vote (e.g. white fill
            // with a darker blue outline on a light lavender background). Interior fill pixels sit
            // directly bracketed on opposite sides by outline pixels while differing from both bg and outline.
            if (TryDetectOutlinedFill(bitmap, ix0, iy0, ix1, iy1, bg, fg, useRotatedPolygons ? sourceRegions : null, out Color interiorFill))
            {
                outlineColor = fg;
                fg = interiorFill;
            }
        }
        else
        {
            fg = BestContrastForeground(bg);
        }

        return (bg, fg, outlineColor);
    }

    private static bool TryDetectOutlinedFill(
        SKBitmap bitmap,
        int x0,
        int y0,
        int x1,
        int y1,
        Color bg,
        Color candidateStroke,
        IReadOnlyList<OCRTextRegion>? rotatedRegions,
        out Color interiorFill)
    {
        interiorFill = default;
        int w = x1 - x0 + 1;
        int h = y1 - y0 + 1;
        if (w < 8 || h < 8)
        {
            return false;
        }

        double bgLum = RelativeLuminance(bg);
        double strokeLum = RelativeLuminance(candidateStroke);
        // Outlined light text on a mid/light background has a darker stroke than background.
        if (bgLum < 0.25 || strokeLum >= bgLum - 0.08)
        {
            return false;
        }

        int stepX = rotatedRegions != null
            ? Math.Clamp(Math.Max(w, h) / 480, 1, 3)
            : Math.Max(1, w / 160);
        int stepY = rotatedRegions != null
            ? Math.Clamp(Math.Max(w, h) / 480, 1, 3)
            : Math.Max(1, h / 64);
        float lineHeight = h;
        if (rotatedRegions != null)
        {
            float sumH = 0f;
            int cntH = 0;
            foreach (OCRTextRegion r in rotatedRegions)
            {
                if (r.Points.Length >= 4)
                {
                    float e0x = r.Points[1].X - r.Points[0].X;
                    float e0y = r.Points[1].Y - r.Points[0].Y;
                    float e1x = r.Points[2].X - r.Points[1].X;
                    float e1y = r.Points[2].Y - r.Points[1].Y;
                    float e0 = MathF.Sqrt((e0x * e0x) + (e0y * e0y));
                    float e1 = MathF.Sqrt((e1x * e1x) + (e1y * e1y));
                    sumH += MathF.Min(e0, e1);
                    cntH++;
                }
            }
            if (cntH > 0)
            {
                lineHeight = sumH / cntH;
            }
        }
        int maxReach = Math.Clamp((int)MathF.Ceiling(lineHeight * 0.4f), 4, 28);
        int shadowReach = Math.Clamp((int)MathF.Ceiling(lineHeight * 0.22f), 2, 5);
        int strokeCount = 0;
        Dictionary<int, (int Count, long R, long G, long B)> interiorBuckets = [];
        Dictionary<int, (int Count, long R, long G, long B)> dropShadowBuckets = [];

        bool IsStrokePixel(SKColor c)
        {
            if (c.Alpha < 200) return false;
            int dr = c.Red - candidateStroke.R;
            int dg = c.Green - candidateStroke.G;
            int db = c.Blue - candidateStroke.B;
            int dStroke = (dr * dr) + (dg * dg) + (db * db);
            int br = c.Red - bg.R;
            int bgG = c.Green - bg.G;
            int bb = c.Blue - bg.B;
            int dBg = (br * br) + (bgG * bgG) + (bb * bb);
            return dStroke <= 65 * 65 && dStroke < dBg;
        }

        for (int y = y0; y <= y1; y += stepY)
        {
            for (int x = x0; x <= x1; x += stepX)
            {
                if (rotatedRegions != null)
                {
                    SKPoint pt = new(x + 0.5f, y + 0.5f);
                    bool inside = false;
                    foreach (OCRTextRegion r in rotatedRegions)
                    {
                        if (r.Points.Length >= 3 && IsPointInsidePolygon(pt, r.Points))
                        {
                            inside = true;
                            break;
                        }
                    }
                    if (!inside) continue;
                }

                SKColor px = bitmap.GetPixel(x, y);
                if (px.Alpha < 200) continue;

                if (IsStrokePixel(px))
                {
                    strokeCount++;
                    continue;
                }

                Color pxCol = Color.FromRgb(px.Red, px.Green, px.Blue);
                double pxLum = RelativeLuminance(pxCol);
                if (pxLum < Math.Max(0.72, bgLum + 0.06))
                {
                    continue;
                }

                int dBg = ColorDistanceSquared(pxCol, bg);
                int dStroke = ColorDistanceSquared(pxCol, candidateStroke);
                if (dBg < 14 * 14 || dStroke < 65 * 65)
                {
                    continue;
                }

                // Check if bracketed by stroke pixels on left+right OR top+bottom within maxReach.
                bool leftStroke = false, rightStroke = false;
                for (int d = 1; d <= maxReach && x - d >= x0; d++)
                {
                    if (IsStrokePixel(bitmap.GetPixel(x - d, y))) { leftStroke = true; break; }
                }
                if (leftStroke)
                {
                    for (int d = 1; d <= maxReach && x + d <= x1; d++)
                    {
                        if (IsStrokePixel(bitmap.GetPixel(x + d, y))) { rightStroke = true; break; }
                    }
                }

                bool bracketed = leftStroke && rightStroke;
                if (!bracketed)
                {
                    bool topStroke = false, botStroke = false;
                    for (int d = 1; d <= maxReach && y - d >= y0; d++)
                    {
                        if (IsStrokePixel(bitmap.GetPixel(x, y - d))) { topStroke = true; break; }
                    }
                    if (topStroke)
                    {
                        for (int d = 1; d <= maxReach && y + d <= y1; d++)
                        {
                            if (IsStrokePixel(bitmap.GetPixel(x, y + d))) { botStroke = true; break; }
                        }
                    }
                    bracketed = topStroke && botStroke;
                }

                if (bracketed)
                {
                    int key = ((px.Red >> 4) << 8) | ((px.Green >> 4) << 4) | (px.Blue >> 4);
                    if (interiorBuckets.TryGetValue(key, out var bk))
                    {
                        interiorBuckets[key] = (bk.Count + 1, bk.R + px.Red, bk.G + px.Green, bk.B + px.Blue);
                    }
                    else
                    {
                        interiorBuckets[key] = (1, px.Red, px.Green, px.Blue);
                    }
                }
                else if (pxLum >= Math.Max(0.78, bgLum + 0.06))
                {
                    // Also detect white/bright glyph fill casting a darker drop shadow immediately
                    // below or to the right (common on light UI buttons like SKIP/AUTO/HISTORY).
                    bool hasAdjShadow = false;
                    for (int d = 1; d <= shadowReach && !hasAdjShadow; d++)
                    {
                        if ((y + d <= y1 && IsStrokePixel(bitmap.GetPixel(x, y + d))) ||
                            (x + d <= x1 && IsStrokePixel(bitmap.GetPixel(x + d, y))))
                        {
                            hasAdjShadow = true;
                        }
                    }

                    if (hasAdjShadow)
                    {
                        int key = ((px.Red >> 4) << 8) | ((px.Green >> 4) << 4) | (px.Blue >> 4);
                        if (dropShadowBuckets.TryGetValue(key, out var bk))
                        {
                            dropShadowBuckets[key] = (bk.Count + 1, bk.R + px.Red, bk.G + px.Green, bk.B + px.Blue);
                        }
                        else
                        {
                            dropShadowBuckets[key] = (1, px.Red, px.Green, px.Blue);
                        }
                    }
                }
            }
        }

        if (strokeCount < 10)
        {
            return false;
        }

        var chosenBuckets = interiorBuckets;
        int totalInterior = interiorBuckets.Values.Sum(b => b.Count);
        if (totalInterior < 10 || totalInterior * 10 < strokeCount)
        {
            int totalShadowFill = dropShadowBuckets.Values.Sum(b => b.Count);
            if (totalShadowFill < 8 || totalShadowFill * 12 < strokeCount)
            {
                return false;
            }
            chosenBuckets = dropShadowBuckets;
        }

        var best = chosenBuckets.Values.OrderByDescending(b => b.Count).First();

        interiorFill = Color.FromRgb((byte)(best.R / best.Count), (byte)(best.G / best.Count), (byte)(best.B / best.Count));
        return true;
    }

    private static byte MedianByte(List<byte> values)
    {
        if (values.Count == 0)
        {
            return 255;
        }
        values.Sort();
        return values[values.Count / 2];
    }

    private static double RelativeLuminance(Color c)
    {
        static double Linearize(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Linearize(c.R)) + (0.7152 * Linearize(c.G)) + (0.0722 * Linearize(c.B));
    }

    private static double ContrastRatio(Color a, Color b)
    {
        double l1 = RelativeLuminance(a);
        double l2 = RelativeLuminance(b);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    private static (Color Foreground, bool SkipOverlay) EnsureReadableForeground(
        Color foreground,
        Color background,
        IReadOnlyList<Color>? regionBackgroundSamples,
        IReadOnlyList<Color>? displayBackgroundSamples)
    {
        bool hasRegionSamples = regionBackgroundSamples is { Count: > 0 };
        bool hasDisplaySamples = displayBackgroundSamples is { Count: > 0 };
        bool needsCorrection = false;
        if (hasRegionSamples)
        {
            needsCorrection |= HasSustainedLowVisibility(foreground, regionBackgroundSamples!);
        }
        if (hasDisplaySamples)
        {
            needsCorrection |= HasSustainedLowVisibility(foreground, displayBackgroundSamples!);
        }
        if (!hasRegionSamples && !hasDisplaySamples)
        {
            // SampleColors derives this representative from many pixels around the text.
            needsCorrection = IsBarelyVisible(foreground, background);
        }

        if (!needsCorrection)
        {
            return (foreground, false);
        }

        // Keep each text block independent so one problematic line never recolors its peers.
        // Evaluate the fallback against all available samples, but ignore isolated low-contrast
        // points when deciding whether to change a color that is otherwise visibly readable.
        List<Color> samples = [];
        if (hasRegionSamples) samples.AddRange(regionBackgroundSamples!);
        if (hasDisplaySamples) samples.AddRange(displayBackgroundSamples!);
        if (samples.Count == 0) samples.Add(background);
        Color dark = Color.FromRgb(20, 20, 20);
        Color light = Color.FromRgb(245, 245, 245);
        Color fallback = GetLowerPercentileContrast(light, samples) > GetLowerPercentileContrast(dark, samples) ? light : dark;
        bool fallbackStillFails = false;
        if (hasRegionSamples)
        {
            fallbackStillFails |= HasSustainedLowVisibility(fallback, regionBackgroundSamples!);
        }
        if (hasDisplaySamples)
        {
            fallbackStillFails |= HasSustainedLowVisibility(fallback, displayBackgroundSamples!);
        }
        if (!hasRegionSamples && !hasDisplaySamples)
        {
            fallbackStillFails = IsBarelyVisible(fallback, background);
        }

        return (fallback, fallbackStillFails);
    }

    private static bool HasSustainedLowVisibility(Color foreground, IReadOnlyList<Color> backgrounds)
    {
        if (backgrounds.Count == 0)
        {
            return false;
        }

        int minimumNearColorSamples = Math.Max(3, (int)Math.Ceiling(backgrounds.Count * 0.8));
        int minimumNearColorRun = Math.Max(3, (int)Math.Ceiling(backgrounds.Count * 0.6));
        int nearColorSamples = 0;
        int longestNearColorRun = 0;
        int currentNearColorRun = 0;
        foreach (Color background in backgrounds)
        {
            if (IsBarelyVisible(foreground, background))
            {
                nearColorSamples++;
                currentNearColorRun++;
                longestNearColorRun = Math.Max(longestNearColorRun, currentNearColorRun);
            }
            else
            {
                currentNearColorRun = 0;
            }
        }

        return nearColorSamples >= minimumNearColorSamples && longestNearColorRun >= minimumNearColorRun;
    }

    private static bool IsBarelyVisible(Color foreground, Color background) =>
        ContrastRatio(foreground, background) < MinimumVisibleContrastRatio &&
        ColorDistanceSquared(foreground, background) <= MaximumNearColorDistanceSquared;

    private static double GetLowerPercentileContrast(Color foreground, IReadOnlyList<Color> backgrounds)
    {
        double[] ratios = backgrounds.Select(background => ContrastRatio(foreground, background)).OrderBy(ratio => ratio).ToArray();
        int lowerPercentileIndex = Math.Clamp((int)Math.Floor((ratios.Length - 1) * 0.2), 0, ratios.Length - 1);
        return ratios[lowerPercentileIndex];
    }

    private static Color BestContrastForeground(Color background)
    {
        Color light = Color.FromRgb(245, 245, 245);
        Color dark = Color.FromRgb(20, 20, 20);
        return ContrastRatio(background, light) >= ContrastRatio(background, dark) ? light : dark;
    }

    private static bool IsCjkOrFullwidth(char ch) =>
        ch is (>= '\u3000' and <= '\u30FF') or (>= '\u3400' and <= '\u4DBF') or (>= '\u4E00' and <= '\u9FFF')
            or (>= '\uAC00' and <= '\uD7AF') or (>= '\uFE30' and <= '\uFE4F') or (>= '\uFF00' and <= '\uFFEF');
}
