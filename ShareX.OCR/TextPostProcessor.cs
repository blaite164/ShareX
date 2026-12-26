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

    [GeneratedRegex(@"[A-Za-z\u00C0-\u024F\u1E00-\u1EFF\u0400-\u04FF]+")]
    internal static partial Regex WordSpanRegex();

    [GeneratedRegex(@"[A-Za-z\u00C0-\u024F\u1E00-\u1EFF\u0400-\u04FF0-9]+")]
    private static partial Regex HomoglyphSpanRegex();

    [GeneratedRegex(@"\S+")]
    internal static partial Regex NonWhitespaceRegex();

    [GeneratedRegex(@"\s+")]
    internal static partial Regex WhitespaceRegex();

    [GeneratedRegex(@":\s+([\\/])")]
    private static partial Regex PathColonSpaceRegex();

    [GeneratedRegex(@"[A-Za-z0-9\u0660-\u0669]+(?:[./:-][A-Za-z0-9\u0660-\u0669]+)*")]
    private static partial Regex EmbeddedLtrRunRegex();

    [GeneratedRegex(@"\.+\u2026|\u2026\.+")]
    private static partial Regex MixedEllipsisRegex();

    [GeneratedRegex(@"(?<=[\p{L}\p{Nd}\)\]""'»”’])\.{4}(?=\s|$)")]
    private static partial Regex FourDotEllipsisRegex();

    [GeneratedRegex(@"(?<=[\p{L}\p{Nd}\)\]""'»”’])\.\.(?=$)")]
    private static partial Regex TrailingTwoDotEllipsisRegex();

    public static bool IsCyrillic(char ch) => ch is >= '\u0400' and <= '\u04FF';

    public static bool IsLatin(char ch) =>
        ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '\u00C0' and <= '\u024F') or (>= '\u1E00' and <= '\u1EFF');

    public static bool IsLatinDiacritic(char ch) => ch is (>= '\u00C0' and <= '\u024F') or (>= '\u1E00' and <= '\u1EFF');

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

    public static int CountLatinDiacritics(string text)
    {
        int count = 0;
        foreach (char ch in text)
        {
            if (IsLatinDiacritic(ch))
            {
                count++;
            }
        }
        return count;
    }

    public static bool ContainsDigitInsideLetters(string token)
    {
        for (int i = 1; i < token.Length - 1; i++)
        {
            if (char.IsDigit(token[i]) && char.IsLetter(token[i - 1]) && char.IsLetter(token[i + 1]))
            {
                return true;
            }
        }
        return false;
    }

    // Detects garbled Latin/Cyrillic substitutions such as Greek letters mixed with Latin or digits inside words.
    public static bool HasCorruptedLatinToken(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (Match m in NonWhitespaceRegex().Matches(text))
        {
            string tok = m.Value;
            bool hasLat = false;
            bool hasGreek = false;

            foreach (char ch in tok)
            {
                if (IsLatin(ch))
                {
                    hasLat = true;
                }
                else if (IsGreek(ch))
                {
                    hasGreek = true;
                }
            }

            if ((hasGreek && hasLat) || ContainsDigitInsideLetters(tok))
            {
                return true;
            }
        }

        return false;
    }

    // Detects Cyrillic words misread in Latin characters by eslav/latin models (e.g. "icnancbka", "pymyncbka").
    public static bool LooksLikeLatinizedCyrillic(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length < 4)
        {
            return false;
        }

        string lower = MapCyrToLat(token).ToLowerInvariant()
            .Replace('к', 'k')
            .Replace('н', 'h')
            .Replace('т', 't')
            .Replace('м', 'm');
        if (ContainsDigitInsideLetters(lower) && (lower.Contains("bka", StringComparison.Ordinal) || lower.Contains("ck", StringComparison.Ordinal)))
        {
            return true;
        }

        // Cyrillic 'Ш'/'Щ' inside an uppercase word on small fonts is often misread by Latin-biased
        // context as mixed-case vertical strokes ("Il", "Ill", "IIl", "lIl") between uppercase letters
        // (e.g. "США" -> "CIlA" / "CIllA").
        if (HasUppercaseBracketedIlCluster(token))
        {
            return true;
        }

        return lower.Contains("cbk", StringComparison.Ordinal) ||
            lower.Contains("hcbk", StringComparison.Ordinal) ||
            lower.EndsWith("bka", StringComparison.Ordinal) ||
            lower.EndsWith("bko", StringComparison.Ordinal);
    }

    private static bool HasUppercaseBracketedIlCluster(string token)
    {
        for (int i = 1; i + 2 < token.Length; i++)
        {
            if (token[i] is not ('I' or 'l'))
            {
                continue;
            }

            int end = i;
            bool hasUpperI = false;
            bool hasLowerL = false;
            while (end < token.Length && token[end] is 'I' or 'l')
            {
                if (token[end] == 'I') hasUpperI = true;
                else hasLowerL = true;
                end++;
            }

            if (hasUpperI && hasLowerL && (end - i) >= 2 &&
                char.IsUpper(token[i - 1]) && end < token.Length && char.IsUpper(token[end]))
            {
                return true;
            }

            i = end;
        }

        return false;
    }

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

    // Converts visual left-to-right RTL OCR output to logical Unicode order while keeping embedded LTR runs forward
    // and mirroring directional paired brackets.
    public static string ReverseVisualRtlToLogical(string text)
    {
        if (string.IsNullOrEmpty(text) || !HasArabic(text))
        {
            return text;
        }

        char[] chars = text.ToCharArray();
        Array.Reverse(chars);
        for (int i = 0; i < chars.Length; i++)
        {
            chars[i] = chars[i] switch
            {
                '(' => ')',
                ')' => '(',
                '[' => ']',
                ']' => '[',
                '{' => '}',
                '}' => '{',
                '<' => '>',
                '>' => '<',
                '«' => '»',
                '»' => '«',
                _ => chars[i]
            };
        }

        string reversed = new(chars);

        return EmbeddedLtrRunRegex().Replace(reversed, static match =>
        {
            char[] run = match.Value.ToCharArray();
            Array.Reverse(run);
            return new string(run);
        });
    }

    // Normalizes CTC double-emitted ellipsis artifacts (e.g. ".…", "….", "област....") to clean "...".
    public static string NormalizeEllipsisArtifacts(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        string result = text;
        if (result.Contains('\u2026'))
        {
            result = MixedEllipsisRegex().Replace(result, "...");
            if (!HasCjk(result))
            {
                result = result.Replace("\u2026", "...");
            }
        }

        if (result.Contains("....", StringComparison.Ordinal))
        {
            result = FourDotEllipsisRegex().Replace(result, "...");
        }

        if (result.EndsWith("..", StringComparison.Ordinal) && !result.EndsWith("...", StringComparison.Ordinal))
        {
            result = TrailingTwoDotEllipsisRegex().Replace(result, "...");
        }

        return result;
    }

    public static bool HasUniqueCyrillic(string text) => text.Any(ch => IsCyrillic(ch) && !CyrToLat.ContainsKey(ch));

    public static bool HasUniqueLatin(string text) => text.Any(ch => IsLatin(ch) && !LatToCyr.ContainsKey(ch));

    public static int CountUniqueCyrillic(string text) => text.Count(ch => IsCyrillic(ch) && !CyrToLat.ContainsKey(ch));

    public static int CountUniqueLatin(string text) => text.Count(ch => IsLatin(ch) && !LatToCyr.ContainsKey(ch));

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

            // Sans-serif uppercase Cyrillic 'І' is visually identical to Latin lowercase 'l' (e.g. "Шl" for "ШІ").
            if (uniqueCyr > 0 && word.All(ch => IsCyrillic(ch) || LatToCyr.ContainsKey(ch) || ch == 'l'))
            {
                StringBuilder sb = new(word.Length);
                for (int idx = 0; idx < word.Length; idx++)
                {
                    char ch = word[idx];
                    if (ch == 'l')
                    {
                        bool upperContext = (idx > 0 && char.IsUpper(word[idx - 1])) ||
                            (idx + 1 < word.Length && char.IsUpper(word[idx + 1]));
                        sb.Append(upperContext ? '\u0406' : '\u0456');
                    }
                    else
                    {
                        sb.Append(LatToCyr.TryGetValue(ch, out char mapped) ? mapped : ch);
                    }
                }
                return sb.ToString();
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

    // Fixes a single stray uppercase Cyrillic letter strictly between lowercase Cyrillic letters
    // (e.g. "текСта" -> "текста") where bicameral glyphs like с/С look nearly identical at small font sizes.
    public static string RepairStrayInteriorCyrillicUppercase(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        return HomoglyphSpanRegex().Replace(text, static match =>
        {
            string word = match.Value;
            if (word.Length < 4 || !word.All(IsCyrillic))
            {
                return word;
            }

            int strayIdx = -1;
            for (int i = 1; i < word.Length; i++)
            {
                if (char.IsUpper(word[i]))
                {
                    if (strayIdx >= 0 || i == word.Length - 1)
                    {
                        return word;
                    }
                    strayIdx = i;
                }
            }

            if (strayIdx > 0 && char.IsLower(word[strayIdx - 1]) && char.IsLower(word[strayIdx + 1]))
            {
                char[] chars = word.ToCharArray();
                chars[strayIdx] = char.ToLowerInvariant(chars[strayIdx]);
                return new string(chars);
            }

            return word;
        });
    }

    // Converts stray standalone Latin 'y'/'i' between Cyrillic/numeric tokens into Ukrainian 'у'/'і'
    // when the line has unique Cyrillic context and no math/Latin adjacency.
    public static string RepairStandaloneCyrillicConnectors(string text, bool pageHasUkrainian = false)
    {
        bool lineHasUniqueCyr = HasUniqueCyrillic(text);
        if (string.IsNullOrEmpty(text) || (!lineHasUniqueCyr && !pageHasUkrainian))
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

            if (!lineHasUniqueCyr)
            {
                // On a Ukrainian page, a standalone lowercase "i" between two capitalized names
                // (e.g. "ArtistA i ArtistB") is the Ukrainian
                // conjunction "і" ("and"), not English "I".
                if (tok == "i" && i > 0 && i + 1 < matches.Count)
                {
                    string prevTok = matches[i - 1].Value;
                    string nextTok = matches[i + 1].Value;
                    if (prevTok.Length >= 2 && nextTok.Length >= 2 &&
                        char.IsUpper(prevTok[0]) && char.IsUpper(nextTok[0]))
                    {
                        reps.Add(new TextReplacement(matches[i].Index, matches[i].Index + matches[i].Length, "\u0456"));
                    }
                }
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

    public static string ApplyReplacements(string text, IReadOnlyList<TextReplacement> replacements)
    {
        if (replacements.Count == 0 || string.IsNullOrEmpty(text))
        {
            return text;
        }

        StringBuilder sb = new(text);
        int lastStart = int.MaxValue;
        int lastZeroLenStart = -1;
        foreach (TextReplacement rep in replacements.OrderByDescending(r => r.Start).ThenByDescending(r => r.End))
        {
            if (rep.Start < 0 || rep.End < rep.Start || rep.End > sb.Length)
            {
                continue;
            }

            if (rep.End > lastStart || (rep.Start == rep.End && rep.Start == lastZeroLenStart))
            {
                continue;
            }

            sb.Remove(rep.Start, rep.End - rep.Start);
            sb.Insert(rep.Start, rep.Value);
            lastStart = rep.Start;
            if (rep.Start == rep.End)
            {
                lastZeroLenStart = rep.Start;
            }
        }

        return sb.ToString();
    }
}
