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

namespace ShareX.OCR;

internal readonly record struct DetectedTextBox(
    SKPoint[] Box,
    SKBitmap? PreCropped = null,
    SKPoint[]? OutlinePoints = null,
    bool IsCurved = false);

// Finds text lines with a DB (differentiable binarization) model. The model returns a text probability for every pixel,
// and each connected area above the threshold becomes one rotated box.
internal sealed class TextDetector : IDisposable
{
    // Images are scaled up until their short side reaches this, and down until their long side fits the max.
    private const int MinSideLength = 64;
    private const int MaxSideLength = 4000;
    // The model works on sizes that are a multiple of its downsampling stride.
    private const int SizeMultiple = 32;
    private const float MinBoxSize = 3;

    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly float[] _mean;
    private readonly float[] _std;
    private readonly float _threshold;
    private readonly float _boxThreshold;
    private readonly float _unclipRatio;
    private readonly int _maxCandidates;

    public TextDetector(string modelFolder, SessionOptions sessionOptions)
    {
        string configPath = Path.Combine(modelFolder, "inference.yml");
        if (File.Exists(configPath))
        {
            ModelConfig config = ModelConfig.Load(configPath);
            _mean = config.GetFloats("mean", [0.485f, 0.456f, 0.406f]);
            _std = config.GetFloats("std", [0.229f, 0.224f, 0.225f]);
            _threshold = config.GetFloat("thresh", 0.3f);
            _boxThreshold = config.GetFloat("box_thresh", 0.6f);
            _unclipRatio = config.GetFloat("unclip_ratio", 1.5f);
            _maxCandidates = config.GetInt("max_candidates", 1000);
        }
        else
        {
            _mean = [0.485f, 0.456f, 0.406f];
            _std = [0.229f, 0.224f, 0.225f];
            _threshold = 0.3f;
            _boxThreshold = 0.5f;
            _unclipRatio = 1.5f;
            _maxCandidates = 1000;
        }

        _session = new InferenceSession(GetModelPath(modelFolder), sessionOptions);
        try
        {
            _inputName = _session.InputMetadata.Keys.First();
        }
        catch
        {
            _session.Dispose();
            throw;
        }
    }

    // Returns the boxes in source image coordinates, each as top-left, top-right, bottom-right, bottom-left.
    public List<SKPoint[]> Detect(SKImage image)
    {
        return [.. DetectWithCurves(image, null).Select(static d => d.Box)];
    }

    // Detects both standard straight/rotated boxes and unwarped crops for strongly curved text arcs.
    public List<DetectedTextBox> DetectWithCurves(SKImage image, SKBitmap? sourceBitmap)
    {
        (int inputWidth, int inputHeight) = GetInputSize(image.Width, image.Height);
        DenseTensor<float> input = new([1, 3, inputHeight, inputWidth]);

        using (SKBitmap resized = ImageTensor.Resize(image, inputWidth, inputHeight))
        {
            ImageTensor.Fill(input.Buffer.Span, 0, inputWidth, inputHeight, resized, _mean, _std);
        }

        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = _session.Run([NamedOnnxValue.CreateFromTensor(_inputName, input)]);
        Tensor<float> output = outputs.First().AsTensor<float>();
        ReadOnlySpan<int> dimensions = output.Dimensions;
        int mapHeight = dimensions[^2];
        int mapWidth = dimensions[^1];
        float[] probabilities = output is DenseTensor<float> dense ? dense.Buffer.ToArray() : output.ToArray();

        float scaleX = (float)image.Width / mapWidth;
        float scaleY = (float)image.Height / mapHeight;
        List<DetectedTextBox> boxes = [];

        try
        {
            foreach (DetectedTextBox raw in FindBoxes(probabilities, mapWidth, mapHeight, scaleX, scaleY, sourceBitmap))
            {
                SKPoint[] scaled = new SKPoint[4];

                for (int i = 0; i < 4; i++)
                {
                    scaled[i] = new SKPoint(
                        Math.Clamp(raw.Box[i].X * scaleX, 0, image.Width - 1),
                        Math.Clamp(raw.Box[i].Y * scaleY, 0, image.Height - 1));
                }

                if (SKPoint.Distance(scaled[0], scaled[1]) > MinBoxSize && SKPoint.Distance(scaled[0], scaled[3]) > MinBoxSize)
                {
                    SKPoint[]? scaledOutline = raw.OutlinePoints?.Select(point => new SKPoint(
                        Math.Clamp(point.X * scaleX, 0, image.Width - 1),
                        Math.Clamp(point.Y * scaleY, 0, image.Height - 1))).ToArray();
                    boxes.Add(new DetectedTextBox(scaled, raw.PreCropped, scaledOutline, raw.IsCurved));
                }
                else
                {
                    raw.PreCropped?.Dispose();
                }
            }

            return boxes;
        }
        catch
        {
            foreach (DetectedTextBox item in boxes)
            {
                item.PreCropped?.Dispose();
            }

            throw;
        }
    }

    private static (int Width, int Height) GetInputSize(int width, int height)
    {
        float ratio = 1f;

        if (Math.Min(width, height) < MinSideLength)
        {
            ratio = (float)MinSideLength / Math.Min(width, height);
        }

        if (Math.Max(width, height) * ratio > MaxSideLength)
        {
            ratio = (float)MaxSideLength / Math.Max(width, height);
        }

        int RoundToMultiple(float value) => Math.Max((int)Math.Round(value / SizeMultiple) * SizeMultiple, SizeMultiple);

        return (RoundToMultiple(width * ratio), RoundToMultiple(height * ratio));
    }

    private IEnumerable<DetectedTextBox> FindBoxes(
        float[] probabilities,
        int width,
        int height,
        float scaleX,
        float scaleY,
        SKBitmap? sourceBitmap)
    {
        bool[] visited = new bool[probabilities.Length];
        Stack<int> pending = new();
        int candidates = 0;

        for (int start = 0; start < probabilities.Length && candidates < _maxCandidates; start++)
        {
            if (visited[start] || probabilities[start] <= _threshold)
            {
                continue;
            }

            candidates++;
            (List<SKPoint> edgePixels, List<SKPoint> allPixels, int pixelCount, float meanProb) = CollectRegion(probabilities, visited, pending, start, width, height, _threshold);
            (SKPoint[] box, float shortSide) = Geometry.MinAreaRect(Geometry.ConvexHull(edgePixels));

            float boxArea = SKPoint.Distance(box[0], box[1]) * SKPoint.Distance(box[0], box[3]);
            float fillRatio = pixelCount / Math.Max(1f, boxArea);
            bool isCurved = sourceBitmap != null && pixelCount >= 120 && fillRatio < 0.8f && LooksLikeCurvedText(allPixels);

            if (sourceBitmap != null && pixelCount >= 120 && meanProb >= 0.60f && fillRatio < 0.56f && shortSide >= 12f)
            {
                List<SKPoint> arcPoints = BuildScaledArcPoints(allPixels, probabilities, width, scaleX, scaleY);
                SKBitmap? unwarped = TryUnwarpArcCrop(sourceBitmap, arcPoints, scaleX, scaleY, out SKPoint[]? ribbonOutline);
                if (unwarped != null)
                {
                    SKPoint[]? outline = ribbonOutline ?? BuildArcTextOutline(arcPoints, scaleX, scaleY);
                    yield return new DetectedTextBox(box, unwarped, outline, IsCurved: true);
                    continue;
                }
            }

            if (!isCurved && shortSide >= 42f && pixelCount >= 2500 &&
                TrySplitMergedComponent(probabilities, width, height, allPixels, pixelCount, shortSide, boxArea) is { } splitSubBoxes)
            {
                foreach (SKPoint[] subBox in splitSubBoxes)
                {
                    yield return new DetectedTextBox(subBox);
                }

                continue;
            }

            float boxScore = GetBoxScore(probabilities, width, height, box);
            float effectiveScore = (fillRatio >= 0.45f && boxScore >= _boxThreshold * 0.72f)
                ? Math.Max(boxScore, meanProb)
                : boxScore;

            if (shortSide >= MinBoxSize && effectiveScore >= _boxThreshold)
            {
                (SKPoint[] expanded, float expandedShortSide) = Geometry.Unclip(box, _unclipRatio);
                if (expandedShortSide >= MinBoxSize + 2)
                {
                    yield return new DetectedTextBox(expanded, IsCurved: isCurved);
                }
            }
        }
    }

    // A curved line can still be recognized from its ordinary rectangular crop when the
    // geometric unwarping cannot fit the arc. Keep that curvature metadata so translation
    // overlays can be skipped instead of being drawn across the original curved lettering.
    private static bool LooksLikeCurvedText(List<SKPoint> points)
    {
        if (points.Count < 120)
        {
            return false;
        }

        float minX = points.Min(point => point.X);
        float maxX = points.Max(point => point.X);
        float minY = points.Min(point => point.Y);
        float maxY = points.Max(point => point.Y);
        float width = maxX - minX;
        float height = maxY - minY;
        if (width < Math.Max(36f, height * 2.2f))
        {
            return false;
        }

        int binCount = Math.Clamp((int)(width / 7f), 6, 20);
        List<float>[] yBins = Enumerable.Range(0, binCount).Select(_ => new List<float>()).ToArray();
        foreach (SKPoint point in points)
        {
            int bin = Math.Clamp((int)((point.X - minX) / width * binCount), 0, binCount - 1);
            yBins[bin].Add(point.Y);
        }

        List<(float X, float CenterY, float InkHeight)> samples = [];
        for (int i = 0; i < yBins.Length; i++)
        {
            List<float> values = yBins[i];
            if (values.Count < 6)
            {
                continue;
            }

            values.Sort();
            float center = values[values.Count / 2];
            float inkHeight = values[(int)((values.Count - 1) * 0.9f)] - values[(int)((values.Count - 1) * 0.1f)];
            samples.Add((minX + ((i + 0.5f) * width / binCount), center, inkHeight));
        }

        if (samples.Count < 6)
        {
            return false;
        }

        // Smooth character-to-character changes before comparing the text band to a straight baseline.
        float[] centers = new float[samples.Count];
        for (int i = 0; i < samples.Count; i++)
        {
            float[] neighbors = samples.Skip(Math.Max(0, i - 1)).Take(Math.Min(samples.Count, i + 2) - Math.Max(0, i - 1))
                .Select(sample => sample.CenterY).Order().ToArray();
            centers[i] = neighbors[neighbors.Length / 2];
        }

        int edgeCount = Math.Max(2, samples.Count / 5);
        float startX = samples.Take(edgeCount).Average(sample => sample.X);
        float startY = centers.Take(edgeCount).Average();
        float endX = samples.TakeLast(edgeCount).Average(sample => sample.X);
        float endY = centers.TakeLast(edgeCount).Average();
        float medianInkHeight = samples.Select(sample => sample.InkHeight).Order().ElementAt(samples.Count / 2);
        float deviationThreshold = Math.Max(2f, medianInkHeight * 0.22f);
        List<float> deviations = [];
        float peakDeviation = 0f;

        for (int i = edgeCount; i < samples.Count - edgeCount; i++)
        {
            float t = (samples[i].X - startX) / Math.Max(1f, endX - startX);
            float deviation = centers[i] - (startY + ((endY - startY) * t));
            deviations.Add(deviation);
            if (Math.Abs(deviation) > peakDeviation)
            {
                peakDeviation = Math.Abs(deviation);
            }
        }

        if (deviations.Count < 3 || peakDeviation < deviationThreshold)
        {
            return false;
        }

        int deviationSign = Math.Sign(deviations.OrderByDescending(deviation => Math.Abs(deviation)).First());
        int sameSideCount = deviations.Count(deviation => Math.Abs(deviation) >= deviationThreshold && Math.Sign(deviation) == deviationSign);
        return sameSideCount >= Math.Max(2, (int)Math.Ceiling(deviations.Count * 0.45f));
    }

    private List<SKPoint> BuildScaledArcPoints(List<SKPoint> allPixels, float[] probabilities, int width, float scaleX, float scaleY)
    {
        float coreThreshold = Math.Max(_threshold, 0.45f);
        List<SKPoint> corePoints = new(allPixels.Count);
        for (int k = 0; k < allPixels.Count; k++)
        {
            int px = (int)allPixels[k].X;
            int py = (int)allPixels[k].Y;
            if (probabilities[(py * width) + px] >= coreThreshold)
            {
                corePoints.Add(new SKPoint(allPixels[k].X * scaleX, allPixels[k].Y * scaleY));
            }
        }

        if (corePoints.Count >= 60)
        {
            return corePoints;
        }

        List<SKPoint> scaledPoints = new(allPixels.Count);
        for (int k = 0; k < allPixels.Count; k++)
        {
            scaledPoints.Add(new SKPoint(allPixels[k].X * scaleX, allPixels[k].Y * scaleY));
        }

        return scaledPoints;
    }

    private static SKPoint[]? BuildArcTextOutline(List<SKPoint> sourcePoints, float scaleX, float scaleY)
    {
        if (sourcePoints.Count < 60 || scaleX <= 0f || scaleY <= 0f)
        {
            return null;
        }

        // Make a narrow ribbon around the detected glyph pixels. The detector box around an
        // arc includes the empty space under the letters; the per-column envelope follows the
        // glyph band instead, so the preview outline does not box the face or other content.
        int binSize = Math.Max(1, (int)MathF.Round(scaleX * 2f));
        List<(int Bin, float MinY, float MaxY, int Count)> columns = sourcePoints
            .GroupBy(point => (int)MathF.Floor(point.X / binSize))
            .Select(group => (Bin: group.Key, MinY: group.Min(point => point.Y), MaxY: group.Max(point => point.Y), Count: group.Count()))
            .Where(column => column.Count >= 2)
            .OrderBy(column => column.Bin)
            .ToList();
        if (columns.Count < 8)
        {
            return null;
        }

        // Smooth isolated detector specks without rounding away narrow glyphs.
        float MedianAt(int index, bool upper)
        {
            List<float> values = [];
            for (int i = Math.Max(0, index - 2); i <= Math.Min(columns.Count - 1, index + 2); i++)
            {
                values.Add(upper ? columns[i].MinY : columns[i].MaxY);
            }
            values.Sort();
            return values[values.Count / 2];
        }

        List<SKPoint> outline = new(columns.Count * 2);
        for (int i = 0; i < columns.Count; i++)
        {
            outline.Add(new SKPoint(columns[i].Bin * binSize / scaleX, MedianAt(i, true) / scaleY));
        }
        for (int i = columns.Count - 1; i >= 0; i--)
        {
            outline.Add(new SKPoint((columns[i].Bin + 1) * binSize / scaleX, MedianAt(i, false) / scaleY));
        }

        return outline.Count >= 8 ? [.. outline] : null;
    }

    private List<SKPoint[]>? TrySplitMergedComponent(
        float[] probabilities,
        int width,
        int height,
        List<SKPoint> parentPixels,
        int parentCount,
        float parentShortSide,
        float parentArea)
    {
        if (parentPixels.Count == 0 || parentArea <= 0f)
        {
            return null;
        }

        int minX = width, minY = height, maxX = -1, maxY = -1;
        bool[] inParent = new bool[width * height];
        for (int i = 0; i < parentPixels.Count; i++)
        {
            int x = (int)parentPixels[i].X;
            int y = (int)parentPixels[i].Y;
            inParent[(y * width) + x] = true;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }

        float[] subThresholds = [Math.Min(0.46f, _threshold + 0.15f), Math.Min(0.48f, _threshold + 0.25f)];
        int minSubPixels = Math.Max(180, (int)(parentCount * 0.06f));

        foreach (float subThresh in subThresholds)
        {
            if (subThresh <= _threshold + 0.02f)
            {
                continue;
            }

            bool[] subVisited = new bool[width * height];
            Stack<int> subPending = new();
            List<SKPoint[]> subBoxes = [];
            float subAreaSum = 0f;
            float maxSubShort = 0f;

            for (int y = minY; y <= maxY; y++)
            {
                int rowOffset = y * width;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = rowOffset + x;
                    if (!inParent[idx] || subVisited[idx] || probabilities[idx] <= subThresh)
                    {
                        continue;
                    }

                    (List<SKPoint> subEdge, _, int subCount, float subMean) = CollectRegion(
                        probabilities, subVisited, subPending, idx, width, height, subThresh, inParent);
                    if (subCount < minSubPixels)
                    {
                        continue;
                    }

                    (SKPoint[] subBox, float subShort) = Geometry.MinAreaRect(Geometry.ConvexHull(subEdge));
                    float subBoxScore = GetBoxScore(probabilities, width, height, subBox);
                    float subArea = SKPoint.Distance(subBox[0], subBox[1]) * SKPoint.Distance(subBox[0], subBox[3]);
                    float subFill = subCount / Math.Max(1f, subArea);
                    float subEff = (subFill >= 0.45f && subBoxScore >= _boxThreshold * 0.72f)
                        ? Math.Max(subBoxScore, subMean)
                        : subBoxScore;

                    if (subShort < MinBoxSize || subEff < _boxThreshold)
                    {
                        continue;
                    }

                    (SKPoint[] expanded, float expandedShort) = Geometry.Unclip(subBox, _unclipRatio);
                    if (expandedShort >= MinBoxSize + 2)
                    {
                        subBoxes.Add(expanded);
                        subAreaSum += subArea;
                        if (subShort > maxSubShort)
                        {
                            maxSubShort = subShort;
                        }
                    }
                }
            }

            if (subBoxes.Count >= 2 && (subAreaSum <= parentArea * 0.85f || maxSubShort <= parentShortSide * 0.72f))
            {
                return subBoxes;
            }
        }

        return null;
    }

    // Flood fills one 8-connected region of text pixels and returns its edge and full pixel sets.
    private static (List<SKPoint> EdgePixels, List<SKPoint> AllPixels, int PixelCount, float MeanProb) CollectRegion(
        float[] probabilities,
        bool[] visited,
        Stack<int> pending,
        int start,
        int width,
        int height,
        float threshold,
        bool[]? maskConstraint = null)
    {
        List<SKPoint> edgePixels = [];
        List<SKPoint> allPixels = [];
        int pixelCount = 0;
        double probSum = 0;
        visited[start] = true;
        pending.Push(start);

        bool IsText(int x, int y)
        {
            if (x < 0 || y < 0 || x >= width || y >= height)
            {
                return false;
            }

            int idx = (y * width) + x;
            return (maskConstraint == null || maskConstraint[idx]) && probabilities[idx] > threshold;
        }

        while (pending.Count > 0)
        {
            int index = pending.Pop();
            pixelCount++;
            probSum += probabilities[index];
            int x = index % width;
            int y = index / width;
            allPixels.Add(new SKPoint(x, y));

            if (!IsText(x - 1, y) || !IsText(x + 1, y) || !IsText(x, y - 1) || !IsText(x, y + 1))
            {
                edgePixels.Add(new SKPoint(x, y));
            }

            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx;
                    int ny = y + dy;

                    if ((dx != 0 || dy != 0) && IsText(nx, ny))
                    {
                        int neighbor = (ny * width) + nx;

                        if (!visited[neighbor])
                        {
                            visited[neighbor] = true;
                            pending.Push(neighbor);
                        }
                    }
                }
            }
        }

        float meanProb = pixelCount > 0 ? (float)(probSum / pixelCount) : 0f;
        return (edgePixels, allPixels, pixelCount, meanProb);
    }

    private static SKBitmap? TryUnwarpArcCrop(
        SKBitmap sourceBitmap,
        List<SKPoint> points,
        float scaleX,
        float scaleY,
        out SKPoint[]? ribbonOutline)
    {
        ribbonOutline = null;
        int n = points.Count;
        if (n < 60 || sourceBitmap.Width < 16 || sourceBitmap.Height < 16 || sourceBitmap.ColorType != SKColorType.Bgra8888)
        {
            return null;
        }

        if (!TryFitCircleKasa(points, out double cx, out double cy))
        {
            return null;
        }

        double[] dists = new double[n];
        double[] angles = new double[n];
        ComputePolar(points, cx, cy, dists, angles);

        // Iteratively refine circle center using equally-weighted angular-bin radial midpoints so uneven glyph density cannot pull the center.
        for (int iter = 0; iter < 2; iter++)
        {
            List<SKPoint> binCenters = [];
            const int refitBins = 48;
            double binWidth = (2.0 * Math.PI) / refitBins;
            for (int b = 0; b < refitBins; b++)
            {
                double a0 = -Math.PI + (b * binWidth);
                double a1 = a0 + binWidth;
                List<double> binDists = [];
                for (int i = 0; i < n; i++)
                {
                    if (angles[i] >= a0 && angles[i] < a1)
                    {
                        binDists.Add(dists[i]);
                    }
                }

                if (binDists.Count >= 8)
                {
                    binDists.Sort();
                    double binMidR = binDists[binDists.Count / 2];
                    double aMid = 0.5 * (a0 + a1);
                    binCenters.Add(new SKPoint((float)(cx + (binMidR * Math.Cos(aMid))), (float)(cy + (binMidR * Math.Sin(aMid)))));
                }
            }

            if (binCenters.Count < 6 || !TryFitCircleKasa(binCenters, out double newCx, out double newCy))
            {
                break;
            }

            double[] newDists = new double[n];
            double[] newAngles = new double[n];
            ComputePolar(points, newCx, newCy, newDists, newAngles);
            double newR = Percentile(newDists, 0.50);
            if (newR < 15.0 || newR > 2000.0)
            {
                break;
            }

            cx = newCx;
            cy = newCy;
            dists = newDists;
            angles = newAngles;
        }

        double rMid = Percentile(dists, 0.50);
        if (rMid < 15.0 || rMid > 2000.0)
        {
            return null;
        }

        double[] sortedAngles = (double[])angles.Clone();
        Array.Sort(sortedAngles);
        int maxGapIdx = 0;
        double maxGap = -1.0;
        for (int i = 0; i < n; i++)
        {
            double next = i + 1 < n ? sortedAngles[i + 1] : sortedAngles[0] + (2.0 * Math.PI);
            double gap = next - sortedAngles[i];
            if (gap > maxGap)
            {
                maxGap = gap;
                maxGapIdx = i;
            }
        }

        double aStart = sortedAngles[(maxGapIdx + 1) % n];
        double twoPi = 2.0 * Math.PI;
        double[] shifted = new double[n];
        for (int i = 0; i < n; i++)
        {
            double s = (angles[i] - aStart) % twoPi;
            if (s < 0)
            {
                s += twoPi;
            }
            shifted[i] = s;
        }

        double aLo = Percentile(shifted, 0.005);
        double aHi = Percentile(shifted, 0.995);
        double aSpan = aHi - aLo;
        double aSpanDeg = aSpan * (180.0 / Math.PI);
        if (aSpanDeg < 30.0 || aSpanDeg > 300.0)
        {
            return null;
        }

        double meanX = 0;
        double meanY = 0;
        double minX = double.MaxValue, maxX = double.MinValue;
        double minY = double.MaxValue, maxY = double.MinValue;
        for (int i = 0; i < n; i++)
        {
            double px = points[i].X;
            double py = points[i].Y;
            meanX += px;
            meanY += py;
            if (px < minX) minX = px;
            if (px > maxX) maxX = px;
            if (py < minY) minY = py;
            if (py > maxY) maxY = py;
        }
        meanX /= n;
        meanY /= n;

        // TryUnwarpArcCrop assumes a horizontal arch (top or bottom arc). Reject tall vertical
        // text columns (e.g. vertical CJK with furigana or slight skew) that are not circular seals.
        double bboxW = maxX - minX;
        double bboxH = maxY - minY;
        if (bboxH > bboxW * 1.4 && aSpanDeg < 135.0)
        {
            return null;
        }

        bool centerBelow = cy > meanY;
        int nBins = Math.Clamp((int)(aSpan * rMid / 6.0), 10, 60);
        List<double>[] radialBins = new List<double>[nBins];
        for (int i = 0; i < radialBins.Length; i++)
        {
            radialBins[i] = [];
        }
        for (int i = 0; i < n; i++)
        {
            int bin = Math.Clamp((int)((shifted[i] - aLo) / aSpan * nBins), 0, nBins - 1);
            radialBins[bin].Add(dists[i]);
        }

        List<double> binThicks = new(nBins);
        List<double> binMids = new(nBins);

        for (int k = 0; k < nBins; k++)
        {
            List<double> dk = radialBins[k];
            if (dk.Count >= 5)
            {
                dk.Sort();
                double rLo = SortedPercentile(dk, 0.05);
                double rHi = SortedPercentile(dk, 0.95);
                binThicks.Add(rHi - rLo);
                // On top arcs (centerBelow), use the outer radial band (0.85) so a connected object
                // beneath the arc (like a person's head) cannot pull the arc inward off the letters.
                // On bottom arcs, keep the true radial midpoint (0.50) so letter tops are not clipped.
                binMids.Add(centerBelow ? SortedPercentile(dk, 0.85) : 0.5 * (rLo + rHi));
            }
        }

        if (binThicks.Count < Math.Max(5, (int)(nBins * 0.55)))
        {
            return null;
        }

        binThicks.Sort();
        binMids.Sort();
        double medThick = binThicks[binThicks.Count / 2];
        rMid = binMids[binMids.Count / 2];
        double sagitta = rMid * (1.0 - Math.Cos(Math.Min(aSpan, Math.PI) * 0.5));
        if (medThick < 4.0 || medThick > rMid * 0.75 || sagitta < Math.Max(7.0, medThick * 0.40))
        {
            return null;
        }

        // On a genuine circular arc, every angular bin sits at nearly the same radius and the
        // circle fit has much lower residual than a straight line through the points.
        double midSpread = SortedPercentile(binMids, 0.90) - SortedPercentile(binMids, 0.10);
        if (midSpread > Math.Max(medThick * 0.85, sagitta * 0.55))
        {
            return null;
        }

        double circleErrSq = 0;
        double sxx = 0, syy = 0, sxy = 0;
        for (int i = 0; i < n; i++)
        {
            double dr = dists[i] - rMid;
            circleErrSq += dr * dr;
            double dx = points[i].X - meanX;
            double dy = points[i].Y - meanY;
            sxx += dx * dx;
            syy += dy * dy;
            sxy += dx * dy;
        }

        double circleRms = Math.Sqrt(circleErrSq / n);
        double trace = (sxx + syy) / n;
        double det = ((sxx * syy) - (sxy * sxy)) / ((double)n * n);
        double disc = Math.Sqrt(Math.Max(0.0, (trace * trace) - (4.0 * det)));
        double lineVar = Math.Max(0.0, 0.5 * (trace - disc));
        double lineRms = Math.Sqrt(lineVar);
        if (lineRms <= 1e-3 || circleRms >= lineRms * 0.72)
        {
            return null;
        }

        double halfH = Math.Clamp(medThick * 1.15, 10.0, Math.Min(rMid * 0.80, 180.0));
        double padA = (medThick * 0.9) / Math.Max(15.0, rMid);
        double arcLen = rMid * (aSpan + (2.0 * padA));
        int outH = Math.Clamp((int)Math.Round(2.0 * halfH * 1.5), 32, 256);
        int outW = Math.Clamp((int)Math.Round(arcLen * 1.5), 48, 2048);

        double thetaBase = centerBelow ? aStart + aLo - padA : aStart + aHi + padA;
        double thetaDelta = (centerBelow ? 1.0 : -1.0) * (aSpan + (2.0 * padA));
        double vDir = centerBelow ? -1.0 : 1.0;

        // Build a clean bent-rectangle ribbon directly from the fitted concentric arc so curved
        // text selection looks like a smooth curved box and never wraps objects beneath the arc.
        if (scaleX > 0f && scaleY > 0f)
        {
            double ribbonThick = centerBelow ? SortedPercentile(binThicks, 0.35) : medThick;
            double ribbonHalfH = Math.Clamp(ribbonThick * (centerBelow ? 0.88 : 1.05), 6.0, Math.Min(rMid * 0.75, 160.0));
            double ribbonCenterR = rMid + (ribbonThick * (centerBelow ? 0.38 : 0.16));
            double ribbonPadA = (ribbonThick * 0.35) / Math.Max(15.0, rMid);
            double ribbonBase = centerBelow ? aStart + aLo - ribbonPadA : aStart + aHi + ribbonPadA;
            double ribbonDelta = (centerBelow ? 1.0 : -1.0) * (aSpan + (2.0 * ribbonPadA));
            double outerR = ribbonCenterR + ribbonHalfH;
            double innerR = Math.Max(2.0, ribbonCenterR - ribbonHalfH);
            const int ribbonSteps = 28;
            SKPoint[] ribbon = new SKPoint[(ribbonSteps + 1) * 2];
            for (int s = 0; s <= ribbonSteps; s++)
            {
                double t = s / (double)ribbonSteps;
                double ang = ribbonBase + (t * ribbonDelta);
                double cosA = Math.Cos(ang);
                double sinA = Math.Sin(ang);
                float ox = (float)Math.Clamp(cx + (outerR * cosA), 0.0, sourceBitmap.Width - 1.0) / scaleX;
                float oy = (float)Math.Clamp(cy + (outerR * sinA), 0.0, sourceBitmap.Height - 1.0) / scaleY;
                float ix = (float)Math.Clamp(cx + (innerR * cosA), 0.0, sourceBitmap.Width - 1.0) / scaleX;
                float iy = (float)Math.Clamp(cy + (innerR * sinA), 0.0, sourceBitmap.Height - 1.0) / scaleY;
                ribbon[s] = new SKPoint(ox, oy);
                ribbon[ribbon.Length - 1 - s] = new SKPoint(ix, iy);
            }
            ribbonOutline = ribbon;
        }

        double[] colCos = new double[outW];
        double[] colSin = new double[outW];
        double wDenom = Math.Max(1, outW - 1);
        for (int ux = 0; ux < outW; ux++)
        {
            double u = ux / wDenom;
            double theta = thetaBase + (u * thetaDelta);
            colCos[ux] = Math.Cos(theta);
            colSin[ux] = Math.Sin(theta);
        }

        SKBitmap output = new(new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Opaque));
        ReadOnlySpan<byte> srcPixels = sourceBitmap.GetPixelSpan();
        Span<byte> dstPixels = output.GetPixelSpan();
        int srcW = sourceBitmap.Width;
        int srcH = sourceBitmap.Height;
        int srcStride = sourceBitmap.RowBytes;
        int dstStride = output.RowBytes;
        double hDenom = Math.Max(1, outH - 1);

        for (int vy = 0; vy < outH; vy++)
        {
            double v = -1.0 + ((2.0 * vy) / hDenom);
            double rad = rMid + (vDir * v * halfH);
            int dstRowOffset = vy * dstStride;

            for (int ux = 0; ux < outW; ux++)
            {
                double sx = Math.Clamp(cx + (rad * colCos[ux]), 0.0, srcW - 1.0);
                double sy = Math.Clamp(cy + (rad * colSin[ux]), 0.0, srcH - 1.0);

                int x0 = (int)Math.Floor(sx);
                int y0 = (int)Math.Floor(sy);
                int x1 = Math.Min(x0 + 1, srcW - 1);
                int y1 = Math.Min(y0 + 1, srcH - 1);
                double fx = sx - x0;
                double fy = sy - y0;
                double w00 = (1.0 - fx) * (1.0 - fy);
                double w10 = fx * (1.0 - fy);
                double w01 = (1.0 - fx) * fy;
                double w11 = fx * fy;

                int p00 = (y0 * srcStride) + (x0 * 4);
                int p10 = (y0 * srcStride) + (x1 * 4);
                int p01 = (y1 * srcStride) + (x0 * 4);
                int p11 = (y1 * srcStride) + (x1 * 4);
                int dIdx = dstRowOffset + (ux * 4);

                dstPixels[dIdx] = (byte)Math.Clamp(Math.Round((srcPixels[p00] * w00) + (srcPixels[p10] * w10) + (srcPixels[p01] * w01) + (srcPixels[p11] * w11)), 0, 255);
                dstPixels[dIdx + 1] = (byte)Math.Clamp(Math.Round((srcPixels[p00 + 1] * w00) + (srcPixels[p10 + 1] * w10) + (srcPixels[p01 + 1] * w01) + (srcPixels[p11 + 1] * w11)), 0, 255);
                dstPixels[dIdx + 2] = (byte)Math.Clamp(Math.Round((srcPixels[p00 + 2] * w00) + (srcPixels[p10 + 2] * w10) + (srcPixels[p01 + 2] * w01) + (srcPixels[p11 + 2] * w11)), 0, 255);
                dstPixels[dIdx + 3] = 255;
            }
        }

        return output;
    }

    private static bool TryFitCircleKasa(List<SKPoint> points, out double cx, out double cy)
    {
        cx = 0;
        cy = 0;
        int n = points.Count;
        if (n < 3)
        {
            return false;
        }

        double meanX = 0;
        double meanY = 0;
        for (int i = 0; i < n; i++)
        {
            meanX += points[i].X;
            meanY += points[i].Y;
        }
        meanX /= n;
        meanY /= n;

        // Centered Kasa algebraic circle fit avoids catastrophic cancellation at large coordinates.
        double sUU = 0, sVV = 0, sUV = 0, sUZ = 0, sVZ = 0;
        for (int i = 0; i < n; i++)
        {
            double u = points[i].X - meanX;
            double v = points[i].Y - meanY;
            double z = (u * u) + (v * v);
            sUU += u * u;
            sVV += v * v;
            sUV += u * v;
            sUZ += u * z;
            sVZ += v * z;
        }

        double det = (sUU * sVV) - (sUV * sUV);
        if (Math.Abs(det) < 1e-6)
        {
            return false;
        }

        cx = meanX + (((sVV * sUZ) - (sUV * sVZ)) / (2.0 * det));
        cy = meanY + (((sUU * sVZ) - (sUV * sUZ)) / (2.0 * det));
        return true;
    }

    private static void ComputePolar(List<SKPoint> points, double cx, double cy, double[] dists, double[] angles)
    {
        for (int i = 0; i < points.Count; i++)
        {
            double dx = points[i].X - cx;
            double dy = points[i].Y - cy;
            dists[i] = Math.Sqrt((dx * dx) + (dy * dy));
            angles[i] = Math.Atan2(dy, dx);
        }
    }

    private static double Percentile(double[] values, double q)
    {
        if (values.Length == 0)
        {
            return 0.0;
        }

        double[] copy = (double[])values.Clone();
        Array.Sort(copy);
        double pos = Math.Clamp(q, 0.0, 1.0) * (copy.Length - 1);
        int lo = (int)Math.Floor(pos);
        int hi = Math.Min(lo + 1, copy.Length - 1);
        double frac = pos - lo;
        return copy[lo] + ((copy[hi] - copy[lo]) * frac);
    }

    private static double SortedPercentile(List<double> sorted, double q)
    {
        if (sorted.Count == 0)
        {
            return 0.0;
        }

        double pos = Math.Clamp(q, 0.0, 1.0) * (sorted.Count - 1);
        int lo = (int)Math.Floor(pos);
        int hi = Math.Min(lo + 1, sorted.Count - 1);
        double frac = pos - lo;
        return sorted[lo] + ((sorted[hi] - sorted[lo]) * frac);
    }

    // The mean probability of the pixels inside the box, which filters out weak detections.
    private static float GetBoxScore(float[] probabilities, int width, int height, SKPoint[] box)
    {
        SKRect bounds = Geometry.GetBounds(box);
        int left = Math.Clamp((int)Math.Floor(bounds.Left), 0, width - 1);
        int right = Math.Clamp((int)Math.Ceiling(bounds.Right), 0, width - 1);
        int top = Math.Clamp((int)Math.Floor(bounds.Top), 0, height - 1);
        int bottom = Math.Clamp((int)Math.Ceiling(bounds.Bottom), 0, height - 1);
        double sum = 0;
        int count = 0;

        for (int y = top; y <= bottom; y++)
        {
            for (int x = left; x <= right; x++)
            {
                if (IsInside(box, x, y))
                {
                    sum += probabilities[(y * width) + x];
                    count++;
                }
            }
        }

        return count > 0 ? (float)(sum / count) : 0;
    }

    // Whether a pixel center is inside the convex box, counting pixels within half a pixel of an edge like a filled polygon does.
    private static bool IsInside(SKPoint[] box, float x, float y)
    {
        int sign = 0;

        for (int i = 0; i < 4; i++)
        {
            SKPoint a = box[i];
            SKPoint b = box[(i + 1) % 4];
            SKPoint edge = b - a;
            float length = edge.Length;

            if (length < 1e-6f)
            {
                continue;
            }

            float distance = ((edge.X * (y - a.Y)) - (edge.Y * (x - a.X))) / length;

            if (Math.Abs(distance) <= 0.5f)
            {
                continue;
            }

            int side = Math.Sign(distance);

            if (sign == 0)
            {
                sign = side;
            }
            else if (side != sign)
            {
                return false;
            }
        }

        return true;
    }

    internal static string GetModelPath(string modelFolder)
    {
        string modelPath = Path.Combine(modelFolder, "inference.onnx");

        if (!File.Exists(modelPath))
        {
            throw new FileNotFoundException("The OCR model file is missing.", modelPath);
        }

        return modelPath;
    }

    public void Dispose()
    {
        _session.Dispose();
    }
}
