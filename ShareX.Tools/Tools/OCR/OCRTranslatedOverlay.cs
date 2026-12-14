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
using System.Text;

namespace ShareX.Tools;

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
    float SafeRight = 0f);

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
    float SafeRight);

internal static class OCRTranslationOverlayBuilder
{
    private sealed class MutableBlock
    {
        public SKRect Bounds;
        public string Text = string.Empty;
        public float FontSize;
        public bool StartsParagraph;
        public bool SameRow;
        public bool IsMultiColumnRow;
        public bool IsVerticalSource;
        public Color Background;
        public Color Foreground;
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
        float imageWidth = sourceBitmap?.Width > 0
            ? sourceBitmap.Width
            : result.Regions.Max(r => r.Bounds.Right) + 16f;

        int verticalCount = result.Lines.Count(line => line.Bounds.Height > line.Bounds.Width * 1.5f && line.Text.Length >= 2);
        bool isVertical = verticalCount * 2 >= result.Lines.Count;

        List<(SKRect Bounds, string Text, float FontSize, bool StartsParagraph, bool SameRow, bool MultiCol, bool MergeableParagraph)> rawBlocks =
            isVertical ? BuildVerticalRawBlocks(result) : BuildHorizontalRawBlocks(result, sourceBitmap);

        List<MutableBlock> merged = [];
        for (int i = 0; i < rawBlocks.Count; i++)
        {
            var cur = rawBlocks[i];
            (Color curBg, Color curFg) = SampleColors(sourceBitmap, cur.Bounds);

            if (cur.MergeableParagraph && merged.Count > 0 && !cur.StartsParagraph && !cur.SameRow)
            {
                MutableBlock prev = merged[^1];
                if (!prev.SameRow && !prev.IsMultiColumnRow &&
                    CanMergeParagraphBlocks(prev, cur, curBg, isVertical, imageWidth))
                {
                    prev.Bounds.Union(cur.Bounds);
                    prev.Text = JoinParagraphLines(prev.Text, cur.Text);
                    prev.FontSize = ((prev.FontSize * prev.LineBounds.Count) + cur.FontSize) / (prev.LineBounds.Count + 1);
                    prev.LineBounds.Add(cur.Bounds);
                    (prev.Background, prev.Foreground) = SampleColors(sourceBitmap, prev.Bounds);
                    continue;
                }
            }

            merged.Add(new MutableBlock
            {
                Bounds = cur.Bounds,
                Text = cur.Text,
                FontSize = cur.FontSize,
                StartsParagraph = cur.StartsParagraph,
                SameRow = cur.SameRow,
                IsMultiColumnRow = cur.MultiCol,
                IsVerticalSource = isVertical,
                Background = curBg,
                Foreground = curFg,
                LineBounds = [cur.Bounds]
            });
        }

        NormalizeBlockFontSizes(merged);

        // Compute median font size for heading boldness detection.
        List<float> sizes = [.. merged.Select(b => b.FontSize).OrderBy(s => s)];
        float medianFontSize = sizes.Count > 0 ? sizes[sizes.Count / 2] : 16f;

        TextAlignment[] alignments = DetectAlignments(merged, imageWidth, isRtlTarget);
        List<OCRTranslationBlock> finalBlocks = new(merged.Count);

        for (int i = 0; i < merged.Count; i++)
        {
            MutableBlock b = merged[i];
            (float safeLeft, float safeRight) = ComputeSafeHorizontalRange(merged, i, imageWidth);
            bool isSingleLine = !b.IsVerticalSource && b.LineBounds.Count == 1;
            bool isBold = sizes.Count >= 3 && b.FontSize >= medianFontSize * 1.18f;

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
                safeRight));
        }

        return finalBlocks;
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
                string seg = (i < translatedSegments.Count ? translatedSegments[i] : blocks[i].OriginalText).Trim();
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
        for (int i = 0; i < blocks.Count; i++)
        {
            string seg = (i < translatedSegments.Count ? translatedSegments[i] : blocks[i].OriginalText).Trim();
            if (seg.Length == 0)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                if (blocks[i].SameVisualRowAsPrevious)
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
        }

        return sb.ToString();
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

    private static List<(SKRect Bounds, string Text, float FontSize, bool StartsParagraph, bool SameRow, bool MultiCol, bool MergeableParagraph)> BuildVerticalRawBlocks(OCRResult result)
    {
        List<(SKRect, string, float, bool, bool, bool, bool)> blocks = new(result.Lines.Count);
        foreach (OCRTextLine line in result.Lines)
        {
            blocks.Add((line.Bounds, line.Text, Math.Max(10f, line.Height), line.StartsParagraph, false, false, true));
        }
        return blocks;
    }

    private static List<(SKRect Bounds, string Text, float FontSize, bool StartsParagraph, bool SameRow, bool MultiCol, bool MergeableParagraph)> BuildHorizontalRawBlocks(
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
            lineHeights.Add(Math.Max(8f, line.Height));
        }

        float medianH = lineHeights.Count > 0 ? MedianFloat(lineHeights) : 16f;
        List<float> columnLefts = DiscoverMultiLineColumnLefts(regionsPerLine, medianH);

        List<(SKRect, string, float, bool, bool, bool, bool)> blocks = [];

        for (int lineIdx = 0; lineIdx < result.Lines.Count; lineIdx++)
        {
            OCRTextLine line = result.Lines[lineIdx];
            List<OCRTextRegion> lineRegions = regionsPerLine[lineIdx];
            float fallbackH = lineHeights[lineIdx];

            if (lineRegions.Count <= 1)
            {
                float effFont = MeasureEffectiveFontSize(sourceBitmap, line.Bounds, fallbackH);
                blocks.Add((line.Bounds, line.Text, effFont, line.StartsParagraph, false, false, true));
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
                SKRect sliceBounds = slice[0].Bounds;
                for (int j = 1; j < slice.Count; j++)
                {
                    sliceBounds.Union(slice[j].Bounds);
                }

                string sliceText = string.Join(" ", slice.Select(r => r.Text));
                float effFont = MeasureEffectiveFontSize(sourceBitmap, sliceBounds, fallbackH);
                blocks.Add((sliceBounds, sliceText, effFont, c == 0 && line.StartsParagraph, c > 0, multiColumn, !multiColumn));
            }
        }

        return blocks;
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

    private static float MeasureEffectiveFontSize(SKBitmap? bitmap, SKRect bounds, float fallbackHeight)
    {
        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0 || bounds.Width < 8f || bounds.Height < 6f)
        {
            return fallbackHeight;
        }

        int bx0 = Math.Clamp((int)MathF.Floor(bounds.Left), 0, bitmap.Width - 1);
        int bx1 = Math.Clamp((int)MathF.Ceiling(bounds.Right), bx0, bitmap.Width - 1);
        int y0 = Math.Clamp((int)MathF.Floor(bounds.Top), 0, bitmap.Height - 1);
        int y1 = Math.Clamp((int)MathF.Ceiling(bounds.Bottom), y0, bitmap.Height - 1);
        int fullW = bx1 - bx0 + 1;
        int h = y1 - y0 + 1;
        if (fullW < 4 || h < 6)
        {
            return fallbackHeight;
        }

        // Sample border luminance across the full box width.
        List<float> borderLums = new(64);
        int bStep = Math.Max(1, fullW / 32);
        for (int x = bx0; x <= bx1; x += bStep)
        {
            SKColor cTop = bitmap.GetPixel(x, y0);
            SKColor cBot = bitmap.GetPixel(x, y1);
            borderLums.Add((0.299f * cTop.Red) + (0.587f * cTop.Green) + (0.114f * cTop.Blue));
            borderLums.Add((0.299f * cBot.Red) + (0.587f * cBot.Green) + (0.114f * cBot.Blue));
        }

        borderLums.Sort();
        float bgLum = borderLums[borderLums.Count / 2];

        // Sample across up to 5 distributed horizontal windows so both capitals/descenders at line edges
        // and slight page tilt are measured accurately without false shrinking.
        int chunkW = Math.Max(48, h * 3);
        int maxInkH = 0;

        static (float MaxDiff, float[] RowMax) ScanSlice(SKBitmap bmp, int xStart, int xEnd, int yStart, int yEnd, float bg)
        {
            int rows = yEnd - yStart + 1;
            float[] rowMax = new float[rows];
            float maxDiff = 0f;
            int stepX = Math.Max(1, (xEnd - xStart) / 96);
            for (int y = 0; y < rows; y++)
            {
                float rMax = 0f;
                for (int x = xStart; x <= xEnd; x += stepX)
                {
                    SKColor c = bmp.GetPixel(x, yStart + y);
                    float lum = (0.299f * c.Red) + (0.587f * c.Green) + (0.114f * c.Blue);
                    float diff = MathF.Abs(lum - bg);
                    if (diff > rMax)
                    {
                        rMax = diff;
                    }
                }
                rowMax[y] = rMax;
                if (rMax > maxDiff)
                {
                    maxDiff = rMax;
                }
            }
            return (maxDiff, rowMax);
        }

        int sliceCount = fullW <= chunkW ? 1 : Math.Clamp((fullW + chunkW - 1) / chunkW, 2, 5);
        for (int sIdx = 0; sIdx < sliceCount; sIdx++)
        {
            int sx0;
            int sx1;
            if (sliceCount == 1)
            {
                sx0 = bx0;
                sx1 = bx1;
            }
            else if (fullW <= chunkW * 5)
            {
                sx0 = bx0 + ((sIdx * fullW) / sliceCount);
                sx1 = sIdx == sliceCount - 1 ? bx1 : Math.Min(bx1, bx0 + (((sIdx + 1) * fullW) / sliceCount));
            }
            else
            {
                int center = bx0 + ((sIdx * (fullW - 1)) / (sliceCount - 1));
                sx0 = Math.Max(bx0, center - (chunkW / 2));
                sx1 = Math.Min(bx1, sx0 + chunkW);
            }

            (float maxDiff, float[] rowMax) = ScanSlice(bitmap, sx0, sx1, y0, y1, bgLum);
            if (maxDiff < 24f)
            {
                continue;
            }

            float thresh = Math.Max(18f, maxDiff * 0.25f);
            int minInkY = h;
            int maxInkY = -1;
            for (int y = 0; y < h; y++)
            {
                if (rowMax[y] >= thresh)
                {
                    if (y < minInkY) minInkY = y;
                    if (y > maxInkY) maxInkY = y;
                }
            }

            int sliceInkH = maxInkY >= minInkY ? (maxInkY - minInkY + 1) : 0;
            if (sliceInkH > maxInkH)
            {
                maxInkH = sliceInkH;
            }
        }

        int inkH = maxInkH;
        if (inkH < 6 || inkH * 1.85f >= fallbackHeight)
        {
            return fallbackHeight;
        }

        return Math.Clamp(inkH * 1.44f, Math.Max(8f, fallbackHeight * 0.55f), fallbackHeight);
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

    private static bool CanMergeParagraphBlocks(
        MutableBlock prev,
        (SKRect Bounds, string Text, float FontSize, bool StartsParagraph, bool SameRow, bool MultiCol, bool MergeableParagraph) curr,
        Color currBg,
        bool isVertical,
        float imageWidth)
    {
        float minSize = Math.Min(prev.FontSize, curr.FontSize);
        if (minSize <= 0f || Math.Max(prev.FontSize, curr.FontSize) / minSize >= 1.18f)
        {
            return false;
        }

        if (ColorDistance(prev.Background, currBg) > 55)
        {
            return false;
        }

        if (isVertical)
        {
            float overlapV = Math.Min(prev.Bounds.Bottom, curr.Bounds.Bottom) - Math.Max(prev.Bounds.Top, curr.Bounds.Top);
            return overlapV > 0f;
        }

        float verticalGap = curr.Bounds.Top - prev.Bounds.Bottom;
        if (verticalGap > minSize * 0.55f || verticalGap < -minSize * 0.35f)
        {
            return false;
        }

        float overlapH = Math.Min(prev.Bounds.Right, curr.Bounds.Right) - Math.Max(prev.Bounds.Left, curr.Bounds.Left);
        float minWidth = Math.Max(1f, Math.Min(prev.Bounds.Width, curr.Bounds.Width));
        if (overlapH < minWidth * 0.25f)
        {
            return false;
        }

        // Keep distinct centered sentences separate (e.g. a 2-line centered subtitle where line 1 already ends
        // with terminal punctuation like '.' and line 2 starts indented/centered below it).
        SKRect prevLastLine = prev.LineBounds[^1];
        float leftDiff = MathF.Abs(curr.Bounds.Left - prevLastLine.Left);
        float midDiff = MathF.Abs(curr.Bounds.MidX - prevLastLine.MidX);
        bool prevEndsSentence = EndsWithSentencePunctuation(prev.Text);

        if (prevEndsSentence && leftDiff > Math.Max(12f, minSize * 0.85f))
        {
            return false;
        }

        if (StartsWithListMarker(curr.Text) || prev.Text.TrimEnd().EndsWith(':'))
        {
            return false;
        }

        if (EndsWithQuotedSentence(prev.Text) && StartsWithOpeningQuote(curr.Text))
        {
            return false;
        }

        if (IsFullyParenthesized(prev.Text) && curr.Text.TrimStart().StartsWith('('))
        {
            return false;
        }

        // Don't merge a centered line with a non-centered line, or a short centered heading into a wider centered subtitle.
        bool prevCentered = IsCenteredOnPage(prevLastLine, imageWidth);
        bool currCentered = IsCenteredOnPage(curr.Bounds, imageWidth);
        if (prevCentered && currCentered && prevLastLine.Width < curr.Bounds.Width * 0.80f)
        {
            return false;
        }

        if (prevCentered != currCentered && leftDiff > Math.Max(14f, minSize * 0.9f) && midDiff > Math.Max(14f, minSize * 0.9f))
        {
            return false;
        }

        return true;
    }

    private static void NormalizeBlockFontSizes(List<MutableBlock> blocks)
    {
        if (blocks.Count < 2)
        {
            return;
        }

        List<float> sorted = [.. blocks.Select(b => b.FontSize).OrderBy(s => s)];
        List<(float Anchor, float Median, float Min, float Max)> clusters = [];

        int start = 0;
        while (start < sorted.Count)
        {
            float anchor = sorted[start];
            int end = start + 1;
            while (end < sorted.Count && anchor > 0f &&
                   (sorted[end] / sorted[end - 1]) <= 1.14f &&
                   (sorted[end] / anchor) <= 1.24f)
            {
                end++;
            }

            float median = sorted[start + ((end - start) / 2)];
            clusters.Add((anchor, median, sorted[start], sorted[end - 1]));
            start = end;
        }

        foreach (MutableBlock b in blocks)
        {
            foreach (var cluster in clusters)
            {
                if (b.FontSize >= cluster.Min && b.FontSize <= cluster.Max)
                {
                    b.FontSize = cluster.Median;
                    break;
                }
            }
        }

        List<float> tableSizes = [.. blocks.Where(b => b.IsMultiColumnRow).Select(b => b.FontSize)];
        if (tableSizes.Count >= 4)
        {
            float tableMedian = MedianFloat(tableSizes);
            if (tableMedian > 0f)
            {
                foreach (MutableBlock b in blocks)
                {
                    if (b.IsMultiColumnRow && b.FontSize >= tableMedian * 0.65f && b.FontSize <= tableMedian * 1.45f)
                    {
                        b.FontSize = tableMedian;
                    }
                }
            }
        }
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
        return MathF.Abs(bounds.MidX - (imageWidth * 0.5f)) <= centerTol;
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

    private static bool EndsWithSentencePunctuation(string text)
    {
        ReadOnlySpan<char> trimmed = text.AsSpan().TrimEnd();
        if (trimmed.Length == 0)
        {
            return false;
        }

        char last = trimmed[^1];
        if (last is '"' or '\'' or ')' or ']' or '»' or '”' or '’' && trimmed.Length >= 2)
        {
            last = trimmed[^2];
        }

        return last is '.' or '!' or '?' or '\u2026' or '。' or '！' or '？' or '؟';
    }

    private static bool StartsWithListMarker(string text)
    {
        ReadOnlySpan<char> trimmed = text.AsSpan().TrimStart();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (trimmed[0] is '•' or '●' or '▪' or '◦' or '‣')
        {
            return true;
        }

        if (trimmed.Length >= 2 && trimmed[0] is '-' or '–' or '—' or '*' && trimmed[1] == ' ')
        {
            return true;
        }

        int digits = 0;
        while (digits < trimmed.Length && char.IsAsciiDigit(trimmed[digits]))
        {
            digits++;
        }

        return digits > 0 && digits + 1 < trimmed.Length && trimmed[digits] is '.' or ')' && trimmed[digits + 1] == ' ';
    }

    private static bool EndsWithQuotedSentence(string text)
    {
        ReadOnlySpan<char> trimmed = text.AsSpan().TrimEnd();
        return trimmed.Length >= 2 &&
            trimmed[^1] is '"' or '”' or '»' or '’' or '\'' &&
            EndsWithSentencePunctuation(text);
    }

    private static bool StartsWithOpeningQuote(string text)
    {
        ReadOnlySpan<char> trimmed = text.AsSpan().TrimStart();
        return trimmed.Length > 0 && trimmed[0] is '"' or '“' or '«' or '‘';
    }

    private static bool IsFullyParenthesized(string text)
    {
        ReadOnlySpan<char> trimmed = text.AsSpan().Trim();
        if (trimmed.Length < 3 || trimmed[0] != '(' || trimmed[^1] != ')')
        {
            return false;
        }

        int depth = 0;
        for (int i = 0; i < trimmed.Length; i++)
        {
            if (trimmed[i] == '(') depth++;
            else if (trimmed[i] == ')') depth--;
            if (depth == 0 && i < trimmed.Length - 1)
            {
                return false;
            }
        }

        return depth == 0;
    }

    private static int ColorDistance(Color a, Color b)
    {
        int dr = a.R - b.R;
        int dg = a.G - b.G;
        int db = a.B - b.B;
        return (int)Math.Sqrt((dr * dr) + (dg * dg) + (db * db));
    }

    private static string JoinParagraphLines(string a, string b)
    {
        if (string.IsNullOrEmpty(a))
        {
            return b;
        }

        if (string.IsNullOrEmpty(b))
        {
            return a;
        }

        if (IsCjkOrFullwidth(a[^1]) || IsCjkOrFullwidth(b[0]))
        {
            return a + b;
        }

        return a + " " + b;
    }

    private static (Color Background, Color Foreground) SampleColors(SKBitmap? bitmap, SKRect bounds)
    {
        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return (Color.FromRgb(255, 255, 255), Color.FromRgb(20, 20, 20));
        }

        int x0 = Math.Clamp((int)MathF.Floor(bounds.Left) - 3, 0, bitmap.Width - 1);
        int y0 = Math.Clamp((int)MathF.Floor(bounds.Top) - 3, 0, bitmap.Height - 1);
        int x1 = Math.Clamp((int)MathF.Ceiling(bounds.Right) + 3, x0, bitmap.Width - 1);
        int y1 = Math.Clamp((int)MathF.Ceiling(bounds.Bottom) + 3, y0, bitmap.Height - 1);

        List<byte> bgR = [];
        List<byte> bgG = [];
        List<byte> bgB = [];

        int stepX = Math.Max(1, (x1 - x0) / 48);
        int stepY = Math.Max(1, (y1 - y0) / 24);

        for (int x = x0; x <= x1; x += stepX)
        {
            SKColor topPx = bitmap.GetPixel(x, y0);
            SKColor botPx = bitmap.GetPixel(x, y1);
            bgR.Add(topPx.Red); bgG.Add(topPx.Green); bgB.Add(topPx.Blue);
            bgR.Add(botPx.Red); bgG.Add(botPx.Green); bgB.Add(botPx.Blue);
        }

        for (int y = y0; y <= y1; y += stepY)
        {
            SKColor leftPx = bitmap.GetPixel(x0, y);
            SKColor rightPx = bitmap.GetPixel(x1, y);
            bgR.Add(leftPx.Red); bgG.Add(leftPx.Green); bgB.Add(leftPx.Blue);
            bgR.Add(rightPx.Red); bgG.Add(rightPx.Green); bgB.Add(rightPx.Blue);
        }

        byte medR = MedianByte(bgR);
        byte medG = MedianByte(bgG);
        byte medB = MedianByte(bgB);
        Color bg = Color.FromRgb(medR, medG, medB);

        int ix0 = Math.Clamp((int)MathF.Floor(bounds.Left), 0, bitmap.Width - 1);
        int iy0 = Math.Clamp((int)MathF.Floor(bounds.Top), 0, bitmap.Height - 1);
        int ix1 = Math.Clamp((int)MathF.Ceiling(bounds.Right), ix0, bitmap.Width - 1);
        int iy1 = Math.Clamp((int)MathF.Ceiling(bounds.Bottom), iy0, bitmap.Height - 1);

        int iStepX = Math.Max(1, (ix1 - ix0) / 48);
        int iStepY = Math.Max(1, (iy1 - iy0) / 24);

        List<(int Dist, SKColor Color)> fgSamples = [];
        int maxDist = 0;

        for (int y = iy0; y <= iy1; y += iStepY)
        {
            for (int x = ix0; x <= ix1; x += iStepX)
            {
                SKColor px = bitmap.GetPixel(x, y);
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
        if (fgSamples.Count > 0 && maxDist > 0)
        {
            int cut = (int)(maxDist * 0.65);
            long sumR = 0, sumG = 0, sumB = 0;
            int count = 0;
            foreach (var sample in fgSamples)
            {
                if (sample.Dist >= cut)
                {
                    sumR += sample.Color.Red;
                    sumG += sample.Color.Green;
                    sumB += sample.Color.Blue;
                    count++;
                }
            }

            fg = count > 0
                ? Color.FromRgb((byte)(sumR / count), (byte)(sumG / count), (byte)(sumB / count))
                : Color.FromRgb(20, 20, 20);
        }
        else
        {
            fg = Color.FromRgb(20, 20, 20);
        }

        if (ContrastRatio(bg, fg) < 4.5)
        {
            Color softLight = Color.FromRgb(245, 245, 245);
            Color softDark = Color.FromRgb(20, 20, 20);
            double lightRatio = ContrastRatio(bg, softLight);
            double darkRatio = ContrastRatio(bg, softDark);
            if (Math.Max(lightRatio, darkRatio) >= 4.5)
            {
                fg = lightRatio >= darkRatio ? softLight : softDark;
            }
            else
            {
                fg = ContrastRatio(bg, Colors.White) >= ContrastRatio(bg, Colors.Black) ? Colors.White : Colors.Black;
            }
        }

        return (bg, fg);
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

    private static bool IsCjkOrFullwidth(char ch) =>
        ch is (>= '\u3000' and <= '\u30FF') or (>= '\u3400' and <= '\u4DBF') or (>= '\u4E00' and <= '\u9FFF')
            or (>= '\uAC00' and <= '\uD7AF') or (>= '\uFE30' and <= '\uFE4F') or (>= '\uFF00' and <= '\uFFEF');
}
