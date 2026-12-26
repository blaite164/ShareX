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
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;
using System.Text;

namespace ShareX.OCR;

internal readonly record struct RecognizedLine(string Text, float Score, (int Start, int End)[] Spans, float ActiveSteps);

// Reads the text of line images with a CTC model. Each line is scaled to the model height and the model returns
// character probabilities/logits for every horizontal step.
internal sealed class TextRecognizer : IDisposable
{
    private const int BatchSize = 12;
    private const int MaxInputWidth = 3200;
    // Lines this much taller than wide are vertical text and are turned to read left to right.
    private const float VerticalTextRatio = 1.5f;
    private static readonly float[] Mean = [0.5f, 0.5f, 0.5f];
    private static readonly float[] Std = [0.5f, 0.5f, 0.5f];

    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly int _inputHeight;
    private readonly int _minInputWidth;
    private readonly int _dictionaryCount;
    // Index 0 is the CTC blank, followed by the dictionary and a trailing space.
    private readonly string[] _characters;

    public TextRecognizer(string modelFolder, SessionOptions sessionOptions)
    {
        string ymlPath = Path.Combine(modelFolder, "inference.yml");
        string dictPath = Path.Combine(modelFolder, "dict.txt");

        List<string> dictionary;
        int? configHeight = null;
        int? configMinWidth = null;

        if (File.Exists(ymlPath))
        {
            ModelConfig config = ModelConfig.Load(ymlPath);
            dictionary = config.GetList("character_dict");
            List<string> imageShape = config.GetList("image_shape");

            if (imageShape.Count == 3)
            {
                if (int.TryParse(imageShape[1], out int parsedHeight) && parsedHeight > 0)
                {
                    configHeight = parsedHeight;
                }

                if (int.TryParse(imageShape[2], out int parsedWidth) && parsedWidth > 0)
                {
                    configMinWidth = parsedWidth;
                }
            }
        }
        else if (File.Exists(dictPath))
        {
            dictionary = [.. File.ReadLines(dictPath, Encoding.UTF8)
                .Select(line => line.TrimEnd('\r', '\n'))
                .Where(line => line.Length > 0)];
        }
        else
        {
            throw new FileNotFoundException("The OCR recognition model dictionary file is missing.", ymlPath);
        }

        if (dictionary.Count == 0)
        {
            throw new InvalidDataException("The OCR recognition model configuration has no character dictionary.");
        }

        _dictionaryCount = dictionary.Count;
        _characters = [string.Empty, .. dictionary, " "];

        _session = new InferenceSession(TextDetector.GetModelPath(modelFolder), sessionOptions);
        try
        {
            _inputName = _session.InputMetadata.Keys.First();

            int[] inputDimensions = _session.InputMetadata[_inputName].Dimensions;
            int modelHeight = inputDimensions.Length >= 3 && inputDimensions[2] > 0 ? inputDimensions[2] : 48;

            _inputHeight = configHeight ?? modelHeight;
            _minInputWidth = configMinWidth ?? 32;
        }
        catch
        {
            _session.Dispose();
            throw;
        }
    }

    internal static bool HasModelFiles(string modelFolder)
    {
        return File.Exists(Path.Combine(modelFolder, "inference.onnx")) &&
            (File.Exists(Path.Combine(modelFolder, "inference.yml")) || File.Exists(Path.Combine(modelFolder, "dict.txt")));
    }

    internal static SKBitmap CropBox(SKImage image, SKPoint[] box, out bool isRotatedOrVertical, out float angleDeg)
    {
        float width = Math.Max(SKPoint.Distance(box[0], box[1]), SKPoint.Distance(box[3], box[2]));
        float height = Math.Max(SKPoint.Distance(box[0], box[3]), SKPoint.Distance(box[1], box[2]));
        width = Math.Max(width, 1f);
        height = Math.Max(height, 1f);

        SKPoint origin;
        SKPoint xEdge;
        SKPoint yEdge;
        float lineWidth;
        float lineHeight;

        if (height / width >= VerticalTextRatio)
        {
            // Turned a quarter counter-clockwise: the top-right corner becomes the origin and the right edge the x axis.
            origin = box[1];
            xEdge = box[2] - box[1];
            yEdge = box[0] - box[1];
            lineWidth = height;
            lineHeight = width;
            angleDeg = MathF.Atan2(xEdge.Y, xEdge.X) * (180f / MathF.PI);
            isRotatedOrVertical = true;
        }
        else
        {
            origin = box[0];
            xEdge = box[1] - box[0];
            yEdge = box[3] - box[0];
            lineWidth = width;
            lineHeight = height;
            angleDeg = MathF.Atan2(xEdge.Y, xEdge.X) * (180f / MathF.PI);

            // Geometry.OrderBox orders corners by X, so a vertical column tilted slightly clockwise
            // (+2..+30 deg) has box[0] at bottom-left and box[1] at top-left, making xEdge point
            // upward (-90..-60 deg). Orient it top-to-bottom so vertical CJK reads upright; genuine
            // upward-reading rotated Latin/Cyrillic text is still handled by TryFlippedRotated.
            if (angleDeg < -60f && lineWidth >= lineHeight * VerticalTextRatio)
            {
                origin = box[2];
                xEdge = box[3] - box[2];
                yEdge = box[1] - box[2];
                angleDeg = MathF.Atan2(xEdge.Y, xEdge.X) * (180f / MathF.PI);
            }

            isRotatedOrVertical = MathF.Abs(angleDeg) >= 4f;
        }

        int cropHeight = Math.Clamp((int)MathF.Ceiling(lineHeight), 12, 128);
        int cropWidth = Math.Clamp((int)MathF.Ceiling(cropHeight * (lineWidth / lineHeight)), 8, MaxInputWidth);
        return ImageTensor.Crop(image, origin, xEdge, yEdge, cropWidth, cropHeight);
    }

    internal RecognizedLine[] RecognizeCrops(IReadOnlyList<SKBitmap> crops)
    {
        RecognizedLine[] results = new RecognizedLine[crops.Count];
        if (crops.Count == 0)
        {
            return results;
        }

        // Lines of similar aspect ratio are batched together so short boxes (e.g. icons) are not padded to wide-line widths.
        int[] order = [.. Enumerable.Range(0, crops.Count).OrderBy(i => GetAspectRatio(crops[i]))];

        int batchStart = 0;
        while (batchStart < order.Length)
        {
            float baseAspect = GetAspectRatio(crops[order[batchStart]]);
            float maxBatchAspect = Math.Max(baseAspect * 1.8f, baseAspect + 1.5f);
            int batchEnd = batchStart + 1;

            while (batchEnd < order.Length &&
                   batchEnd - batchStart < BatchSize &&
                   GetAspectRatio(crops[order[batchEnd]]) <= maxBatchAspect)
            {
                batchEnd++;
            }

            int[] batch = order[batchStart..batchEnd];
            RecognizeCropBatch(crops, batch, results);
            batchStart = batchEnd;
        }

        return results;
    }

    private void RecognizeCropBatch(IReadOnlyList<SKBitmap> crops, int[] batch, RecognizedLine[] results)
    {
        float maxAspectRatio = batch.Max(i => GetAspectRatio(crops[i]));
        int inputWidth = Math.Clamp((int)Math.Ceiling(_inputHeight * maxAspectRatio), _minInputWidth, MaxInputWidth);
        DenseTensor<float> input = new([batch.Length, 3, _inputHeight, inputWidth]);
        int[] cropWidths = new int[batch.Length];

        for (int i = 0; i < batch.Length; i++)
        {
            SKBitmap crop = crops[batch[i]];
            int width = Math.Clamp((int)Math.Ceiling(_inputHeight * GetAspectRatio(crop)), 1, inputWidth);
            cropWidths[i] = width;

            using SKBitmap resized = ImageTensor.Resize(crop, width, _inputHeight);
            ImageTensor.Fill(input.Buffer.Span, i, inputWidth, _inputHeight, resized, Mean, Std);
        }

        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = _session.Run([NamedOnnxValue.CreateFromTensor(_inputName, input)]);
        Tensor<float> output = outputs.First().AsTensor<float>();
        int steps = output.Dimensions[1];
        int classes = output.Dimensions[2];
        ReadOnlySpan<float> rawOutput = output is DenseTensor<float> dense ? dense.Buffer.Span : output.ToArray();

        for (int i = 0; i < batch.Length; i++)
        {
            float activeSteps = Math.Max(1f, steps * ((float)cropWidths[i] / inputWidth));
            results[batch[i]] = DecodeWithSpans(rawOutput.Slice(i * steps * classes, steps * classes), steps, classes, activeSteps);
        }
    }

    private static float GetAspectRatio(SKBitmap crop)
    {
        return (float)Math.Max(1, crop.Width) / Math.Max(1, crop.Height);
    }

    // Greedy CTC decoding with softmax fallback, exact step spans, and leading/trailing space trimming.
    private RecognizedLine DecodeWithSpans(ReadOnlySpan<float> logits, int steps, int classes, float activeSteps)
    {
        if (steps <= 0 || classes <= 1)
        {
            return new RecognizedLine(string.Empty, 0f, [], activeSteps);
        }

        List<string> tokens = [];
        List<float> scores = [];
        List<(int Start, int End)> spans = [];
        int previous = -1;

        for (int step = 0; step < steps; step++)
        {
            ReadOnlySpan<float> stepValues = logits.Slice(step * classes, classes);
            (int best, float bestProb) = ArgMaxWithProbability(stepValues);

            if (best > 0 && best != previous)
            {
                string ch = ResolveCharacter(best, classes);
                if (ch.Length > 0)
                {
                    tokens.Add(ch);
                    scores.Add(bestProb);
                    spans.Add((step, step + 1));
                }
            }
            else if (best > 0 && best == previous && spans.Count > 0)
            {
                (int s, _) = spans[^1];
                spans[^1] = (s, step + 1);
            }

            previous = best;
        }

        if (tokens.Count == 0)
        {
            return new RecognizedLine(string.Empty, 0f, [], activeSteps);
        }

        int leftTrim = 0;
        while (leftTrim < tokens.Count && string.IsNullOrWhiteSpace(tokens[leftTrim]))
        {
            leftTrim++;
        }

        int rightTrim = tokens.Count;
        while (rightTrim > leftTrim && string.IsNullOrWhiteSpace(tokens[rightTrim - 1]))
        {
            rightTrim--;
        }

        if (leftTrim >= rightTrim)
        {
            return new RecognizedLine(string.Empty, 0f, [], activeSteps);
        }

        StringBuilder text = new(rightTrim - leftTrim);
        float scoreSum = 0f;
        int trimmedCount = rightTrim - leftTrim;
        (int Start, int End)[] trimmedSpans = new (int Start, int End)[trimmedCount];

        for (int i = leftTrim; i < rightTrim; i++)
        {
            text.Append(tokens[i]);
            scoreSum += scores[i];
            trimmedSpans[i - leftTrim] = spans[i];
        }

        return new RecognizedLine(text.ToString(), scoreSum / trimmedCount, trimmedSpans, activeSteps);
    }

    private static (int Index, float Probability) ArgMaxWithProbability(ReadOnlySpan<float> values)
    {
        int best = 0;
        float maxVal = values[0];
        bool looksLikeProbabilities = maxVal >= 0f && maxVal <= 1.001f;
        float sum = maxVal;

        for (int c = 1; c < values.Length; c++)
        {
            float v = values[c];
            if (v > maxVal)
            {
                maxVal = v;
                best = c;
            }

            if (looksLikeProbabilities)
            {
                if (v < 0f || v > 1.001f)
                {
                    looksLikeProbabilities = false;
                }
                else
                {
                    sum += v;
                }
            }
        }

        if (looksLikeProbabilities && MathF.Abs(sum - 1f) <= 0.05f)
        {
            return (best, maxVal);
        }

        double expSum = 0d;
        for (int c = 0; c < values.Length; c++)
        {
            expSum += Math.Exp(values[c] - maxVal);
        }

        float prob = expSum > 0d ? (float)(1d / expSum) : 0f;
        return (best, prob);
    }

    private string ResolveCharacter(int index, int classes)
    {
        if (index <= _dictionaryCount && index < _characters.Length)
        {
            return _characters[index];
        }

        if (index == classes - 1 && classes >= _dictionaryCount + 2)
        {
            return " ";
        }

        return string.Empty;
    }

    public void Dispose()
    {
        _session.Dispose();
    }
}
