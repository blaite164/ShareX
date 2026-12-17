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

public sealed partial class PaddleOCREngine
{
    private static bool ContainsLatinizedCyrillicToken(string text)
    {
        foreach (Match m in TextPostProcessor.NonWhitespaceRegex().Matches(text))
        {
            string core = TrimOuterPunct(m.Value);
            if (TextPostProcessor.LooksLikeLatinizedCyrillic(core))
            {
                return true;
            }
        }
        return false;
    }

    private static string TrimOuterPunct(string token) =>
        token.Trim(',', '.', ';', ':', '!', '?', '"', '\'', '«', '»', '(', ')', '[', ']', '-', '–', '—');

    private readonly record struct GapCropTask(int LineIndex, int RepStart, int RepEnd, char PrevChar, char NextChar, SKBitmap Crop);
    private readonly record struct TokenRefineTask(int LineIndex, int Start, int End, string RawToken, string CoreToken, bool IsCjkPinyinContext, SKBitmap Crop);
    private readonly record struct LatinSpanTask(int LineIndex, int Start, int End, string OriginalSpan, SKBitmap Crop);

    private Dictionary<int, List<TextReplacement>> CollectMixedAndGapReplacements(
        SKBitmap[] crops,
        bool[] isRotated,
        string[] bestPacks,
        RecognizedLine[] bestDetails,
        TextRecognizer? latinRecognizer,
        bool[] hadRecoveredGap)
    {
        Dictionary<int, List<TextReplacement>> byLine = [];
        List<SKBitmap> tempCrops = [];

        try
        {
            // Step A: Unexplained ink gaps inside horizontal eslav/latin lines (e.g. inline Arabic or Hanzi).
            List<GapCropTask> gapTasks = [];
            for (int lineI = 0; lineI < crops.Length; lineI++)
            {
                if (isRotated[lineI] || !(bestPacks[lineI] is "eslav" or "latin"))
                {
                    continue;
                }

                RecognizedLine det = bestDetails[lineI];
                string txt = det.Text;
                SKBitmap crop = crops[lineI];
                if (crop.Width < 32 || txt.Length < 2 || det.Spans.Length != txt.Length || det.ActiveSteps < 4f)
                {
                    continue;
                }

                int minGapNoSpace = Math.Max(16, (int)MathF.Round(crop.Height * 0.78f));
                int minGapWithSpace = Math.Max(18, (int)MathF.Round(crop.Height * 0.85f));
                int padPx = Math.Clamp(crop.Height / 7, 4, 6);
                EstimateCropBackground(crop, out float bgLum, out float cropMaxDiff);

                int prevIdx = -1;
                for (int idx = 0; idx < txt.Length; idx++)
                {
                    if (char.IsWhiteSpace(txt[idx]))
                    {
                        continue;
                    }

                    if (prevIdx >= 0)
                    {
                        int x1 = Math.Clamp((int)MathF.Floor((det.Spans[prevIdx].End / det.ActiveSteps) * crop.Width), 0, crop.Width - 1);
                        int x2 = Math.Clamp((int)MathF.Ceiling((det.Spans[idx].Start / det.ActiveSteps) * crop.Width), 0, crop.Width);
                        bool hasCtcSpace = idx > prevIdx + 1;
                        int requiredGap = hasCtcSpace ? minGapWithSpace : minGapNoSpace;
                        if (x2 - x1 >= requiredGap && TryFindIsolatedGapInkBounds(crop, x1, x2, bgLum, cropMaxDiff, out int inkX1, out int inkX2))
                        {
                            int cx1 = Math.Max(0, inkX1 - padPx);
                            int cx2 = Math.Min(crop.Width, inkX2 + padPx + 1);
                            if (cx2 - cx1 >= 8)
                            {
                                SKBitmap sub = ImageTensor.CropHorizontal(crop, cx1, cx2);
                                tempCrops.Add(sub);
                                gapTasks.Add(new GapCropTask(lineI, prevIdx + 1, idx, txt[prevIdx], txt[idx], sub));
                            }
                        }
                    }

                    prevIdx = idx;
                }
            }

            bool[] hasRecoveredCjkGap = new bool[crops.Length];
            if (gapTasks.Count > 0)
            {
                string?[] gapTexts = new string?[gapTasks.Count];
                void TryGapPack(string? folder, ref TextRecognizer? field, Func<string, bool> hasScript, Func<string, string> normalize, bool allowSingleChar)
                {
                    List<int> pending = [];
                    for (int g = 0; g < gapTasks.Count; g++)
                    {
                        if (gapTexts[g] == null)
                        {
                            pending.Add(g);
                        }
                    }

                    if (pending.Count == 0 || folder == null || GetOptionalRecognizer(folder, ref field) is not { } rec)
                    {
                        return;
                    }

                    RecognizedLine[] res = rec.RecognizeCrops([.. pending.Select(g => gapTasks[g].Crop)]);
                    for (int k = 0; k < pending.Count; k++)
                    {
                        RecognizedLine cand = res[k];
                        string normalized = cand.Text.Length > 0 ? normalize(cand.Text).Trim() : string.Empty;
                        int scriptChars = normalized.Count(ch => !char.IsWhiteSpace(ch) && !char.IsPunctuation(ch));
                        if (cand.Score >= 0.80f && hasScript(normalized) && (allowSingleChar || scriptChars >= 2))
                        {
                            gapTexts[pending[k]] = normalized;
                        }
                    }
                }

                TryGapPack(_cjkModelFolder, ref _cjkRecognizer, TextPostProcessor.HasCjk, s => s, true);
                TryGapPack(_arabicModelFolder, ref _arabicRecognizer, TextPostProcessor.HasArabic, TextPostProcessor.ReverseVisualRtlToLogical, false);
                TryGapPack(_koreanModelFolder, ref _koreanRecognizer, TextPostProcessor.HasKorean, s => s.Normalize(NormalizationForm.FormC), false);
                TryGapPack(_devanagariModelFolder, ref _devanagariRecognizer, TextPostProcessor.HasDevanagari, s => s, false);
                TryGapPack(_thaiModelFolder, ref _thaiRecognizer, TextPostProcessor.HasThai, s => s, false);
                TryGapPack(_greekModelFolder, ref _greekRecognizer, TextPostProcessor.HasGreek, s => s, false);

                for (int g = 0; g < gapTasks.Count; g++)
                {
                    string? rawGap = gapTexts[g];
                    if (string.IsNullOrEmpty(rawGap))
                    {
                        continue;
                    }

                    GapCropTask gt = gapTasks[g];
                    string clean = CleanGapRecoveryText(rawGap, gt.PrevChar, gt.NextChar);
                    if (clean.Length == 0)
                    {
                        continue;
                    }

                    bool isCjkGap = TextPostProcessor.HasCjk(clean);
                    if (isCjkGap)
                    {
                        hasRecoveredCjkGap[gt.LineIndex] = true;
                    }
                    hadRecoveredGap[gt.LineIndex] = true;

                    bool origHadGapSpace = gt.RepEnd > gt.RepStart;
                    string prefixSpace = origHadGapSpace || gt.PrevChar is '(' or '[' or '"' or '«' ? (origHadGapSpace ? " " : string.Empty) : " ";
                    string suffixSpace = origHadGapSpace && !(gt.NextChar is ')' or ']' or ';' or ':' or ',' or '.') ? " " : string.Empty;
                    string spliced = prefixSpace + clean + suffixSpace;
                    AddReplacement(byLine, gt.LineIndex, new TextReplacement(gt.RepStart, gt.RepEnd, spliced));
                }
            }

            // Step B: Isolated mixed/garbled token & Pinyin recovery (respecting gap split boundaries).
            List<TokenRefineTask> tokTasks = [];
            for (int lineI = 0; lineI < crops.Length; lineI++)
            {
                if (isRotated[lineI] || !(bestPacks[lineI] is "eslav" or "latin"))
                {
                    continue;
                }

                RecognizedLine det = bestDetails[lineI];
                string txt = det.Text;
                SKBitmap crop = crops[lineI];
                if (crop.Width < 16 || txt.Length == 0 || det.Spans.Length != txt.Length || det.ActiveSteps < 1f)
                {
                    continue;
                }

                List<TextReplacement>? lineReps = byLine.TryGetValue(lineI, out List<TextReplacement>? existing) ? existing : null;
                int padPx = Math.Clamp(crop.Height / 4, 4, 8);

                foreach (Match m in TextPostProcessor.NonWhitespaceRegex().Matches(txt))
                {
                    List<(int Start, int End)> slices = SplitTokenAcrossGaps(m.Index, m.Index + m.Length, lineReps);
                    foreach ((int sStart, int sEnd) in slices)
                    {
                        if (sEnd <= sStart)
                        {
                            continue;
                        }

                        string rawTok = txt[sStart..sEnd];
                        string core = TrimOuterPunct(rawTok);
                        if (core.Length == 0)
                        {
                            continue;
                        }

                        bool mixedScripts = TextPostProcessor.HasCyrillic(core) && TextPostProcessor.HasLatin(core);
                        bool corruptedOrLatinizedCyr = TextPostProcessor.HasCorruptedLatinToken(core) ||
                            TextPostProcessor.LooksLikeLatinizedCyrillic(core);
                        bool cjkPinyinParen = hasRecoveredCjkGap[lineI] &&
                            rawTok.StartsWith('(') &&
                            rawTok.EndsWith(')') &&
                            (TextPostProcessor.HasLatin(core) || TextPostProcessor.AllCyrillicAreLookalikes(core));

                        if (!mixedScripts && !corruptedOrLatinizedCyr && !cjkPinyinParen)
                        {
                            continue;
                        }

                        int tS = det.Spans[sStart].Start;
                        int tE = det.Spans[sEnd - 1].End;
                        int wx1 = Math.Max(0, (int)MathF.Floor((tS / det.ActiveSteps) * crop.Width) - padPx);
                        int wx2 = Math.Min(crop.Width, (int)MathF.Ceiling((tE / det.ActiveSteps) * crop.Width) + padPx);
                        if (wx2 - wx1 >= 8)
                        {
                            SKBitmap sub = ImageTensor.CropHorizontal(crop, wx1, wx2);
                            tempCrops.Add(sub);
                            tokTasks.Add(new TokenRefineTask(lineI, sStart, sEnd, rawTok, core, cjkPinyinParen, sub));
                        }
                    }
                }
            }

            bool[] lineGainedCyrillicToken = new bool[crops.Length];
            if (tokTasks.Count > 0)
            {
                SKBitmap[] tokCrops = [.. tokTasks.Select(t => t.Crop)];
                RecognizedLine[] eslavTokRes = _eslavRecognizer!.RecognizeCrops(tokCrops);
                RecognizedLine[]? latTokRes = latinRecognizer?.RecognizeCrops(tokCrops);

                List<int> cjkTokIndices = [];
                for (int t = 0; t < tokTasks.Count; t++)
                {
                    if (tokTasks[t].IsCjkPinyinContext)
                    {
                        cjkTokIndices.Add(t);
                    }
                }

                Dictionary<int, RecognizedLine> cjkTokRes = [];
                if (cjkTokIndices.Count > 0 && GetOptionalRecognizer(_cjkModelFolder, ref _cjkRecognizer) is { } cjkRec)
                {
                    RecognizedLine[] res = cjkRec.RecognizeCrops([.. cjkTokIndices.Select(t => tokTasks[t].Crop)]);
                    for (int k = 0; k < cjkTokIndices.Count; k++)
                    {
                        cjkTokRes[cjkTokIndices[k]] = res[k];
                    }
                }

                for (int t = 0; t < tokTasks.Count; t++)
                {
                    TokenRefineTask tt = tokTasks[t];
                    RecognizedLine esCand = eslavTokRes[t];
                    RecognizedLine? latCand = latTokRes != null ? latTokRes[t] : null;
                    RecognizedLine? cjkCand = cjkTokRes.TryGetValue(t, out RecognizedLine cr) ? cr : null;

                    if (tt.IsCjkPinyinContext && cjkCand is { Score: >= 0.88f } cc)
                    {
                        string ccTrim = cc.Text.Trim();
                        if (ccTrim.Length > 0 && !TextPostProcessor.HasCyrillic(ccTrim) && !TextPostProcessor.HasCjk(ccTrim))
                        {
                            AddReplacement(byLine, tt.LineIndex, new TextReplacement(tt.Start, tt.End, PreserveOuterPunct(tt.RawToken, ccTrim)));
                            continue;
                        }
                    }

                    string esTrim = esCand.Text.Trim();
                    string esCore = TrimOuterPunct(esTrim);
                    if (esCand.Score >= 0.85f &&
                        esCore.Length > 0 &&
                        TextPostProcessor.HasUniqueCyrillic(esCore) &&
                        !TextPostProcessor.HasLatin(esCore) &&
                        !TextPostProcessor.HasCorruptedLatinToken(esCore) &&
                        Math.Abs(esCore.Length - tt.CoreToken.Length) <= Math.Max(3, tt.CoreToken.Length / 2))
                    {
                        AddReplacement(byLine, tt.LineIndex, new TextReplacement(tt.Start, tt.End, PreserveOuterPunct(tt.RawToken, esTrim)));
                        lineGainedCyrillicToken[tt.LineIndex] = true;
                        continue;
                    }

                    bool cyrillicDominant = TextPostProcessor.CountUniqueCyrillic(tt.CoreToken) >
                        TextPostProcessor.CountUniqueLatin(tt.CoreToken);
                    if (latCand is { Score: >= 0.88f } lc)
                    {
                        string lcTrim = lc.Text.Trim();
                        string lcCore = TrimOuterPunct(lcTrim).Trim();
                        float latinScore = lc.Score;

                        // Nearby glyphs can contaminate a short mixed-script crop. Retry with less padding when
                        // the first Latin pass already found a diacritic but the neighboring ink lowered its score.
                        if (cyrillicDominant && latinScore < 0.95f && TextPostProcessor.HasLatinDiacritic(lcCore) && tt.Crop.Width > 16)
                        {
                            int trimPx = Math.Clamp(tt.Crop.Height / 10, 2, 4);
                            using SKBitmap tightCrop = ImageTensor.CropHorizontal(tt.Crop, trimPx, tt.Crop.Width - trimPx);
                            RecognizedLine tightLatin = latinRecognizer!.RecognizeCrops([tightCrop])[0];
                            string tightTrim = tightLatin.Text.Trim();
                            string tightCore = TrimOuterPunct(tightTrim).Trim();

                            if (tightLatin.Score > latinScore && TextPostProcessor.HasLatinDiacritic(tightCore))
                            {
                                lcTrim = tightTrim;
                                lcCore = tightCore;
                                latinScore = tightLatin.Score;
                            }
                        }

                        // A short Latin word inside a Cyrillic line can be mostly mistaken for Cyrillic, so normally
                        // keep the Cyrillic reading. A very confident Latin result with a real diacritic is strong
                        // evidence for transliteration (for example, "al-luġa") rather than a homoglyph correction.
                        bool strongLatinDiacritic = latinScore >= 0.95f &&
                            TextPostProcessor.HasLatinDiacritic(lcCore) &&
                            Math.Abs(lcCore.Length - tt.CoreToken.Length) <= Math.Max(2, tt.CoreToken.Length / 2);

                        if ((!cyrillicDominant || strongLatinDiacritic) &&
                            lcCore.Length > 0 &&
                            !TextPostProcessor.HasCyrillic(lcCore) &&
                            !TextPostProcessor.HasCorruptedLatinToken(lcCore))
                        {
                            string replacement = strongLatinDiacritic ? lcCore : lcTrim;
                            AddReplacement(byLine, tt.LineIndex, new TextReplacement(tt.Start, tt.End, PreserveOuterPunct(tt.RawToken, replacement)));
                        }
                    }
                }
            }

            // Step C: Upgrade pure-Latin multi-word spans on mixed eslav+Cyrillic lines for missing diacritics (e.g. Romanian/French).
            if (latinRecognizer != null)
            {
                List<LatinSpanTask> spanTasks = [];
                for (int lineI = 0; lineI < crops.Length; lineI++)
                {
                    if (isRotated[lineI] || bestPacks[lineI] != "eslav" || hadRecoveredGap[lineI])
                    {
                        continue;
                    }

                    RecognizedLine det = bestDetails[lineI];
                    string txt = det.Text;
                    if (txt.Length == 0 || det.Spans.Length != txt.Length || det.ActiveSteps < 1f)
                    {
                        continue;
                    }

                    bool hasCyrContext = lineGainedCyrillicToken[lineI] || TextPostProcessor.HasCyrillic(txt);
                    if (!hasCyrContext)
                    {
                        continue;
                    }

                    List<TextReplacement>? lineReps = byLine.TryGetValue(lineI, out List<TextReplacement>? existing) ? existing : null;
                    SKBitmap crop = crops[lineI];
                    int padPx = Math.Clamp(crop.Height / 4, 4, 8);
                    MatchCollection matches = TextPostProcessor.NonWhitespaceRegex().Matches(txt);

                    int runStartIdx = -1;
                    int runEndIdx = -1;
                    int runTokens = 0;

                    void FlushRun()
                    {
                        if (runTokens >= 3 && runStartIdx >= 0 && runEndIdx > runStartIdx)
                        {
                            TextReplacement repCheck = new(runStartIdx, runEndIdx, string.Empty);
                            if (lineReps == null || !OverlapsAny(repCheck, lineReps))
                            {
                                int tS = det.Spans[runStartIdx].Start;
                                int tE = det.Spans[runEndIdx - 1].End;
                                int wx1 = Math.Max(0, (int)MathF.Floor((tS / det.ActiveSteps) * crop.Width) - padPx);
                                int wx2 = Math.Min(crop.Width, (int)MathF.Ceiling((tE / det.ActiveSteps) * crop.Width) + padPx);
                                if (wx2 - wx1 >= 24)
                                {
                                    SKBitmap sub = ImageTensor.CropHorizontal(crop, wx1, wx2);
                                    tempCrops.Add(sub);
                                    spanTasks.Add(new LatinSpanTask(lineI, runStartIdx, runEndIdx, txt[runStartIdx..runEndIdx], sub));
                                }
                            }
                        }

                        runStartIdx = -1;
                        runEndIdx = -1;
                        runTokens = 0;
                    }

                    foreach (Match m in matches)
                    {
                        int mS = m.Index;
                        int mE = m.Index + m.Length;
                        bool blocked = lineReps != null && OverlapsAny(new TextReplacement(mS, mE, string.Empty), lineReps);
                        string val = m.Value;
                        bool pureLatinTok = !blocked &&
                            TextPostProcessor.HasLatin(val) &&
                            !TextPostProcessor.HasCyrillic(val) &&
                            !TextPostProcessor.HasCorruptedLatinToken(val) &&
                            !TextPostProcessor.LooksLikeLatinizedCyrillic(TrimOuterPunct(val));

                        if (pureLatinTok)
                        {
                            if (runStartIdx < 0)
                            {
                                runStartIdx = mS;
                            }
                            runEndIdx = mE;
                            runTokens++;
                        }
                        else
                        {
                            FlushRun();
                        }
                    }

                    FlushRun();
                }

                if (spanTasks.Count > 0)
                {
                    RecognizedLine[] latSpanRes = latinRecognizer.RecognizeCrops([.. spanTasks.Select(s => s.Crop)]);
                    for (int s = 0; s < spanTasks.Count; s++)
                    {
                        LatinSpanTask st = spanTasks[s];
                        RecognizedLine lr = latSpanRes[s];
                        string cand = lr.Text.Trim();
                        if (cand.Length == 0 || lr.Score < 0.92f ||
                            TextPostProcessor.HasCyrillic(cand) ||
                            TextPostProcessor.HasCorruptedLatinToken(cand) ||
                            CollapsedSpaces(st.OriginalSpan, cand, 0.90f, lr.Score))
                        {
                            continue;
                        }

                        if (TextPostProcessor.CountLatinDiacritics(cand) > TextPostProcessor.CountLatinDiacritics(st.OriginalSpan) &&
                            Math.Abs(cand.Length - st.OriginalSpan.Length) <= Math.Max(3, st.OriginalSpan.Length / 6))
                        {
                            AddReplacement(byLine, st.LineIndex, new TextReplacement(st.Start, st.End, cand));
                        }
                    }
                }
            }

            return byLine;
        }
        finally
        {
            foreach (SKBitmap crop in tempCrops)
            {
                crop.Dispose();
            }
        }
    }

    private static List<(int Start, int End)> SplitTokenAcrossGaps(int tokStart, int tokEnd, List<TextReplacement>? gapReps)
    {
        if (gapReps == null || gapReps.Count == 0)
        {
            return [(tokStart, tokEnd)];
        }

        List<(int Start, int End)> splits = [];
        int cursor = tokStart;
        foreach (TextReplacement rep in gapReps.OrderBy(r => r.Start))
        {
            if (rep.Start > cursor && rep.Start < tokEnd)
            {
                splits.Add((cursor, rep.Start));
                cursor = Math.Max(rep.End, rep.Start);
            }
            else if (rep.End > cursor && rep.Start <= cursor && rep.End <= tokEnd)
            {
                cursor = rep.End;
            }
        }

        if (cursor < tokEnd)
        {
            splits.Add((cursor, tokEnd));
        }

        return splits;
    }

    private static string PreserveOuterPunct(string rawToken, string replacement)
    {
        if (string.IsNullOrEmpty(rawToken) || string.IsNullOrEmpty(replacement))
        {
            return replacement;
        }

        bool hadLeadingParen = rawToken.StartsWith('(');
        bool hadLeadingSemi = rawToken.StartsWith(';');
        bool hadTrailingParen = rawToken.EndsWith(')') || rawToken.EndsWith(")-", StringComparison.Ordinal);
        string trimmed = replacement.Trim();

        if (hadLeadingParen && !trimmed.StartsWith('('))
        {
            trimmed = "(" + trimmed;
        }
        else if (hadLeadingSemi && !trimmed.StartsWith(';'))
        {
            trimmed = ";" + trimmed;
        }

        if (rawToken.EndsWith(")-", StringComparison.Ordinal))
        {
            if (!trimmed.EndsWith(")-", StringComparison.Ordinal))
            {
                trimmed = trimmed.TrimEnd('-', ')') + ")-";
            }
        }
        else if (hadTrailingParen && !trimmed.EndsWith(')'))
        {
            trimmed += ")";
        }

        return trimmed;
    }

    private static string CleanGapRecoveryText(string raw, char prevChar, char nextChar)
    {
        string s = raw.Trim();
        if (s.Length == 0)
        {
            return string.Empty;
        }

        if (prevChar is '-' or '–' or '—' or '(' or '[' or ';' or ':' &&
            s.Length > 1 &&
            (s[0] == prevChar || (prevChar is '-' or '–' or '—' && s[0] is '-' or '–' or '—')))
        {
            s = s[1..].TrimStart();
        }

        if (nextChar is '(' or '[' or '-' or '–' or '—' or ';' or ':' or ')' or ']' &&
            s.Length > 1 &&
            s[^1] == nextChar)
        {
            s = s[..^1].TrimEnd();
        }

        // Strip a single stray ASCII letter/digit attached at the boundary by minimal crop padding (e.g. "a اللغة العربية").
        if (s.Length >= 4 && s[1] == ' ' && (s[0] is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z')))
        {
            s = s[2..].TrimStart();
        }

        return s;
    }

    private static void EstimateCropBackground(SKBitmap crop, out float bgLum, out float maxDiff)
    {
        int w = crop.Width;
        int h = crop.Height;
        List<float> borderLums = new((w * 2) + 4);
        for (int x = 0; x < w; x++)
        {
            SKColor top = crop.GetPixel(x, 0);
            SKColor bot = crop.GetPixel(x, h - 1);
            borderLums.Add((0.299f * top.Red) + (0.587f * top.Green) + (0.114f * top.Blue));
            borderLums.Add((0.299f * bot.Red) + (0.587f * bot.Green) + (0.114f * bot.Blue));
        }

        borderLums.Sort();
        bgLum = borderLums[borderLums.Count / 2];
        maxDiff = 0f;

        int stepX = Math.Max(1, w / 64);
        int stepY = Math.Max(1, h / 16);
        for (int y = 0; y < h; y += stepY)
        {
            for (int x = 0; x < w; x += stepX)
            {
                SKColor c = crop.GetPixel(x, y);
                float lum = (0.299f * c.Red) + (0.587f * c.Green) + (0.114f * c.Blue);
                float diff = MathF.Abs(lum - bgLum);
                if (diff > maxDiff)
                {
                    maxDiff = diff;
                }
            }
        }
    }

    private static bool TryFindIsolatedGapInkBounds(
        SKBitmap crop,
        int gapX1,
        int gapX2,
        float bgLum,
        float cropMaxDiff,
        out int inkStartX,
        out int inkEndX)
    {
        inkStartX = 0;
        inkEndX = 0;
        if (cropMaxDiff < 24f || crop.Width < 8)
        {
            return false;
        }

        int scanStart = Math.Max(0, gapX1 - 2);
        int scanEnd = Math.Min(crop.Width - 1, gapX2 + 2);
        int scanLen = scanEnd - scanStart + 1;
        if (scanLen < 8)
        {
            return false;
        }

        int h = crop.Height;
        float thresh = Math.Max(22f, cropMaxDiff * 0.28f);
        bool[] hasInk = new bool[scanLen];
        int[] colMinY = new int[scanLen];
        int[] colMaxY = new int[scanLen];

        for (int i = 0; i < scanLen; i++)
        {
            int x = scanStart + i;
            int mn = h;
            int mx = -1;
            for (int y = 0; y < h; y++)
            {
                SKColor c = crop.GetPixel(x, y);
                float lum = (0.299f * c.Red) + (0.587f * c.Green) + (0.114f * c.Blue);
                if (MathF.Abs(lum - bgLum) >= thresh)
                {
                    if (y < mn) mn = y;
                    if (y > mx) mx = y;
                }
            }

            if (mx >= mn)
            {
                hasInk[i] = true;
                colMinY[i] = mn;
                colMaxY[i] = mx;
            }
        }

        // Skip any ink attached to the left boundary (prevChar's stroke) until we hit a blank separator.
        int innerLeft = 0;
        if (hasInk[0] || hasInk[1])
        {
            while (innerLeft < scanLen && hasInk[innerLeft])
            {
                innerLeft++;
            }
        }

        // Skip any ink attached to the right boundary (nextChar's stroke) until we hit a blank separator.
        int innerRight = scanLen - 1;
        if (hasInk[scanLen - 1] || hasInk[scanLen - 2])
        {
            while (innerRight >= 0 && hasInk[innerRight])
            {
                innerRight--;
            }
        }

        // Must have at least 1 blank column separating left/right boundaries when ink touched those edges.
        if (innerLeft >= innerRight)
        {
            return false;
        }

        int minCols = Math.Max(4, (int)MathF.Round(h * 0.25f));
        int minInkH = Math.Max(6, (int)MathF.Round(h * 0.30f));
        int inkCols = 0;
        int minY = h;
        int maxY = -1;
        int firstIso = -1;
        int lastIso = -1;

        for (int i = innerLeft; i <= innerRight; i++)
        {
            if (hasInk[i])
            {
                if (firstIso < 0) firstIso = i;
                lastIso = i;
                inkCols++;
                if (colMinY[i] < minY) minY = colMinY[i];
                if (colMaxY[i] > maxY) maxY = colMaxY[i];
            }
        }

        if (inkCols < minCols || maxY < minY || (maxY - minY + 1) < minInkH)
        {
            return false;
        }

        inkStartX = scanStart + firstIso;
        inkEndX = scanStart + lastIso;
        return true;
    }

    private readonly record struct MixedRefinementTask(bool IsPath, int LineIndex, int Start, int End, string OriginalWord, SKBitmap Crop);

    private static Dictionary<int, List<TextReplacement>> CollectMixedLatinReplacements(
        TextRecognizer latinRecognizer,
        SKBitmap[] crops,
        string[] bestPacks,
        RecognizedLine[] eslavDetails)
    {
        List<MixedRefinementTask> tasks = [];

        try
        {
            for (int lineI = 0; lineI < crops.Length; lineI++)
            {
                if (bestPacks[lineI] != "eslav")
                {
                    continue;
                }

                RecognizedLine detail = eslavDetails[lineI];
                string txt = detail.Text;
                if (txt.Length == 0 || detail.Spans.Length != txt.Length)
                {
                    continue;
                }

                SKBitmap crop = crops[lineI];
                int cropW = crop.Width;
                if (cropW < 16)
                {
                    continue;
                }

                int padPx = Math.Max(8, (int)Math.Round(crop.Height * 0.22));
                List<(int Start, int End)> coveredSpans = [];

                foreach (Match m in TextPostProcessor.NonWhitespaceRegex().Matches(txt))
                {
                    string rawTok = m.Value;
                    string trimmedStart = rawTok.TrimStart(',', '.', ';', '!', '?', '"', '\'', '«', '»');
                    string trimmedBoth = trimmedStart.TrimEnd(',', '.', ';', '!', '?', '"', '\'', '«', '»');
                    int lTrim = rawTok.Length - trimmedStart.Length;
                    int coreS = m.Index + lTrim;
                    int coreE = coreS + trimmedBoth.Length;
                    if (coreE <= coreS)
                    {
                        continue;
                    }

                    string coreTok = txt[coreS..coreE];
                    if (coreTok.Length < 5)
                    {
                        continue;
                    }

                    bool hasPathSep = coreTok.Contains('\\') ||
                        coreTok.Contains(":/", StringComparison.Ordinal) ||
                        (coreTok.Contains(':') && (coreTok.Contains('\\') || coreTok.Contains('/') || coreTok.Contains('[') || coreTok.Contains(']') || coreTok.Contains('|')));
                    if (!hasPathSep)
                    {
                        continue;
                    }

                    if (!TextPostProcessor.HasUniqueLatin(coreTok) || TextPostProcessor.HasUniqueCyrillic(coreTok))
                    {
                        continue;
                    }

                    bool needsPathRefine = TextPostProcessor.HasCyrillic(coreTok) ||
                        ((coreTok.Contains('[') || coreTok.Contains(']') || coreTok.Contains('|')) && (coreTok.Contains('\\') || coreTok.Contains(':')));
                    if (!needsPathRefine)
                    {
                        continue;
                    }

                    int tS = detail.Spans[coreS].Start;
                    int tE = detail.Spans[coreE - 1].End;
                    int wx1 = Math.Max(0, (int)Math.Round((tS / detail.ActiveSteps) * cropW) - padPx);
                    int wx2 = Math.Min(cropW, (int)Math.Round((tE / detail.ActiveSteps) * cropW) + padPx);
                    if (wx2 - wx1 >= 8)
                    {
                        tasks.Add(new MixedRefinementTask(true, lineI, coreS, coreE, coreTok, ImageTensor.CropHorizontal(crop, wx1, wx2)));
                        coveredSpans.Add((coreS, coreE));
                    }
                }

                foreach (Match m in TextPostProcessor.WordSpanRegex().Matches(txt))
                {
                    int mStart = m.Index;
                    int mEnd = m.Index + m.Length;
                    if (coveredSpans.Any(cs => mStart < cs.End && cs.Start < mEnd))
                    {
                        continue;
                    }

                    string wtxt = m.Value;
                    if (!TextPostProcessor.HasLatin(wtxt) || !TextPostProcessor.HasCyrillic(wtxt) || !TextPostProcessor.HasUniqueLatin(wtxt))
                    {
                        continue;
                    }

                    if (TextPostProcessor.AllCyrillicAreLookalikes(wtxt))
                    {
                        continue;
                    }

                    int tS = detail.Spans[mStart].Start;
                    int tE = detail.Spans[mEnd - 1].End;
                    int wx1 = Math.Max(0, (int)Math.Round((tS / detail.ActiveSteps) * cropW) - padPx);
                    int wx2 = Math.Min(cropW, (int)Math.Round((tE / detail.ActiveSteps) * cropW) + padPx);
                    if (wx2 - wx1 >= 8)
                    {
                        tasks.Add(new MixedRefinementTask(false, lineI, mStart, mEnd, wtxt, ImageTensor.CropHorizontal(crop, wx1, wx2)));
                    }
                }
            }

            if (tasks.Count == 0)
            {
                return [];
            }

            SKBitmap[] taskCrops = [.. tasks.Select(t => t.Crop)];
            RecognizedLine[] latResults = latinRecognizer.RecognizeCrops(taskCrops);
            Dictionary<int, List<TextReplacement>> byLine = [];

            for (int i = 0; i < tasks.Count; i++)
            {
                MixedRefinementTask task = tasks[i];
                RecognizedLine latRes = latResults[i];

                if (task.IsPath)
                {
                    string cleanPath = TextPostProcessor.ExtractRefinedPathToken(latRes.Text, task.OriginalWord);
                    if (cleanPath.Length > 0 && latRes.Score >= 0.90f)
                    {
                        AddReplacement(byLine, task.LineIndex, new TextReplacement(task.Start, task.End, cleanPath));
                    }
                    continue;
                }

                string cleanLat = TextPostProcessor.ExtractRefinedLatinWord(latRes.Text, task.OriginalWord);
                if (cleanLat.Length > 0 && latRes.Score >= 0.85f && !TextPostProcessor.HasCyrillic(cleanLat))
                {
                    string aligned = TextPostProcessor.AlignRefinedLatinReplacement(task.OriginalWord, cleanLat);
                    int compactLen = aligned.Replace(" ", string.Empty).Length;
                    if (Math.Abs(compactLen - task.OriginalWord.Length) <= Math.Max(2, task.OriginalWord.Length / 2))
                    {
                        AddReplacement(byLine, task.LineIndex, new TextReplacement(task.Start, task.End, aligned));
                    }
                }
            }

            return byLine;
        }
        finally
        {
            foreach (MixedRefinementTask task in tasks)
            {
                task.Crop.Dispose();
            }
        }
    }
}
