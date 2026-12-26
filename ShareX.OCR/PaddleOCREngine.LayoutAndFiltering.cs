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

using SkiaSharp;

namespace ShareX.OCR;

public sealed partial class PaddleOCREngine
{
    private static bool HasReliableText(RecognizedLine[] details)
    {
        for (int i = 0; i < details.Length; i++)
        {
            if (details[i].Score >= 0.85f && details[i].Text.Trim().Length >= 4)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasReliableText(string[] texts, RecognizedLine[] details)
    {
        for (int i = 0; i < texts.Length; i++)
        {
            if (details[i].Score >= 0.85f && texts[i].Trim().Length >= 4)
            {
                return true;
            }
        }

        return false;
    }

    private static float GetMedianReliableCropHeight(SKBitmap[] crops, string[] texts, RecognizedLine[] details)
    {
        List<int> heights = [];
        for (int i = 0; i < texts.Length; i++)
        {
            if (details[i].Score >= 0.85f && texts[i].Trim().Length >= 4)
            {
                heights.Add(crops[i].Height);
            }
        }

        if (heights.Count == 0)
        {
            return 20f;
        }

        heights.Sort();
        return heights[heights.Count / 2];
    }

    private static bool PageHasMultiCharGreek(string[] texts, RecognizedLine[] details)
    {
        for (int i = 0; i < texts.Length; i++)
        {
            if (details[i].Score >= 0.75f && texts[i].Count(TextPostProcessor.IsGreek) >= 2)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLikelySmallSquareIcon(
        SKPoint[] box,
        string text,
        string eslavText,
        float score,
        float angleDeg,
        bool hasReliableText,
        float medianReliableHeight,
        bool pageHasMultiCharGreek)
    {
        float boxW = Math.Max(SKPoint.Distance(box[0], box[1]), SKPoint.Distance(box[3], box[2]));
        float boxH = Math.Max(SKPoint.Distance(box[0], box[3]), SKPoint.Distance(box[1], box[2]));
        float maxIconDim = Math.Max(48f, medianReliableHeight * 2.2f);
        if (!hasReliableText || boxW > maxIconDim || boxH > maxIconDim)
        {
            return false;
        }

        float aspect = boxW / Math.Max(1f, boxH);
        if (aspect is < 0.60f or > 1.65f)
        {
            return false;
        }

        string trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return true;
        }

        if (trimmed.Length != 1)
        {
            return false;
        }

        char c = trimmed[0];
        return c is '©' or '®' or '℗' or '•' or '·' or '°' or '✓' or '✔' or '☑' or '☐' or '○' or '◯' or '◉' or '◎'
                or 'Ø' or 'ø' or '⊗' or '⊘' or '⊕' or '⊙' or '●' ||
            c is >= '\u2460' and <= '\u24FF' ||
            (!pageHasMultiCharGreek && c is 'Θ' or 'θ' or 'Φ' or 'φ' or 'Ο') ||
            (c is '0' or 'O' or 'o' or 'v' or 'V' or 'C' or 'c' or 'U' or 'u' or 'Q' or 'D' &&
                (eslavText.Trim().Length == 0 || score < 0.90f || MathF.Abs(angleDeg) >= 8f));
    }

    private static bool IsVisualRowIcon(
        IReadOnlyList<SKPoint[]> boxes,
        SKBitmap[] crops,
        string[] texts,
        RecognizedLine[] details,
        int index,
        bool hasReliableText,
        float medianReliableHeight)
    {
        if (!hasReliableText)
        {
            return false;
        }

        string trimmed = texts[index].Trim();
        if (trimmed.Length != 1)
        {
            return false;
        }

        SKPoint[] box = boxes[index];
        float boxW = Math.Max(SKPoint.Distance(box[0], box[1]), SKPoint.Distance(box[3], box[2]));
        float boxH = Math.Max(SKPoint.Distance(box[0], box[3]), SKPoint.Distance(box[1], box[2]));
        float maxIconDim = Math.Max(48f, medianReliableHeight * 2.2f);
        if (boxW > maxIconDim || boxH > maxIconDim)
        {
            return false;
        }

        float boxAspect = boxW / Math.Max(1f, boxH);
        if (boxAspect is < 0.60f or > 1.65f)
        {
            return false;
        }

        if (!TextPostProcessor.AnalyzeSingleGlyphShape(crops[index], out float inkAspect, out bool hasEnclosedHole))
        {
            return false;
        }

        char c = trimmed[0];

        // Rule B: Enclosed circular/square glyph shape contradicting a non-enclosed character (e.g., circular check read as 'T').
        if (inkAspect is >= 0.84f and <= 1.22f && hasEnclosedHole && IsNonEnclosedCharacter(c))
        {
            return true;
        }

        // Rule C: Standalone square glyph sitting immediately to the left of reliable row text.
        SKRect curBounds = Geometry.GetBounds(box);
        float maxNeighborGap = Math.Max(32f, boxH * 2.8f);
        int neighborIdx = -1;
        float bestGap = float.MaxValue;

        for (int j = 0; j < boxes.Count; j++)
        {
            if (j == index || details[j].Score < 0.85f || texts[j].Trim().Length < 4)
            {
                continue;
            }

            SKRect other = Geometry.GetBounds(boxes[j]);
            float overlapV = Math.Min(curBounds.Bottom, other.Bottom) - Math.Max(curBounds.Top, other.Top);
            float minH = Math.Max(1f, Math.Min(curBounds.Height, other.Height));
            if (overlapV < minH * 0.40f)
            {
                continue;
            }

            float gap = other.Left - curBounds.Right;
            if (gap >= 2f && gap <= maxNeighborGap && gap < bestGap)
            {
                bestGap = gap;
                neighborIdx = j;
            }
        }

        if (neighborIdx >= 0)
        {
            if (inkAspect is >= 0.72f and <= 1.30f &&
                TextPostProcessor.TrySampleForegroundColor(crops[index], out SKColor iconFg) &&
                TextPostProcessor.TrySampleForegroundColor(crops[neighborIdx], out SKColor textFg))
            {
                int dr = iconFg.Red - textFg.Red;
                int dg = iconFg.Green - textFg.Green;
                int db = iconFg.Blue - textFg.Blue;
                float colorDist = MathF.Sqrt((dr * dr) + (dg * dg) + (db * db));
                if (colorDist >= 75f)
                {
                    return true;
                }
            }

            if (details[index].Score < 0.88f && inkAspect is >= 0.84f and <= 1.22f && c is not (>= '1' and <= '9'))
            {
                return true;
            }
        }

        // Rule D: Isolated crosshair/close symbol (e.g. circled '*'/'×' icon) with no nearby same-row text.
        if (c is '*' or '×' && boxAspect is >= 0.75f and <= 1.45f)
        {
            bool hasCloseRowText = false;
            for (int j = 0; j < boxes.Count; j++)
            {
                if (j == index || texts[j].Trim().Length == 0)
                {
                    continue;
                }

                SKRect other = Geometry.GetBounds(boxes[j]);
                float overlapV = Math.Min(curBounds.Bottom, other.Bottom) - Math.Max(curBounds.Top, other.Top);
                if (overlapV < Math.Max(1f, Math.Min(curBounds.Height, other.Height)) * 0.40f)
                {
                    continue;
                }

                float horizGap = Math.Max(other.Left - curBounds.Right, curBounds.Left - other.Right);
                if (horizGap <= maxNeighborGap)
                {
                    hasCloseRowText = true;
                    break;
                }
            }

            if (!hasCloseRowText)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsNonEnclosedCharacter(char c) =>
        c is 'C' or 'E' or 'F' or 'G' or 'H' or 'I' or 'J' or 'K' or 'L' or 'M' or 'N' or 'S' or 'T' or 'U' or 'V' or 'W' or 'X' or 'Y' or 'Z'
            or 'c' or 'f' or 'h' or 'i' or 'j' or 'k' or 'l' or 'm' or 'n' or 'r' or 's' or 't' or 'u' or 'v' or 'w' or 'x' or 'y' or 'z'
            or '1' or '2' or '3' or '5' or '7' or '*' or '+' or '×'
            or 'Г' or 'Е' or 'Ж' or 'З' or 'И' or 'Й' or 'К' or 'Л' or 'М' or 'Н' or 'П' or 'С' or 'Т' or 'У' or 'Х' or 'Ц' or 'Ч' or 'Ш' or 'Щ' or 'Э' or 'І' or 'Ї' or 'Є' or 'Ґ'
            or 'г' or 'е' or 'ж' or 'з' or 'и' or 'й' or 'к' or 'л' or 'м' or 'н' or 'п' or 'с' or 'т' or 'у' or 'х' or 'ц' or 'ч' or 'ш' or 'щ' or 'э' or 'і' or 'ї' or 'є' or 'ґ';

    // Filters periodic geometric patterns misread as low-diversity loop characters (e.g. notebook wire spirals read as "CCCCCCCCCCC" / "ecceceecee" / "JJJJJJJJJJ").
    internal static bool IsRepeatingGeometricNoise(
        string text,
        float score,
        bool isRotated,
        bool hasReliableText)
    {
        if (!hasReliableText || !isRotated)
        {
            return false;
        }

        string compact = TextPostProcessor.WhitespaceRegex().Replace(text, string.Empty);
        if (compact.Length < 4 || compact.Any(char.IsDigit))
        {
            return false;
        }

        Dictionary<char, int> counts = [];
        int loopChars = 0;
        foreach (char ch in compact)
        {
            counts[ch] = counts.TryGetValue(ch, out int n) ? n + 1 : 1;
            if (ch is 'c' or 'C' or 'e' or 'o' or 'O' or 'u' or 'U' or 'с' or 'С' or 'е' or 'о' or 'О' or 'و' or 'q' or 'n')
            {
                loopChars++;
            }
        }

        if (counts.Count <= 2 && compact.Length >= 5 && score < 0.94f)
        {
            return true;
        }

        if (score >= 0.85f)
        {
            return false;
        }

        int topTwo = counts.Values.OrderByDescending(static v => v).Take(2).Sum();
        return (loopChars * 4 >= compact.Length * 3) && (topTwo * 4 >= compact.Length * 3);
    }

    private static List<DetectedTextBox> SplitMergedColumnBoxes(SKImage paddedImage, List<DetectedTextBox> detected)
    {
        if (detected.Count == 0 || paddedImage.Width <= 0 || paddedImage.Height <= 0)
        {
            return detected;
        }

        List<SKPoint[]> boxes = [.. detected.Select(static d => d.Box)];
        List<float> horizHeights = [];
        List<float> horizAnglesRad = [];
        SKRect[] boundsArr = new SKRect[boxes.Count];
        bool[] isNearHoriz = new bool[boxes.Count];

        for (int i = 0; i < boxes.Count; i++)
        {
            if (detected[i].PreCropped != null || detected[i].IsCurved)
            {
                boundsArr[i] = Geometry.GetBounds(boxes[i]);
                continue;
            }

            SKPoint[] box = boxes[i];
            SKRect rect = Geometry.GetBounds(box);
            boundsArr[i] = rect;

            SKPoint xEdge = box[1] - box[0];
            float width = Math.Max(xEdge.Length, SKPoint.Distance(box[3], box[2]));
            float height = Math.Max(SKPoint.Distance(box[0], box[3]), SKPoint.Distance(box[1], box[2]));
            float angleRad = MathF.Atan2(xEdge.Y, xEdge.X);
            float angleDeg = angleRad * (180f / MathF.PI);

            if (height >= 6f && width > height * 1.2f && MathF.Abs(angleDeg) < 8f)
            {
                isNearHoriz[i] = true;
                horizHeights.Add(height);
                horizAnglesRad.Add(angleRad);
            }
        }

        if (horizHeights.Count == 0)
        {
            return detected;
        }

        horizHeights.Sort();
        float medianH = horizHeights[horizHeights.Count / 2];
        horizAnglesRad.Sort();
        float medianAngleRad = horizAnglesRad[horizAnglesRad.Count / 2];

        List<float> columnLefts = DiscoverTableColumnBoundaries(boxes, boundsArr, isNearHoriz, medianH, medianAngleRad);

        List<DetectedTextBox> result = new(detected.Count + 4);
        for (int i = 0; i < detected.Count; i++)
        {
            if (detected[i].PreCropped != null || detected[i].IsCurved)
            {
                result.Add(detected[i]);
                continue;
            }

            SKPoint[] box = boxes[i];
            float boxWidth = Math.Max(SKPoint.Distance(box[0], box[1]), SKPoint.Distance(box[3], box[2]));
            float boxHeight = Math.Max(SKPoint.Distance(box[0], box[3]), SKPoint.Distance(box[1], box[2]));
            if (!isNearHoriz[i] || boxWidth < boxHeight * 3.5f || boxHeight < 8f)
            {
                result.Add(detected[i]);
                continue;
            }

            List<SKPoint[]>? split = TrySplitWideHorizontalBox(paddedImage, box, boundsArr[i], columnLefts, medianAngleRad);
            if (split != null && split.Count > 1)
            {
                foreach (SKPoint[] sub in split)
                {
                    result.Add(new DetectedTextBox(sub));
                }
            }
            else
            {
                result.Add(detected[i]);
            }
        }

        return result;
    }

    private static List<float> DiscoverTableColumnBoundaries(
        IReadOnlyList<SKPoint[]> boxes,
        SKRect[] boundsArr,
        bool[] isNearHoriz,
        float medianH,
        float medianAngleRad)
    {
        float cos = MathF.Cos(medianAngleRad);
        float sin = MathF.Sin(medianAngleRad);
        float ProjX(float x, float y) => (x * cos) + (y * sin);
        float ProjY(float x, float y) => (-x * sin) + (y * cos);

        float rowTol = Math.Max(6f, medianH * 0.55f);
        List<int> horizIndices = [];
        for (int i = 0; i < boundsArr.Length; i++)
        {
            if (isNearHoriz[i])
            {
                horizIndices.Add(i);
            }
        }

        horizIndices.Sort((a, b) => ProjY(boundsArr[a].MidX, boundsArr[a].MidY).CompareTo(ProjY(boundsArr[b].MidX, boundsArr[b].MidY)));

        List<List<int>> rows = [];
        List<float> rowCenters = [];
        foreach (int idx in horizIndices)
        {
            float cy = ProjY(boundsArr[idx].MidX, boundsArr[idx].MidY);
            bool placed = false;
            for (int r = rows.Count - 1; r >= 0; r--)
            {
                if (MathF.Abs(cy - rowCenters[r]) <= rowTol)
                {
                    rows[r].Add(idx);
                    rowCenters[r] = rows[r].Average(k => ProjY(boundsArr[k].MidX, boundsArr[k].MidY));
                    placed = true;
                    break;
                }
            }

            if (!placed)
            {
                rows.Add([idx]);
                rowCenters.Add(cy);
            }
        }

        float minRowGap = Math.Max(8f, medianH * 0.45f);
        List<float> candidateLefts = [];
        foreach (List<int> row in rows)
        {
            if (row.Count < 2)
            {
                continue;
            }

            row.Sort((a, b) =>
            {
                float ax = (boxes[a][0].X + boxes[a][3].X) * 0.5f;
                float bx = (boxes[b][0].X + boxes[b][3].X) * 0.5f;
                return ax.CompareTo(bx);
            });

            for (int k = 1; k < row.Count; k++)
            {
                SKPoint[] prevBox = boxes[row[k - 1]];
                SKPoint[] currBox = boxes[row[k]];
                float prevRight = ProjX((prevBox[1].X + prevBox[2].X) * 0.5f, (prevBox[1].Y + prevBox[2].Y) * 0.5f);
                float currLeft = ProjX((currBox[0].X + currBox[3].X) * 0.5f, (currBox[0].Y + currBox[3].Y) * 0.5f);
                if (currLeft - prevRight >= minRowGap)
                {
                    candidateLefts.Add(currLeft);
                }
            }
        }

        if (candidateLefts.Count < 2)
        {
            return [];
        }

        candidateLefts.Sort();
        float clusterTol = Math.Max(8f, medianH * 0.6f);
        List<float> confirmed = [];
        int start = 0;
        while (start < candidateLefts.Count)
        {
            int end = start + 1;
            while (end < candidateLefts.Count && candidateLefts[end] - candidateLefts[start] <= clusterTol)
            {
                end++;
            }

            if (end - start >= 2)
            {
                confirmed.Add(candidateLefts[start + ((end - start) / 2)]);
            }

            start = end;
        }

        return confirmed;
    }

    private static List<SKPoint[]>? TrySplitWideHorizontalBox(
        SKImage paddedImage,
        SKPoint[] box,
        SKRect rect,
        List<float> columnLefts,
        float medianAngleRad)
    {
        using SKBitmap crop = TextRecognizer.CropBox(paddedImage, box, out _, out _);
        int w = crop.Width;
        int h = crop.Height;
        if (w < 40 || h < 6)
        {
            return null;
        }

        List<float> borderLums = new((w * 2) + 8);
        for (int x = 0; x < w; x++)
        {
            SKColor cTop = crop.GetPixel(x, 0);
            SKColor cBot = crop.GetPixel(x, h - 1);
            borderLums.Add((0.299f * cTop.Red) + (0.587f * cTop.Green) + (0.114f * cTop.Blue));
            borderLums.Add((0.299f * cBot.Red) + (0.587f * cBot.Green) + (0.114f * cBot.Blue));
        }

        borderLums.Sort();
        float bgLum = borderLums[borderLums.Count / 2];

        float maxDiff = 0f;
        float[] colMaxDiff = new float[w];
        for (int x = 0; x < w; x++)
        {
            float cMax = 0f;
            for (int y = 0; y < h; y++)
            {
                SKColor c = crop.GetPixel(x, y);
                float lum = (0.299f * c.Red) + (0.587f * c.Green) + (0.114f * c.Blue);
                float diff = MathF.Abs(lum - bgLum);
                if (diff > cMax)
                {
                    cMax = diff;
                }
            }
            colMaxDiff[x] = cMax;
            if (cMax > maxDiff)
            {
                maxDiff = cMax;
            }
        }

        if (maxDiff < 24f)
        {
            return null;
        }

        float thresh = Math.Max(18f, maxDiff * 0.25f);
        int minInkY = h;
        int maxInkY = -1;
        bool[] colInk = new bool[w];
        for (int x = 0; x < w; x++)
        {
            if (colMaxDiff[x] < thresh)
            {
                continue;
            }

            colInk[x] = true;
            for (int y = 0; y < h; y++)
            {
                SKColor c = crop.GetPixel(x, y);
                float lum = (0.299f * c.Red) + (0.587f * c.Green) + (0.114f * c.Blue);
                if (MathF.Abs(lum - bgLum) >= thresh)
                {
                    if (y < minInkY) minInkY = y;
                    if (y > maxInkY) maxInkY = y;
                }
            }
        }

        if (maxInkY < minInkY)
        {
            return null;
        }

        int inkH = Math.Max(6, maxInkY - minInkY + 1);
        List<(int StartX, int EndX, int Width)> gaps = [];
        int firstInkX = -1;
        int lastInkX = -1;
        bool inGap = false;
        int gapStart = 0;

        for (int x = 0; x < w; x++)
        {
            if (colInk[x])
            {
                if (firstInkX < 0)
                {
                    firstInkX = x;
                }
                lastInkX = x;
                if (inGap)
                {
                    gaps.Add((gapStart, x - 1, x - gapStart));
                    inGap = false;
                }
            }
            else if (firstInkX >= 0 && !inGap)
            {
                inGap = true;
                gapStart = x;
            }
        }

        if (gaps.Count == 0 || firstInkX < 0)
        {
            return null;
        }

        float minSegmentSpan = Math.Max(8f, inkH * 0.5f);
        float tableGapMin = Math.Max(8f, inkH * 0.65f);
        float tableEdgeTol = Math.Max(10f, rect.Height * 0.65f);
        float standaloneGapMin = Math.Max(26f, inkH * 2.2f);
        float cos = MathF.Cos(medianAngleRad);
        float sin = MathF.Sin(medianAngleRad);

        List<(int StartX, int EndX, int Width)> splitGaps = [];
        foreach (var gap in gaps)
        {
            if ((gap.StartX - firstInkX) < minSegmentSpan || (lastInkX - gap.EndX) < minSegmentSpan)
            {
                continue;
            }

            bool matchesTableCol = false;
            if (gap.Width >= tableGapMin && columnLefts.Count > 0)
            {
                float frac = (gap.EndX + 1f) / Math.Max(1f, w);
                SKPoint topPt = LerpPoint(box[0], box[1], frac);
                SKPoint botPt = LerpPoint(box[3], box[2], frac);
                float midX = (topPt.X + botPt.X) * 0.5f;
                float midY = (topPt.Y + botPt.Y) * 0.5f;
                float projRight = (midX * cos) + (midY * sin);

                foreach (float colLeft in columnLefts)
                {
                    if (MathF.Abs(projRight - colLeft) <= tableEdgeTol)
                    {
                        matchesTableCol = true;
                        break;
                    }
                }
            }

            if (matchesTableCol || gap.Width >= standaloneGapMin)
            {
                splitGaps.Add(gap);
            }
        }

        if (splitGaps.Count == 0)
        {
            return null;
        }

        List<SKPoint[]> subBoxes = new(splitGaps.Count + 1);
        float cropW = Math.Max(1f, w);
        float segLeft = 0f;
        foreach (var gap in splitGaps)
        {
            float pad = Math.Min(2f, gap.Width * 0.15f);
            float segRight = gap.StartX + pad;
            if (segRight - segLeft >= minSegmentSpan)
            {
                subBoxes.Add(SliceBoxByFraction(box, segLeft / cropW, segRight / cropW));
            }
            segLeft = gap.EndX - pad;
        }

        if (cropW - segLeft >= minSegmentSpan)
        {
            subBoxes.Add(SliceBoxByFraction(box, segLeft / cropW, 1f));
        }

        return subBoxes.Count > 1 ? subBoxes : null;
    }

    private static SKPoint[] SliceBoxByFraction(SKPoint[] box, float fracLeft, float fracRight)
    {
        float t0 = Math.Clamp(fracLeft, 0f, 1f);
        float t1 = Math.Clamp(fracRight, 0f, 1f);
        SKPoint topLeft = LerpPoint(box[0], box[1], t0);
        SKPoint topRight = LerpPoint(box[0], box[1], t1);
        SKPoint botRight = LerpPoint(box[3], box[2], t1);
        SKPoint botLeft = LerpPoint(box[3], box[2], t0);
        return [topLeft, topRight, botRight, botLeft];
    }

    private static SKPoint LerpPoint(SKPoint a, SKPoint b, float t) =>
        new(a.X + ((b.X - a.X) * t), a.Y + ((b.Y - a.Y) * t));

    // Recovers vertical CJK (tategaki) speech bubbles where the horizontal-biased DB detector
    // accidentally sliced tightly spaced columns horizontally (e.g. "持運少 / っべ佐 / てとの")
    // or produced mixed horizontal + vertical overlapping boxes. Strictly gated so clean horizontal
    // CJK menus/lists/paragraphs are never touched.
    private void TryRecoverVerticalCjkClusters(SKBitmap sourceBitmap, List<OCRTextRegion> regions, float minScore)
    {
        if (regions.Count < 2 || sourceBitmap.Width < 24 || sourceBitmap.Height < 36 || _cjkModelFolder == null)
        {
            return;
        }

        List<int> candidateIndices = [];
        List<float> charSizes = [];
        for (int i = 0; i < regions.Count; i++)
        {
            OCRTextRegion r = regions[i];
            if (r.IsCurved || !TextPostProcessor.HasCjk(r.Text))
            {
                continue;
            }

            SKRect b = r.Bounds;
            int cjkCount = r.Text.Count(TextPostProcessor.IsCjk);
            // Skip long horizontal CJK sentences (e.g. book paragraphs).
            if (b.Width >= b.Height * 2.5f && cjkCount >= 7)
            {
                continue;
            }

            candidateIndices.Add(i);
            charSizes.Add(Math.Min(b.Width, b.Height));
        }

        if (candidateIndices.Count < 2)
        {
            return;
        }

        charSizes.Sort();
        float medianCharDim = Math.Max(8f, charSizes[charSizes.Count / 2]);
        float clusterGap = Math.Max(22f, medianCharDim * 1.45f);

        // Build spatial clusters via union-find.
        int n = candidateIndices.Count;
        int[] parent = new int[n];
        for (int i = 0; i < n; i++) parent[i] = i;
        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        for (int i = 0; i < n; i++)
        {
            SKRect bi = regions[candidateIndices[i]].Bounds;
            for (int j = i + 1; j < n; j++)
            {
                SKRect bj = regions[candidateIndices[j]].Bounds;
                float dx = Math.Max(0f, Math.Max(bi.Left - bj.Right, bj.Left - bi.Right));
                float dy = Math.Max(0f, Math.Max(bi.Top - bj.Bottom, bj.Top - bi.Bottom));
                if (dx <= clusterGap && dy <= clusterGap)
                {
                    int ri = Find(i);
                    int rj = Find(j);
                    if (ri != rj)
                    {
                        parent[ri] = rj;
                    }
                }
            }
        }

        Dictionary<int, List<int>> clusters = [];
        for (int i = 0; i < n; i++)
        {
            int root = Find(i);
            if (!clusters.TryGetValue(root, out List<int>? list))
            {
                list = [];
                clusters[root] = list;
            }
            list.Add(candidateIndices[i]);
        }

        TextRecognizer? cjkRecognizer = null;
        HashSet<int> toRemove = [];
        List<OCRTextRegion> toAdd = [];

        foreach (List<int> cluster in clusters.Values)
        {
            if (cluster.Count < 2)
            {
                continue;
            }

            // Compute initial union bounds and absorb any touching short pure-garbage fragments
            // (e.g. a lone "↑", "<", "3", "I\"" that is really a misread CJK glyph inside the bubble)
            // before evaluating recovery triggers so those glyphs stay inside the vertical slice.
            SKRect union = regions[cluster[0]].Bounds;
            for (int i = 1; i < cluster.Count; i++)
            {
                union.Union(regions[cluster[i]].Bounds);
            }

            int pad = Math.Clamp((int)MathF.Round(medianCharDim * 0.35f), 4, 14);
            int ux0 = Math.Clamp((int)MathF.Floor(union.Left) - pad, 0, sourceBitmap.Width - 1);
            int uy0 = Math.Clamp((int)MathF.Floor(union.Top) - pad, 0, sourceBitmap.Height - 1);
            int ux1 = Math.Clamp((int)MathF.Ceiling(union.Right) + pad, ux0 + 1, sourceBitmap.Width);
            int uy1 = Math.Clamp((int)MathF.Ceiling(union.Bottom) + pad, uy0 + 1, sourceBitmap.Height);

            bool expandedUnion = false;
            for (int rIdx = 0; rIdx < regions.Count; rIdx++)
            {
                if (cluster.Contains(rIdx))
                {
                    continue;
                }

                OCRTextRegion other = regions[rIdx];
                if (other.IsCurved)
                {
                    continue;
                }

                string otherTrim = other.Text.Trim();
                if (otherTrim.Length is 0 or > 4 || HasConsecutiveAsciiLetters(otherTrim, 2))
                {
                    continue;
                }

                SKRect ob = other.Bounds;
                float dx = Math.Max(0f, Math.Max(ux0 - ob.Right, ob.Left - ux1));
                float dy = Math.Max(0f, Math.Max(uy0 - ob.Bottom, ob.Top - uy1));
                bool touchesCluster = dx <= 2f && dy <= 4f && ob.Right >= ux0 && ob.Left <= ux1;
                if (touchesCluster && CountCjkBlockGarbageChars(otherTrim) > 0)
                {
                    cluster.Add(rIdx);
                    union.Union(ob);
                    expandedUnion = true;
                }
            }

            if (expandedUnion)
            {
                ux0 = Math.Clamp((int)MathF.Floor(union.Left) - pad, 0, sourceBitmap.Width - 1);
                uy0 = Math.Clamp((int)MathF.Floor(union.Top) - pad, 0, sourceBitmap.Height - 1);
                ux1 = Math.Clamp((int)MathF.Ceiling(union.Right) + pad, ux0 + 1, sourceBitmap.Width);
                uy1 = Math.Clamp((int)MathF.Ceiling(union.Bottom) + pad, uy0 + 1, sourceBitmap.Height);
            }

            if (!ShouldAttemptVerticalCjkRecovery(regions, cluster, out int horCjkCount, out int horGarbageCount, out int horBadJaStarts, out float horMeanScore, out bool hasMixedOrient))
            {
                continue;
            }

            int uw = ux1 - ux0;
            int uh = uy1 - uy0;
            if (uw < 20 || uh < 36)
            {
                continue;
            }

            // Guard against absorbing unrelated horizontal/vertical text outside the cluster.
            // Use the core (unpadded) union when finding slices for dark-bg/tight borders.
            List<(int X0, int X1, int Y0, int Y1)> slices = FindVerticalCjkColumnSlices(sourceBitmap, ux0, uy0, ux1, uy1);
            if (slices.Count is < 2 or > 8)
            {
                continue;
            }

            // Guard against tiny stray non-CJK artifacts (e.g. a lone "↑" or "3") right next to the cluster.
            float minColW = slices.Min(static s => s.X1 - s.X0);
            float maxColW = slices.Max(static s => s.X1 - s.X0);
            if (minColW < 8f || maxColW > minColW * 1.95f || slices.Any(s => (s.Y1 - s.Y0) < (s.X1 - s.X0) * 1.8f))
            {
                continue;
            }

            cjkRecognizer ??= GetOptionalRecognizer(_cjkModelFolder, ref _cjkRecognizer);
            if (cjkRecognizer == null)
            {
                break;
            }

            // Order columns right-to-left (standard tategaki reading order).
            slices.Sort(static (a, b) => b.X0.CompareTo(a.X0));

            using SKImage srcImage = SKImage.FromBitmap(sourceBitmap);
            List<SKBitmap> colCrops = new(slices.Count);
            List<SKPoint[]> colBoxes = new(slices.Count);
            try
            {
                for (int sIdx = 0; sIdx < slices.Count; sIdx++)
                {
                    var (sx0, sx1, sy0, sy1) = slices[sIdx];
                    int leftLimit = 0;
                    int rightLimit = sourceBitmap.Width;
                    if (sIdx + 1 < slices.Count)
                    {
                        leftLimit = (slices[sIdx + 1].X1 + sx0) / 2;
                    }
                    if (sIdx > 0)
                    {
                        rightLimit = (sx1 + slices[sIdx - 1].X0) / 2;
                    }

                    int cropPadX = Math.Clamp((int)MathF.Round((sx1 - sx0) * 0.12f), 2, 5);
                    int cropPadY = Math.Clamp((int)MathF.Round((sx1 - sx0) * 0.14f), 2, 6);
                    int cx0 = Math.Max(leftLimit, sx0 - cropPadX);
                    int cx1 = Math.Min(rightLimit, sx1 + cropPadX);
                    int cy0 = Math.Max(0, sy0 - cropPadY);
                    int cy1 = Math.Min(sourceBitmap.Height, sy1 + cropPadY);
                    if (cx1 - cx0 < 8 || cy1 - cy0 < 16)
                    {
                        continue;
                    }

                    SKPoint[] cropBox =
                    [
                        new SKPoint(cx0, cy0),
                        new SKPoint(cx1, cy0),
                        new SKPoint(cx1, cy1),
                        new SKPoint(cx0, cy1)
                    ];
                    colCrops.Add(TextRecognizer.CropBox(srcImage, cropBox, out _, out _));

                    // Tight display box wraps actual glyph ink with a small clean margin.
                    int tightPad = Math.Clamp((int)MathF.Round((sx1 - sx0) * 0.06f), 1, 3);
                    int bx0 = Math.Max(leftLimit, sx0 - tightPad);
                    int bx1 = Math.Min(rightLimit, sx1 + tightPad);
                    int by0 = Math.Max(0, sy0 - tightPad);
                    int by1 = Math.Min(sourceBitmap.Height, sy1 + tightPad);
                    colBoxes.Add(
                    [
                        new SKPoint(bx0, by0),
                        new SKPoint(bx1, by0),
                        new SKPoint(bx1, by1),
                        new SKPoint(bx0, by1)
                    ]);
                }

                if (colCrops.Count < 2)
                {
                    continue;
                }

                RecognizedLine[] verDetails = cjkRecognizer.RecognizeCrops([.. colCrops]);
                int verCjkCount = 0;
                int verGarbageCount = 0;
                int verBadJaStarts = 0;
                float verScoreSum = 0f;
                float verMinScore = float.MaxValue;
                bool allValid = true;
                int totalChars = 0;

                for (int k = 0; k < verDetails.Length; k++)
                {
                    string txt = TextPostProcessor.NormalizeEllipsisArtifacts(verDetails[k].Text).Trim();
                    float sc = verDetails[k].Score;
                    if (txt.Length == 0 || sc < Math.Max(minScore, 0.70f))
                    {
                        allValid = false;
                        break;
                    }

                    verCjkCount += txt.Count(TextPostProcessor.IsCjk);
                    verGarbageCount += CountCjkBlockGarbageChars(txt);
                    if (StartsWithJapaneseContinuation(txt))
                    {
                        verBadJaStarts++;
                    }
                    totalChars += txt.Length;
                    verScoreSum += sc;
                    if (sc < verMinScore) verMinScore = sc;
                }

                if (!allValid)
                {
                    continue;
                }

                float verMeanScore = verScoreSum / verDetails.Length;
                float avgCharsPerCol = totalChars / (float)verDetails.Length;
                // Reject if vertical slicing invented impossible Japanese line starts, lost real text,
                // or failed to produce coherent multi-char columns.
                if (verMeanScore < 0.85f || verMinScore < 0.70f || avgCharsPerCol < 2.5f || verBadJaStarts > horBadJaStarts)
                {
                    continue;
                }

                bool preservedText = verCjkCount >= horCjkCount ||
                    (horGarbageCount > 0 && verCjkCount >= horCjkCount - 1 && verGarbageCount < horGarbageCount);
                if (!preservedText)
                {
                    continue;
                }

                bool clearImprovement =
                    verDetails.Length < cluster.Count ||
                    hasMixedOrient ||
                    verGarbageCount < horGarbageCount ||
                    verBadJaStarts < horBadJaStarts ||
                    verMeanScore > horMeanScore + 0.02f;
                if (!clearImprovement)
                {
                    continue;
                }

                foreach (int idx in cluster)
                {
                    toRemove.Add(idx);
                }

                for (int k = 0; k < verDetails.Length; k++)
                {
                    string txt = TextPostProcessor.NormalizeEllipsisArtifacts(verDetails[k].Text).Trim();
                    toAdd.Add(new OCRTextRegion(colBoxes[k], txt, verDetails[k].Score)
                    {
                        ReadingAngleDegrees = 90f
                    });
                }
            }
            finally
            {
                foreach (SKBitmap cb in colCrops)
                {
                    cb.Dispose();
                }
            }
        }

        if (toRemove.Count == 0)
        {
            return;
        }

        for (int i = regions.Count - 1; i >= 0; i--)
        {
            if (toRemove.Contains(i))
            {
                regions.RemoveAt(i);
            }
        }
        regions.AddRange(toAdd);
    }

    private static bool ShouldAttemptVerticalCjkRecovery(
        IReadOnlyList<OCRTextRegion> regions,
        List<int> cluster,
        out int horCjkCount,
        out int horGarbageCount,
        out int horBadJaStarts,
        out float horMeanScore,
        out bool hasMixedOrient)
    {
        horCjkCount = 0;
        horGarbageCount = 0;
        horBadJaStarts = 0;
        hasMixedOrient = false;

        int totalNonSpace = 0;
        int horCount = 0;
        int vertCount = 0;
        int singleCharCount = 0;
        int lowScoreCount = 0;
        int sameRowSplitCount = 0;
        float scoreSum = 0f;
        List<SKRect> horRects = [];
        List<SKRect> vertRects = [];
        List<float> rowHeights = [];
        List<float> horLefts = [];

        foreach (int idx in cluster)
        {
            OCRTextRegion r = regions[idx];
            string txt = r.Text.Trim();
            SKRect b = r.Bounds;
            scoreSum += r.Score;

            if (r.Score < 0.85f)
            {
                lowScoreCount++;
            }

            // Clean multi-letter Latin word inside a cluster indicates a horizontal UI/mixed block (e.g. "保存 / OK / 終了").
            if (HasConsecutiveAsciiLetters(txt, 2))
            {
                horMeanScore = 0f;
                return false;
            }

            foreach (char ch in txt)
            {
                if (!char.IsWhiteSpace(ch))
                {
                    totalNonSpace++;
                    if (TextPostProcessor.IsCjk(ch))
                    {
                        horCjkCount++;
                    }
                }
            }

            horGarbageCount += CountCjkBlockGarbageChars(txt);
            if (txt.Length <= 1)
            {
                singleCharCount++;
            }

            bool isVert = b.Height >= b.Width * 1.35f;
            bool isHoriz = b.Width >= b.Height * 1.15f;
            if (isVert)
            {
                vertCount++;
                vertRects.Add(b);
            }
            else if (isHoriz)
            {
                horCount++;
                horRects.Add(b);
                rowHeights.Add(b.Height);
                horLefts.Add(b.Left);
                if (StartsWithJapaneseContinuation(txt))
                {
                    horBadJaStarts++;
                }
            }
            else if (StartsWithJapaneseContinuation(txt))
            {
                horBadJaStarts++;
            }
        }

        horMeanScore = scoreSum / cluster.Count;
        if (totalNonSpace == 0 || (horCjkCount / (float)totalNonSpace) < 0.65f)
        {
            return false;
        }

        // Clean pure vertical cluster already detected properly — nothing to recover.
        if (horCount == 0 && singleCharCount == 0 && horGarbageCount == 0 && lowScoreCount == 0)
        {
            return false;
        }

        // T1: Mixed horizontal + vertical CJK boxes in the same tight cluster (e.g. "持運少" above vertical cols).
        if (horCount >= 1 && vertCount >= 1)
        {
            hasMixedOrient = true;
            return true;
        }

        // T2: Horizontal fragmentation / low confidence / garbage characters / mid-row splits.
        for (int i = 0; i < cluster.Count; i++)
        {
            SKRect a = regions[cluster[i]].Bounds;
            for (int j = i + 1; j < cluster.Count; j++)
            {
                SKRect b = regions[cluster[j]].Bounds;
                float ovY = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
                float minH = Math.Max(1f, Math.Min(a.Height, b.Height));
                if (ovY >= minH * 0.50f)
                {
                    sameRowSplitCount++;
                }
            }
        }

        if (lowScoreCount > 0 || horGarbageCount > 0 || sameRowSplitCount >= 1)
        {
            return true;
        }

        // T3: Impossible Japanese word-start continuation on a horizontal row (e.g. "っべ佐").
        if (horBadJaStarts > 0)
        {
            return true;
        }

        // T4: Many unaligned/fragmented horizontal boxes or large missing-row gap inside cluster.
        if (cluster.Count >= 5 && rowHeights.Count >= 3)
        {
            rowHeights.Sort();
            float medRowH = Math.Max(8f, rowHeights[rowHeights.Count / 2]);
            float leftSpread = horLefts.Max() - horLefts.Min();
            bool hasUnalignedWidthsOrSingle = singleCharCount >= 1 || leftSpread > medRowH * 0.85f;

            List<SKRect> byTop = [.. horRects.OrderBy(static r => r.Top)];
            bool hasLargeMissingRowGap = false;
            for (int i = 1; i < byTop.Count; i++)
            {
                if (byTop[i].Top - byTop[i - 1].Bottom > medRowH * 1.4f)
                {
                    hasLargeMissingRowGap = true;
                    break;
                }
            }

            if (hasUnalignedWidthsOrSingle || hasLargeMissingRowGap)
            {
                return true;
            }
        }

        return false;
    }

    private static bool StartsWithJapaneseContinuation(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        char ch = text[0];
        return ch is 'っ' or 'ッ' or 'ー' or '―' or 'ぁ' or 'ぃ' or 'ぅ' or 'ぇ' or 'ぉ'
            or 'ゃ' or 'ゅ' or 'ょ' or 'ァ' or 'ィ' or 'ゥ' or 'ェ' or 'ォ'
            or 'ャ' or 'ュ' or 'ョ' or '、' or '。' or '」' or '』' or '）'
            or '］' or '】' or '〉' or '》';
    }

    private static bool HasConsecutiveAsciiLetters(string text, int minRun)
    {
        int run = 0;
        foreach (char ch in text)
        {
            if (ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'))
            {
                run++;
                if (run >= minRun)
                {
                    return true;
                }
            }
            else
            {
                run = 0;
            }
        }
        return false;
    }

    private static int CountCjkBlockGarbageChars(string text)
    {
        int count = 0;
        foreach (char ch in text)
        {
            if (ch is '<' or '>' or '"' or '|' or '\\' or '^' or '~' or '`' or '↑' or '↓' or '←' or '→')
            {
                count++;
            }
            else if (ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                count++;
            }
        }
        return count;
    }

    private static int EstimateRegionBackgroundLuminance(SKBitmap bitmap, int x0, int y0, int x1, int y1)
    {
        int w = x1 - x0;
        int h = y1 - y0;
        if (w <= 0 || h <= 0)
        {
            return 255;
        }

        List<int> lums = [];
        int stepX = Math.Max(1, w / 24);
        int stepY = Math.Max(1, h / 24);
        for (int x = x0; x < x1; x += stepX)
        {
            SKColor t = bitmap.GetPixel(x, y0);
            SKColor b = bitmap.GetPixel(x, y1 - 1);
            lums.Add((t.Red + t.Green + t.Blue) / 3);
            lums.Add((b.Red + b.Green + b.Blue) / 3);
        }
        for (int y = y0; y < y1; y += stepY)
        {
            SKColor l = bitmap.GetPixel(x0, y);
            SKColor r = bitmap.GetPixel(x1 - 1, y);
            lums.Add((l.Red + l.Green + l.Blue) / 3);
            lums.Add((r.Red + r.Green + r.Blue) / 3);
        }
        lums.Sort();
        return lums[lums.Count / 2];
    }

    private static List<(int X0, int X1, int Y0, int Y1)> FindVerticalCjkColumnSlices(SKBitmap bitmap, int x0, int y0, int x1, int y1)
    {
        int w = x1 - x0;
        int h = y1 - y0;
        int bgLum = EstimateRegionBackgroundLuminance(bitmap, x0, y0, x1, y1);

        int[] colInk = new int[w];
        for (int x = 0; x < w; x++)
        {
            int cnt = 0;
            for (int y = 0; y < h; y++)
            {
                SKColor p = bitmap.GetPixel(x0 + x, y0 + y);
                int lum = (p.Red + p.Green + p.Blue) / 3;
                if (Math.Abs(lum - bgLum) > 55)
                {
                    cnt++;
                }
            }
            colInk[x] = cnt;
        }

        // Ignore 1px specks or thin horizontal border lines.
        int inkThresh = Math.Max(2, (int)(h * 0.015f));
        List<(int X0, int X1)> xRanges = [];
        int start = -1;
        for (int x = 0; x < w; x++)
        {
            if (colInk[x] > inkThresh)
            {
                if (start < 0) start = x;
            }
            else if (start >= 0)
            {
                if (x - start >= 6)
                {
                    xRanges.Add((x0 + start, x0 + x));
                }
                start = -1;
            }
        }
        if (start >= 0 && w - start >= 6)
        {
            xRanges.Add((x0 + start, x0 + w));
        }

        // Fallback for extremely tight columns whose anti-aliased edges barely dip to 0-ink:
        // if xRanges has only 1 wide range, allow slight valley tolerance up to 8% of peak ink.
        if (xRanges.Count == 1 && (xRanges[0].X1 - xRanges[0].X0) > h * 0.30f)
        {
            int peakInk = colInk.Max();
            int softThresh = Math.Max(inkThresh + 1, (int)(peakInk * 0.08f));
            List<(int X0, int X1)> softRanges = [];
            int s = -1;
            for (int x = 0; x < w; x++)
            {
                if (colInk[x] > softThresh)
                {
                    if (s < 0) s = x;
                }
                else if (s >= 0)
                {
                    if (x - s >= 6) softRanges.Add((x0 + s, x0 + x));
                    s = -1;
                }
            }
            if (s >= 0 && w - s >= 6) softRanges.Add((x0 + s, x0 + w));
            if (softRanges.Count >= 2)
            {
                xRanges = softRanges;
            }
        }

        List<(int X0, int X1, int Y0, int Y1)> result = new(xRanges.Count);
        foreach (var (sx0, sx1) in xRanges)
        {
            int colW = sx1 - sx0;
            int rowInkThresh = Math.Max(1, (int)(colW * 0.03f));
            int minY = -1;
            int maxY = -1;
            for (int y = y0; y < y1; y++)
            {
                int rowCnt = 0;
                for (int x = sx0; x < sx1; x++)
                {
                    SKColor p = bitmap.GetPixel(x, y);
                    int lum = (p.Red + p.Green + p.Blue) / 3;
                    if (Math.Abs(lum - bgLum) > 55)
                    {
                        rowCnt++;
                    }
                }
                if (rowCnt >= rowInkThresh)
                {
                    if (minY < 0) minY = y;
                    maxY = y;
                }
            }

            if (minY >= 0 && maxY > minY + 12)
            {
                result.Add((sx0, sx1, minY, maxY + 1));
            }
        }

        return result;
    }

    // Tightens horizontal DB Unclip bloat on straight vertical columns so blue selection boxes
    // and translation overlays wrap actual glyph ink instead of overlapping neighboring columns.
    private static void TightenVerticalColumnBoxes(SKBitmap sourceBitmap, List<OCRTextRegion> regions)
    {
        if (regions.Count == 0 || sourceBitmap.Width < 16 || sourceBitmap.Height < 16)
        {
            return;
        }

        List<int> verticalIndices = [];
        for (int i = 0; i < regions.Count; i++)
        {
            OCRTextRegion r = regions[i];
            if (r.IsCurved || r.Points.Length != 4)
            {
                continue;
            }

            SKRect b = r.Bounds;
            if (b.Height < b.Width * 1.6f || b.Width < 12f)
            {
                continue;
            }

            if (r.ReadingAngleDegrees is float ang && MathF.Abs(MathF.Abs(ang) - 90f) > 7f)
            {
                continue;
            }

            verticalIndices.Add(i);
        }

        if (verticalIndices.Count == 0)
        {
            return;
        }

        Dictionary<int, (int Left, int Right)> tightenedX = [];
        foreach (int idx in verticalIndices)
        {
            SKRect b = regions[idx].Bounds;
            int x0 = Math.Clamp((int)MathF.Floor(b.Left), 0, sourceBitmap.Width - 1);
            int y0 = Math.Clamp((int)MathF.Floor(b.Top), 0, sourceBitmap.Height - 1);
            int x1 = Math.Clamp((int)MathF.Ceiling(b.Right), x0 + 1, sourceBitmap.Width);
            int y1 = Math.Clamp((int)MathF.Ceiling(b.Bottom), y0 + 1, sourceBitmap.Height);
            int w = x1 - x0;
            int h = y1 - y0;
            if (w < 12 || h < 20)
            {
                continue;
            }

            int bgLum = EstimateRegionBackgroundLuminance(sourceBitmap, x0, y0, x1, y1);
            int[] colInk = new int[w];
            int peak = 0;
            for (int x = 0; x < w; x++)
            {
                int cnt = 0;
                for (int y = 0; y < h; y++)
                {
                    SKColor p = sourceBitmap.GetPixel(x0 + x, y0 + y);
                    int lum = (p.Red + p.Green + p.Blue) / 3;
                    if (Math.Abs(lum - bgLum) > 55)
                    {
                        cnt++;
                    }
                }
                colInk[x] = cnt;
                if (cnt > peak) peak = cnt;
            }

            if (peak < 4)
            {
                continue;
            }

        // Pick the contiguous ink band containing the center peak (so overlapping edge strokes
        // from an adjacent column are dropped cleanly at the white valley).
        // Note: use a gentle margin so small tilt never leaves the box clipped.
        int inkThresh = Math.Max(2, (int)(h * 0.015f));
            int center = w / 2;
            int peakX = center;
            int bestCenterScore = -1;
            int searchLo = w / 4;
            int searchHi = w - (w / 4);
            for (int x = searchLo; x < searchHi; x++)
            {
                if (colInk[x] > bestCenterScore)
                {
                    bestCenterScore = colInk[x];
                    peakX = x;
                }
            }

            int lx = peakX;
            while (lx > 0 && colInk[lx - 1] > inkThresh) lx--;
            int rx = peakX;
            while (rx + 1 < w && colInk[rx + 1] > inkThresh) rx++;

            // Only tighten when we clearly found a centered main glyph core (not a clipped partial stroke).
            if (rx - lx + 1 >= Math.Max(6, (int)(w * 0.35f)) && rx - lx + 1 < w - 4)
            {
                int pad = Math.Clamp((int)MathF.Round((rx - lx + 1) * 0.06f), 2, 4);
                tightenedX[idx] = (Math.Max(0, x0 + lx - pad), Math.Min(sourceBitmap.Width, x0 + rx + 1 + pad));
            }
        }

        // Apply tightened X bounds while keeping original Y bounds.
        // Construct a fresh OCRTextRegion (not `with { Points = ... }`) so Bounds is recomputed from Points.
        foreach (var (idx, (newLeft, newRight)) in tightenedX)
        {
            OCRTextRegion r = regions[idx];
            SKRect b = r.Bounds;
            SKPoint[] tightQuad =
            [
                new SKPoint(newLeft, b.Top),
                new SKPoint(newRight, b.Top),
                new SKPoint(newRight, b.Bottom),
                new SKPoint(newLeft, b.Bottom)
            ];
            regions[idx] = new OCRTextRegion(tightQuad, r.Text, r.Score, r.IsCurved)
            {
                ReadingAngleDegrees = r.ReadingAngleDegrees
            };
        }

        // Resolve any remaining horizontal overlap between neighboring vertical columns at the lowest-ink X valley.
        for (int aPos = 0; aPos < verticalIndices.Count; aPos++)
        {
            int ia = verticalIndices[aPos];
            for (int bPos = aPos + 1; bPos < verticalIndices.Count; bPos++)
            {
                int ib = verticalIndices[bPos];
                SKRect ra = regions[ia].Bounds;
                SKRect rb = regions[ib].Bounds;
                float ovY = Math.Min(ra.Bottom, rb.Bottom) - Math.Max(ra.Top, rb.Top);
                float minH = Math.Max(1f, Math.Min(ra.Height, rb.Height));
                if (ovY < minH * 0.30f)
                {
                    continue;
                }

                bool aIsLeft = ra.MidX <= rb.MidX;
                int leftIdx = aIsLeft ? ia : ib;
                int rightIdx = aIsLeft ? ib : ia;
                SKRect leftR = aIsLeft ? ra : rb;
                SKRect rightR = aIsLeft ? rb : ra;
                if (leftR.Right <= rightR.Left)
                {
                    continue;
                }

                int ovX0 = Math.Clamp((int)MathF.Floor(rightR.Left), 0, sourceBitmap.Width - 1);
                int ovX1 = Math.Clamp((int)MathF.Ceiling(leftR.Right), ovX0 + 1, sourceBitmap.Width);
                int ovY0 = Math.Clamp((int)MathF.Floor(Math.Max(leftR.Top, rightR.Top)), 0, sourceBitmap.Height - 1);
                int ovY1 = Math.Clamp((int)MathF.Ceiling(Math.Min(leftR.Bottom, rightR.Bottom)), ovY0 + 1, sourceBitmap.Height);
                int bgLum = EstimateRegionBackgroundLuminance(sourceBitmap, ovX0, ovY0, ovX1, ovY1);

                int bestX = (ovX0 + ovX1) / 2;
                int minInk = int.MaxValue;
                for (int x = ovX0; x < ovX1; x++)
                {
                    int cnt = 0;
                    for (int y = ovY0; y < ovY1; y++)
                    {
                        SKColor p = sourceBitmap.GetPixel(x, y);
                        if (Math.Abs(((p.Red + p.Green + p.Blue) / 3) - bgLum) > 55)
                        {
                            cnt++;
                        }
                    }
                    if (cnt < minInk)
                    {
                        minInk = cnt;
                        bestX = x;
                    }
                }

                if (bestX > leftR.Left + 6 && bestX < rightR.Right - 6)
                {
                    OCRTextRegion lr = regions[leftIdx];
                    regions[leftIdx] = new OCRTextRegion(
                        [
                            new SKPoint(leftR.Left, leftR.Top),
                            new SKPoint(bestX, leftR.Top),
                            new SKPoint(bestX, leftR.Bottom),
                            new SKPoint(leftR.Left, leftR.Bottom)
                        ],
                        lr.Text,
                        lr.Score,
                        lr.IsCurved)
                    {
                        ReadingAngleDegrees = lr.ReadingAngleDegrees
                    };
                    OCRTextRegion rr = regions[rightIdx];
                    regions[rightIdx] = new OCRTextRegion(
                        [
                            new SKPoint(bestX + 1, rightR.Top),
                            new SKPoint(rightR.Right, rightR.Top),
                            new SKPoint(rightR.Right, rightR.Bottom),
                            new SKPoint(bestX + 1, rightR.Bottom)
                        ],
                        rr.Text,
                        rr.Score,
                        rr.IsCurved)
                    {
                        ReadingAngleDegrees = rr.ReadingAngleDegrees
                    };
                }
            }
        }
    }
}
