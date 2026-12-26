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
using System.Text;

namespace ShareX.OCR;

// One detected piece of text. Points are the corners of its box in image coordinates: top-left, top-right,
// bottom-right, bottom-left.
public sealed record OCRTextRegion(SKPoint[] Points, string Text, float Score, bool IsCurved = false)
{
    public SKRect Bounds { get; } = Geometry.GetBounds(Points);

    // Direction in which the OCR recognizer read the rotated text, including a selected 180° correction.
    public float? ReadingAngleDegrees { get; init; }
}

// Regions that sit side by side, joined in reading order. Height is the typical text height of the line.
// StartsParagraph is true when the line is set apart from the one above it, so it begins a new block of text.
public sealed record OCRTextLine(string Text, SKRect Bounds, float Height, bool StartsParagraph, IReadOnlyList<OCRTextRegion>? Regions = null);

public sealed class OCRResult
{
    // Two regions are on the same line (or vertical column) when they share at least this much of the shorter one's span.
    private const float SameLineOverlap = 0.5f;

    // Line spacing assumed inside a paragraph, as a share of the text height, when there are too few lines to measure it.
    private const float DefaultLineGap = 0.35f;

    // A gap splits a paragraph when it is at least twice the line spacing and wider by at least this share of the text height.
    private const float ParagraphGapMargin = 0.35f;

    // Lines whose text heights differ this much, such as a heading and the text under it, are in different paragraphs.
    private const float ParagraphHeightRatio = 1.6f;

    public IReadOnlyList<OCRTextRegion> Regions { get; }
    public IReadOnlyList<OCRTextLine> Lines { get; }

    public OCRResult(IReadOnlyList<OCRTextRegion> regions)
    {
        Regions = regions;
        Lines = GroupLines(regions);
    }

    // Lines are joined with a new line, and with an empty line between paragraphs when separateParagraphs is set.
    public string GetText(bool singleLine = false, bool separateParagraphs = true)
    {
        if (singleLine)
        {
            return JoinSegments(Lines.Select(line => line.Text));
        }

        StringBuilder text = new();

        foreach (OCRTextLine line in Lines)
        {
            if (text.Length > 0)
            {
                text.Append(Environment.NewLine);

                if (separateParagraphs && line.StartsParagraph)
                {
                    text.Append(Environment.NewLine);
                }
            }

            text.Append(line.Text);
        }

        return text.ToString();
    }

    public override string ToString() => GetText();

    // Joins regions into reading-order lines: vertical columns (tategaki, right-to-left for CJK) when the page
    // is predominantly vertical, or horizontal rows (top-to-bottom, left-to-right) otherwise.
    private static List<OCRTextLine> GroupLines(IReadOnlyList<OCRTextRegion> regions)
    {
        if (regions.Count == 0)
        {
            return [];
        }

        if (IsVerticalLayout(regions))
        {
            return GroupVerticalColumns(regions);
        }

        float medianH = Median(regions.Select(GetRegionLineHeight));
        float rowTolerance = Math.Max(6f, medianH * 0.55f);

        // When a page or block is tilted at a shared angle (e.g. +20 deg), a long upper line's
        // axis-aligned MidY can sit lower than a short line beneath its left end. Project centers
        // onto the shared tilted reading frame so lines stay in true top-to-bottom reading order.
        float? pageTiltDeg = GetSharedTiltAngleDegrees(regions);
        float cosTilt = pageTiltDeg.HasValue ? MathF.Cos(pageTiltDeg.Value * (MathF.PI / 180f)) : 1f;
        float sinTilt = pageTiltDeg.HasValue ? MathF.Sin(pageTiltDeg.Value * (MathF.PI / 180f)) : 0f;
        float GetReadingY(OCRTextRegion r) => (-r.Bounds.MidX * sinTilt) + (r.Bounds.MidY * cosTilt);
        float GetReadingX(OCRTextRegion r) => (r.Bounds.MidX * cosTilt) + (r.Bounds.MidY * sinTilt);

        List<List<OCRTextRegion>> groups = [];
        List<float> rowCenters = [];

        foreach (OCRTextRegion region in regions.OrderBy(GetReadingY).ThenBy(GetReadingX))
        {
            float cy = GetReadingY(region);
            bool placed = false;

            for (int i = groups.Count - 1; i >= 0; i--)
            {
                bool verticalMatch = MathF.Abs(cy - rowCenters[i]) <= rowTolerance ||
                    (!pageTiltDeg.HasValue && IsSameLine(groups[i], region));
                if (verticalMatch && !HasHorizontalOverlap(groups[i], region))
                {
                    groups[i].Add(region);
                    rowCenters[i] = groups[i].Average(GetReadingY);
                    placed = true;
                    break;
                }
            }

            if (!placed)
            {
                groups.Add([region]);
                rowCenters.Add(cy);
            }
        }

        List<OCRTextLine> lines =
        [
            .. groups
                .Select((group, idx) => (Line: CreateLine(group), CenterY: rowCenters[idx]))
                .OrderBy(entry => entry.CenterY)
                .Select(entry => entry.Line)
        ];
        return MarkParagraphs(lines);
    }

    private static float? GetSharedTiltAngleDegrees(IReadOnlyList<OCRTextRegion> regions)
    {
        if (regions.Count < 2)
        {
            return null;
        }

        List<float> angles = [];
        foreach (OCRTextRegion region in regions)
        {
            float angle;
            if (region.ReadingAngleDegrees is float explicitAngle)
            {
                angle = explicitAngle;
            }
            else if (region.Points.Length >= 4)
            {
                SKPoint edge = region.Points[1] - region.Points[0];
                angle = MathF.Atan2(edge.Y, edge.X) * (180f / MathF.PI);
            }
            else
            {
                continue;
            }

            if (MathF.Abs(angle) is >= 5f and <= 75f)
            {
                angles.Add(angle);
            }
        }

        if (angles.Count < 2 || angles.Count * 2 <= regions.Count)
        {
            return null;
        }

        float medianAngle = Median(angles);
        return angles.All(a => MathF.Abs(a - medianAngle) <= 15f) ? medianAngle : null;
    }

    private static List<OCRTextLine> GroupVerticalColumns(IReadOnlyList<OCRTextRegion> regions)
    {
        bool rightToLeft = regions.Any(r => r.Text.Any(IsCjkOrFullwidth));
        List<OCRTextRegion> horizontalRegions = [];
        List<OCRTextRegion> verticalRegions = [];

        foreach (OCRTextRegion region in regions)
        {
            if (IsHorizontalRegion(region))
            {
                horizontalRegions.Add(region);
            }
            else
            {
                verticalRegions.Add(region);
            }
        }

        if (verticalRegions.Count == 0)
        {
            verticalRegions = [.. regions];
            horizontalRegions.Clear();
        }

        float medianW = Median(verticalRegions.Select(GetRegionLineHeight));
        float colTolerance = Math.Max(6f, medianW * 0.55f);

        IOrderedEnumerable<OCRTextRegion> sorted = rightToLeft
            ? verticalRegions.OrderByDescending(r => r.Bounds.MidX).ThenBy(r => r.Bounds.Top)
            : verticalRegions.OrderBy(r => r.Bounds.MidX).ThenBy(r => r.Bounds.Top);

        List<List<OCRTextRegion>> groups = [];
        List<float> colCenters = [];

        foreach (OCRTextRegion region in sorted)
        {
            float cx = region.Bounds.MidX;
            bool placed = false;

            for (int i = groups.Count - 1; i >= 0; i--)
            {
                bool horizontalMatch = MathF.Abs(cx - colCenters[i]) <= colTolerance || IsSameColumn(groups[i], region);
                if (horizontalMatch && !HasVerticalOverlap(groups[i], region))
                {
                    groups[i].Add(region);
                    colCenters[i] = groups[i].Average(item => item.Bounds.MidX);
                    placed = true;
                    break;
                }
            }

            if (!placed)
            {
                groups.Add([region]);
                colCenters.Add(cx);
            }
        }

        IEnumerable<(OCRTextLine Line, float CenterX)> projected = groups.Select((group, idx) => (Line: CreateVerticalLine(group), CenterX: colCenters[idx]));
        List<OCRTextLine> verticalLines = MarkVerticalParagraphs(
        [
            .. (rightToLeft ? projected.OrderByDescending(entry => entry.CenterX) : projected.OrderBy(entry => entry.CenterX))
                .Select(entry => entry.Line)
        ], rightToLeft);

        if (horizontalRegions.Count == 0)
        {
            return verticalLines;
        }

        float verticalTop = verticalLines.Min(l => l.Bounds.Top);
        float verticalBottom = verticalLines.Max(l => l.Bounds.Bottom);
        List<OCRTextLine> headers = [];
        List<OCRTextLine> footers = [];

        foreach (OCRTextRegion hRegion in horizontalRegions.OrderBy(r => r.Bounds.Top).ThenBy(r => r.Bounds.Left))
        {
            OCRTextLine hLine = CreateLine([hRegion]) with { StartsParagraph = true };
            if (hRegion.Bounds.MidY <= verticalTop + medianW)
            {
                headers.Add(hLine);
            }
            else if (hRegion.Bounds.MidY >= verticalBottom - medianW)
            {
                footers.Add(hLine);
            }
            else
            {
                headers.Add(hLine);
            }
        }

        List<OCRTextLine> combined = new(headers.Count + verticalLines.Count + footers.Count);
        for (int i = 0; i < headers.Count; i++)
        {
            combined.Add(i == 0 ? headers[i] with { StartsParagraph = false } : headers[i]);
        }

        for (int i = 0; i < verticalLines.Count; i++)
        {
            OCRTextLine line = verticalLines[i];
            if (i == 0 && headers.Count > 0)
            {
                line = line with { StartsParagraph = true };
            }
            combined.Add(line);
        }

        combined.AddRange(footers);
        return combined;
    }

    private static bool IsHorizontalRegion(OCRTextRegion region)
    {
        (float width, float height) = GetOrientedSize(region);
        return width >= height * 1.5f && region.Text.Length >= 2;
    }

    private static bool IsVerticalLayout(IReadOnlyList<OCRTextRegion> regions)
    {
        int verticalChars = 0;
        int totalChars = 0;

        foreach (OCRTextRegion region in regions)
        {
            int len = region.Text.Length;
            totalChars += len;
            if (IsVerticalRegion(region))
            {
                verticalChars += len;
            }
        }

        return verticalChars > 0 && verticalChars * 2 >= totalChars;
    }

    private static bool IsVerticalRegion(OCRTextRegion region)
    {
        (float width, float height) = GetOrientedSize(region);
        return height >= width * 1.5f && (region.Text.Length >= 2 || height >= width * 2.2f);
    }

    private static (float Width, float Height) GetOrientedSize(OCRTextRegion region)
    {
        if (region.Points.Length >= 4)
        {
            SKPoint edge01 = region.Points[1] - region.Points[0];
            float edge01Len = Math.Max(edge01.Length, SKPoint.Distance(region.Points[3], region.Points[2]));
            float edge03Len = Math.Max(SKPoint.Distance(region.Points[0], region.Points[3]), SKPoint.Distance(region.Points[1], region.Points[2]));
            if (edge01Len > 0f && edge03Len > 0f)
            {
                // Geometry.OrderBox sorts corners by X, so a slightly clockwise-tilted vertical column
                // has Points[0]->Points[1] running vertically. Swap dimensions when edge01 is steeper than 45 deg.
                return MathF.Abs(edge01.Y) > MathF.Abs(edge01.X)
                    ? (edge03Len, edge01Len)
                    : (edge01Len, edge03Len);
            }
        }

        return (Math.Max(1f, region.Bounds.Width), Math.Max(1f, region.Bounds.Height));
    }

    private static float GetRegionLineHeight(OCRTextRegion region)
    {
        (float width, float height) = GetOrientedSize(region);
        return height / width >= 1.5f ? width : height;
    }

    private static bool IsCjkOrFullwidth(char ch) =>
        ch is (>= '\u3000' and <= '\u30FF') or (>= '\u3400' and <= '\u4DBF') or (>= '\u4E00' and <= '\u9FFF')
            or (>= '\uAC00' and <= '\uD7AF') or (>= '\uFE30' and <= '\uFE4F') or (>= '\uFF00' and <= '\uFFEF');

    private static string JoinSegments(IEnumerable<string> parts)
    {
        StringBuilder sb = new();
        foreach (string part in parts)
        {
            if (string.IsNullOrEmpty(part))
            {
                continue;
            }

            if (sb.Length > 0 && !char.IsWhiteSpace(sb[^1]) && !char.IsWhiteSpace(part[0]) &&
                !IsCjkOrFullwidth(sb[^1]) && !IsCjkOrFullwidth(part[0]))
            {
                sb.Append(' ');
            }

            sb.Append(part);
        }
        return sb.ToString();
    }

    private static bool HasHorizontalOverlap(List<OCRTextRegion> line, OCRTextRegion region)
    {
        foreach (OCRTextRegion item in line)
        {
            float overlap = Math.Min(region.Bounds.Right, item.Bounds.Right) - Math.Max(region.Bounds.Left, item.Bounds.Left);
            float minWidth = Math.Max(1f, Math.Min(region.Bounds.Width, item.Bounds.Width));
            if (overlap > 0.35f * minWidth)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasVerticalOverlap(List<OCRTextRegion> column, OCRTextRegion region)
    {
        foreach (OCRTextRegion item in column)
        {
            float overlap = Math.Min(region.Bounds.Bottom, item.Bounds.Bottom) - Math.Max(region.Bounds.Top, item.Bounds.Top);
            float minHeight = Math.Max(1f, Math.Min(region.Bounds.Height, item.Bounds.Height));
            if (overlap > 0.35f * minHeight)
            {
                return true;
            }
        }

        return false;
    }

    private static OCRTextLine CreateLine(List<OCRTextRegion> group)
    {
        List<OCRTextRegion> ordered = [.. group.OrderBy(region => region.Bounds.Left)];
        string text = string.Join(" ", ordered.Select(region => region.Text));

        SKRect bounds = ordered[0].Bounds;
        foreach (OCRTextRegion region in ordered)
        {
            bounds.Union(region.Bounds);
        }

        // The median keeps one tall or short box, such as a symbol, from deciding the height of the whole line.
        float height = Median(ordered.Select(GetRegionLineHeight));
        return new OCRTextLine(text, bounds, height, false, ordered);
    }

    private static OCRTextLine CreateVerticalLine(List<OCRTextRegion> group)
    {
        List<OCRTextRegion> ordered = [.. group.OrderBy(region => region.Bounds.Top)];
        string text = JoinSegments(ordered.Select(region => region.Text));

        SKRect bounds = ordered[0].Bounds;
        foreach (OCRTextRegion region in ordered)
        {
            bounds.Union(region.Bounds);
        }

        float charSize = Median(ordered.Select(GetRegionLineHeight));
        return new OCRTextLine(text, bounds, charSize, false, ordered);
    }

    private static bool IsSameLine(List<OCRTextRegion> line, OCRTextRegion region)
    {
        float top = line.Min(item => item.Bounds.Top);
        float bottom = line.Max(item => item.Bounds.Bottom);
        float overlap = Math.Min(bottom, region.Bounds.Bottom) - Math.Max(top, region.Bounds.Top);
        float height = Math.Min(bottom - top, region.Bounds.Height);
        return height > 0 && overlap >= height * SameLineOverlap;
    }

    private static bool IsSameColumn(List<OCRTextRegion> column, OCRTextRegion region)
    {
        float left = column.Min(item => item.Bounds.Left);
        float right = column.Max(item => item.Bounds.Right);
        float overlap = Math.Min(right, region.Bounds.Right) - Math.Max(left, region.Bounds.Left);
        float width = Math.Min(right - left, region.Bounds.Width);
        return width > 0 && overlap >= width * SameLineOverlap;
    }

    // Decides where paragraphs begin. Text is set in blocks whose lines are evenly spaced, so the usual line spacing is
    // measured from the image and a line starts a paragraph when it is clearly further from the line above than that.
    // A change of text size, such as after a heading, or a line that does not sit under the one above it at all,
    // such as text in another part of the screen, starts a paragraph too.
    private static List<OCRTextLine> MarkParagraphs(List<OCRTextLine> lines)
    {
        if (lines.Count < 2)
        {
            return lines;
        }

        float lineGap = GetLineGap(lines);
        bool[] inUniformRun = FindUniformPitchRuns(lines);
        List<OCRTextLine> result = [lines[0]];

        for (int i = 1; i < lines.Count; i++)
        {
            OCRTextLine previous = lines[i - 1];
            OCRTextLine line = lines[i];
            float height = Math.Min(previous.Height, line.Height);

            float gap = GetNormalizedLineGap(previous, line);
            bool exceedsUniformBoundary = !inUniformRun[i] &&
                ((i + 1 < lines.Count && inUniformRun[i + 1] && gap > GetNormalizedLineGap(line, lines[i + 1]) + ParagraphGapMargin) ||
                 (i - 1 >= 1 && inUniformRun[i - 1] && gap > GetNormalizedLineGap(lines[i - 2], previous) + ParagraphGapMargin));

            bool startsParagraph = height > 0 &&
                ((!inUniformRun[i] && gap > Math.Max(lineGap * 2, lineGap + ParagraphGapMargin)) ||
                exceedsUniformBoundary ||
                Math.Max(previous.Height, line.Height) / height >= ParagraphHeightRatio ||
                !OverlapsHorizontally(previous, line));

            result.Add(line with { StartsParagraph = startsParagraph });
        }

        return result;
    }

    private static List<OCRTextLine> MarkVerticalParagraphs(List<OCRTextLine> lines, bool rightToLeft)
    {
        if (lines.Count < 2)
        {
            return lines;
        }

        float colGap = GetVerticalColumnGap(lines, rightToLeft);
        float typicalTop = 0f;
        float typicalBottom = 0f;

        if (lines.Count >= 3)
        {
            List<float> tops = [.. lines.Select(l => l.Bounds.Top).Order()];
            List<float> bottoms = [.. lines.Select(l => l.Bounds.Bottom).Order()];
            typicalTop = tops[(tops.Count - 1) / 4];
            typicalBottom = bottoms[(bottoms.Count - 1) * 3 / 4];
        }

        List<OCRTextLine> result = [lines[0]];

        for (int i = 1; i < lines.Count; i++)
        {
            OCRTextLine previous = lines[i - 1];
            OCRTextLine line = lines[i];
            float charSize = Math.Min(previous.Height, line.Height);
            bool overlapsV = OverlapsVertically(previous, line);

            bool startsParagraph = charSize > 0 &&
                (GetVerticalGap(previous, line, rightToLeft) / charSize > Math.Max(colGap * 2, colGap + ParagraphGapMargin) ||
                Math.Max(previous.Height, line.Height) / charSize >= ParagraphHeightRatio ||
                !overlapsV ||
                (lines.Count >= 3 && overlapsV &&
                    ((typicalBottom - previous.Bounds.Bottom) >= charSize * 1.8f ||
                    (EndsWithCjkParagraphPunctuation(previous.Text) && (line.Bounds.Top - typicalTop) >= charSize * 0.55f))));

            result.Add(line with { StartsParagraph = startsParagraph });
        }

        return result;
    }

    // The line spacing inside paragraphs, as a share of the text height. Most gaps between lines are inside a
    // paragraph, and the gaps between paragraphs are the wide ones, so a low percentile of the gaps is the spacing.
    // Only pairs of lines that could be in one paragraph, under each other and of a similar size, are measured.
    private static float GetLineGap(List<OCRTextLine> lines)
    {
        List<float> gaps = [];

        for (int i = 1; i < lines.Count; i++)
        {
            OCRTextLine previous = lines[i - 1];
            OCRTextLine line = lines[i];
            float height = Math.Min(previous.Height, line.Height);

            if (height > 0 && Math.Max(previous.Height, line.Height) / height < ParagraphHeightRatio && OverlapsHorizontally(previous, line))
            {
                gaps.Add(GetNormalizedLineGap(previous, line));
            }
        }

        if (gaps.Count < 2)
        {
            return DefaultLineGap;
        }

        gaps.Sort();
        return gaps[(gaps.Count - 1) / 4];
    }

    private static float GetVerticalColumnGap(List<OCRTextLine> lines, bool rightToLeft)
    {
        List<float> gaps = [];

        for (int i = 1; i < lines.Count; i++)
        {
            OCRTextLine previous = lines[i - 1];
            OCRTextLine line = lines[i];
            float charSize = Math.Min(previous.Height, line.Height);

            if (charSize > 0 && Math.Max(previous.Height, line.Height) / charSize < ParagraphHeightRatio && OverlapsVertically(previous, line))
            {
                gaps.Add(Math.Max(GetVerticalGap(previous, line, rightToLeft), 0) / charSize);
            }
        }

        if (gaps.Count < 2)
        {
            return DefaultLineGap;
        }

        gaps.Sort();
        return gaps[(gaps.Count - 1) / 4];
    }

    private static float GetNormalizedLineGap(OCRTextLine upper, OCRTextLine lower)
    {
        float refHeight = (upper.Height + lower.Height) * 0.5f;
        if (refHeight <= 0)
        {
            return 0f;
        }

        // A wrapped continuation line with no uppercase letters has a shorter detected box
        // (x-height instead of cap-height), which shifts its MidY down and shrinks avgHeight,
        // artificially inflating the gap ratio. Use the taller line's height as reference.
        if (lower.Height < upper.Height &&
            upper.Height / Math.Max(1f, lower.Height) < ParagraphHeightRatio &&
            StartsWithLowercaseLetter(lower.Text))
        {
            refHeight = upper.Height;
        }

        float centerGap = (lower.Bounds.MidY - upper.Bounds.MidY) - refHeight;
        return Math.Max(centerGap, 0f) / refHeight;
    }

    private static bool StartsWithLowercaseLetter(string text)
    {
        foreach (char ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                continue;
            }
            return char.IsLower(ch);
        }

        return false;
    }

    private static bool[] FindUniformPitchRuns(List<OCRTextLine> lines)
    {
        bool[] inUniformRun = new bool[lines.Count];
        int runStart = -1;
        int runEnd = -1;
        float prevPitch = 0f;
        float runMinPitch = 0f;
        float runMaxPitch = 0f;

        void FinalizeRun()
        {
            if (runStart >= 1 && runEnd - runStart + 1 >= 3)
            {
                for (int k = runStart; k <= runEnd; k++)
                {
                    inUniformRun[k] = true;
                }
            }
            runStart = -1;
            runEnd = -1;
        }

        for (int i = 1; i < lines.Count; i++)
        {
            OCRTextLine previous = lines[i - 1];
            OCRTextLine line = lines[i];
            float minHeight = Math.Min(previous.Height, line.Height);
            float pitch = line.Bounds.MidY - previous.Bounds.MidY;
            bool valid = minHeight > 0 &&
                Math.Max(previous.Height, line.Height) / minHeight < ParagraphHeightRatio &&
                OverlapsHorizontally(previous, line) &&
                pitch > 0;

            if (!valid)
            {
                FinalizeRun();
                continue;
            }

            if (runStart >= 1 &&
                Math.Max(prevPitch, pitch) <= Math.Min(prevPitch, pitch) * 1.15f &&
                Math.Max(runMaxPitch, pitch) <= Math.Min(runMinPitch, pitch) * 1.20f)
            {
                runEnd = i;
                prevPitch = pitch;
                runMinPitch = Math.Min(runMinPitch, pitch);
                runMaxPitch = Math.Max(runMaxPitch, pitch);
            }
            else
            {
                FinalizeRun();
                runStart = i;
                runEnd = i;
                prevPitch = pitch;
                runMinPitch = pitch;
                runMaxPitch = pitch;
            }
        }

        FinalizeRun();
        return inUniformRun;
    }

    private static float GetVerticalGap(OCRTextLine previous, OCRTextLine next, bool rightToLeft)
    {
        return rightToLeft ? previous.Bounds.Left - next.Bounds.Right : next.Bounds.Left - previous.Bounds.Right;
    }

    private static bool OverlapsHorizontally(OCRTextLine a, OCRTextLine b)
    {
        return Math.Min(a.Bounds.Right, b.Bounds.Right) > Math.Max(a.Bounds.Left, b.Bounds.Left);
    }

    private static bool OverlapsVertically(OCRTextLine a, OCRTextLine b)
    {
        return Math.Min(a.Bounds.Bottom, b.Bounds.Bottom) > Math.Max(a.Bounds.Top, b.Bounds.Top);
    }

    private static bool EndsWithCjkParagraphPunctuation(string text)
    {
        ReadOnlySpan<char> trimmed = text.AsSpan().TrimEnd();
        return trimmed.Length > 0 && trimmed[^1] is '。' or '！' or '？' or '」' or '』' or '）' or '…' or '.' or '!' or '?';
    }

    private static float Median(IEnumerable<float> values)
    {
        List<float> sorted = [.. values.Order()];
        if (sorted.Count == 0)
        {
            return 0f;
        }

        int middle = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }
}
