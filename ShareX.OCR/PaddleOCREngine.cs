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

using Microsoft.ML.OnnxRuntime;
using SkiaSharp;
using System.Text;
using System.Text.RegularExpressions;

namespace ShareX.OCR;

// Offline multilingual OCR combining PaddleOCR detection with specialized recognition packs:
// East Slavic + English (eslav), European Latin (latin), CJK/diacritics (PP-OCRv6),
// and lazy-loaded packs for Arabic, Korean, Devanagari, Thai, and Greek.
public sealed class PaddleOCREngine : IDisposable
{
    private static readonly string[] DetectionModelNames = ["PP-OCRv6_medium_det", "PP-OCRv6_small_det", "PP-OCRv6_tiny_det", "PP-OCRv5_mobile_det"];
    private static readonly string[] EslavModelNames = ["PP-OCRv5_eslav_rec"];
    private static readonly string[] LatinModelNames = ["PP-OCRv5_latin_rec"];
    private static readonly string[] GeneralRecognitionModelNames = ["PP-OCRv6_medium_rec", "PP-OCRv6_small_rec", "PP-OCRv6_tiny_rec", "PP-OCRv5_cjk_rec"];
    private static readonly string[] ArabicModelNames = ["PP-OCRv5_arabic_rec"];
    private static readonly string[] KoreanModelNames = ["PP-OCRv5_korean_rec"];
    private static readonly string[] DevanagariModelNames = ["PP-OCRv5_devanagari_rec"];
    private static readonly string[] ThaiModelNames = ["PP-OCRv5_thai_rec"];
    private static readonly string[] GreekModelNames = ["PP-OCRv5_greek_rec"];

    private const string BuiltInDetectionModelName = "PP-OCRv6_small_det";
    private const string BuiltInRecognitionModelName = "PP-OCRv6_small_rec";

    // Hugging Face names the ONNX downloads with this suffix, so a folder copied from there as-is is found too.
    private const string DownloadFolderSuffix = "_onnx";

    private const int EdgePadding = 16;

    // Recognized text below this confidence is usually an icon or noise read as characters.
    public const float DefaultMinScore = 0.5f;

    private static readonly Lock SharedLock = new();
    private static PaddleOCREngine? _shared;

    private readonly Lock _modelLock = new();
    private readonly TextDetector _detector;
    private readonly TextRecognizer? _eslavRecognizer;
    private readonly string? _latinModelFolder;
    private readonly string? _cjkModelFolder;
    private readonly string? _arabicModelFolder;
    private readonly string? _koreanModelFolder;
    private readonly string? _devanagariModelFolder;
    private readonly string? _thaiModelFolder;
    private readonly string? _greekModelFolder;

    private TextRecognizer? _latinRecognizer;
    private TextRecognizer? _cjkRecognizer;
    private TextRecognizer? _arabicRecognizer;
    private TextRecognizer? _koreanRecognizer;
    private TextRecognizer? _devanagariRecognizer;
    private TextRecognizer? _thaiRecognizer;
    private TextRecognizer? _greekRecognizer;
    private bool _disposed;

    // The folders of the primary models in use.
    public string DetectionModelFolder { get; }
    public string RecognitionModelFolder { get; }

    // The models are copied next to the application under this folder.
    public static string DefaultModelsFolder => Path.Combine(AppContext.BaseDirectory, "Models");

    // Loading the models takes a moment, so one engine is kept for the life of the process.
    public static PaddleOCREngine Shared
    {
        get
        {
            lock (SharedLock)
            {
                return _shared ??= new PaddleOCREngine(DefaultModelsFolder);
            }
        }
    }

    public PaddleOCREngine(string modelsFolder)
    {
        DetectionModelFolder = TryFindModelFolder(modelsFolder, DetectionModelNames, HasDetectorFiles)
            ?? Path.Combine(modelsFolder, BuiltInDetectionModelName);
        string? eslavFolder = TryFindModelFolder(modelsFolder, EslavModelNames, TextRecognizer.HasModelFiles);
        _latinModelFolder = TryFindModelFolder(modelsFolder, LatinModelNames, TextRecognizer.HasModelFiles);
        _cjkModelFolder = TryFindModelFolder(modelsFolder, GeneralRecognitionModelNames, TextRecognizer.HasModelFiles);
        _arabicModelFolder = TryFindModelFolder(modelsFolder, ArabicModelNames, TextRecognizer.HasModelFiles);
        _koreanModelFolder = TryFindModelFolder(modelsFolder, KoreanModelNames, TextRecognizer.HasModelFiles);
        _devanagariModelFolder = TryFindModelFolder(modelsFolder, DevanagariModelNames, TextRecognizer.HasModelFiles);
        _thaiModelFolder = TryFindModelFolder(modelsFolder, ThaiModelNames, TextRecognizer.HasModelFiles);
        _greekModelFolder = TryFindModelFolder(modelsFolder, GreekModelNames, TextRecognizer.HasModelFiles);

        RecognitionModelFolder = eslavFolder ?? _cjkModelFolder ?? Path.Combine(modelsFolder, BuiltInRecognitionModelName);

        using SessionOptions sessionOptions = CreateSessionOptions();
        _detector = new TextDetector(DetectionModelFolder, sessionOptions);

        try
        {
            if (eslavFolder != null)
            {
                _eslavRecognizer = new TextRecognizer(eslavFolder, sessionOptions);
            }
            else
            {
                _cjkRecognizer = new TextRecognizer(RecognitionModelFolder, sessionOptions);
            }
        }
        catch
        {
            _detector.Dispose();
            _eslavRecognizer?.Dispose();
            _cjkRecognizer?.Dispose();
            throw;
        }
    }

    private static SessionOptions CreateSessionOptions()
    {
        return new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount, 1, 4),
            InterOpNumThreads = 1,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
    }

    private static string? TryFindModelFolder(string modelsFolder, string[] modelNames, Func<string, bool> hasFiles)
    {
        foreach (string modelName in modelNames)
        {
            foreach (string folderName in (string[])[modelName, modelName + DownloadFolderSuffix])
            {
                string folder = Path.Combine(modelsFolder, folderName);
                if (hasFiles(folder))
                {
                    return folder;
                }
            }
        }

        return null;
    }

    private static bool HasDetectorFiles(string folder)
    {
        return File.Exists(Path.Combine(folder, "inference.onnx"));
    }

    private TextRecognizer? GetOptionalRecognizer(string? folder, ref TextRecognizer? field)
    {
        if (folder == null)
        {
            return null;
        }

        lock (_modelLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (field == null)
            {
                using SessionOptions options = CreateSessionOptions();
                field = new TextRecognizer(folder, options);
            }
            return field;
        }
    }

    public OCRResult Recognize(SKBitmap bitmap, float minScore = DefaultMinScore)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return new OCRResult([]);
        }

        using SKBitmap opaque = ImageTensor.ToOpaqueBgra(bitmap);
        float scale = (opaque.Width < 110 || opaque.Height < 110 || (opaque.Height < 180 && opaque.Width < 500)) ? 2f : 1f;
        using SKBitmap? upscaled = scale > 1f ? ImageTensor.Resize(opaque, opaque.Width * 2, opaque.Height * 2) : null;
        SKBitmap work = upscaled ?? opaque;

        using SKBitmap padded = ImageTensor.PadEdge(work, EdgePadding);
        using SKImage paddedImage = SKImage.FromBitmap(padded);

        List<SKPoint[]> boxes = _detector.Detect(paddedImage);
        if (boxes.Count == 0)
        {
            float left = Math.Max(0, EdgePadding - 4);
            float top = Math.Max(0, EdgePadding - 4);
            float right = Math.Min(padded.Width, padded.Width - EdgePadding + 4);
            float bottom = Math.Min(padded.Height, padded.Height - EdgePadding + 4);
            boxes.Add([new SKPoint(left, top), new SKPoint(right, top), new SKPoint(right, bottom), new SKPoint(left, bottom)]);
        }

        SKBitmap[] crops = new SKBitmap[boxes.Count];
        bool[] isRotated = new bool[boxes.Count];
        float[] angles = new float[boxes.Count];

        try
        {
            for (int i = 0; i < boxes.Count; i++)
            {
                crops[i] = TextRecognizer.CropBox(paddedImage, boxes[i], out isRotated[i], out angles[i]);
            }

            if (_eslavRecognizer != null)
            {
                return RecognizeMultilingual(bitmap.Width, bitmap.Height, scale, boxes, crops, isRotated, angles, minScore);
            }

            return RecognizeSinglePack(_cjkRecognizer!, bitmap.Width, bitmap.Height, scale, boxes, crops, isRotated, angles, minScore);
        }
        finally
        {
            foreach (SKBitmap? crop in crops)
            {
                crop?.Dispose();
            }
        }
    }

    private OCRResult RecognizeSinglePack(
        TextRecognizer recognizer,
        int origWidth,
        int origHeight,
        float scale,
        List<SKPoint[]> boxes,
        SKBitmap[] crops,
        bool[] isRotated,
        float[] angles,
        float minScore)
    {
        RecognizedLine[] lines = recognizer.RecognizeCrops(crops);
        TryFlippedRotated(recognizer, crops, isRotated, angles, lines);

        List<OCRTextRegion> regions = [];
        for (int i = 0; i < boxes.Count; i++)
        {
            RecognizedLine line = lines[i];
            string text = line.Text;

            List<TextReplacement> reps = TextPostProcessor.FindMergedParenReplacements(crops[i], text, line.Spans, line.ActiveSteps);
            reps.AddRange(TextPostProcessor.FindZeroToOReplacements(crops[i], text, line.Spans, line.ActiveSteps));
            if (reps.Count > 0)
            {
                text = TextPostProcessor.ApplyReplacements(text, reps);
            }

            text = text.Trim();
            if (text.Length > 0 && line.Score >= minScore)
            {
                regions.Add(new OCRTextRegion(UnmapBox(boxes[i], EdgePadding, scale, origWidth, origHeight), text, line.Score));
            }
        }

        return new OCRResult(regions);
    }

    private OCRResult RecognizeMultilingual(
        int origWidth,
        int origHeight,
        float scale,
        List<SKPoint[]> boxes,
        SKBitmap[] crops,
        bool[] isRotated,
        float[] angles,
        float minScore)
    {
        RecognizedLine[] eslavDetails = _eslavRecognizer!.RecognizeCrops(crops);
        TryFlippedRotated(_eslavRecognizer, crops, isRotated, angles, eslavDetails);

        RecognizedLine[] bestDetails = (RecognizedLine[])eslavDetails.Clone();
        string[] bestTexts = [.. bestDetails.Select(d => d.Text)];
        string[] bestPacks = new string[crops.Length];
        Array.Fill(bestPacks, "eslav");

        // Pass 2: European Latin & pure English / mixed-stray-Cyrillic hotkey lines.
        TextRecognizer? latinRecognizer = GetOptionalRecognizer(_latinModelFolder, ref _latinRecognizer);
        Dictionary<int, List<TextReplacement>> wordReps = [];

        if (latinRecognizer != null)
        {
            List<int> latIndices = [];
            for (int i = 0; i < eslavDetails.Length; i++)
            {
                RecognizedLine det = eslavDetails[i];
                if ((det.Text.Length == 0 || !TextPostProcessor.HasCyrillic(det.Text)) ||
                    (det.Score < 0.90f && !TextPostProcessor.HasUniqueCyrillic(det.Text)) ||
                    TextPostProcessor.IsPredominantlyLatinWithStrayCyrillic(det.Text))
                {
                    latIndices.Add(i);
                }
            }

            if (latIndices.Count > 0)
            {
                SKBitmap[] latCrops = [.. latIndices.Select(i => crops[i])];
                RecognizedLine[] latDetails = latinRecognizer.RecognizeCrops(latCrops);

                for (int k = 0; k < latIndices.Count; k++)
                {
                    int idx = latIndices[k];
                    RecognizedLine latLine = latDetails[k];
                    if (latLine.Text.Length == 0)
                    {
                        continue;
                    }

                    string curTxt = bestDetails[idx].Text;
                    float curScore = bestDetails[idx].Score;
                    bool hasUniqueCyr = TextPostProcessor.HasUniqueCyrillic(curTxt);
                    bool predLatinStray = TextPostProcessor.IsPredominantlyLatinWithStrayCyrillic(curTxt);
                    bool latinCollapsedSpaces = !TextPostProcessor.HasLatinDiacritic(latLine.Text) &&
                        CollapsedSpaces(curTxt, latLine.Text, curScore, latLine.Score);

                    if (!latinCollapsedSpaces &&
                        ((!TextPostProcessor.HasCyrillic(curTxt) && latLine.Score >= curScore - 0.01f) ||
                         (!hasUniqueCyr && latLine.Score > curScore + 0.04f) ||
                         (predLatinStray && !TextPostProcessor.HasCyrillic(latLine.Text) && latLine.Score >= curScore - 0.03f)))
                    {
                        bestDetails[idx] = latLine;
                        bestTexts[idx] = latLine.Text;
                        bestPacks[idx] = "latin";
                    }
                }
            }

            wordReps = CollectMixedLatinReplacements(latinRecognizer, crops, bestPacks, eslavDetails);
        }

        // Pass 3 & 4: Mixed-line Latin word/path replacements and geometric paren / 0-vs-O fixes.
        for (int i = 0; i < crops.Length; i++)
        {
            RecognizedLine det = bestDetails[i];
            List<TextReplacement> mergedReps = wordReps.TryGetValue(i, out List<TextReplacement>? wr) ? [.. wr] : [];

            foreach (TextReplacement rep in TextPostProcessor.FindMergedParenReplacements(crops[i], det.Text, det.Spans, det.ActiveSteps))
            {
                if (!OverlapsAny(rep, mergedReps))
                {
                    mergedReps.Add(rep);
                }
            }

            foreach (TextReplacement rep in TextPostProcessor.FindZeroToOReplacements(crops[i], det.Text, det.Spans, det.ActiveSteps))
            {
                if (!OverlapsAny(rep, mergedReps))
                {
                    mergedReps.Add(rep);
                }
            }

            if (mergedReps.Count > 0)
            {
                bestTexts[i] = TextPostProcessor.ApplyReplacements(bestTexts[i], mergedReps);
            }
        }

        // Pass 5: Lazy PP-OCRv6_small_rec for CJK + high-accuracy European Latin diacritics (e.g. Polish/Czech/Turkish).
        if (_cjkModelFolder != null)
        {
            List<int> v6Indices = [];
            for (int i = 0; i < crops.Length; i++)
            {
                string txt = bestTexts[i];
                float score = bestDetails[i].Score;
                float aspect = crops[i].Width / Math.Max(1f, crops[i].Height);
                bool hasLargeGap = HasLargeCtcGap(eslavDetails[i]);
                bool isSquareCopyrightIcon = txt.Length == 1 && txt[0] is '©' or '®' or '℗' && aspect is >= 0.65f and <= 1.55f;
                bool needsDiacriticUpgrade = txt.Length > 0 && !isSquareCopyrightIcon && !TextPostProcessor.HasCyrillic(txt) &&
                    (TextPostProcessor.HasLatinDiacritic(txt) || score < 0.96f);

                if (!isSquareCopyrightIcon &&
                    (txt.Length == 0 || score < 0.82f || hasLargeGap ||
                     (txt.Length <= 2 && aspect >= 2.2f && score < 0.94f) ||
                     needsDiacriticUpgrade))
                {
                    v6Indices.Add(i);
                }
            }

            if (v6Indices.Count > 0 && GetOptionalRecognizer(_cjkModelFolder, ref _cjkRecognizer) is { } v6Recognizer)
            {
                SKBitmap[] v6Crops = [.. v6Indices.Select(i => crops[i])];
                RecognizedLine[] v6Details = v6Recognizer.RecognizeCrops(v6Crops);

                for (int k = 0; k < v6Indices.Count; k++)
                {
                    int idx = v6Indices[k];
                    RecognizedLine v6Line = v6Details[k];
                    if (v6Line.Text.Length == 0)
                    {
                        continue;
                    }

                    string curTxt = bestTexts[idx];
                    float curScore = bestDetails[idx].Score;
                    bool hasCjkChars = TextPostProcessor.HasCjk(v6Line.Text);
                    bool droppedSpanishInverted = (curTxt.Contains('¡') && !v6Line.Text.Contains('¡')) ||
                        (curTxt.Contains('¿') && !v6Line.Text.Contains('¿'));

                    if (hasCjkChars && v6Line.Score >= 0.65f &&
                        (curTxt.Length == 0 || v6Line.Text.Length > curTxt.Length || v6Line.Score >= curScore - 0.05f || curScore < 0.88f))
                    {
                        bestDetails[idx] = v6Line;
                        bestTexts[idx] = v6Line.Text;
                        bestPacks[idx] = "cjk";
                    }
                    else if (!TextPostProcessor.HasCyrillic(curTxt) && !hasCjkChars &&
                        !(droppedSpanishInverted && curScore >= 0.98f) &&
                        !CollapsedSpaces(curTxt, v6Line.Text, curScore, v6Line.Score) &&
                        v6Line.Score > curScore + 0.01f)
                    {
                        bestDetails[idx] = v6Line;
                        bestTexts[idx] = v6Line.Text;
                        bestPacks[idx] = "v6_latin";
                    }
                    else if (v6Line.Score > curScore + 0.06f &&
                        (!TextPostProcessor.HasUniqueCyrillic(curTxt) || curScore < 0.55f) &&
                        !CollapsedSpaces(curTxt, v6Line.Text, curScore, v6Line.Score))
                    {
                        bestDetails[idx] = v6Line;
                        bestTexts[idx] = v6Line.Text;
                        bestPacks[idx] = "cjk";
                    }
                }
            }
        }

        // Pass 5b: Direct Greek upgrade when partial Greek letters appeared in eslav/latin/v6.
        if (_greekModelFolder != null)
        {
            List<int> greekHints = [];
            for (int i = 0; i < bestTexts.Length; i++)
            {
                if (TextPostProcessor.HasGreek(bestTexts[i]))
                {
                    greekHints.Add(i);
                }
            }

            if (greekHints.Count > 0 && GetOptionalRecognizer(_greekModelFolder, ref _greekRecognizer) is { } greekRecognizer)
            {
                RunScriptPackOnIndices("greek", greekRecognizer, crops, greekHints, bestDetails, bestTexts, bestPacks,
                    TextPostProcessor.HasGreek, s => s, null);
            }
        }

        // Pass 5c: Lazy multi-script fallback for unresolved non-Latin/non-Cyrillic lines (Arabic, Korean, Devanagari, Thai, Greek).
        List<int> unresolvedIndices = [];
        for (int i = 0; i < crops.Length; i++)
        {
            string txt = bestTexts[i];
            float score = bestDetails[i].Score;
            float aspect = crops[i].Width / Math.Max(1f, crops[i].Height);
            bool isSquareCopyrightIcon = txt.Length == 1 && txt[0] is '©' or '®' or '℗' && aspect is >= 0.65f and <= 1.55f;
            bool resolvedKnownScript = TextPostProcessor.HasCjk(txt) ||
                TextPostProcessor.HasUniqueCyrillic(txt) ||
                bestPacks[i] == "greek" ||
                isSquareCopyrightIcon;

            if (!resolvedKnownScript &&
                (txt.Length == 0 ||
                 score < 0.85f ||
                 HasLargeCtcGap(eslavDetails[i]) ||
                 (txt.Length <= 2 && aspect >= 2.2f && score < 0.94f)))
            {
                unresolvedIndices.Add(i);
            }
        }

        if (unresolvedIndices.Count > 0)
        {
            bool[] matchedNative = new bool[crops.Length];

            void TryScriptPack(
                string packName,
                string? folder,
                ref TextRecognizer? field,
                Func<string, bool> hasNativeScript,
                Func<string, string> normalize)
            {
                if (folder == null)
                {
                    return;
                }

                List<int> pending = [.. unresolvedIndices.Where(i => !matchedNative[i])];
                if (pending.Count == 0)
                {
                    return;
                }

                if (GetOptionalRecognizer(folder, ref field) is { } recognizer)
                {
                    RunScriptPackOnIndices(packName, recognizer, crops, pending, bestDetails, bestTexts, bestPacks,
                        hasNativeScript, normalize, matchedNative);
                }
            }

            TryScriptPack("arabic", _arabicModelFolder, ref _arabicRecognizer, TextPostProcessor.HasArabic, TextPostProcessor.ReverseVisualRtlToLogical);
            TryScriptPack("korean", _koreanModelFolder, ref _koreanRecognizer, TextPostProcessor.HasKorean, s => s.Normalize(NormalizationForm.FormC));
            TryScriptPack("devanagari", _devanagariModelFolder, ref _devanagariRecognizer, TextPostProcessor.HasDevanagari, s => s);
            TryScriptPack("thai", _thaiModelFolder, ref _thaiRecognizer, TextPostProcessor.HasThai, s => s);
            TryScriptPack("greek", _greekModelFolder, ref _greekRecognizer, TextPostProcessor.HasGreek, s => s);
        }

        // Pass 6: Homoglyph repair and adaptive icon/noise filtering.
        for (int i = 0; i < bestTexts.Length; i++)
        {
            if (bestPacks[i] is "eslav" or "latin" or "v6_latin")
            {
                bestTexts[i] = TextPostProcessor.RepairMixedScriptHomoglyphs(bestTexts[i]);
                bestTexts[i] = TextPostProcessor.RepairStandaloneCyrillicConnectors(bestTexts[i]);
            }
            bestTexts[i] = bestTexts[i].Trim();
        }

        bool hasReliableBox = false;
        for (int i = 0; i < bestTexts.Length; i++)
        {
            if (bestDetails[i].Score >= 0.85f && bestTexts[i].Length >= 4)
            {
                hasReliableBox = true;
                break;
            }
        }

        List<OCRTextRegion> regions = [];
        for (int i = 0; i < boxes.Count; i++)
        {
            string text = bestTexts[i];
            float score = bestDetails[i].Score;
            if (text.Length == 0 || score < minScore)
            {
                continue;
            }

            int cropH = crops[i].Height;
            float aspect = crops[i].Width / Math.Max(1f, cropH);

            // Standalone 1-character copyright marks (or UI icons that eslav left empty) inside square boxes are circular icons.
            if (hasReliableBox && text.Length == 1 && aspect is >= 0.65f and <= 1.55f &&
                (text[0] is '©' or '®' or '℗' || (text[0] is '0' or 'O' or 'o' && eslavDetails[i].Text.Length == 0)))
            {
                continue;
            }

            if (hasReliableBox && minScore <= 0.66f &&
                ((score < 0.58f && text.Length <= 4 && cropH <= 24) ||
                 (score < 0.66f && text.Length <= 3 && cropH <= 20)))
            {
                continue;
            }

            regions.Add(new OCRTextRegion(UnmapBox(boxes[i], EdgePadding, scale, origWidth, origHeight), text, score));
        }

        return new OCRResult(regions);
    }

    private static void RunScriptPackOnIndices(
        string packName,
        TextRecognizer recognizer,
        SKBitmap[] crops,
        List<int> indices,
        RecognizedLine[] bestDetails,
        string[] bestTexts,
        string[] bestPacks,
        Func<string, bool> hasNativeScript,
        Func<string, string> normalize,
        bool[]? matchedNative)
    {
        SKBitmap[] packCrops = [.. indices.Select(i => crops[i])];
        RecognizedLine[] packDetails = recognizer.RecognizeCrops(packCrops);

        for (int k = 0; k < indices.Count; k++)
        {
            int idx = indices[k];
            RecognizedLine cand = packDetails[k];
            if (cand.Text.Length == 0 || !hasNativeScript(cand.Text))
            {
                continue;
            }

            string curTxt = bestTexts[idx];
            float curScore = bestDetails[idx].Score;

            if (cand.Score >= 0.65f &&
                (curTxt.Length == 0 || cand.Score > curScore + 0.02f || (curScore < 0.85f && cand.Score >= curScore - 0.05f) || cand.Text.Length > curTxt.Length + 2))
            {
                string normalized = normalize(cand.Text);
                bestDetails[idx] = cand with { Text = normalized };
                bestTexts[idx] = normalized;
                bestPacks[idx] = packName;

                if (matchedNative != null && cand.Score >= 0.82f)
                {
                    matchedNative[idx] = true;
                }
            }
        }
    }

    private static bool CollapsedSpaces(string curTxt, string candTxt, float curScore, float candScore)
    {
        string curCompact = TextPostProcessor.WhitespaceRegex().Replace(curTxt, string.Empty).ToLowerInvariant();
        string candCompact = TextPostProcessor.WhitespaceRegex().Replace(candTxt, string.Empty).ToLowerInvariant();

        return curTxt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length >
                candTxt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length &&
            curCompact.Length > 0 &&
            TextPostProcessor.SequenceSimilarity(curCompact, candCompact) >= 0.92 &&
            candScore < curScore + 0.06f;
    }

    private static void TryFlippedRotated(
        TextRecognizer recognizer,
        SKBitmap[] crops,
        bool[] isRotated,
        float[] angles,
        RecognizedLine[] details)
    {
        List<int> flipIndices = [];
        for (int i = 0; i < crops.Length; i++)
        {
            if (isRotated[i] && (MathF.Abs(angles[i]) >= 55f || details[i].Score < 0.85f))
            {
                flipIndices.Add(i);
            }
        }

        if (flipIndices.Count == 0)
        {
            return;
        }

        SKBitmap[] flippedCrops = new SKBitmap[flipIndices.Count];
        try
        {
            for (int k = 0; k < flipIndices.Count; k++)
            {
                flippedCrops[k] = ImageTensor.Rotate180(crops[flipIndices[k]]);
            }

            RecognizedLine[] flippedDetails = recognizer.RecognizeCrops(flippedCrops);
            for (int k = 0; k < flipIndices.Count; k++)
            {
                int idx = flipIndices[k];
                RecognizedLine orig = details[idx];
                RecognizedLine flipped = flippedDetails[k];

                if (flipped.Text.Length > 0 && (flipped.Score > orig.Score + 0.03f || orig.Text.Length == 0))
                {
                    crops[idx].Dispose();
                    crops[idx] = flippedCrops[k];
                    flippedCrops[k] = null!;
                    details[idx] = flipped;
                }
            }
        }
        finally
        {
            foreach (SKBitmap? fc in flippedCrops)
            {
                fc?.Dispose();
            }
        }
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

    private static void AddReplacement(Dictionary<int, List<TextReplacement>> byLine, int lineIndex, TextReplacement replacement)
    {
        if (!byLine.TryGetValue(lineIndex, out List<TextReplacement>? list))
        {
            list = [];
            byLine[lineIndex] = list;
        }
        list.Add(replacement);
    }

    private static bool OverlapsAny(TextReplacement rep, List<TextReplacement> existing)
    {
        foreach (TextReplacement other in existing)
        {
            if (rep.Start < other.End && other.Start < rep.End)
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasLargeCtcGap(RecognizedLine detail)
    {
        if (detail.Spans.Length == 0 || detail.ActiveSteps < 8f)
        {
            return false;
        }

        float leadGap = detail.Spans[0].Start / detail.ActiveSteps;
        float trailGap = Math.Max(0f, 1f - (detail.Spans[^1].End / detail.ActiveSteps));
        if (leadGap >= 0.24f || trailGap >= 0.24f)
        {
            return true;
        }

        for (int j = 0; j < detail.Spans.Length - 1; j++)
        {
            float gap = (detail.Spans[j + 1].Start - detail.Spans[j].End) / detail.ActiveSteps;
            if (gap >= 0.24f)
            {
                return true;
            }
        }

        return false;
    }

    private static SKPoint[] UnmapBox(SKPoint[] box, int pad, float scale, int origWidth, int origHeight)
    {
        SKPoint[] unmapped = new SKPoint[4];
        for (int i = 0; i < 4; i++)
        {
            unmapped[i] = new SKPoint(
                Math.Clamp((box[i].X - pad) / scale, 0f, origWidth),
                Math.Clamp((box[i].Y - pad) / scale, 0f, origHeight));
        }
        return unmapped;
    }

    public void Dispose()
    {
        lock (_modelLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _detector.Dispose();
            _eslavRecognizer?.Dispose();
            _latinRecognizer?.Dispose();
            _cjkRecognizer?.Dispose();
            _arabicRecognizer?.Dispose();
            _koreanRecognizer?.Dispose();
            _devanagariRecognizer?.Dispose();
            _thaiRecognizer?.Dispose();
            _greekRecognizer?.Dispose();
        }
    }
}
