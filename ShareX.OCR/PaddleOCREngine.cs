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

namespace ShareX.OCR;

public enum OCRScriptMode
{
    Auto,
    Cjk,
    EastSlavic,
    Latin,
    Arabic,
    Korean,
    Greek,
    Devanagari,
    Thai
}

// Offline multilingual OCR combining PaddleOCR detection with specialized recognition packs:
// East Slavic + English (eslav), European Latin (latin), CJK/diacritics (PP-OCRv6),
// and lazy-loaded packs for Arabic, Korean, Devanagari, Thai, and Greek.
public sealed partial class PaddleOCREngine : IDisposable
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

    public static bool HasRequiredModels(string modelsFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsFolder);
        bool hasDetector = TryFindModelFolder(modelsFolder, DetectionModelNames, HasDetectorFiles) != null;
        bool hasRecognizer = TryFindModelFolder(modelsFolder, EslavModelNames, TextRecognizer.HasModelFiles) != null ||
            TryFindModelFolder(modelsFolder, GeneralRecognitionModelNames, TextRecognizer.HasModelFiles) != null;
        return hasDetector && hasRecognizer;
    }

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
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsFolder);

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

    public void WarmUpCommonModels()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using SKBitmap detectorBitmap = new(new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Opaque));
        detectorBitmap.Erase(SKColors.White);
        using SKImage detectorImage = SKImage.FromBitmap(detectorBitmap);
        _ = _detector.Detect(detectorImage);

        WarmUpRecognizer(_eslavRecognizer);
        WarmUpRecognizer(GetOptionalRecognizer(_latinModelFolder, ref _latinRecognizer));
        WarmUpRecognizer(Volatile.Read(ref _cjkRecognizer) ?? GetOptionalRecognizer(_cjkModelFolder, ref _cjkRecognizer));
    }

    private static void WarmUpRecognizer(TextRecognizer? recognizer)
    {
        if (recognizer == null)
        {
            return;
        }

        using SKBitmap sample = new(new SKImageInfo(48, 48, SKColorType.Bgra8888, SKAlphaType.Opaque));
        sample.Erase(SKColors.White);
        _ = recognizer.RecognizeCrops([sample]);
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
                Volatile.Write(ref field, new TextRecognizer(folder, options));
            }
            return field;
        }
    }

    public OCRResult Recognize(SKBitmap bitmap, float minScore = DefaultMinScore, OCRScriptMode scriptMode = OCRScriptMode.Auto)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return new OCRResult([]);
        }

        using SKBitmap opaque = ImageTensor.ToOpaqueBgra(bitmap);
        float scale = 1f;
        if (opaque.Width < 110 || opaque.Height < 110 || (opaque.Height < 180 && opaque.Width < 500))
        {
            // Very narrow portrait crops (e.g. tight manga speech bubbles < 90px wide) need upscaling
            // to ~180px width so the DB detector separates adjacent vertical columns instead of merging them horizontally.
            scale = (opaque.Height > opaque.Width * 1.2f && opaque.Width < 90)
                ? Math.Clamp(180f / opaque.Width, 2f, 4f)
                : 2f;
        }
        using SKBitmap? upscaled = scale > 1f
            ? ImageTensor.Resize(opaque, (int)MathF.Round(opaque.Width * scale), (int)MathF.Round(opaque.Height * scale))
            : null;
        SKBitmap work = upscaled ?? opaque;

        using SKBitmap padded = ImageTensor.PadEdge(work, EdgePadding);
        using SKImage paddedImage = SKImage.FromBitmap(padded);

        List<DetectedTextBox> detected = _detector.DetectWithCurves(paddedImage, padded);
        List<SKBitmap?> preCropped = [];
        SKBitmap?[]? crops = null;

        try
        {
            List<SKPoint[]> boxes;
            List<SKPoint[]?> outlines;
            List<bool> curvedRegions;
            if (detected.Count == 0)
            {
                float left = Math.Max(0, EdgePadding - 4);
                float top = Math.Max(0, EdgePadding - 4);
                float right = Math.Min(padded.Width, padded.Width - EdgePadding + 4);
                float bottom = Math.Min(padded.Height, padded.Height - EdgePadding + 4);
                boxes = [[new SKPoint(left, top), new SKPoint(right, top), new SKPoint(right, bottom), new SKPoint(left, bottom)]];
                outlines = [null];
                preCropped.Add(null);
                curvedRegions = [false];
            }
            else
            {
                List<DetectedTextBox> split = SplitMergedColumnBoxes(paddedImage, detected);
                boxes = new List<SKPoint[]>(split.Count);
                outlines = new List<SKPoint[]?>(split.Count);
                curvedRegions = new List<bool>(split.Count);
                foreach (DetectedTextBox item in split)
                {
                    boxes.Add(item.Box);
                    outlines.Add(item.OutlinePoints);
                    preCropped.Add(item.PreCropped);
                    curvedRegions.Add(item.IsCurved);
                }
                detected.Clear();
            }

            crops = new SKBitmap?[boxes.Count];
            bool[] isRotated = new bool[boxes.Count];
            float[] angles = new float[boxes.Count];

            for (int i = 0; i < boxes.Count; i++)
            {
                if (preCropped[i] is { } curvedCrop)
                {
                    crops[i] = curvedCrop;
                    preCropped[i] = null;
                    isRotated[i] = false;
                    angles[i] = 0f;
                }
                else
                {
                    SKPoint[] cropBox = ComputePaddedCropBox(boxes, i, padded.Width, padded.Height);
                    crops[i] = TextRecognizer.CropBox(paddedImage, cropBox, out isRotated[i], out angles[i]);
                }
            }

            SKBitmap[] readyCrops = Array.ConvertAll(crops, static c => c!);
            OCRResult result;
            if (scriptMode != OCRScriptMode.Auto && ResolveRecognizerForMode(scriptMode) is { } forcedRecognizer)
            {
                result = RecognizeSinglePack(forcedRecognizer, bitmap.Width, bitmap.Height, scale, boxes, outlines, curvedRegions, readyCrops, isRotated, angles, minScore, scriptMode);
            }
            else if (_eslavRecognizer != null)
            {
                result = RecognizeMultilingual(bitmap.Width, bitmap.Height, scale, boxes, outlines, curvedRegions, readyCrops, isRotated, angles, minScore);
            }
            else
            {
                result = RecognizeSinglePack(_cjkRecognizer!, bitmap.Width, bitmap.Height, scale, boxes, outlines, curvedRegions, readyCrops, isRotated, angles, minScore, OCRScriptMode.Cjk);
            }

            if (scriptMode is OCRScriptMode.Auto or OCRScriptMode.Cjk && result.Regions.Count > 0)
            {
                List<OCRTextRegion> refined = [.. result.Regions];
                TryRecoverVerticalCjkClusters(opaque, refined, minScore);
                FilterVerticalCjkFuriganaRegions(refined);
                TightenVerticalColumnBoxes(opaque, refined);
                return new OCRResult(refined);
            }

            return result;
        }
        finally
        {
            foreach (DetectedTextBox item in detected)
            {
                item.PreCropped?.Dispose();
            }

            foreach (SKBitmap? extra in preCropped)
            {
                extra?.Dispose();
            }

            if (crops != null)
            {
                foreach (SKBitmap? crop in crops)
                {
                    crop?.Dispose();
                }
            }
        }
    }

    private TextRecognizer? ResolveRecognizerForMode(OCRScriptMode scriptMode) => scriptMode switch
    {
        OCRScriptMode.Cjk => Volatile.Read(ref _cjkRecognizer) ?? GetOptionalRecognizer(_cjkModelFolder, ref _cjkRecognizer),
        OCRScriptMode.EastSlavic => _eslavRecognizer,
        OCRScriptMode.Latin => GetOptionalRecognizer(_latinModelFolder, ref _latinRecognizer),
        OCRScriptMode.Arabic => GetOptionalRecognizer(_arabicModelFolder, ref _arabicRecognizer),
        OCRScriptMode.Korean => GetOptionalRecognizer(_koreanModelFolder, ref _koreanRecognizer),
        OCRScriptMode.Greek => GetOptionalRecognizer(_greekModelFolder, ref _greekRecognizer),
        OCRScriptMode.Devanagari => GetOptionalRecognizer(_devanagariModelFolder, ref _devanagariRecognizer),
        OCRScriptMode.Thai => GetOptionalRecognizer(_thaiModelFolder, ref _thaiRecognizer),
        _ => null
    };

    private OCRResult RecognizeSinglePack(
        TextRecognizer recognizer,
        int origWidth,
        int origHeight,
        float scale,
        List<SKPoint[]> boxes,
        List<SKPoint[]?> outlines,
        List<bool> curvedRegions,
        SKBitmap[] crops,
        bool[] isRotated,
        float[] angles,
        float minScore,
        OCRScriptMode scriptMode = OCRScriptMode.Auto)
    {
        RecognizedLine[] lines = recognizer.RecognizeCrops(crops);
        bool[] flippedForReading = TryFlippedRotated(recognizer, crops, isRotated, angles, lines);
        bool pageHasUkrainian = scriptMode == OCRScriptMode.EastSlavic && lines.Any(l =>
            TextPostProcessor.HasUniqueCyrillic(l.Text) &&
            l.Text.IndexOfAny(['і', 'І', 'ї', 'Ї', 'є', 'Є', 'ґ', 'Ґ']) >= 0);

        List<OCRTextRegion> regions = [];
        for (int i = 0; i < boxes.Count; i++)
        {
            RecognizedLine line = lines[i];
            string text = line.Text;

            if (scriptMode == OCRScriptMode.Arabic)
            {
                text = TextPostProcessor.ReverseVisualRtlToLogical(text);
            }
            else if (scriptMode == OCRScriptMode.Korean)
            {
                text = text.Normalize(NormalizationForm.FormC);
            }
            else if (scriptMode is OCRScriptMode.Auto or OCRScriptMode.EastSlavic or OCRScriptMode.Latin or OCRScriptMode.Cjk)
            {
                List<TextReplacement> reps = TextPostProcessor.FindMergedParenReplacements(crops[i], text, line.Spans, line.ActiveSteps);
                reps.AddRange(TextPostProcessor.FindZeroToOReplacements(crops[i], text, line.Spans, line.ActiveSteps));
                foreach (TextReplacement rep in TextPostProcessor.FindHotkeyCaseReplacements(crops[i], text, line.Spans, line.ActiveSteps))
                {
                    if (!OverlapsAny(rep, reps))
                    {
                        reps.Add(rep);
                    }
                }
                foreach (TextReplacement rep in TextPostProcessor.FindCyrillicIReplacements(crops[i], text, line.Spans, line.ActiveSteps))
                {
                    if (!OverlapsAny(rep, reps))
                    {
                        reps.Add(rep);
                    }
                }
                if (scriptMode == OCRScriptMode.EastSlavic)
                {
                    foreach (TextReplacement rep in TextPostProcessor.FindCyrillicShReplacements(crops[i], text, line.Spans, line.ActiveSteps))
                    {
                        reps.RemoveAll(existing => existing.Start < rep.End && rep.Start < existing.End);
                        reps.Add(rep);
                    }
                }
                if (reps.Count > 0)
                {
                    text = TextPostProcessor.ApplyReplacements(text, reps);
                }
            }

            if (scriptMode is OCRScriptMode.EastSlavic or OCRScriptMode.Latin)
            {
                text = TextPostProcessor.RepairMixedScriptHomoglyphs(text);
                text = TextPostProcessor.RepairStrayInteriorCyrillicUppercase(text);
                text = TextPostProcessor.RepairStandaloneCyrillicConnectors(text, pageHasUkrainian);
            }

            text = TextPostProcessor.NormalizeEllipsisArtifacts(text).Trim();
            if (text.Length > 0 && line.Score >= minScore)
            {
                SKPoint[] mappedBox = UnmapBox(boxes[i], EdgePadding, scale, origWidth, origHeight);
                SKPoint[] points = outlines[i] is { Length: >= 8 } outline
                    ? UnmapPoints(outline, EdgePadding, scale, origWidth, origHeight)
                    : mappedBox;
                bool isCurved = curvedRegions[i];
                points = ExpandTrailingPunctuationOutline(points, text, isCurved, flippedForReading[i], origWidth, origHeight);
                float? readingAngle = isRotated[i]
                    ? NormalizeReadingAngle(angles[i] + (flippedForReading[i] ? 180f : 0f))
                    : null;
                regions.Add(new OCRTextRegion(points, text, line.Score, IsCurved: isCurved)
                {
                    ReadingAngleDegrees = readingAngle
                });
            }
        }

        FilterVerticalCjkFuriganaRegions(regions);
        return new OCRResult(regions);
    }

    private OCRResult RecognizeMultilingual(
        int origWidth,
        int origHeight,
        float scale,
        List<SKPoint[]> boxes,
        List<SKPoint[]?> outlines,
        List<bool> curvedRegions,
        SKBitmap[] crops,
        bool[] isRotated,
        float[] angles,
        float minScore)
    {
        RecognizedLine[] eslavDetails = _eslavRecognizer!.RecognizeCrops(crops);
        bool[] flippedForReading = TryFlippedRotated(_eslavRecognizer, crops, isRotated, angles, eslavDetails);
        TryExtractDominantBandFromTallCrops(_eslavRecognizer, crops, isRotated, eslavDetails, flippedForReading);
        TryReRecognizeWithoutBoxFrame(_eslavRecognizer, crops, isRotated, eslavDetails);

        RecognizedLine[] bestDetails = (RecognizedLine[])eslavDetails.Clone();
        string[] bestTexts = [.. bestDetails.Select(d => d.Text)];
        string[] bestPacks = new string[crops.Length];
        Array.Fill(bestPacks, "eslav");

        // Pass 2: European Latin & pure English / mixed-stray-Cyrillic hotkey lines.
        bool hasReliableEslav = HasReliableText(eslavDetails);
        bool greekEslav = PageHasMultiCharGreek(bestTexts, eslavDetails);
        float medianReliableEslavHeight = GetMedianReliableCropHeight(crops, bestTexts, eslavDetails);
        TextRecognizer? latinRecognizer = GetOptionalRecognizer(_latinModelFolder, ref _latinRecognizer);
        Dictionary<int, List<TextReplacement>> wordReps = [];

        if (latinRecognizer != null)
        {
            List<int> latIndices = [];
            for (int i = 0; i < eslavDetails.Length; i++)
            {
                RecognizedLine det = eslavDetails[i];
                if (IsLikelySmallSquareIcon(boxes[i], det.Text, det.Text, det.Score, angles[i], hasReliableEslav, medianReliableEslavHeight, greekEslav))
                {
                    continue;
                }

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
                    bool latinCorrupted = TextPostProcessor.HasCorruptedLatinToken(latLine.Text);
                    bool hasLatinizedCyr = ContainsLatinizedCyrillicToken(curTxt);
                    bool rejectForCyrillicContext = (TextPostProcessor.HasCyrillic(curTxt) || hasLatinizedCyr) &&
                        (latinCorrupted || latLine.Text.Length <= curTxt.Length - 3 || hasLatinizedCyr);

                    if (!latinCollapsedSpaces && !rejectForCyrillicContext &&
                        !(latinCorrupted && latLine.Score < curScore + 0.05f) &&
                        ((!TextPostProcessor.HasCyrillic(curTxt) && (latLine.Score >= curScore - 0.01f || (TextPostProcessor.HasLatinDiacritic(latLine.Text) && latLine.Score >= curScore - 0.03f))) ||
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

        // Pass 3 & 4: Mixed-line ink-gap recovery, token/span refinement, word/path fixes, and paren/0-vs-O fixes.
        bool[] hadRecoveredGap = new bool[crops.Length];
        Dictionary<int, List<TextReplacement>> mixedReps = CollectMixedAndGapReplacements(
            crops, isRotated, bestPacks, bestDetails, latinRecognizer, hadRecoveredGap);

        for (int i = 0; i < crops.Length; i++)
        {
            RecognizedLine det = bestDetails[i];
            List<TextReplacement> mergedReps = mixedReps.TryGetValue(i, out List<TextReplacement>? mr) ? [.. mr] : [];

            if (wordReps.TryGetValue(i, out List<TextReplacement>? wr))
            {
                foreach (TextReplacement rep in wr)
                {
                    if (!OverlapsAny(rep, mergedReps))
                    {
                        mergedReps.Add(rep);
                    }
                }
            }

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

            foreach (TextReplacement rep in TextPostProcessor.FindHotkeyCaseReplacements(crops[i], det.Text, det.Spans, det.ActiveSteps))
            {
                if (!OverlapsAny(rep, mergedReps))
                {
                    mergedReps.Add(rep);
                }
            }

            foreach (TextReplacement rep in TextPostProcessor.FindCyrillicIReplacements(crops[i], det.Text, det.Spans, det.ActiveSteps))
            {
                if (!OverlapsAny(rep, mergedReps))
                {
                    mergedReps.Add(rep);
                }
            }

            foreach (TextReplacement rep in TextPostProcessor.FindCyrillicShReplacements(crops[i], det.Text, det.Spans, det.ActiveSteps))
            {
                mergedReps.RemoveAll(existing => existing.Start < rep.End && rep.Start < existing.End);
                mergedReps.Add(rep);
            }

            if (mergedReps.Count > 0)
            {
                bestTexts[i] = TextPostProcessor.ApplyReplacements(bestTexts[i], mergedReps);
            }
        }

        // Pass 5: Lazy PP-OCRv6_small_rec fallback for CJK and unresolved low-confidence lines.
        bool hasReliableAfterLatin = HasReliableText(bestTexts, bestDetails);
        bool greekAfterLatin = PageHasMultiCharGreek(bestTexts, bestDetails);
        float medianReliableAfterLatinHeight = GetMedianReliableCropHeight(crops, bestTexts, bestDetails);
        if (_cjkModelFolder != null)
        {
            List<int> v6Indices = [];
            for (int i = 0; i < crops.Length; i++)
            {
                string txt = bestTexts[i];
                float score = bestDetails[i].Score;
                float aspect = crops[i].Width / Math.Max(1f, crops[i].Height);
                bool hasLargeGap = !hadRecoveredGap[i] && HasLargeCtcGap(eslavDetails[i]);
                if (IsLikelySmallSquareIcon(boxes[i], txt, eslavDetails[i].Text, score, angles[i], hasReliableAfterLatin, medianReliableAfterLatinHeight, greekAfterLatin))
                {
                    continue;
                }

                if (txt.Length == 0 || score < 0.82f || hasLargeGap ||
                    (txt.Length <= 2 && aspect >= 2.2f && score < 0.94f) ||
                    (flippedForReading[i] && (score < 0.90f || (aspect >= 4.0f && txt.Length <= 4))))
                {
                    v6Indices.Add(i);
                }
            }

            if (v6Indices.Count > 0 && GetOptionalRecognizer(_cjkModelFolder, ref _cjkRecognizer) is { } v6Recognizer)
            {
                SKBitmap[] v6Crops = [.. v6Indices.Select(i => crops[i])];
                RecognizedLine[] v6Details = v6Recognizer.RecognizeCrops(v6Crops);

                // If TryFlippedRotated flipped a vertical/rotated crop on low-confidence eslav output,
                // also test its original (unflipped) orientation with the CJK recognizer so vertical CJK
                // columns are never stuck upside-down.
                List<int> unflipCheckV6Pos = [];
                SKBitmap?[] unflippedCrops = [];
                try
                {
                    for (int k = 0; k < v6Indices.Count; k++)
                    {
                        if (flippedForReading[v6Indices[k]])
                        {
                            unflipCheckV6Pos.Add(k);
                        }
                    }

                    if (unflipCheckV6Pos.Count > 0)
                    {
                        unflippedCrops = new SKBitmap?[unflipCheckV6Pos.Count];
                        for (int u = 0; u < unflipCheckV6Pos.Count; u++)
                        {
                            unflippedCrops[u] = ImageTensor.Rotate180(crops[v6Indices[unflipCheckV6Pos[u]]]);
                        }

                        RecognizedLine[] unflippedDetails = v6Recognizer.RecognizeCrops([.. unflippedCrops.Select(static c => c!)]);
                        for (int u = 0; u < unflipCheckV6Pos.Count; u++)
                        {
                            int k = unflipCheckV6Pos[u];
                            int idx = v6Indices[k];
                            RecognizedLine origCand = v6Details[k];
                            RecognizedLine unflippedCand = unflippedDetails[u];
                            if (TextPostProcessor.HasCjk(unflippedCand.Text) && unflippedCand.Score >= 0.65f &&
                                (!TextPostProcessor.HasCjk(origCand.Text) ||
                                 unflippedCand.Text.Length > origCand.Text.Length ||
                                 unflippedCand.Score > origCand.Score + 0.02f))
                            {
                                crops[idx].Dispose();
                                crops[idx] = unflippedCrops[u]!;
                                unflippedCrops[u] = null;
                                flippedForReading[idx] = false;
                                v6Details[k] = unflippedCand;
                            }
                        }
                    }
                }
                finally
                {
                    foreach (SKBitmap? uc in unflippedCrops)
                    {
                        uc?.Dispose();
                    }
                }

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
        bool[] triedGreek = new bool[crops.Length];
        if (_greekModelFolder != null)
        {
            List<int> greekHints = [];
            for (int i = 0; i < bestTexts.Length; i++)
            {
                if (TextPostProcessor.HasGreek(bestTexts[i]))
                {
                    greekHints.Add(i);
                    triedGreek[i] = true;
                }
            }

            if (greekHints.Count > 0 && GetOptionalRecognizer(_greekModelFolder, ref _greekRecognizer) is { } greekRecognizer)
            {
                RunScriptPackOnIndices("greek", greekRecognizer, crops, greekHints, bestDetails, bestTexts, bestPacks,
                    TextPostProcessor.IsGreek, s => s, null);
            }
        }

        // Pass 5c: Lazy multi-script fallback for unresolved non-Latin/non-Cyrillic lines (Arabic, Korean, Devanagari, Thai, Greek).
        List<int> unresolvedIndices = [];
        for (int i = 0; i < crops.Length; i++)
        {
            string txt = bestTexts[i];
            float score = bestDetails[i].Score;
            float aspect = crops[i].Width / Math.Max(1f, crops[i].Height);
            if (IsLikelySmallSquareIcon(boxes[i], txt, eslavDetails[i].Text, score, angles[i], hasReliableAfterLatin, medianReliableAfterLatinHeight, greekAfterLatin))
            {
                continue;
            }

            bool resolvedKnownScript = TextPostProcessor.HasCjk(txt) ||
                TextPostProcessor.HasUniqueCyrillic(txt) ||
                bestPacks[i] == "greek";

            if (!resolvedKnownScript && !hadRecoveredGap[i] &&
                (txt.Length == 0 ||
                 score < 0.85f ||
                 HasLargeCtcGap(bestDetails[i]) ||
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
                Func<char, bool> isNativeChar,
                Func<string, string> normalize,
                bool[]? alreadyTried = null)
            {
                if (folder == null)
                {
                    return;
                }

                List<int> pending = [.. unresolvedIndices.Where(i => !matchedNative[i] && (alreadyTried == null || !alreadyTried[i]))];
                if (pending.Count == 0)
                {
                    return;
                }

                if (GetOptionalRecognizer(folder, ref field) is { } recognizer)
                {
                    RunScriptPackOnIndices(packName, recognizer, crops, pending, bestDetails, bestTexts, bestPacks,
                        isNativeChar, normalize, matchedNative);
                }
            }

            TryScriptPack("arabic", _arabicModelFolder, ref _arabicRecognizer, TextPostProcessor.IsArabic, TextPostProcessor.ReverseVisualRtlToLogical);
            TryScriptPack("korean", _koreanModelFolder, ref _koreanRecognizer, TextPostProcessor.IsKorean, s => s.Normalize(NormalizationForm.FormC));
            TryScriptPack("devanagari", _devanagariModelFolder, ref _devanagariRecognizer, TextPostProcessor.IsDevanagari, s => s);
            TryScriptPack("thai", _thaiModelFolder, ref _thaiRecognizer, TextPostProcessor.IsThai, s => s);
            TryScriptPack("greek", _greekModelFolder, ref _greekRecognizer, TextPostProcessor.IsGreek, s => s, triedGreek);
        }

        // Pass 6: Homoglyph repair and adaptive icon/noise filtering.
        bool pageHasUkrainian = bestTexts.Any(t =>
            TextPostProcessor.HasUniqueCyrillic(t) &&
            t.IndexOfAny(['і', 'І', 'ї', 'Ї', 'є', 'Є', 'ґ', 'Ґ']) >= 0);

        for (int i = 0; i < bestTexts.Length; i++)
        {
            if (bestPacks[i] is "eslav" or "latin" or "v6_latin")
            {
                bestTexts[i] = TextPostProcessor.RepairMixedScriptHomoglyphs(bestTexts[i]);
                bestTexts[i] = TextPostProcessor.RepairStrayInteriorCyrillicUppercase(bestTexts[i]);
                bestTexts[i] = TextPostProcessor.RepairStandaloneCyrillicConnectors(bestTexts[i], pageHasUkrainian);
            }
            bestTexts[i] = TextPostProcessor.NormalizeEllipsisArtifacts(bestTexts[i]).Trim();
        }

        bool hasReliableBox = HasReliableText(bestTexts, bestDetails);
        bool pageHasMultiCharGreek = PageHasMultiCharGreek(bestTexts, bestDetails);
        float medianReliableHeight = GetMedianReliableCropHeight(crops, bestTexts, bestDetails);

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
            if (IsLikelySmallSquareIcon(boxes[i], text, eslavDetails[i].Text, score, angles[i], hasReliableBox, medianReliableHeight, pageHasMultiCharGreek) ||
                IsVisualRowIcon(boxes, crops, bestTexts, bestDetails, i, hasReliableBox, medianReliableHeight) ||
                IsRepeatingGeometricNoise(text, score, isRotated[i], hasReliableBox))
            {
                continue;
            }

            if (hasReliableBox && minScore <= 0.66f &&
                ((score < 0.58f && text.Length <= 4 && cropH <= 24) ||
                 (score < 0.66f && text.Length <= 3 && cropH <= 20)))
            {
                continue;
            }

            SKPoint[] mappedBox = UnmapBox(boxes[i], EdgePadding, scale, origWidth, origHeight);
            SKPoint[] points = outlines[i] is { Length: >= 8 } outline
                ? UnmapPoints(outline, EdgePadding, scale, origWidth, origHeight)
                : mappedBox;
            bool isCurved = curvedRegions[i];
            points = ExpandTrailingPunctuationOutline(points, text, isCurved, flippedForReading[i], origWidth, origHeight);
            float? readingAngle = isRotated[i]
                ? NormalizeReadingAngle(angles[i] + (flippedForReading[i] ? 180f : 0f))
                : null;
            regions.Add(new OCRTextRegion(points, text, score, IsCurved: isCurved)
            {
                ReadingAngleDegrees = readingAngle
            });
        }

        FilterVerticalCjkFuriganaRegions(regions);
        return new OCRResult(regions);
    }

    private static void FilterVerticalCjkFuriganaRegions(List<OCRTextRegion> regions)
    {
        if (regions.Count < 3)
        {
            return;
        }

        // Collect main vertical CJK columns (tategaki).
        List<(int Index, SKRect Bounds, float Width, float Height)> mainColumns = [];
        for (int i = 0; i < regions.Count; i++)
        {
            OCRTextRegion r = regions[i];
            if (!TextPostProcessor.HasCjk(r.Text))
            {
                continue;
            }

            SKRect b = r.Bounds;
            if (b.Height >= b.Width * 1.8f && b.Width >= 14f && r.Text.Length >= 3)
            {
                mainColumns.Add((i, b, b.Width, b.Height));
            }
        }

        if (mainColumns.Count < 2)
        {
            return;
        }

        List<float> widths = [.. mainColumns.Select(static c => c.Width).Order()];
        float medianColW = widths[widths.Count / 2];
        float maxFuriganaW = medianColW * 0.58f;

        HashSet<int> toRemove = [];
        for (int i = 0; i < regions.Count; i++)
        {
            OCRTextRegion r = regions[i];
            SKRect b = r.Bounds;

            // Furigana (ruby) sits as a narrow vertical strip right along the right edge of a main vertical CJK column.
            if (b.Width > maxFuriganaW || b.Width > b.Height * 1.15f)
            {
                continue;
            }

            foreach (var col in mainColumns)
            {
                if (col.Index == i || b.Height > col.Height * 0.5f)
                {
                    continue;
                }

                bool horizontallyAdjacentRight =
                    b.Left >= col.Bounds.Right - (col.Width * 0.45f) &&
                    b.Left <= col.Bounds.Right + (col.Width * 0.60f);
                bool verticallyInside =
                    b.Top >= col.Bounds.Top - (col.Width * 0.5f) &&
                    b.Bottom <= col.Bounds.Bottom + (col.Width * 0.5f);

                if (horizontallyAdjacentRight && verticallyInside)
                {
                    toRemove.Add(i);
                    break;
                }
            }
        }

        if (toRemove.Count > 0)
        {
            for (int i = regions.Count - 1; i >= 0; i--)
            {
                if (toRemove.Contains(i))
                {
                    regions.RemoveAt(i);
                }
            }
        }
    }

    private static void TryExtractDominantBandFromTallCrops(
        TextRecognizer recognizer,
        SKBitmap[] crops,
        bool[] isRotated,
        RecognizedLine[] details,
        bool[] flippedForReading)
    {
        List<(int CropIndex, SKBitmap? BandCrop, bool IsFlipped)> bandCandidates = [];

        try
        {
            for (int i = 0; i < crops.Length; i++)
            {
                SKBitmap crop = crops[i];
                if (crop.Height < 56 || crop.Width < 24 || details[i].Score >= 0.85f)
                {
                    continue;
                }

                List<(int StartY, int EndY)> bands = FindHorizontalEdgeBands(crop);
                foreach ((int sy, int ey) in bands)
                {
                    if ((ey - sy) >= crop.Height - 6)
                    {
                        continue;
                    }

                    SKBitmap sub = ImageTensor.CropVertical(crop, sy, ey);
                    bandCandidates.Add((i, sub, false));
                    if (isRotated[i])
                    {
                        bandCandidates.Add((i, ImageTensor.Rotate180(sub), true));
                    }
                }
            }

            if (bandCandidates.Count == 0)
            {
                return;
            }

            SKBitmap[] candBitmaps = [.. bandCandidates.Select(static c => c.BandCrop!)];
            RecognizedLine[] candDetails = recognizer.RecognizeCrops(candBitmaps);

            Dictionary<int, int> bestByCrop = [];
            for (int k = 0; k < bandCandidates.Count; k++)
            {
                int idx = bandCandidates[k].CropIndex;
                RecognizedLine cand = candDetails[k];
                string trimmed = cand.Text.Trim();
                if (trimmed.Length < 3 || trimmed.Count(char.IsLetterOrDigit) < 3 ||
                    IsRepeatingGeometricNoise(trimmed, cand.Score, isRotated[idx], hasReliableText: true))
                {
                    continue;
                }

                float origScore = details[idx].Score;
                if (cand.Score < Math.Max(0.75f, origScore + 0.12f))
                {
                    continue;
                }

                if (!bestByCrop.TryGetValue(idx, out int bestK) || cand.Score > candDetails[bestK].Score)
                {
                    bestByCrop[idx] = k;
                }
            }

            foreach ((int idx, int bestK) in bestByCrop)
            {
                crops[idx].Dispose();
                crops[idx] = bandCandidates[bestK].BandCrop!;
                if (bandCandidates[bestK].IsFlipped)
                {
                    flippedForReading[idx] = !flippedForReading[idx];
                }
                bandCandidates[bestK] = (idx, null, false);
                details[idx] = candDetails[bestK];
            }
        }
        finally
        {
            foreach ((_, SKBitmap? b, _) in bandCandidates)
            {
                b?.Dispose();
            }
        }
    }

    private static List<(int StartY, int EndY)> FindHorizontalEdgeBands(SKBitmap crop)
    {
        int w = crop.Width;
        int h = crop.Height;
        ReadOnlySpan<byte> pixels = crop.GetPixelSpan();
        int rowBytes = crop.RowBytes;
        float[] rowEnergy = new float[h];
        float maxEnergy = 0f;

        for (int y = 0; y < h; y++)
        {
            int rowOff = y * rowBytes;
            float sumDiff = 0f;
            float prevLum = (0.114f * pixels[rowOff]) + (0.587f * pixels[rowOff + 1]) + (0.299f * pixels[rowOff + 2]);
            for (int x = 1; x < w; x++)
            {
                int p = rowOff + (x * 4);
                float lum = (0.114f * pixels[p]) + (0.587f * pixels[p + 1]) + (0.299f * pixels[p + 2]);
                sumDiff += MathF.Abs(lum - prevLum);
                prevLum = lum;
            }

            float avg = sumDiff / Math.Max(1, w - 1);
            rowEnergy[y] = avg;
            if (avg > maxEnergy)
            {
                maxEnergy = avg;
            }
        }

        if (maxEnergy < 8f)
        {
            return [];
        }

        float thresh = Math.Max(3.5f, maxEnergy * 0.24f);
        List<(int StartY, int EndY)> raw = [];
        int start = -1;
        int gap = 0;

        for (int y = 0; y < h; y++)
        {
            if (rowEnergy[y] >= thresh)
            {
                if (start < 0)
                {
                    start = y;
                }
                gap = 0;
            }
            else if (start >= 0)
            {
                gap++;
                if (gap > 2)
                {
                    raw.Add((start, y - gap + 1));
                    start = -1;
                    gap = 0;
                }
            }
        }

        if (start >= 0)
        {
            raw.Add((start, h - gap));
        }

        List<(int StartY, int EndY)> bands = [];
        foreach ((int sy, int ey) in raw)
        {
            if ((ey - sy) < 10)
            {
                continue;
            }

            int py0 = Math.Max(0, sy - 4);
            int py1 = Math.Min(h, ey + 4);
            bands.Add((py0, py1));
        }

        return bands;
    }

    private static void TryReRecognizeWithoutBoxFrame(
        TextRecognizer recognizer,
        SKBitmap[] crops,
        bool[] isRotated,
        RecognizedLine[] details)
    {
        List<int> candidates = [];
        List<SKBitmap?> cleanedCrops = [];

        try
        {
            for (int i = 0; i < crops.Length; i++)
            {
                if (isRotated[i] || details[i].Score >= 0.86f)
                {
                    continue;
                }

                if (TextPostProcessor.TryCleanEnclosingFrame(crops[i]) is { } cleaned)
                {
                    candidates.Add(i);
                    cleanedCrops.Add(cleaned);
                }
            }

            if (candidates.Count == 0)
            {
                return;
            }

            RecognizedLine[] rescanned = recognizer.RecognizeCrops([.. cleanedCrops.Select(static c => c!)]);
            for (int k = 0; k < candidates.Count; k++)
            {
                int idx = candidates[k];
                RecognizedLine orig = details[idx];
                RecognizedLine cand = rescanned[k];
                if (cand.Text.Length == 0 || cand.Text.Trim().Length + 2 < orig.Text.Trim().Length)
                {
                    continue;
                }

                if (cand.Score >= orig.Score + 0.04f)
                {
                    crops[idx].Dispose();
                    crops[idx] = cleanedCrops[k]!;
                    cleanedCrops[k] = null;
                    details[idx] = cand;
                }
            }
        }
        finally
        {
            foreach (SKBitmap? c in cleanedCrops)
            {
                c?.Dispose();
            }
        }
    }

    private static void RunScriptPackOnIndices(
        string packName,
        TextRecognizer recognizer,
        SKBitmap[] crops,
        List<int> indices,
        RecognizedLine[] bestDetails,
        string[] bestTexts,
        string[] bestPacks,
        Func<char, bool> isNativeChar,
        Func<string, string> normalize,
        bool[]? matchedNative)
    {
        SKBitmap[] packCrops = [.. indices.Select(i => crops[i])];
        RecognizedLine[] packDetails = recognizer.RecognizeCrops(packCrops);

        for (int k = 0; k < indices.Count; k++)
        {
            int idx = indices[k];
            RecognizedLine cand = packDetails[k];
            if (cand.Text.Length == 0)
            {
                continue;
            }

            int nativeCount = 0;
            int totalNonSpace = 0;
            foreach (char ch in cand.Text)
            {
                if (!char.IsWhiteSpace(ch))
                {
                    totalNonSpace++;
                    if (isNativeChar(ch))
                    {
                        nativeCount++;
                    }
                }
            }

            if (nativeCount == 0)
            {
                continue;
            }

            string curTxt = bestTexts[idx];
            float curScore = bestDetails[idx].Score;
            if (curTxt.Length >= 5 && curScore >= 0.70f && (nativeCount < 2 || (nativeCount * 5) < (totalNonSpace * 2)))
            {
                continue;
            }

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

    private static bool[] TryFlippedRotated(
        TextRecognizer recognizer,
        SKBitmap[] crops,
        bool[] isRotated,
        float[] angles,
        RecognizedLine[] details)
    {
        bool[] flippedForReading = new bool[crops.Length];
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
            return flippedForReading;
        }

        SKBitmap?[] flippedCrops = new SKBitmap?[flipIndices.Count];
        try
        {
            for (int k = 0; k < flipIndices.Count; k++)
            {
                flippedCrops[k] = ImageTensor.Rotate180(crops[flipIndices[k]]);
            }

            RecognizedLine[] flippedDetails = recognizer.RecognizeCrops([.. flippedCrops.Select(static c => c!)]);
            for (int k = 0; k < flipIndices.Count; k++)
            {
                int idx = flipIndices[k];
                RecognizedLine orig = details[idx];
                RecognizedLine flipped = flippedDetails[k];

                if (flipped.Text.Length > 0 &&
                    flipped.Score >= (orig.Text.Length == 0 ? 0.68f : 0.72f) &&
                    (flipped.Score > orig.Score + 0.03f || orig.Text.Length == 0))
                {
                    float aspect = crops[idx].Width / Math.Max(1f, crops[idx].Height);
                    int alnumCount = flipped.Text.Count(char.IsLetterOrDigit);
                    if ((aspect >= 3.0f && alnumCount < 2) ||
                        (aspect >= 8.0f && (alnumCount < 3 || flipped.Score < 0.78f)))
                    {
                        continue;
                    }

                    crops[idx].Dispose();
                    crops[idx] = flippedCrops[k]!;
                    flippedCrops[k] = null;
                    details[idx] = flipped;
                    flippedForReading[idx] = true;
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

        return flippedForReading;
    }

    private static float NormalizeReadingAngle(float angle)
    {
        while (angle > 180f) angle -= 360f;
        while (angle <= -180f) angle += 360f;
        return angle;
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
        bool repZero = rep.Start == rep.End;
        foreach (TextReplacement other in existing)
        {
            bool otherZero = other.Start == other.End;
            if (repZero && otherZero)
            {
                if (rep.Start == other.Start)
                {
                    return true;
                }
                continue;
            }

            if (repZero)
            {
                if (other.Start < rep.Start && rep.Start < other.End)
                {
                    return true;
                }
                continue;
            }

            if (otherZero)
            {
                if (rep.Start < other.Start && other.Start < rep.End)
                {
                    return true;
                }
                continue;
            }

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

    private static SKPoint[] ComputePaddedCropBox(IReadOnlyList<SKPoint[]> boxes, int index, int imageWidth, int imageHeight)
    {
        SKPoint[] box = boxes[index];
        SKPoint xEdge = box[1] - box[0];
        float width = Math.Max(xEdge.Length, SKPoint.Distance(box[3], box[2]));
        float height = Math.Max(SKPoint.Distance(box[0], box[3]), SKPoint.Distance(box[1], box[2]));
        if (width < 4f || height < 4f || height / width >= 1.5f || width / height <= 1.65f)
        {
            return box;
        }

        float angleDeg = MathF.Atan2(xEdge.Y, xEdge.X) * (180f / MathF.PI);
        if (MathF.Abs(angleDeg) >= 4f)
        {
            return box;
        }

        SKRect bounds = Geometry.GetBounds(box);
        float desiredPad = Math.Clamp(height * 0.24f, 3f, 6f);
        float leftPad = desiredPad;
        float rightPad = desiredPad;

        for (int j = 0; j < boxes.Count; j++)
        {
            if (j == index)
            {
                continue;
            }

            SKRect other = Geometry.GetBounds(boxes[j]);
            float overlapV = Math.Min(bounds.Bottom, other.Bottom) - Math.Max(bounds.Top, other.Top);
            float minH = Math.Max(1f, Math.Min(bounds.Height, other.Height));
            if (overlapV < minH * 0.30f)
            {
                continue;
            }

            if (other.Right <= bounds.Left + 2f)
            {
                float gap = Math.Max(0f, bounds.Left - other.Right);
                leftPad = Math.Min(leftPad, gap * 0.45f);
            }
            else if (other.Left >= bounds.Right - 2f)
            {
                float gap = Math.Max(0f, other.Left - bounds.Right);
                rightPad = Math.Min(rightPad, gap * 0.45f);
            }
        }

        if (leftPad < 0.5f && rightPad < 0.5f)
        {
            return box;
        }

        float len = Math.Max(1f, xEdge.Length);
        SKPoint dir = new(xEdge.X / len, xEdge.Y / len);

        static SKPoint ClampPoint(SKPoint p, int maxW, int maxH) =>
            new(Math.Clamp(p.X, 0f, maxW - 1), Math.Clamp(p.Y, 0f, maxH - 1));

        return
        [
            ClampPoint(new SKPoint(box[0].X - (dir.X * leftPad), box[0].Y - (dir.Y * leftPad)), imageWidth, imageHeight),
            ClampPoint(new SKPoint(box[1].X + (dir.X * rightPad), box[1].Y + (dir.Y * rightPad)), imageWidth, imageHeight),
            ClampPoint(new SKPoint(box[2].X + (dir.X * rightPad), box[2].Y + (dir.Y * rightPad)), imageWidth, imageHeight),
            ClampPoint(new SKPoint(box[3].X - (dir.X * leftPad), box[3].Y - (dir.Y * leftPad)), imageWidth, imageHeight)
        ];
    }

    private static SKPoint[] UnmapBox(SKPoint[] box, int pad, float scale, int origWidth, int origHeight)
    {
        return UnmapPoints(box, pad, scale, origWidth, origHeight);
    }

    private static SKPoint[] ExpandTrailingPunctuationOutline(
        SKPoint[] points,
        string text,
        bool isCurved,
        bool flippedReadingDirection,
        int imageWidth,
        int imageHeight)
    {
        ReadOnlySpan<char> trimmed = text.AsSpan().TrimEnd();
        if (isCurved || points.Length != 4 || trimmed.IsEmpty)
        {
            return points;
        }

        char trailingCharacter = trimmed[^1];
        bool isClosingQuote = trailingCharacter is '"' or '\u201D' or '\u00BB' or '\u300D' or '\u300F';
        bool isTrailingDash = trailingCharacter is '\u2014' or '\u2013' or '\u2015' or '-';
        if (!isClosingQuote && !isTrailingDash)
        {
            return points;
        }

        float lineWidth = (SKPoint.Distance(points[0], points[1]) + SKPoint.Distance(points[3], points[2])) * 0.5f;
        float lineHeight = (SKPoint.Distance(points[0], points[3]) + SKPoint.Distance(points[1], points[2])) * 0.5f;
        if (lineWidth < lineHeight * 1.2f)
        {
            return points;
        }

        float centerLeftX = (points[0].X + points[3].X) * 0.5f;
        float centerLeftY = (points[0].Y + points[3].Y) * 0.5f;
        float centerRightX = (points[1].X + points[2].X) * 0.5f;
        float centerRightY = (points[1].Y + points[2].Y) * 0.5f;
        float axisX = centerRightX - centerLeftX;
        float axisY = centerRightY - centerLeftY;
        float axisLength = MathF.Sqrt((axisX * axisX) + (axisY * axisY));
        if (axisLength < 1f)
        {
            return points;
        }

        // OCR boxes can trim the final quote or dash. Extend only the text-ending edge so
        // punctuation remains inside both the visible outline and the overlay mask.
        float extension = isTrailingDash
            ? Math.Clamp(lineHeight * 1.25f, 4f, 30f)
            : Math.Clamp(lineHeight * 0.15f, 2f, 6f);
        float direction = flippedReadingDirection ? -1f : 1f;
        float offsetX = axisX / axisLength * extension * direction;
        float offsetY = axisY / axisLength * extension * direction;
        SKPoint[] expanded = (SKPoint[])points.Clone();
        int idxA = flippedReadingDirection ? 0 : 1;
        int idxB = flippedReadingDirection ? 3 : 2;
        expanded[idxA] = new SKPoint(
            Math.Clamp(expanded[idxA].X + offsetX, 0f, imageWidth - 1f),
            Math.Clamp(expanded[idxA].Y + offsetY, 0f, imageHeight - 1f));
        expanded[idxB] = new SKPoint(
            Math.Clamp(expanded[idxB].X + offsetX, 0f, imageWidth - 1f),
            Math.Clamp(expanded[idxB].Y + offsetY, 0f, imageHeight - 1f));
        return expanded;
    }

    private static SKPoint[] UnmapPoints(IReadOnlyList<SKPoint> points, int pad, float scale, int origWidth, int origHeight)
    {
        SKPoint[] unmapped = new SKPoint[points.Count];
        for (int i = 0; i < points.Count; i++)
        {
            unmapped[i] = new SKPoint(
                Math.Clamp((points[i].X - pad) / scale, 0f, origWidth),
                Math.Clamp((points[i].Y - pad) / scale, 0f, origHeight));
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
