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
using System.Text.RegularExpressions;

namespace ShareX.OCR;

internal static partial class TextPostProcessor
{
    private static readonly int[] NeighborDx = [-1, 0, 1, -1, 1, -1, 0, 1];
    private static readonly int[] NeighborDy = [-1, -1, -1, 0, 0, 1, 1, 1];

    [GeneratedRegex(@"(?i:\b(?:Ctrl|Shift|Alt|Win|Cmd|Super|Meta|Option)\b(?:\s*\+\s*(?:Ctrl|Shift|Alt|Win|Cmd|Super|Meta|Option))*\s*\+\s*)(?<key>[a-z])\b")]
    private static partial Regex HotkeyLowerKeyRegex();

    public static List<TextReplacement> FindMergedParenReplacements(
        SKBitmap crop,
        string text,
        (int Start, int End)[] spans,
        float activeSteps)
    {
        if (string.IsNullOrEmpty(text) || (!text.Contains('(') && !text.Contains(')')) || spans.Length != text.Length)
        {
            return [];
        }

        if (crop.Width < 8 || crop.Height < 6)
        {
            return [];
        }

        if (!TryComputeForeground(crop, 0.34f, out bool[] fgBin, out int width, out int height))
        {
            return [];
        }

        int y0 = -1;
        int y1 = -1;
        for (int y = 0; y < height; y++)
        {
            int rowOffset = y * width;
            for (int x = 0; x < width; x++)
            {
                if (fgBin[rowOffset + x])
                {
                    if (y0 < 0)
                    {
                        y0 = y;
                    }
                    y1 = y + 1;
                    break;
                }
            }
        }

        if (y0 < 0)
        {
            return [];
        }

        int bandH = Math.Max(4, y1 - y0);
        float pxPerT = width / Math.Max(1f, activeSteps);
        List<TextReplacement> reps = [];

        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c != '(' && c != ')')
            {
                i++;
                continue;
            }

            int j = i + 1;
            while (j < text.Length && text[j] == c)
            {
                j++;
            }

            int countCtc = j - i;
            int ts = spans[i].Start;
            int te = spans[j - 1].End;
            int spanLen = te - ts;
            if (spanLen < Math.Max(3, (2 * countCtc) + 1))
            {
                i = j;
                continue;
            }

            int prevTe = i > 0 ? spans[i - 1].End : 0;
            float nextTs = j < text.Length ? spans[j].Start : activeSteps;
            bool hasLeftNeighbor = i > 0 && text[i - 1] != ' ';
            bool hasRightNeighbor = j < text.Length && text[j] != ' ';
            int padPx = Math.Max(2, (int)Math.Round(bandH * 0.25));
            int leftPx = Math.Max(0, (int)Math.Round(ts * pxPerT) - padPx);
            int rightPx = Math.Min(width, (int)Math.Round(te * pxPerT) + padPx);

            if (hasLeftNeighbor)
            {
                int midL = (int)Math.Round((prevTe + ts) * 0.5f * pxPerT);
                leftPx = Math.Max(leftPx, midL - 1);
            }

            if (hasRightNeighbor)
            {
                int midR = (int)Math.Round((te + nextTs) * 0.5f * pxPerT);
                rightPx = Math.Min(rightPx, midR + 2);
            }

            int subW = rightPx - leftPx;
            if (subW < 4)
            {
                i = j;
                continue;
            }

            int subH = y1 - y0;
            bool[] subMask = new bool[subW * subH];
            for (int y = 0; y < subH; y++)
            {
                Array.Copy(fgBin, ((y0 + y) * width) + leftPx, subMask, y * subW, subW);
            }

            List<ComponentInfo> components = LabelComponents(subMask, subW, subH, out int[] labels);
            List<(int H, int W)> candCcs = [];

            foreach (ComponentInfo cc in components)
            {
                if (cc.Height < Math.Max(6, (int)Math.Round(bandH * 0.62)))
                {
                    continue;
                }

                if (hasLeftNeighbor && cc.X0 == 0 && cc.Width <= 2)
                {
                    continue;
                }

                if (hasRightNeighbor && cc.X1 == subW - 1 && cc.Width <= 2)
                {
                    continue;
                }

                if (IsParenGlyphMask(labels, subW, cc, c))
                {
                    candCcs.Add((cc.Height, cc.Width));
                }
            }

            if (candCcs.Count > countCtc)
            {
                int maxH = candCcs.Max(cc => cc.H);
                int[] refWs = [.. candCcs.Where(cc => cc.H >= maxH - 3).Select(cc => cc.W).OrderBy(w => w)];
                int medW = refWs.Length > 0 ? refWs[refWs.Length / 2] : 4;
                int hTol = Math.Max(3, (int)Math.Round(maxH * 0.15));
                int wTol = Math.Max(2, (int)Math.Round(medW * 0.45));
                int consistentCount = candCcs.Count(cc => cc.H >= maxH - hTol && Math.Abs(cc.W - medW) <= wTol);

                if (consistentCount > countCtc)
                {
                    int validCount = Math.Min(countCtc + 2, consistentCount);
                    reps.Add(new TextReplacement(i, j, new string(c, validCount)));
                }
            }

            i = j;
        }

        return reps;
    }

    public static List<TextReplacement> FindZeroToOReplacements(
        SKBitmap crop,
        string text,
        (int Start, int End)[] spans,
        float activeSteps)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('0') || spans.Length != text.Length)
        {
            return [];
        }

        if (crop.Width < 8 || crop.Height < 6)
        {
            return [];
        }

        bool hasLat = HasLatin(text);
        bool hasCyr = HasCyrillic(text);
        if (!hasLat && !hasCyr)
        {
            return [];
        }

        if (!TryComputeForeground(crop, 0.42f, out bool[] fgBin, out int width, out int height))
        {
            return [];
        }

        List<ComponentInfo> allComponents = LabelComponents(fgBin, width, height, out int[] labels);
        int minH = Math.Max(6, (int)(height * 0.35));
        List<ComponentInfo> ccInfo = [.. allComponents.Where(cc => cc.Height >= minH && cc.Width >= 4)];
        if (ccInfo.Count == 0)
        {
            return [];
        }

        float pxPerT = width / Math.Max(1f, activeSteps);
        float maxDist = Math.Max(8f, height * 0.55f);
        List<TextReplacement> reps = [];

        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '0')
            {
                continue;
            }

            char prevCh = i > 0 ? text[i - 1] : '\0';
            char nextCh = i + 1 < text.Length ? text[i + 1] : '\0';
            if (char.IsDigit(prevCh) || char.IsDigit(nextCh) || nextCh == '%')
            {
                continue;
            }

            if (prevCh is '.' or ',' or ':' or '$' or '€' or '£' or '₴' || nextCh is '.' or ',')
            {
                continue;
            }

            ReadOnlySpan<char> beforeTrimmed = text.AsSpan(0, i).TrimEnd();
            if (beforeTrimmed.Length > 0 && beforeTrimmed[^1] is '=' or '<' or '>' or '≈' or '±')
            {
                continue;
            }

            (int ts, int te) = spans[i];
            float cx = ((ts + te) * 0.5f) * pxPerT;
            ComponentInfo? best = null;
            float bestDist = float.MaxValue;

            foreach (ComponentInfo info in ccInfo)
            {
                float dist = MathF.Abs(info.CenterX - cx);
                if (dist < bestDist && dist <= maxDist)
                {
                    bestDist = dist;
                    best = info;
                }
            }

            if (best is not { } b)
            {
                continue;
            }

            float ar = b.Width / Math.Max(1f, b.Height);
            if (ar is < 0.835f or > 1.25f)
            {
                continue;
            }

            if (!HasCleanCircularHole(labels, fgBin, width, b))
            {
                continue;
            }

            int tokS = i;
            while (tokS > 0 && !char.IsWhiteSpace(text[tokS - 1]))
            {
                tokS--;
            }

            int tokE = i + 1;
            while (tokE < text.Length && !char.IsWhiteSpace(text[tokE]))
            {
                tokE++;
            }

            string tok = text[tokS..tokE];
            string repCh;
            if (HasLatin(tok))
            {
                repCh = "O";
            }
            else if (HasCyrillic(tok))
            {
                repCh = "О";
            }
            else if (hasLat && !hasCyr)
            {
                repCh = "O";
            }
            else
            {
                repCh = hasCyr ? "О" : "O";
            }

            reps.Add(new TextReplacement(i, i + 1, repCh));
        }

        return reps;
    }

    // Repairs case-ambiguous hotkey letters (e.g. 's'/'c'/'o'/'v'/'w'/'x'/'z') misread as lowercase after modifiers
    // by verifying both glyph pixel height and cap-line top alignment against uppercase modifier initials.
    public static List<TextReplacement> FindHotkeyCaseReplacements(
        SKBitmap crop,
        string text,
        (int Start, int End)[] spans,
        float activeSteps)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('+') || spans.Length != text.Length)
        {
            return [];
        }

        if (crop.Width < 8 || crop.Height < 6)
        {
            return [];
        }

        MatchCollection matches = HotkeyLowerKeyRegex().Matches(text);
        if (matches.Count == 0)
        {
            return [];
        }

        if (!TryComputeForeground(crop, 0.35f, out bool[] fgBin, out int width, out int height))
        {
            return [];
        }

        List<ComponentInfo> allComponents = LabelComponents(fgBin, width, height, out _);
        int minH = Math.Max(5, (int)(height * 0.25));
        List<ComponentInfo> ccInfo = [.. allComponents.Where(cc => cc.Height >= minH && cc.Width >= 2)];
        if (ccInfo.Count == 0)
        {
            return [];
        }

        float pxPerT = width / Math.Max(1f, activeSteps);
        float maxDist = Math.Max(8f, height * 0.60f);

        ComponentInfo? FindNearestComponent(int charIdx)
        {
            float cx = ((spans[charIdx].Start + spans[charIdx].End) * 0.5f) * pxPerT;
            ComponentInfo? best = null;
            float bestDist = float.MaxValue;
            foreach (ComponentInfo info in ccInfo)
            {
                float dist = Math.Abs(info.CenterX - cx);
                if (dist < bestDist && dist <= maxDist)
                {
                    bestDist = dist;
                    best = info;
                }
            }
            return best;
        }

        List<TextReplacement> reps = [];
        foreach (Match m in matches)
        {
            Group keyGroup = m.Groups["key"];
            if (!keyGroup.Success || keyGroup.Length != 1)
            {
                continue;
            }

            int keyIdx = keyGroup.Index;
            if (!char.IsAsciiLetterLower(text[keyIdx]))
            {
                continue;
            }

            List<int> capHeights = [];
            List<int> capTops = [];
            List<int> capBots = [];
            for (int cIdx = m.Index; cIdx < keyIdx; cIdx++)
            {
                if (!char.IsAsciiLetterUpper(text[cIdx]))
                {
                    continue;
                }

                if (FindNearestComponent(cIdx) is ComponentInfo cc)
                {
                    capHeights.Add(cc.Height);
                    capTops.Add(cc.Y0);
                    capBots.Add(cc.Y1);
                }
            }

            if (capHeights.Count == 0)
            {
                continue;
            }

            capHeights.Sort();
            capTops.Sort();
            capBots.Sort();
            float capH = capHeights[capHeights.Count / 2];
            float capTop = capTops[capTops.Count / 2];
            float capBot = capBots[capBots.Count / 2];
            if (capH < 6f)
            {
                continue;
            }

            if (FindNearestComponent(keyIdx) is not ComponentInfo keyCc)
            {
                continue;
            }

            bool alignedCapTop = keyCc.Y0 <= capTop + Math.Max(1.5f, capH * 0.14f);
            bool noDescender = keyCc.Y1 <= capBot + Math.Max(1.5f, capH * 0.15f);
            if (keyCc.Height >= capH * 0.85f && alignedCapTop && noDescender)
            {
                reps.Add(new TextReplacement(keyIdx, keyIdx + 1, char.ToUpperInvariant(text[keyIdx]).ToString()));
            }
        }

        return reps;
    }

    // Repairs Cyrillic 'Ш' misread as Latin 'W' (e.g. "WI" -> "ШІ") on Cyrillic lines by checking
    // whether the glyph has a flat horizontal bottom bar connecting its stems (Ш) instead of a V-gap (W).
    public static List<TextReplacement> FindCyrillicShReplacements(
        SKBitmap crop,
        string text,
        (int Start, int End)[] spans,
        float activeSteps)
    {
        if (string.IsNullOrEmpty(text) || spans.Length != text.Length || crop.Width < 8 || crop.Height < 8)
        {
            return [];
        }

        if (!text.Contains('W') || !HasUniqueCyrillic(text))
        {
            return [];
        }

        if (!TryReadGrayscaleWithContrast(crop, out float[] gray, out int width, out int height))
        {
            return [];
        }

        float pxPerT = width / Math.Max(1f, activeSteps);
        int padLoc = Math.Max(20, height * 2);
        List<TextReplacement> reps = [];

        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != 'W')
            {
                continue;
            }

            // Only inspect standalone short tokens (e.g. "WI", "W") or W touching Cyrillic.
            int tokStart = i;
            while (tokStart > 0 && !char.IsWhiteSpace(text[tokStart - 1])) tokStart--;
            int tokEnd = i + 1;
            while (tokEnd < text.Length && !char.IsWhiteSpace(text[tokEnd])) tokEnd++;
            string tok = text[tokStart..tokEnd];
            if (tok.Length > 3 && !HasCyrillic(tok))
            {
                continue;
            }

            (int ts, int te) = spans[i];
            int cxInt = (int)MathF.Round(((ts + te) * 0.5f) * pxPerT);
            int prevTe = i > 0 ? spans[i - 1].End : 0;
            float nextTs = i + 1 < text.Length ? spans[i + 1].Start : activeSteps;
            int winL = Math.Max(0, (int)MathF.Round((i > 0 ? (prevTe + ts) * 0.5f : MathF.Max(0f, ts - 2)) * pxPerT));
            int winR = Math.Min(width, (int)MathF.Round((i + 1 < text.Length ? (te + nextTs) * 0.5f : MathF.Min(activeSteps, te + 2)) * pxPerT) + 1);
            if (winR - winL < 5)
            {
                continue;
            }

            int lx0 = Math.Max(0, cxInt - padLoc);
            int lx1 = Math.Min(width, cxInt + padLoc + 1);
            int locW = lx1 - lx0;
            if (!TryBinarizeLocalBand(gray, width, height, lx0, locW, cxInt - lx0, out bool[] locMask))
            {
                continue;
            }

            int relL = Math.Clamp(winL - lx0, 0, locW - 1);
            int relR = Math.Clamp(winR - lx0, relL + 1, locW);
            int relCx = Math.Clamp(cxInt - lx0, relL, relR - 1);
            List<ComponentInfo> ccs = LabelComponents(locMask, locW, height, out int[] locLabels);
            ComponentInfo? targetCc = null;
            int bestDist = int.MaxValue;
            foreach (ComponentInfo cc in ccs)
            {
                if (cc.Height < Math.Max(6, (int)(height * 0.30f)) || cc.Width < 5)
                {
                    continue;
                }

                if (cc.X1 < relL || cc.X0 >= relR)
                {
                    continue;
                }

                int ccMidX = (cc.X0 + cc.X1) / 2;
                int dist = Math.Abs(ccMidX - relCx);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    targetCc = cc;
                }
            }

            if (targetCc is not { } glyph)
            {
                continue;
            }

            int minY = glyph.Y0, maxY = glyph.Y1, minX = glyph.X0, maxX = glyph.X1;
            int glyphH = glyph.Height;
            int glyphW = glyph.Width;
            if (glyphH < 7 || glyphW < 6)
            {
                continue;
            }

            // Check the bottom 25% of the glyph component: Ш has a solid horizontal baseline bar connecting all 3 stems,
            // while W has a gap between its two bottom V-vertices.
            int botY0 = Math.Max(minY, maxY - Math.Max(1, (int)(glyphH * 0.25f)));
            int midX0 = minX + (int)(glyphW * 0.12f);
            int midX1 = maxX - (int)(glyphW * 0.12f);
            if (midX1 <= midX0)
            {
                continue;
            }

            int coveredCols = 0;
            int totalCols = midX1 - midX0 + 1;
            for (int x = midX0; x <= midX1; x++)
            {
                bool hasInk = false;
                for (int y = botY0; y <= maxY; y++)
                {
                    if (locLabels[(y * locW) + x] == glyph.Id)
                    {
                        hasInk = true;
                        break;
                    }
                }
                if (hasInk)
                {
                    coveredCols++;
                }
            }

            if (coveredCols / (float)totalCols >= 0.72f)
            {
                if (i + 1 < text.Length && text[i + 1] is 'I' or 'l' or '\u0406' && tok.Length == 2)
                {
                    reps.Add(new TextReplacement(i, i + 2, "ШІ"));
                    i++;
                }
                else
                {
                    reps.Add(new TextReplacement(i, i + 1, "Ш"));
                }
            }
        }

        return reps;
    }

    // Repairs Cyrillic и/і (И/І) confusions by inspecting local contrast foreground components,
    // mid-height horizontal stroke counts, and floating dot geometry above the stem.
    public static List<TextReplacement> FindCyrillicIReplacements(
        SKBitmap crop,
        string text,
        (int Start, int End)[] spans,
        float activeSteps)
    {
        if (string.IsNullOrEmpty(text) || spans.Length != text.Length || crop.Width < 8 || crop.Height < 8)
        {
            return [];
        }

        if (!text.Contains('и') && !text.Contains('і') && !text.Contains('И') && !text.Contains('І'))
        {
            return [];
        }

        if (!TryReadGrayscaleWithContrast(crop, out float[] gray, out int width, out int height))
        {
            return [];
        }

        float pxPerT = width / Math.Max(1f, activeSteps);
        int padLoc = Math.Max(24, height * 2);
        int minMainH = Math.Max(5, (int)(height * 0.25f));
        int maxDotH = Math.Max(5, (int)(height * 0.30f));
        int maxDotW = Math.Max(6, (int)(height * 0.34f));

        List<TextReplacement> reps = [];
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is not ('и' or 'і' or 'И' or 'І'))
            {
                continue;
            }

            (int ts, int te) = spans[i];
            float cx = ((ts + te) * 0.5f) * pxPerT;
            int prevTe = i > 0 ? spans[i - 1].End : 0;
            float nextTs = i + 1 < text.Length ? spans[i + 1].Start : activeSteps;
            int winL = Math.Max(0, (int)MathF.Round((i > 0 ? (prevTe + ts) * 0.5f : MathF.Max(0f, ts - 2)) * pxPerT));
            int winR = Math.Min(width, (int)MathF.Round((i + 1 < text.Length ? (te + nextTs) * 0.5f : MathF.Min(activeSteps, te + 2)) * pxPerT) + 1);
            if (winR - winL < 2)
            {
                continue;
            }

            int cxInt = (int)MathF.Round(cx);
            int lx0 = Math.Max(0, cxInt - padLoc);
            int lx1 = Math.Min(width, cxInt + padLoc + 1);
            int locW = lx1 - lx0;
            if (!TryBinarizeLocalBand(gray, width, height, lx0, locW, cxInt - lx0, out bool[] locMask))
            {
                continue;
            }

            List<ComponentInfo> allCcs = LabelComponents(locMask, locW, height, out int[] locLabels);
            List<ComponentInfo> mainCcs = [];
            List<ComponentInfo> dotCcs = [];
            foreach (ComponentInfo cc in allCcs)
            {
                if (cc.Height >= minMainH)
                {
                    mainCcs.Add(cc);
                }
                else if (cc.Height >= 1 && cc.Height <= maxDotH && cc.Width >= 1 && cc.Width <= maxDotW)
                {
                    dotCcs.Add(cc);
                }
            }

            if (mainCcs.Count == 0)
            {
                continue;
            }

            float medH = GetMedianInt(mainCcs, static cc => cc.Height);
            if (medH < 6f)
            {
                continue;
            }

            float medY0 = GetMedianInt(mainCcs, static cc => cc.Y0);
            float medY1 = GetMedianInt(mainCcs, static cc => cc.Y1);
            float cxLoc = cx - lx0;
            int winLLoc = winL - lx0;
            int winRLoc = winR - lx0;

            ComponentInfo? best = null;
            float bestDist = float.MaxValue;
            float maxDist = Math.Max(6f, medH * 0.65f);
            foreach (ComponentInfo cc in mainCcs)
            {
                float dist = (cc.X0 - 1 <= cxLoc && cxLoc <= cc.X1 + 1)
                    ? MathF.Abs(cc.CenterX - cxLoc) * 0.25f
                    : MathF.Abs(cc.CenterX - cxLoc);
                if (dist < bestDist && dist <= maxDist)
                {
                    bestDist = dist;
                    best = cc;
                }
            }

            float dotSearchR = Math.Max(4f, medH * 0.45f);
            List<ComponentInfo> nearDots = [];
            foreach (ComponentInfo d in dotCcs)
            {
                if (d.X0 <= cxLoc + dotSearchR && d.X1 >= cxLoc - dotSearchR &&
                    d.Y1 < medY0 + 1.5f && medY0 - d.Y1 <= Math.Max(5f, medH * 0.70f))
                {
                    nearDots.Add(d);
                }
            }

            bool singleDotAbove = nearDots.Count == 1 &&
                nearDots[0].Width <= Math.Max(4, (int)MathF.Round(medH * 0.45f)) &&
                nearDots[0].Height <= Math.Max(4, (int)MathF.Round(medH * 0.42f));

            int by0 = best?.Y0 ?? (int)MathF.Round(medY0);
            int by1 = best?.Y1 ?? (int)MathF.Round(medY1);
            int bh = best?.Height ?? Math.Max(6, by1 - by0 + 1);
            int midY0 = by0 + Math.Max(1, (int)(bh * 0.28f));
            int midY1 = Math.Min(height, by0 + Math.Max(2, (int)(bh * 0.72f)));
            if (midY1 <= midY0)
            {
                continue;
            }

            if (c == 'и')
            {
                if (best is ComponentInfo b && b.X0 >= winLLoc - 2 && b.X1 <= winRLoc + 2)
                {
                    int medRuns = GetMedianComponentRuns(locLabels, locW, b, midY0, midY1, out _);
                    if (b.Width <= Math.Max(5, (int)MathF.Round(b.Height * 0.56f)) &&
                        medRuns == 1 &&
                        (singleDotAbove || b.Width <= b.Height * 0.38f))
                    {
                        reps.Add(new TextReplacement(i, i + 1, "і"));
                        continue;
                    }
                }

                if (singleDotAbove)
                {
                    int dotCxLoc = (int)MathF.Round(nearDots[0].CenterX);
                    int maxStemW = Math.Max(4, (int)MathF.Round(medH * 0.45f));
                    int stemTotalRows = midY1 - midY0;
                    int stemRowsOk = CountNarrowStemRows(locMask, locW, dotCxLoc, midY0, midY1, maxStemW);
                    if (stemRowsOk >= Math.Max(2, (int)(stemTotalRows * 0.65f)))
                    {
                        reps.Add(new TextReplacement(i, i + 1, "і"));
                    }
                }
            }
            else if (c == 'И')
            {
                if (best is ComponentInfo b && b.X0 >= winLLoc - 2 && b.X1 <= winRLoc + 2 && nearDots.Count == 0)
                {
                    int medRuns = GetMedianComponentRuns(locLabels, locW, b, midY0, midY1, out _);
                    if (b.Width <= Math.Max(5, (int)MathF.Round(b.Height * 0.42f)) && medRuns == 1)
                    {
                        reps.Add(new TextReplacement(i, i + 1, "І"));
                    }
                }
            }
            else if (best is ComponentInfo b && nearDots.Count == 0 && b.X0 >= winLLoc - 1 && b.X1 <= winRLoc + 1)
            {
                bool leftClear = b.X0 == 0 || !HasAnyForegroundInColumn(locMask, locW, b.X0 - 1, b.Y0, b.Y1);
                bool rightClear = b.X1 + 1 >= locW || !HasAnyForegroundInColumn(locMask, locW, b.X1 + 1, b.Y0, b.Y1);
                if (!leftClear || !rightClear)
                {
                    continue;
                }

                GetMedianComponentRuns(locLabels, locW, b, midY0, midY1, out List<int> rowRuns);
                int twoStemRows = rowRuns.Count(static x => x == 2);
                float minWRatio = c == 'і' ? 0.72f : 0.65f;
                if (b.Width >= Math.Max(7, (int)MathF.Round(b.Height * minWRatio)) &&
                    twoStemRows >= Math.Max(2, (int)(rowRuns.Count * 0.50f)) &&
                    (c == 'І' || b.Y0 >= medY0 - 1.5f))
                {
                    reps.Add(new TextReplacement(i, i + 1, c == 'і' ? "и" : "И"));
                }
            }
        }

        return reps;
    }

    private static bool TryReadGrayscaleWithContrast(SKBitmap crop, out float[] gray, out int width, out int height)
    {
        width = crop.Width;
        height = crop.Height;
        int total = width * height;
        gray = [];

        if (total == 0)
        {
            return false;
        }

        ReadOnlySpan<byte> pixels = crop.GetPixelSpan();
        int rowBytes = crop.RowBytes;
        gray = new float[total];
        float[] border = new float[width * 2];

        for (int y = 0; y < height; y++)
        {
            int srcRow = y * rowBytes;
            int dstRow = y * width;

            for (int x = 0; x < width; x++)
            {
                int p = srcRow + (x * 4);
                float g = (0.114f * pixels[p]) + (0.587f * pixels[p + 1]) + (0.299f * pixels[p + 2]);
                gray[dstRow + x] = g;
                if (y == 0)
                {
                    border[x] = g;
                }

                if (y == height - 1)
                {
                    border[width + x] = g;
                }
            }
        }

        Array.Sort(border);
        float bg = border[border.Length / 2];

        float[] sortedFg = new float[total];
        for (int i = 0; i < total; i++)
        {
            sortedFg[i] = MathF.Abs(gray[i] - bg);
        }

        Array.Sort(sortedFg);
        int p98Idx = Math.Clamp((int)Math.Round(0.98 * (sortedFg.Length - 1)), 0, sortedFg.Length - 1);
        return sortedFg[p98Idx] >= 15f;
    }

    private static bool TryComputeForeground(SKBitmap crop, float thresholdRatio, out bool[] fgBin, out int width, out int height)
    {
        width = crop.Width;
        height = crop.Height;
        fgBin = [];
        if (!TryReadGrayscaleWithContrast(crop, out float[] gray, out width, out height))
        {
            return false;
        }

        return TryBinarizeBand(gray, width, height, 0, width, 0, width, thresholdRatio, out fgBin);
    }

    private static bool TryBinarizeLocalBand(float[] gray, int fullWidth, int height, int lx0, int locW, int localCx, out bool[] mask)
    {
        int wordL = Math.Max(0, localCx - Math.Max(10, height));
        int wordR = Math.Min(locW, localCx + Math.Max(10, height) + 1);
        return TryBinarizeBand(gray, fullWidth, height, lx0, locW, wordL, wordR, 0.32f, out mask);
    }

    private static bool TryBinarizeBand(
        float[] gray,
        int fullWidth,
        int height,
        int lx0,
        int bandW,
        int wordL,
        int wordR,
        float thresholdRatio,
        out bool[] mask)
    {
        mask = [];
        if (bandW <= 0 || wordR <= wordL)
        {
            return false;
        }

        float[] border = new float[bandW * 2];
        int botOffset = (height - 1) * fullWidth + lx0;
        for (int x = 0; x < bandW; x++)
        {
            border[x] = gray[lx0 + x];
            border[bandW + x] = gray[botOffset + x];
        }

        Array.Sort(border);
        float bg = border[border.Length / 2];

        int wordW = wordR - wordL;
        float[] wordFg = new float[height * wordW];
        int wIdx = 0;
        for (int y = 0; y < height; y++)
        {
            int rowBase = y * fullWidth + lx0;
            for (int x = wordL; x < wordR; x++)
            {
                wordFg[wIdx++] = MathF.Abs(gray[rowBase + x] - bg);
            }
        }

        Array.Sort(wordFg);
        int p98Idx = Math.Clamp((int)Math.Round(0.98 * (wordFg.Length - 1)), 0, wordFg.Length - 1);
        float fmax = wordFg[p98Idx];
        if (fmax < 15f)
        {
            return false;
        }

        float cutoff = thresholdRatio * fmax;
        mask = new bool[height * bandW];
        for (int y = 0; y < height; y++)
        {
            int srcRow = y * fullWidth + lx0;
            int dstRow = y * bandW;
            for (int x = 0; x < bandW; x++)
            {
                mask[dstRow + x] = MathF.Abs(gray[srcRow + x] - bg) > cutoff;
            }
        }

        return true;
    }

    private static float GetMedianInt(List<ComponentInfo> ccs, Func<ComponentInfo, int> selector)
    {
        int[] vals = new int[ccs.Count];
        for (int i = 0; i < ccs.Count; i++)
        {
            vals[i] = selector(ccs[i]);
        }

        Array.Sort(vals);
        return vals[vals.Length / 2];
    }

    private static int GetMedianComponentRuns(int[] labels, int width, ComponentInfo cc, int y0, int y1, out List<int> rowRuns)
    {
        rowRuns = new List<int>(Math.Max(1, y1 - y0));
        for (int y = y0; y < y1; y++)
        {
            int rowBase = y * width;
            int cnt = 0;
            bool inRun = false;
            for (int x = cc.X0; x <= cc.X1; x++)
            {
                bool fg = labels[rowBase + x] == cc.Id;
                if (fg && !inRun)
                {
                    cnt++;
                    inRun = true;
                }
                else if (!fg)
                {
                    inRun = false;
                }
            }

            rowRuns.Add(cnt);
        }

        if (rowRuns.Count == 0)
        {
            return 0;
        }

        List<int> sorted = [.. rowRuns];
        sorted.Sort();
        return sorted[sorted.Count / 2];
    }

    private static int CountNarrowStemRows(bool[] mask, int width, int dotCx, int y0, int y1, int maxStemW)
    {
        int ok = 0;
        int[] offsets = [0, -1, 1, -2, 2];

        for (int y = y0; y < y1; y++)
        {
            int rowBase = y * width;
            int seed = -1;
            foreach (int off in offsets)
            {
                int px = dotCx + off;
                if ((uint)px < (uint)width && mask[rowBase + px])
                {
                    seed = px;
                    break;
                }
            }

            if (seed < 0)
            {
                continue;
            }

            int rl = seed;
            while (rl > 0 && mask[rowBase + rl - 1])
            {
                rl--;
            }

            int rr = seed;
            while (rr + 1 < width && mask[rowBase + rr + 1])
            {
                rr++;
            }

            if (rr - rl + 1 <= maxStemW)
            {
                ok++;
            }
        }

        return ok;
    }

    private static bool HasAnyForegroundInColumn(bool[] mask, int width, int x, int y0, int y1)
    {
        for (int y = y0; y <= y1; y++)
        {
            if (mask[y * width + x])
            {
                return true;
            }
        }

        return false;
    }

    private readonly record struct ComponentInfo(int Id, int X0, int X1, int Y0, int Y1)
    {
        public int Width => X1 - X0 + 1;
        public int Height => Y1 - Y0 + 1;
        public float CenterX => 0.5f * (X0 + X1);
    }

    private static List<ComponentInfo> LabelComponents(bool[] mask, int width, int height, out int[] labels)
    {
        labels = new int[mask.Length];
        List<ComponentInfo> components = [];
        Queue<int> queue = new();
        int nextId = 0;

        for (int start = 0; start < mask.Length; start++)
        {
            if (!mask[start] || labels[start] != 0)
            {
                continue;
            }

            nextId++;
            labels[start] = nextId;
            queue.Enqueue(start);

            int x0 = width;
            int x1 = 0;
            int y0 = height;
            int y1 = 0;

            while (queue.Count > 0)
            {
                int idx = queue.Dequeue();
                int x = idx % width;
                int y = idx / width;

                if (x < x0) x0 = x;
                if (x > x1) x1 = x;
                if (y < y0) y0 = y;
                if (y > y1) y1 = y;

                for (int d = 0; d < 8; d++)
                {
                    int nx = x + NeighborDx[d];
                    int ny = y + NeighborDy[d];
                    if ((uint)nx < (uint)width && (uint)ny < (uint)height)
                    {
                        int nIdx = (ny * width) + nx;
                        if (mask[nIdx] && labels[nIdx] == 0)
                        {
                            labels[nIdx] = nextId;
                            queue.Enqueue(nIdx);
                        }
                    }
                }
            }

            components.Add(new ComponentInfo(nextId, x0, x1, y0, y1));
        }

        return components;
    }

    private static bool IsParenGlyphMask(int[] labels, int stride, ComponentInfo cc, char chParen)
    {
        int h = cc.Height;
        int w = cc.Width;
        if (h < 6 || w < 3)
        {
            return false;
        }

        int q = Math.Max(1, h / 5);
        int midS = Math.Max(0, (h / 2) - Math.Max(1, h / 6));
        int midE = Math.Min(h, (h / 2) + Math.Max(1, h / 6) + 1);

        double topSum = 0, midSum = 0, botSum = 0;
        int topCnt = 0, midCnt = 0, botCnt = 0;
        int midHalfCnt = 0;
        int midHalfTotal = 0;
        int halfStart = chParen == '(' ? Math.Max(1, w / 2) : 0;
        int halfEnd = chParen == '(' ? w : Math.Max(1, w - (w / 2));

        for (int ly = 0; ly < h; ly++)
        {
            int rowBase = (cc.Y0 + ly) * stride + cc.X0;
            bool inTop = ly < q;
            bool inMid = ly >= midS && ly < midE;
            bool inBot = ly >= h - q;

            for (int lx = 0; lx < w; lx++)
            {
                bool active = labels[rowBase + lx] == cc.Id;
                if (active)
                {
                    if (inTop) { topSum += lx; topCnt++; }
                    if (inMid) { midSum += lx; midCnt++; }
                    if (inBot) { botSum += lx; botCnt++; }
                }

                if (inMid && lx >= halfStart && lx < halfEnd)
                {
                    midHalfTotal++;
                    if (active)
                    {
                        midHalfCnt++;
                    }
                }
            }
        }

        if (topCnt == 0 || midCnt == 0 || botCnt == 0 || midHalfTotal == 0)
        {
            return false;
        }

        double topX = topSum / topCnt;
        double midX = midSum / midCnt;
        double botX = botSum / botCnt;
        double halfMean = (double)midHalfCnt / midHalfTotal;

        if (chParen == '(')
        {
            return (topX - midX) >= 0.65 && (botX - midX) >= 0.65 && halfMean < 0.28;
        }

        return (midX - topX) >= 0.65 && (midX - botX) >= 0.65 && halfMean < 0.28;
    }

    private static bool HasCleanCircularHole(int[] labels, bool[] fgBin, int stride, ComponentInfo cc)
    {
        int w = cc.Width;
        int h = cc.Height;
        int pw = w + 2;
        int ph = h + 2;
        bool[] paddedMask = new bool[pw * ph];

        for (int ly = 0; ly < h; ly++)
        {
            int srcRow = (cc.Y0 + ly) * stride + cc.X0;
            int dstRow = (ly + 1) * pw + 1;
            for (int lx = 0; lx < w; lx++)
            {
                if (labels[srcRow + lx] == cc.Id)
                {
                    paddedMask[dstRow + lx] = true;
                }
            }
        }

        // Flood-fill 4-connected background from (0,0) in padded space to locate exterior; unvisited false pixels are holes.
        bool[] exterior = new bool[pw * ph];
        Queue<int> queue = new();
        exterior[0] = true;
        queue.Enqueue(0);

        while (queue.Count > 0)
        {
            int idx = queue.Dequeue();
            int x = idx % pw;
            int y = idx / pw;

            if (x > 0) TryVisit(idx - 1);
            if (x + 1 < pw) TryVisit(idx + 1);
            if (y > 0) TryVisit(idx - pw);
            if (y + 1 < ph) TryVisit(idx + pw);
        }

        void TryVisit(int nIdx)
        {
            if (!exterior[nIdx] && !paddedMask[nIdx])
            {
                exterior[nIdx] = true;
                queue.Enqueue(nIdx);
            }
        }

        int holePx = 0;
        int hxMin = w, hxMax = -1, hyMin = h, hyMax = -1;

        for (int ly = 0; ly < h; ly++)
        {
            int pRow = (ly + 1) * pw + 1;
            for (int lx = 0; lx < w; lx++)
            {
                int pIdx = pRow + lx;
                if (!paddedMask[pIdx] && !exterior[pIdx])
                {
                    holePx++;
                    if (lx < hxMin) hxMin = lx;
                    if (lx > hxMax) hxMax = lx;
                    if (ly < hyMin) hyMin = ly;
                    if (ly > hyMax) hyMax = ly;
                }
            }
        }

        if (holePx < Math.Max(4, (int)(w * h * 0.08)))
        {
            return false;
        }

        float holeAr = (hxMax - hxMin + 1) / Math.Max(1f, hyMax - hyMin + 1);
        if (holeAr < 0.42f)
        {
            return false;
        }

        int cy0 = Math.Max(0, (h / 2) - Math.Max(1, h / 8));
        int cy1 = Math.Min(h, (h / 2) + Math.Max(1, h / 8) + 1);
        int cx0 = Math.Max(0, (w / 2) - Math.Max(1, w / 8));
        int cx1 = Math.Min(w, (w / 2) + Math.Max(1, w / 8) + 1);

        int centerActive = 0;
        int centerTotal = 0;
        for (int ly = cy0; ly < cy1; ly++)
        {
            int rowBase = (cc.Y0 + ly) * stride + cc.X0;
            for (int lx = cx0; lx < cx1; lx++)
            {
                centerTotal++;
                if (fgBin[rowBase + lx])
                {
                    centerActive++;
                }
            }
        }

        return centerTotal > 0 && ((float)centerActive / centerTotal) < 0.15f;
    }

    public static bool AnalyzeSingleGlyphShape(SKBitmap crop, out float inkAspect, out bool hasEnclosedHole)
    {
        inkAspect = 0f;
        hasEnclosedHole = false;

        if (!TryComputeForeground(crop, 0.30f, out bool[] fgBin, out int w, out int h))
        {
            return false;
        }

        int minX = w, maxX = -1, minY = h, maxY = -1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                if (fgBin[row + x])
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        int inkW = maxX - minX + 1;
        int inkH = maxY - minY + 1;
        if (inkW < 4 || inkH < 4)
        {
            return false;
        }

        inkAspect = inkW / (float)inkH;

        int pw = inkW + 2;
        int ph = inkH + 2;
        bool[] paddedMask = new bool[pw * ph];
        for (int ly = 0; ly < inkH; ly++)
        {
            int srcBase = ((minY + ly) * w) + minX;
            int dstBase = (ly + 1) * pw + 1;
            for (int lx = 0; lx < inkW; lx++)
            {
                paddedMask[dstBase + lx] = fgBin[srcBase + lx];
            }
        }

        bool[] exterior = new bool[pw * ph];
        Queue<int> queue = new();
        exterior[0] = true;
        queue.Enqueue(0);

        void TryVisit(int nIdx)
        {
            if (!exterior[nIdx] && !paddedMask[nIdx])
            {
                exterior[nIdx] = true;
                queue.Enqueue(nIdx);
            }
        }

        while (queue.Count > 0)
        {
            int idx = queue.Dequeue();
            int x = idx % pw;
            int y = idx / pw;

            if (x > 0) TryVisit(idx - 1);
            if (x + 1 < pw) TryVisit(idx + 1);
            if (y > 0) TryVisit(idx - pw);
            if (y + 1 < ph) TryVisit(idx + pw);
        }

        int holePx = 0;
        for (int ly = 0; ly < inkH; ly++)
        {
            int pRow = (ly + 1) * pw + 1;
            for (int lx = 0; lx < inkW; lx++)
            {
                int pIdx = pRow + lx;
                if (!paddedMask[pIdx] && !exterior[pIdx])
                {
                    holePx++;
                }
            }
        }

        hasEnclosedHole = holePx >= Math.Max(4, (int)(inkW * inkH * 0.06f));
        return true;
    }

    public static bool TrySampleForegroundColor(SKBitmap crop, out SKColor fgColor)
    {
        fgColor = default;
        if (crop.Width <= 0 || crop.Height <= 0)
        {
            return false;
        }

        int w = crop.Width;
        int h = crop.Height;
        List<byte> bgR = new((w + h) * 2);
        List<byte> bgG = new((w + h) * 2);
        List<byte> bgB = new((w + h) * 2);

        for (int x = 0; x < w; x++)
        {
            SKColor top = crop.GetPixel(x, 0);
            SKColor bot = crop.GetPixel(x, h - 1);
            bgR.Add(top.Red); bgG.Add(top.Green); bgB.Add(top.Blue);
            bgR.Add(bot.Red); bgG.Add(bot.Green); bgB.Add(bot.Blue);
        }

        for (int y = 0; y < h; y++)
        {
            SKColor left = crop.GetPixel(0, y);
            SKColor right = crop.GetPixel(w - 1, y);
            bgR.Add(left.Red); bgG.Add(left.Green); bgB.Add(left.Blue);
            bgR.Add(right.Red); bgG.Add(right.Green); bgB.Add(right.Blue);
        }

        bgR.Sort(); bgG.Sort(); bgB.Sort();
        byte medR = bgR[bgR.Count / 2];
        byte medG = bgG[bgG.Count / 2];
        byte medB = bgB[bgB.Count / 2];

        int stepX = Math.Max(1, w / 32);
        int stepY = Math.Max(1, h / 16);
        List<(int Dist, SKColor Color)> samples = [];
        int maxDist = 0;

        for (int y = 0; y < h; y += stepY)
        {
            for (int x = 0; x < w; x += stepX)
            {
                SKColor px = crop.GetPixel(x, y);
                int dr = px.Red - medR;
                int dg = px.Green - medG;
                int db = px.Blue - medB;
                int dist = (dr * dr) + (dg * dg) + (db * db);
                samples.Add((dist, px));
                if (dist > maxDist)
                {
                    maxDist = dist;
                }
            }
        }

        if (maxDist < 900)
        {
            return false;
        }

        int cut = (int)(maxDist * 0.65);
        long sumR = 0, sumG = 0, sumB = 0;
        int count = 0;
        foreach (var s in samples)
        {
            if (s.Dist >= cut)
            {
                sumR += s.Color.Red;
                sumG += s.Color.Green;
                sumB += s.Color.Blue;
                count++;
            }
        }

        if (count == 0)
        {
            return false;
        }

        fgColor = new SKColor((byte)(sumR / count), (byte)(sumG / count), (byte)(sumB / count), 255);
        return true;
    }

    // Detects and strips continuous enclosing UI callout borders (e.g. a 1-2px blue frame tightly wrapping text)
    // and pads the stripped interior with the interior background color.
    public static SKBitmap? TryCleanEnclosingFrame(SKBitmap crop)
    {
        int w = crop.Width;
        int h = crop.Height;
        if (w < 16 || h < 10)
        {
            return null;
        }

        int yBandStart = Math.Max(2, h / 5);
        int yBandEnd = Math.Min(h - 3, h - 1 - (h / 5));
        if (yBandEnd < yBandStart || w <= 7)
        {
            return null;
        }

        List<float> lums = new((yBandEnd - yBandStart + 1) * (w - 6));
        for (int y = yBandStart; y <= yBandEnd; y++)
        {
            for (int x = 3; x <= w - 4; x++)
            {
                SKColor c = crop.GetPixel(x, y);
                lums.Add((0.299f * c.Red) + (0.587f * c.Green) + (0.114f * c.Blue));
            }
        }

        if (lums.Count == 0)
        {
            return null;
        }

        lums.Sort();
        float bgLum = lums[lums.Count / 2];

        float RowBorderFraction(int y)
        {
            int count = 0;
            for (int x = 2; x <= w - 3; x++)
            {
                SKColor c = crop.GetPixel(x, y);
                float lum = (0.299f * c.Red) + (0.587f * c.Green) + (0.114f * c.Blue);
                if (MathF.Abs(lum - bgLum) >= 28f)
                {
                    count++;
                }
            }

            return (float)count / Math.Max(1, w - 4);
        }

        int maxHBorder = Math.Min(3, h / 4);
        int y0 = 0;
        bool foundTopBorder = false;
        for (int y = 0; y <= maxHBorder; y++)
        {
            if (RowBorderFraction(y) >= 0.65f)
            {
                y0 = y + 1;
                foundTopBorder = true;
            }
            else if (foundTopBorder || y >= 1)
            {
                break;
            }
        }

        int y1 = h;
        bool foundBottomBorder = false;
        for (int y = h - 1; y >= Math.Max(0, h - 1 - maxHBorder); y--)
        {
            if (RowBorderFraction(y) >= 0.65f)
            {
                y1 = y;
                foundBottomBorder = true;
            }
            else if (foundBottomBorder || (h - 1 - y) >= 1)
            {
                break;
            }
        }

        if (y0 == 0 && y1 == h)
        {
            return null;
        }

        float VerticalInteriorBorderFraction(int x)
        {
            int count = 0;
            for (int y = y0; y < y1; y++)
            {
                SKColor c = crop.GetPixel(x, y);
                float lum = (0.299f * c.Red) + (0.587f * c.Green) + (0.114f * c.Blue);
                if (MathF.Abs(lum - bgLum) >= 28f)
                {
                    count++;
                }
            }

            return (float)count / Math.Max(1, y1 - y0);
        }

        int maxWBorder = Math.Min(3, w / 10);
        int x0 = 0;
        bool foundLeftBorder = false;
        for (int x = 0; x <= maxWBorder; x++)
        {
            if (VerticalInteriorBorderFraction(x) >= 0.45f)
            {
                x0 = x + 1;
                foundLeftBorder = true;
            }
            else if (foundLeftBorder || x >= 1)
            {
                break;
            }
        }

        int x1 = w;
        bool foundRightBorder = false;
        for (int x = w - 1; x >= Math.Max(0, w - 1 - maxWBorder); x--)
        {
            if (VerticalInteriorBorderFraction(x) >= 0.45f)
            {
                x1 = x;
                foundRightBorder = true;
            }
            else if (foundRightBorder || (w - 1 - x) >= 1)
            {
                break;
            }
        }

        if ((y1 - y0) < 8 || (x1 - x0) < 8)
        {
            return null;
        }

        long bgR = 0;
        long bgG = 0;
        long bgB = 0;
        int bgCount = 0;
        for (int y = Math.Max(y0, yBandStart); y <= Math.Min(y1 - 1, yBandEnd); y++)
        {
            for (int x = Math.Max(x0, 3); x <= Math.Min(x1 - 1, w - 4); x++)
            {
                SKColor c = crop.GetPixel(x, y);
                float lum = (0.299f * c.Red) + (0.587f * c.Green) + (0.114f * c.Blue);
                if (MathF.Abs(lum - bgLum) <= 16f)
                {
                    bgR += c.Red;
                    bgG += c.Green;
                    bgB += c.Blue;
                    bgCount++;
                }
            }
        }

        byte fallbackGray = (byte)Math.Clamp(MathF.Round(bgLum), 0f, 255f);
        SKColor fillColor = bgCount > 0
            ? new SKColor((byte)(bgR / bgCount), (byte)(bgG / bgCount), (byte)(bgB / bgCount), 255)
            : new SKColor(fallbackGray, fallbackGray, fallbackGray, 255);

        SKBitmap cleaned = ImageTensor.CreateBitmap((x1 - x0) + 8, (y1 - y0) + 6);
        using SKCanvas canvas = new(cleaned);
        canvas.Clear(fillColor);
        canvas.DrawBitmap(crop, new SKRect(x0, y0, x1, y1), new SKRect(4, 3, 4 + (x1 - x0), 3 + (y1 - y0)));
        return cleaned;
    }
}
