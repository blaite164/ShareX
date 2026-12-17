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
        SKBitmap crop,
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
}
