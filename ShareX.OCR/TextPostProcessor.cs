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
using System.Text.RegularExpressions;

namespace ShareX.OCR;

internal readonly record struct TextReplacement(int Start, int End, string Value);

internal static partial class TextPostProcessor
{
    private static readonly Dictionary<char, char> LatToCyr = new()
    {
        ['A'] = 'А', ['B'] = 'В', ['C'] = 'С', ['E'] = 'Е', ['H'] = 'Н',
        ['I'] = 'І', ['K'] = 'К', ['M'] = 'М', ['O'] = 'О', ['P'] = 'Р',
        ['T'] = 'Т', ['X'] = 'Х',
        ['a'] = 'а', ['c'] = 'с', ['e'] = 'е', ['i'] = 'і', ['o'] = 'о',
        ['p'] = 'р', ['x'] = 'х', ['y'] = 'у'
    };

    private static readonly Dictionary<char, char> CyrToLat = LatToCyr.ToDictionary(kv => kv.Value, kv => kv.Key);

    private static readonly int[] NeighborDx = [-1, 0, 1, -1, 1, -1, 0, 1];
    private static readonly int[] NeighborDy = [-1, -1, -1, 0, 0, 1, 1, 1];

    [GeneratedRegex(@"[A-Za-z\u00C0-\u024F\u0400-\u04FF]+")]
    internal static partial Regex WordSpanRegex();

    [GeneratedRegex(@"[A-Za-z\u00C0-\u024F\u0400-\u04FF0-9]+")]
    private static partial Regex HomoglyphSpanRegex();

    [GeneratedRegex(@"\S+")]
    internal static partial Regex NonWhitespaceRegex();

    [GeneratedRegex(@"\s+")]
    internal static partial Regex WhitespaceRegex();

    [GeneratedRegex(@":\s+([\\/])")]
    private static partial Regex PathColonSpaceRegex();

    public static bool IsCyrillic(char ch) => ch is >= '\u0400' and <= '\u04FF';

    public static bool IsLatin(char ch) => ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '\u00C0' and <= '\u024F');

    public static bool IsLatinDiacritic(char ch) => ch is >= '\u00C0' and <= '\u024F';

    public static bool IsCjk(char ch) =>
        ch is (>= '\u3040' and <= '\u30FF') or (>= '\u3400' and <= '\u4DBF') or (>= '\u4E00' and <= '\u9FFF') or (>= '\uAC00' and <= '\uD7AF');

    public static bool IsArabic(char ch) =>
        ch is (>= '\u0600' and <= '\u06FF') or (>= '\u0750' and <= '\u077F') or (>= '\u08A0' and <= '\u08FF')
            or (>= '\uFB50' and <= '\uFDFF') or (>= '\uFE70' and <= '\uFEFF');

    public static bool IsKorean(char ch) =>
        ch is (>= '\uAC00' and <= '\uD7AF') or (>= '\u1100' and <= '\u11FF') or (>= '\u3130' and <= '\u318F');

    public static bool IsDevanagari(char ch) => ch is >= '\u0900' and <= '\u097F';

    public static bool IsThai(char ch) => ch is >= '\u0E00' and <= '\u0E7F';

    public static bool IsGreek(char ch) => ch is (>= '\u0370' and <= '\u03FF') or (>= '\u1F00' and <= '\u1FFF');

    public static bool HasCyrillic(string text) => text.Any(IsCyrillic);

    public static bool HasLatin(string text) => text.Any(IsLatin);

    public static bool HasLatinDiacritic(string text) => text.Any(IsLatinDiacritic);

    public static bool HasCjk(string text) => text.Any(IsCjk);

    public static bool HasArabic(string text) => text.Any(IsArabic);

    public static bool HasKorean(string text) => text.Any(IsKorean);

    public static bool HasDevanagari(string text) => text.Any(IsDevanagari);

    public static bool HasThai(string text) => text.Any(IsThai);

    public static bool HasGreek(string text) => text.Any(IsGreek);

    public static bool IsPredominantlyLatinWithStrayCyrillic(string text)
    {
        int latinCount = 0;
        int uniqueLatinCount = 0;
        int cyrillicCount = 0;

        foreach (char ch in text)
        {
            if (IsLatin(ch))
            {
                latinCount++;
                if (!LatToCyr.ContainsKey(ch))
                {
                    uniqueLatinCount++;
                }
            }
            else if (IsCyrillic(ch))
            {
                cyrillicCount++;
            }
        }

        return latinCount >= 3 && uniqueLatinCount >= 2 && cyrillicCount is >= 1 and <= 2 && (cyrillicCount * 3) < latinCount;
    }

    // Converts visual left-to-right RTL OCR output to logical Unicode order while keeping embedded LTR runs forward.
    public static string ReverseVisualRtlToLogical(string text)
    {
        if (string.IsNullOrEmpty(text) || !HasArabic(text))
        {
            return text;
        }

        char[] chars = text.ToCharArray();
        Array.Reverse(chars);
        string reversed = new(chars);

        return Regex.Replace(reversed, @"[A-Za-z0-9]+(?:[./:-][A-Za-z0-9]+)*", match =>
        {
            char[] run = match.Value.ToCharArray();
            Array.Reverse(run);
            return new string(run);
        });
    }

    public static bool HasUniqueCyrillic(string text) => text.Any(ch => IsCyrillic(ch) && !CyrToLat.ContainsKey(ch));

    public static bool HasUniqueLatin(string text) => text.Any(ch => IsLatin(ch) && !LatToCyr.ContainsKey(ch));

    public static bool AllCyrillicAreLookalikes(string text) => text.Where(IsCyrillic).All(CyrToLat.ContainsKey);

    public static string MapCyrToLat(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        StringBuilder sb = new(text.Length);
        foreach (char ch in text)
        {
            sb.Append(CyrToLat.TryGetValue(ch, out char mapped) ? mapped : ch);
        }
        return sb.ToString();
    }

    public static string MapLatToCyr(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        StringBuilder sb = new(text.Length);
        foreach (char ch in text)
        {
            sb.Append(LatToCyr.TryGetValue(ch, out char mapped) ? mapped : ch);
        }
        return sb.ToString();
    }

    // Fixes stray lookalike homoglyphs inside single-script words while keeping real mixed-script sentences intact.
    public static string RepairMixedScriptHomoglyphs(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return HomoglyphSpanRegex().Replace(text, match =>
        {
            string word = match.Value;
            int nCyr = 0;
            int nLat = 0;
            int uniqueCyr = 0;
            int uniqueLat = 0;
            bool allLatLookalikes = true;
            bool allCyrLookalikes = true;

            foreach (char ch in word)
            {
                if (IsCyrillic(ch))
                {
                    nCyr++;
                    if (!CyrToLat.ContainsKey(ch))
                    {
                        uniqueCyr++;
                        allCyrLookalikes = false;
                    }
                }
                else if (IsLatin(ch))
                {
                    nLat++;
                    if (!LatToCyr.ContainsKey(ch))
                    {
                        uniqueLat++;
                        allLatLookalikes = false;
                    }
                }
            }

            if (nCyr == 0 || nLat == 0)
            {
                return word;
            }

            if (uniqueLat > 0 && uniqueCyr == 0 && allCyrLookalikes)
            {
                return MapCyrToLat(word);
            }

            if (uniqueCyr > 0 && uniqueLat == 0 && allLatLookalikes)
            {
                return MapLatToCyr(word);
            }

            if (uniqueCyr == 0 && uniqueLat == 0)
            {
                if (nLat > nCyr && nLat >= 2 && allCyrLookalikes)
                {
                    return MapCyrToLat(word);
                }

                if (nCyr > nLat && nCyr >= 2 && allLatLookalikes)
                {
                    return MapLatToCyr(word);
                }
            }

            return word;
        });
    }

    // Converts stray standalone Latin 'y'/'i' between Cyrillic/numeric tokens into Ukrainian 'у'/'і'
    // when the line has unique Cyrillic context and no math/Latin adjacency.
    public static string RepairStandaloneCyrillicConnectors(string text)
    {
        if (string.IsNullOrEmpty(text) || !HasUniqueCyrillic(text))
        {
            return text;
        }

        if (text.IndexOfAny(['=', '+', '*', '<', '>']) >= 0)
        {
            return text;
        }

        MatchCollection matches = NonWhitespaceRegex().Matches(text);
        if (matches.Count < 2)
        {
            return text;
        }

        List<TextReplacement> reps = [];
        for (int i = 0; i < matches.Count; i++)
        {
            string tok = matches[i].Value;
            if (tok is not ("y" or "i"))
            {
                continue;
            }

            string? prev = i > 0 ? matches[i - 1].Value : null;
            string? next = i + 1 < matches.Count ? matches[i + 1].Value : null;
            bool prevHasUniqueLat = prev != null && HasUniqueLatin(prev);
            bool nextHasUniqueLat = next != null && HasUniqueLatin(next);
            bool neighborHasUniqueCyr = (prev != null && HasUniqueCyrillic(prev)) || (next != null && HasUniqueCyrillic(next));

            if (neighborHasUniqueCyr && !prevHasUniqueLat && !nextHasUniqueLat)
            {
                reps.Add(new TextReplacement(matches[i].Index, matches[i].Index + matches[i].Length, tok == "y" ? "у" : "і"));
            }
        }

        return reps.Count > 0 ? ApplyReplacements(text, reps) : text;
    }

    // Computes similarity ratio in [0, 1] equivalent to Python's difflib.SequenceMatcher.ratio().
    public static double SequenceSimilarity(string a, string b)
    {
        if (a.Length == 0 && b.Length == 0)
        {
            return 1.0;
        }

        if (a.Length == 0 || b.Length == 0)
        {
            return 0.0;
        }

        int matches = CountMatchingChars(a, 0, a.Length, b, 0, b.Length);
        return (2.0 * matches) / (a.Length + b.Length);
    }

    private static int CountMatchingChars(string a, int aStart, int aEnd, string b, int bStart, int bEnd)
    {
        if (aStart >= aEnd || bStart >= bEnd)
        {
            return 0;
        }

        int bestA = aStart;
        int bestB = bStart;
        int bestLen = 0;
        int bLen = bEnd - bStart;
        int[] prev = new int[bLen + 1];
        int[] curr = new int[bLen + 1];

        for (int i = aStart; i < aEnd; i++)
        {
            Array.Clear(curr);
            char ca = a[i];

            for (int j = 0; j < bLen; j++)
            {
                if (ca == b[bStart + j])
                {
                    int len = prev[j] + 1;
                    curr[j + 1] = len;
                    if (len > bestLen)
                    {
                        bestLen = len;
                        bestA = i - len + 1;
                        bestB = bStart + j - len + 1;
                    }
                }
            }

            (prev, curr) = (curr, prev);
        }

        if (bestLen == 0)
        {
            return 0;
        }

        return bestLen
            + CountMatchingChars(a, aStart, bestA, b, bStart, bestB)
            + CountMatchingChars(a, bestA + bestLen, aEnd, b, bestB + bestLen, bEnd);
    }

    public static string ExtractRefinedLatinWord(string latWord, string origWord)
    {
        string trimmed = (latWord ?? string.Empty).Trim();
        List<string> tokens = [];

        foreach (Match m in WordSpanRegex().Matches(trimmed))
        {
            if (!HasCyrillic(m.Value))
            {
                tokens.Add(m.Value);
            }
        }

        if (tokens.Count == 0)
        {
            return string.Empty;
        }

        if (tokens.Count == 1)
        {
            return tokens[0];
        }

        string origNorm = MapCyrToLat(origWord).ToLowerInvariant();
        string bestTok = string.Empty;
        double bestRatio = -1.0;
        int bestLenPenalty = int.MinValue;

        foreach (string tok in tokens)
        {
            double ratio = SequenceSimilarity(origNorm, tok.ToLowerInvariant());
            int lenPenalty = -Math.Abs(tok.Length - origWord.Length);
            if (ratio > bestRatio || (Math.Abs(ratio - bestRatio) < 1e-12 && lenPenalty > bestLenPenalty))
            {
                bestRatio = ratio;
                bestLenPenalty = lenPenalty;
                bestTok = tok;
            }
        }

        return bestRatio >= 0.45 ? bestTok : string.Empty;
    }

    public static string AlignRefinedLatinReplacement(string origWord, string cleanLat)
    {
        if (string.IsNullOrEmpty(origWord) || string.IsNullOrEmpty(cleanLat) || cleanLat.Length >= origWord.Length)
        {
            return cleanLat;
        }

        string origNorm = MapCyrToLat(origWord);
        string latCf = cleanLat.ToLowerInvariant();
        double bestRatio = -1.0;
        int bestNegLenDiff = int.MinValue;
        string? bestReplacement = null;

        for (int k = 1; k < origWord.Length; k++)
        {
            string prefix = origWord[..k];
            if (HasUniqueCyrillic(prefix) && !HasUniqueLatin(prefix))
            {
                string restNorm = origNorm[k..];
                int lenDiff = Math.Abs(restNorm.Length - cleanLat.Length);
                if (restNorm.Length > 0 && lenDiff <= 1)
                {
                    double ratio = SequenceSimilarity(restNorm.ToLowerInvariant(), latCf);
                    if (ratio >= 0.80 && (ratio > bestRatio || (Math.Abs(ratio - bestRatio) < 1e-12 && -lenDiff > bestNegLenDiff)))
                    {
                        bestRatio = ratio;
                        bestNegLenDiff = -lenDiff;
                        bestReplacement = $"{MapLatToCyr(prefix)} {cleanLat}";
                    }
                }
            }

            string suffix = origWord[k..];
            if (HasUniqueCyrillic(suffix) && !HasUniqueLatin(suffix))
            {
                string headNorm = origNorm[..k];
                int lenDiff = Math.Abs(headNorm.Length - cleanLat.Length);
                if (headNorm.Length > 0 && lenDiff <= 1)
                {
                    double ratio = SequenceSimilarity(headNorm.ToLowerInvariant(), latCf);
                    if (ratio >= 0.80 && (ratio > bestRatio || (Math.Abs(ratio - bestRatio) < 1e-12 && -lenDiff > bestNegLenDiff)))
                    {
                        bestRatio = ratio;
                        bestNegLenDiff = -lenDiff;
                        bestReplacement = $"{cleanLat} {MapLatToCyr(suffix)}";
                    }
                }
            }
        }

        return bestReplacement ?? cleanLat;
    }

    public static string ExtractRefinedPathToken(string latWord, string origToken)
    {
        string raw = (latWord ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return string.Empty;
        }

        raw = PathColonSpaceRegex().Replace(raw, ":$1");
        string origNorm = MapCyrToLat(origToken).ToLowerInvariant();
        string bestTok = string.Empty;
        double bestRatio = -1.0;
        int bestLenPenalty = int.MinValue;

        foreach (string part in raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            string cand = part;
            while (cand.Length > 0 && ",.;!?".Contains(cand[0]) && !origToken.StartsWith(cand[0]))
            {
                cand = cand[1..];
            }

            while (cand.Length > 0 && ",.;!?".Contains(cand[^1]) && !origToken.EndsWith(cand[^1]))
            {
                cand = cand[..^1];
            }

            if (cand.Length == 0 || HasCyrillic(cand))
            {
                continue;
            }

            if (Math.Abs(cand.Length - origToken.Length) > Math.Max(2, origToken.Length / 4))
            {
                continue;
            }

            double ratio = SequenceSimilarity(origNorm, cand.ToLowerInvariant());
            int lenPenalty = -Math.Abs(cand.Length - origToken.Length);
            if (ratio > bestRatio || (Math.Abs(ratio - bestRatio) < 1e-12 && lenPenalty > bestLenPenalty))
            {
                bestRatio = ratio;
                bestLenPenalty = lenPenalty;
                bestTok = cand;
            }
        }

        return bestRatio >= 0.65 ? bestTok : string.Empty;
    }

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

    public static string ApplyReplacements(string text, IReadOnlyList<TextReplacement> replacements)
    {
        if (replacements.Count == 0 || string.IsNullOrEmpty(text))
        {
            return text;
        }

        StringBuilder sb = new(text);
        foreach (TextReplacement rep in replacements.OrderByDescending(r => r.Start))
        {
            if (rep.Start >= 0 && rep.End >= rep.Start && rep.End <= sb.Length)
            {
                sb.Remove(rep.Start, rep.End - rep.Start);
                sb.Insert(rep.Start, rep.Value);
            }
        }

        return sb.ToString();
    }

    private static bool TryComputeForeground(SKBitmap crop, float thresholdRatio, out bool[] fgBin, out int width, out int height)
    {
        width = crop.Width;
        height = crop.Height;
        int total = width * height;
        fgBin = [];

        if (total == 0)
        {
            return false;
        }

        ReadOnlySpan<byte> pixels = crop.GetPixelSpan();
        int rowBytes = crop.RowBytes;
        float[] gray = new float[total];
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

        float[] fg = new float[total];
        for (int i = 0; i < total; i++)
        {
            fg[i] = MathF.Abs(gray[i] - bg);
        }

        float[] sortedFg = (float[])fg.Clone();
        Array.Sort(sortedFg);
        int p98Idx = Math.Clamp((int)Math.Round(0.98 * (sortedFg.Length - 1)), 0, sortedFg.Length - 1);
        float fmax = Math.Max(1f, sortedFg[p98Idx]);
        if (fmax < 15f)
        {
            return false;
        }

        float cutoff = thresholdRatio * fmax;
        fgBin = new bool[total];
        for (int i = 0; i < total; i++)
        {
            fgBin[i] = fg[i] > cutoff;
        }

        return true;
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
}
