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

    private readonly record struct GapCropTask(int LineIndex, int RepStart, int RepEnd, char PrevChar, char NextChar, int GapX1, int GapX2, float BgLum, float CropMaxDiff, SKColor BgColor, int BgPadPx, SKBitmap Crop);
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
            List<(int LineIndex, float BgLum, float CropMaxDiff)> punctuationScanLines = [];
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
                int bgPadPx = Math.Clamp(crop.Height / 3, 6, 12);
                EstimateCropBackground(crop, out float bgLum, out float cropMaxDiff, out SKColor bgColor);
                punctuationScanLines.Add((lineI, bgLum, cropMaxDiff));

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
                            int cx1 = Math.Max(0, inkX1);
                            int cx2 = Math.Min(crop.Width, inkX2 + 1);
                            if (cx2 - cx1 >= 8)
                            {
                                SKBitmap sub = CropHorizontalWithBackgroundPad(crop, cx1, cx2, bgPadPx, bgColor);
                                tempCrops.Add(sub);
                                gapTasks.Add(new GapCropTask(lineI, prevIdx + 1, idx, txt[prevIdx], txt[idx], x1, x2, bgLum, cropMaxDiff, bgColor, bgPadPx, sub));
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

                // Merge/expand Arabic gaps when eslav hallucinated a 1-char glyph (e.g. 'Ш', 'i', '1') inside or at the edge of the Arabic span.
                if (Volatile.Read(ref _arabicRecognizer) is { } arabicRecognizer)
                {
                    RefineArabicGaps(arabicRecognizer, crops, bestDetails, gapTasks, gapTexts);
                }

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
                    string prefixSpace = gt.PrevChar is '(' or '[' or '"' or '«' ? string.Empty : " ";
                    string suffixSpace = origHadGapSpace && !(gt.NextChar is ')' or ']' or ';' or ':' or ',' or '.') ? " " : string.Empty;
                    string spliced = prefixSpace + clean + suffixSpace;
                    AddReplacement(byLine, gt.LineIndex, new TextReplacement(gt.RepStart, gt.RepEnd, spliced));

                    // When an inline non-Latin/non-Cyrillic gap sits inside "( ... ; transliteration )",
                    // eslav often reads the italic Latin transliteration after ';' as garbled Cyrillic
                    // (e.g. "al-ида- агабіууа" for "al-luġa 'l-ʻarabiyya"). Re-read that span with latinRecognizer.
                    if (latinRecognizer != null && gt.PrevChar == '(')
                    {
                        RecognizedLine det = bestDetails[gt.LineIndex];
                        string txt = det.Text;
                        int closeIdx = txt.IndexOf(')', gt.RepEnd);
                        if (closeIdx > gt.RepEnd + 2 && closeIdx < txt.Length)
                        {
                            int spanStart = gt.RepEnd;
                            if (txt[spanStart] is ';' or ',' or ':')
                            {
                                spanStart++;
                            }
                            while (spanStart < closeIdx && char.IsWhiteSpace(txt[spanStart]))
                            {
                                spanStart++;
                            }

                            if (closeIdx > spanStart + 1)
                            {
                                string origSpan = txt[spanStart..closeIdx];
                                bool looksSuspicious = TextPostProcessor.HasCyrillic(origSpan) ||
                                    TextPostProcessor.HasCorruptedLatinToken(origSpan) ||
                                    origSpan.Contains('/', StringComparison.Ordinal);
                                if (looksSuspicious)
                                {
                                    SKBitmap crop = crops[gt.LineIndex];
                                    int padPx = Math.Clamp(crop.Height / 3, 6, 12);
                                    int sx1 = Math.Clamp((int)MathF.Floor((det.Spans[spanStart].Start / det.ActiveSteps) * crop.Width), 0, crop.Width - 1);
                                    int sx2 = Math.Clamp((int)MathF.Ceiling((det.Spans[closeIdx - 1].End / det.ActiveSteps) * crop.Width), sx1, crop.Width);
                                    if (sx2 - sx1 >= 12)
                                    {
                                        using SKBitmap latCrop = CropHorizontalWithBackgroundPad(crop, sx1, sx2, padPx, gt.BgColor);
                                        RecognizedLine latCand = latinRecognizer.RecognizeCrops([latCrop])[0];
                                        string latText = latCand.Text.Trim().TrimStart(';', ',', ':').TrimEnd(')').Trim();
                                        if (latCand.Score >= 0.85f &&
                                            latText.Length >= 2 &&
                                            TextPostProcessor.HasLatin(latText) &&
                                            !TextPostProcessor.HasCyrillic(latText) &&
                                            !TextPostProcessor.HasCorruptedLatinToken(latText))
                                        {
                                            string leadingSpace = spanStart == gt.RepEnd + 1 && txt[gt.RepEnd] is ';' or ',' or ':' ? " " : string.Empty;
                                            TextReplacement translitRep = new(spanStart, closeIdx, leadingSpace + latText);
                                            if (!byLine.TryGetValue(gt.LineIndex, out List<TextReplacement>? existingLineReps) ||
                                                !OverlapsAny(translitRep, existingLineReps))
                                            {
                                                AddReplacement(byLine, gt.LineIndex, translitRep);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }

            // Recover word spaces that CTC dropped before opening punctuation or dashes (e.g. "мова(" or ")—")
            // ONLY when the crop actually has a wide blank background gap between the two glyphs,
            // and never inside or colliding with gap/transliteration replacements from Step A.
            foreach ((int lineI, float bgLum, float cropMaxDiff) in punctuationScanLines)
            {
                RecoverDroppedPunctuationSpaces(lineI, crops[lineI], bestDetails[lineI], bgLum, cropMaxDiff, byLine);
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
                    List<(int Start, int End)> slices = SplitSlicesByCompoundSeparators(
                        txt, SplitTokenAcrossGaps(m.Index, m.Index + m.Length, lineReps));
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
                            string rawReplacement = strongLatinDiacritic ? lcCore : lcTrim;
                            string replacement = TextPostProcessor.AlignRefinedLatinReplacement(tt.CoreToken, rawReplacement);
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
            else if (rep.End > cursor && rep.Start <= cursor)
            {
                cursor = Math.Min(tokEnd, rep.End);
            }
        }

        if (cursor < tokEnd)
        {
            splits.Add((cursor, tokEnd));
        }

        return splits;
    }

    private static List<(int Start, int End)> SplitSlicesByCompoundSeparators(string txt, List<(int Start, int End)> slices)
    {
        List<(int Start, int End)> result = [];
        foreach ((int start, int end) in slices)
        {
            int cur = start;
            for (int i = start; i < end; i++)
            {
                char ch = txt[i];
                if (ch is '-' or '–' or '—' or '/')
                {
                    if (i > cur)
                    {
                        result.Add((cur, i));
                    }
                    cur = i + 1;
                }
            }

            if (end > cur)
            {
                result.Add((cur, end));
            }
        }

        return result;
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

    private static void RecoverDroppedPunctuationSpaces(
        int lineIndex,
        SKBitmap crop,
        RecognizedLine det,
        float bgLum,
        float cropMaxDiff,
        Dictionary<int, List<TextReplacement>> byLine)
    {
        if (cropMaxDiff < 24f || crop.Height < 10)
        {
            return;
        }

        string txt = det.Text;
        int minBlankCols = Math.Max(4, (int)MathF.Round(crop.Height * 0.22f));
        float thresh = Math.Max(22f, cropMaxDiff * 0.28f);

        for (int i = 1; i < txt.Length; i++)
        {
            char prev = txt[i - 1];
            char curr = txt[i];
            if (char.IsWhiteSpace(prev) || char.IsWhiteSpace(curr))
            {
                continue;
            }

            bool isLetterToDigit = char.IsLetter(prev) && char.IsDigit(curr);
            bool candidatePair =
                (curr is '(' or '[' or '«' or '—' or '–' or '|' && (char.IsLetterOrDigit(prev) || prev is ')' or ']' or '»')) ||
                (prev is '—' or '–' or '|' or ',' && (char.IsLetterOrDigit(curr) || curr is '(' or '[' or '«')) ||
                isLetterToDigit;
            if (!candidatePair)
            {
                continue;
            }

            int pairMinBlankCols = isLetterToDigit
                ? Math.Max(minBlankCols + 1, (int)MathF.Round(crop.Height * 0.28f))
                : minBlankCols;

            int x1 = Math.Clamp((int)MathF.Floor((det.Spans[i - 1].Start / det.ActiveSteps) * crop.Width), 0, crop.Width - 1);
            int x2 = Math.Clamp((int)MathF.Ceiling((det.Spans[i].End / det.ActiveSteps) * crop.Width), x1, crop.Width - 1);
            if (x2 - x1 < pairMinBlankCols + 2)
            {
                continue;
            }

            // Count the widest contiguous run of blank (background-only) columns strictly between the two glyphs.
            int currentBlank = 0;
            bool seenLeftInk = false;
            int bestBlankAfterInk = 0;
            for (int x = x1; x <= x2; x++)
            {
                bool hasInk = false;
                for (int y = 0; y < crop.Height; y++)
                {
                    SKColor c = crop.GetPixel(x, y);
                    float lum = (0.299f * c.Red) + (0.587f * c.Green) + (0.114f * c.Blue);
                    if (MathF.Abs(lum - bgLum) >= thresh)
                    {
                        hasInk = true;
                        break;
                    }
                }

                if (hasInk)
                {
                    if (seenLeftInk && currentBlank > bestBlankAfterInk)
                    {
                        bestBlankAfterInk = currentBlank;
                    }
                    seenLeftInk = true;
                    currentBlank = 0;
                }
                else
                {
                    currentBlank++;
                }
            }

            if (bestBlankAfterInk >= pairMinBlankCols)
            {
                TextReplacement spaceRep = new(i, i, " ");
                if (!byLine.TryGetValue(lineIndex, out List<TextReplacement>? existing) ||
                    !OverlapsAny(spaceRep, existing))
                {
                    AddReplacement(byLine, lineIndex, spaceRep);
                }
            }
        }
    }

    private static void RefineArabicGaps(
        TextRecognizer arabicRecognizer,
        SKBitmap[] crops,
        RecognizedLine[] bestDetails,
        List<GapCropTask> gapTasks,
        string?[] gapTexts)
    {
        static int CountArabic(string s) => s.Count(TextPostProcessor.IsArabic);

        // 1. Merge adjacent Arabic gaps on the same line separated by 1-2 hallucinated non-punctuation chars (e.g. "لعربية i اللغة").
        for (int g = 0; g + 1 < gapTasks.Count; g++)
        {
            string? t1 = gapTexts[g];
            string? t2 = gapTexts[g + 1];
            if (string.IsNullOrEmpty(t1) || string.IsNullOrEmpty(t2) ||
                !TextPostProcessor.HasArabic(t1) || !TextPostProcessor.HasArabic(t2))
            {
                continue;
            }

            GapCropTask gt1 = gapTasks[g];
            GapCropTask gt2 = gapTasks[g + 1];
            if (gt1.LineIndex != gt2.LineIndex)
            {
                continue;
            }

            string txt = bestDetails[gt1.LineIndex].Text;
            if (gt2.RepStart <= gt1.RepEnd)
            {
                continue;
            }

            string between = txt[gt1.RepEnd..gt2.RepStart].Trim();
            if (between.Length is < 1 or > 2 || between.Any(ch => ch is '(' or ')' or '[' or ']' or ';' or ':' or ',' or '.' or '—' or '–'))
            {
                continue;
            }

            SKBitmap crop = crops[gt1.LineIndex];
            if (!TryFindIsolatedGapInkBounds(crop, gt1.GapX1, gt2.GapX2, gt1.BgLum, gt1.CropMaxDiff, out int inkX1, out int inkX2))
            {
                continue;
            }

            int cx1 = Math.Max(0, inkX1);
            int cx2 = Math.Min(crop.Width, inkX2 + 1);
            if (cx2 - cx1 < 8)
            {
                continue;
            }

            using SKBitmap mergedCrop = CropHorizontalWithBackgroundPad(crop, cx1, cx2, gt1.BgPadPx, gt1.BgColor);
            RecognizedLine cand = arabicRecognizer.RecognizeCrops([mergedCrop])[0];
            string normalized = cand.Text.Length > 0 ? TextPostProcessor.ReverseVisualRtlToLogical(cand.Text).Trim() : string.Empty;
            if (cand.Score >= 0.80f && TextPostProcessor.HasArabic(normalized) && CountArabic(normalized) >= Math.Max(CountArabic(t1), CountArabic(t2)))
            {
                gapTasks[g] = gt1 with { RepEnd = gt2.RepEnd, NextChar = gt2.NextChar, GapX2 = gt2.GapX2 };
                gapTexts[g] = normalized;
                gapTexts[g + 1] = null;
            }
        }

        // 2. Absorb a trailing 1-char eslav hallucination (e.g. 'Ш' or '1' before ';') when expanding yields strictly more Arabic letters.
        for (int g = 0; g < gapTasks.Count; g++)
        {
            string? cur = gapTexts[g];
            if (string.IsNullOrEmpty(cur) || !TextPostProcessor.HasArabic(cur))
            {
                continue;
            }

            GapCropTask gt = gapTasks[g];
            RecognizedLine det = bestDetails[gt.LineIndex];
            string txt = det.Text;
            int idx = gt.RepEnd;
            if (idx < 0 || idx >= txt.Length || !char.IsLetterOrDigit(txt[idx]))
            {
                continue;
            }

            // Only consider a single isolated/punctuation-bounded character, never the start of a multi-letter word.
            bool isSingleCharToken = idx + 1 >= txt.Length || !char.IsLetterOrDigit(txt[idx + 1]);
            if (!isSingleCharToken)
            {
                continue;
            }

            int nextNonSpace = idx + 1;
            while (nextNonSpace < txt.Length && char.IsWhiteSpace(txt[nextNonSpace]))
            {
                nextNonSpace++;
            }

            if (nextNonSpace >= txt.Length || !(txt[nextNonSpace] is ';' or ')' or ']' or ',' or '.' or ':' or '—' or '–' or '-'))
            {
                continue;
            }

            SKBitmap crop = crops[gt.LineIndex];
            int newX2 = Math.Clamp((int)MathF.Ceiling((det.Spans[nextNonSpace].Start / det.ActiveSteps) * crop.Width), 0, crop.Width);
            if (newX2 <= gt.GapX2 || !TryFindIsolatedGapInkBounds(crop, gt.GapX1, newX2, gt.BgLum, gt.CropMaxDiff, out int inkX1, out int inkX2))
            {
                continue;
            }

            int cx1 = Math.Max(0, inkX1);
            int cx2 = Math.Min(crop.Width, inkX2 + 1);
            if (cx2 - cx1 < 8)
            {
                continue;
            }

            using SKBitmap expandedCrop = CropHorizontalWithBackgroundPad(crop, cx1, cx2, gt.BgPadPx, gt.BgColor);
            RecognizedLine cand = arabicRecognizer.RecognizeCrops([expandedCrop])[0];
            string normalized = cand.Text.Length > 0 ? TextPostProcessor.ReverseVisualRtlToLogical(cand.Text).Trim() : string.Empty;
            if (cand.Score >= 0.85f && TextPostProcessor.HasArabic(normalized) && CountArabic(normalized) > CountArabic(cur))
            {
                gapTasks[g] = gt with { RepEnd = nextNonSpace, NextChar = txt[nextNonSpace], GapX2 = newX2 };
                gapTexts[g] = normalized;
            }
        }
    }

    private static SKBitmap CropHorizontalWithBackgroundPad(SKBitmap crop, int x1, int x2, int padPx, SKColor bgColor)
    {
        int width = x2 - x1;
        int height = crop.Height;
        SKBitmap padded = new(width + (padPx * 2), height, crop.ColorType, crop.AlphaType);
        using SKCanvas canvas = new(padded);
        canvas.Clear(bgColor);
        canvas.DrawBitmap(crop, new SKRect(x1, 0, x2, height), new SKRect(padPx, 0, padPx + width, height));
        return padded;
    }

    private static void EstimateCropBackground(SKBitmap crop, out float bgLum, out float maxDiff, out SKColor bgColor)
    {
        int w = crop.Width;
        int h = crop.Height;
        List<float> borderLums = new((w * 2) + 4);
        List<byte> borderR = new((w * 2) + 4);
        List<byte> borderG = new((w * 2) + 4);
        List<byte> borderB = new((w * 2) + 4);
        for (int x = 0; x < w; x++)
        {
            SKColor top = crop.GetPixel(x, 0);
            SKColor bot = crop.GetPixel(x, h - 1);
            borderLums.Add((0.299f * top.Red) + (0.587f * top.Green) + (0.114f * top.Blue));
            borderLums.Add((0.299f * bot.Red) + (0.587f * bot.Green) + (0.114f * bot.Blue));
            borderR.Add(top.Red);
            borderR.Add(bot.Red);
            borderG.Add(top.Green);
            borderG.Add(bot.Green);
            borderB.Add(top.Blue);
            borderB.Add(bot.Blue);
        }

        borderLums.Sort();
        borderR.Sort();
        borderG.Sort();
        borderB.Sort();
        int mid = borderLums.Count / 2;
        bgLum = borderLums[mid];
        bgColor = new SKColor(borderR[mid], borderG[mid], borderB[mid]);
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

        int gapLeftIdx = Math.Clamp(gapX1 - scanStart, 0, scanLen - 1);
        int gapRightIdx = Math.Clamp(gapX2 - scanStart, 0, scanLen - 1);
        int maxBoundarySkip = Math.Max(3, (int)MathF.Round(h * 0.35f));

        // Skip any ink attached to the left CTC boundary (prevChar's stroke) until we hit a blank separator.
        // Only walk when the boundary column itself has ink; otherwise gapLeftIdx is already in clean whitespace.
        int innerLeft = gapLeftIdx;
        if (hasInk[innerLeft])
        {
            while (innerLeft < scanLen && hasInk[innerLeft])
            {
                innerLeft++;
            }
        }

        // Skip any ink attached to the right CTC boundary (nextChar's stroke) until we hit a blank separator.
        // Anchoring at gapRightIdx (rather than scanEnd) ensures thin punctuation like ';' is skipped
        // without eating a thin rightmost glyph (like Arabic alif 'ا') when gapRightIdx is already blank.
        int innerRight = gapRightIdx;
        if (hasInk[innerRight])
        {
            while (innerRight >= 0 && hasInk[innerRight])
            {
                innerRight--;
            }
        }

        // If a boundary glyph (e.g. '(' or ';') touches cursive gap text (such as Arabic), the unbounded
        // walk above can eat an entire connected word. Keep the gap start/end at the CTC boundary when
        // the skipped run is wider than a single character overhang and there is still ink in the gap.
        bool hasInteriorInk = false;
        for (int i = innerLeft; i <= innerRight; i++)
        {
            if (hasInk[i])
            {
                hasInteriorInk = true;
                break;
            }
        }

        if (hasInteriorInk)
        {
            if (innerLeft - gapLeftIdx > maxBoundarySkip)
            {
                innerLeft = Math.Min(scanLen - 1, gapLeftIdx + 1);
            }

            if (gapRightIdx - innerRight > maxBoundarySkip)
            {
                innerRight = Math.Max(0, gapRightIdx - 1);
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
