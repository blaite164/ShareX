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

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace ShareX.Tools;

public sealed record OCRTranslationLanguage(string Code, string Name, string ShortName)
{
    private static readonly Dictionary<string, string> UkrainianAccusativeByCode = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = "англійську",
        ["uk"] = "українську",
        ["ru"] = "російську",
        ["pl"] = "польську",
        ["de"] = "німецьку",
        ["fr"] = "французьку",
        ["es"] = "іспанську",
        ["it"] = "італійську",
        ["pt"] = "португальську",
        ["ja"] = "японську",
        ["zh-CN"] = "китайську (спрощ.)",
        ["zh-TW"] = "китайську (трад.)",
        ["ko"] = "корейську",
        ["ar"] = "арабську",
        ["hi"] = "гінді",
        ["th"] = "тайську",
        ["tr"] = "турецьку",
        ["cs"] = "чеську",
        ["nl"] = "нідерландську",
        ["sv"] = "шведську",
        ["el"] = "грецьку",
        ["he"] = "іврит",
        ["vi"] = "в'єтнамську",
        ["id"] = "індонезійську",
        ["ro"] = "румунську",
        ["hu"] = "угорську",
        ["bg"] = "болгарську",
        ["fi"] = "фінську",
        ["da"] = "данську",
        ["no"] = "норвезьку",
        ["fa"] = "перську"
    };

    public override string ToString() => Name;

    public string GetLabelDisplayName()
    {
        string uiLang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        if (uiLang.Equals("uk", StringComparison.OrdinalIgnoreCase) &&
            UkrainianAccusativeByCode.TryGetValue(Code, out string? ukName))
        {
            return ukName;
        }

        if (uiLang.Equals("en", StringComparison.OrdinalIgnoreCase))
        {
            return ShortName;
        }

        try
        {
            string displayName = CultureInfo.GetCultureInfo(Code).DisplayName;
            return string.IsNullOrWhiteSpace(displayName) ? ShortName : displayName;
        }
        catch (CultureNotFoundException)
        {
            return ShortName;
        }
    }
}

public sealed record OCRAIProviderOption(OCRAIProvider Provider, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record OCRAIModelOption(string Id, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed record OCRTranslationRequest(
    OCRTranslationProvider Provider,
    string TargetLanguage,
    string? DeepLAPIKey,
    string? DeepLCustomURL,
    OCRAIProvider AIProvider = OCRAIProvider.Gemini,
    string? AIAPIKey = null,
    string? AIModel = null,
    AIOptions? LegacyAIOptions = null);

public static partial class OCRTranslationService
{
    public const string GeminiAutoModelId = "__auto__";

    private const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    public static IReadOnlyList<OCRAIProviderOption> SupportedAIProviders { get; } =
    [
        new(OCRAIProvider.Gemini, "Google Gemini"),
        new(OCRAIProvider.OpenAI, "OpenAI"),
        new(OCRAIProvider.OpenRouter, "OpenRouter"),
        new(OCRAIProvider.DeepSeek, "DeepSeek"),
        new(OCRAIProvider.Zai, "Z.ai (GLM)")
    ];

    public static IReadOnlyList<OCRTranslationLanguage> SupportedLanguages { get; } =
    [
        new("en", "English", "English"),
        new("uk", "Ukrainian (Українська)", "Ukrainian"),
        new("ru", "Russian (Русский)", "Russian"),
        new("pl", "Polish (Polski)", "Polish"),
        new("de", "German (Deutsch)", "German"),
        new("fr", "French (Français)", "French"),
        new("es", "Spanish (Español)", "Spanish"),
        new("it", "Italian (Italiano)", "Italian"),
        new("pt", "Portuguese (Português)", "Portuguese"),
        new("ja", "Japanese (日本語)", "Japanese"),
        new("zh-CN", "Chinese Simplified (简体中文)", "Chinese (Simplified)"),
        new("zh-TW", "Chinese Traditional (繁體中文)", "Chinese (Traditional)"),
        new("ko", "Korean (한국어)", "Korean"),
        new("ar", "Arabic (العربية)", "Arabic"),
        new("hi", "Hindi (हिन्दी)", "Hindi"),
        new("th", "Thai (ไทย)", "Thai"),
        new("tr", "Turkish (Türkçe)", "Turkish"),
        new("cs", "Czech (Čeština)", "Czech"),
        new("nl", "Dutch (Nederlands)", "Dutch"),
        new("sv", "Swedish (Svenska)", "Swedish"),
        new("el", "Greek (Ελληνικά)", "Greek"),
        new("he", "Hebrew (עברית)", "Hebrew"),
        new("vi", "Vietnamese (Tiếng Việt)", "Vietnamese"),
        new("id", "Indonesian (Bahasa Indonesia)", "Indonesian"),
        new("ro", "Romanian (Română)", "Romanian"),
        new("hu", "Hungarian (Magyar)", "Hungarian"),
        new("bg", "Bulgarian (Български)", "Bulgarian"),
        new("fi", "Finnish (Suomi)", "Finnish"),
        new("da", "Danish (Dansk)", "Danish"),
        new("no", "Norwegian (Norsk)", "Norwegian"),
        new("fa", "Persian (فارسی)", "Persian")
    ];

    [GeneratedRegex(@"^bearer\s+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerPrefixRegex();

    public static OCRTranslationLanguage ResolveLanguage(string? code)
    {
        if (!string.IsNullOrWhiteSpace(code))
        {
            foreach (OCRTranslationLanguage lang in SupportedLanguages)
            {
                if (string.Equals(lang.Code, code, StringComparison.OrdinalIgnoreCase))
                {
                    return lang;
                }
            }
        }

        return SupportedLanguages[0];
    }

    public static async Task<IReadOnlyList<string>> TranslateBatchAsync(
        IReadOnlyList<string> segments,
        OCRTranslationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(request);

        string[] output = new string[segments.Count];
        List<int> activeIndices = [];
        List<string> activeTexts = [];

        for (int i = 0; i < segments.Count; i++)
        {
            string segment = segments[i] ?? string.Empty;
            if (string.IsNullOrWhiteSpace(segment))
            {
                output[i] = segment;
            }
            else
            {
                activeIndices.Add(i);
                activeTexts.Add(segment);
            }
        }

        if (activeTexts.Count == 0)
        {
            return output;
        }

        IReadOnlyList<string> translated = request.Provider switch
        {
            OCRTranslationProvider.Google => await TranslateGoogleBatchAsync(activeTexts, request.TargetLanguage, cancellationToken),
            OCRTranslationProvider.Bing => await TranslateBingBatchAsync(activeTexts, request.TargetLanguage, cancellationToken),
            OCRTranslationProvider.Yandex => await TranslateYandexBatchAsync(activeTexts, request.TargetLanguage, cancellationToken),
            OCRTranslationProvider.MyMemory => await TranslateMyMemoryBatchAsync(activeTexts, request.TargetLanguage, cancellationToken),
            OCRTranslationProvider.DeepL => await TranslateDeepLBatchAsync(activeTexts, request, cancellationToken),
            OCRTranslationProvider.AI => await TranslateAIBatchAsync(activeTexts, request, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(request))
        };

        for (int i = 0; i < activeIndices.Count; i++)
        {
            string translatedText = i < translated.Count ? translated[i] : activeTexts[i];
            output[activeIndices[i]] = PreserveStraightDoubleQuotes(activeTexts[i], translatedText);
        }

        return output;
    }

    public static string FormatTranslationError(Exception exception, OCRTranslationRequest request)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(request);

        string providerTitle = GetTranslationProviderTitle(request);

        if (exception is HttpRequestException httpException)
        {
            if (httpException.StatusCode is HttpStatusCode statusCode)
            {
                return FormatProviderStatusError(providerTitle, (int)statusCode);
            }

            return string.Format(Localization.Strings.OCRWindow_TranslationError_ServiceUnavailable, providerTitle);
        }

        if (exception is TimeoutException or TaskCanceledException)
        {
            return string.Format(Localization.Strings.OCRWindow_TranslationError_ServiceUnavailable, providerTitle);
        }

        if (exception is JsonException)
        {
            return string.Format(Localization.Strings.OCRWindow_Provider_unexpected_response, providerTitle);
        }

        // Provider-specific validation and response errors are already localized at their source.
        return exception.Message;
    }

    private static string GetTranslationProviderTitle(OCRTranslationRequest request)
    {
        if (request.Provider == OCRTranslationProvider.AI)
        {
            return GetAIProviderDisplayName(request.AIProvider);
        }

        return request.Provider switch
        {
            OCRTranslationProvider.Google => "Google Translate",
            OCRTranslationProvider.Bing => "Bing Translator",
            OCRTranslationProvider.Yandex => "Yandex Translate",
            OCRTranslationProvider.MyMemory => "MyMemory",
            OCRTranslationProvider.DeepL => "DeepL",
            _ => "Translation provider"
        };
    }

    private static string FormatProviderStatusError(string providerTitle, int statusCode, string? providerDetail = null)
    {
        string message = statusCode switch
        {
            402 or 456 => string.Format(Localization.Strings.OCRWindow_TranslationError_QuotaExceeded, providerTitle),
            429 => string.Format(Localization.Strings.OCRWindow_TranslationError_RateLimited, providerTitle),
            400 or 401 or 403 or 404 or 409 or 413 or 414 or 422 => string.Format(Localization.Strings.OCRWindow_TranslationError_RequestRejected, providerTitle),
            408 or >= 500 => string.Format(Localization.Strings.OCRWindow_TranslationError_ServiceUnavailable, providerTitle),
            _ => string.Format(Localization.Strings.OCRWindow_Provider_unexpected_response, providerTitle)
        };

        string detail = (providerDetail ?? string.Empty).Trim();
        if (detail.Length > 220)
        {
            detail = detail[..220] + "…";
        }

        return string.IsNullOrWhiteSpace(detail) ? message : $"{message}\n\n{detail}";
    }

    // Keep paragraph lines together for context. Multi-column rows use protected cell boundaries
    // so the contextual translation can be restored to the original boxes without guessing by width.
    public static async Task<IReadOnlyList<string>> TranslateContextualBatchAsync(
        IReadOnlyList<string> segments,
        IReadOnlyList<bool> startsParagraph,
        IReadOnlyList<float> layoutWeights,
        IReadOnlyList<bool> sameVisualRowAsPrevious,
        IReadOnlyList<bool> isMultiColumnRow,
        OCRTranslationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(startsParagraph);
        ArgumentNullException.ThrowIfNull(layoutWeights);
        ArgumentNullException.ThrowIfNull(sameVisualRowAsPrevious);
        ArgumentNullException.ThrowIfNull(isMultiColumnRow);
        ArgumentNullException.ThrowIfNull(request);

        if (startsParagraph.Count != segments.Count || layoutWeights.Count != segments.Count ||
            sameVisualRowAsPrevious.Count != segments.Count || isMultiColumnRow.Count != segments.Count)
        {
            throw new ArgumentException("OCR segment metadata must match the segment count.");
        }

        if (segments.Count == 0)
        {
            return [];
        }

        string[] output = new string[segments.Count];
        List<string> translationUnits = [];
        List<(int Start, int Count, string[]? Markers)> groups = [];

        for (int index = 0; index < segments.Count;)
        {
            if (string.IsNullOrWhiteSpace(segments[index]))
            {
                output[index] = segments[index];
                index++;
                continue;
            }

            int start = index++;
            if (isMultiColumnRow[start])
            {
                int end = index;
                while (end < segments.Count && isMultiColumnRow[end] && sameVisualRowAsPrevious[end])
                {
                    end++;
                }

                int rowSegmentCount = end - start;
                // Google natively translates each `&q=` entry independently inside one batch request,
                // so wrapping table cells in boundary markers only bloats the URL, causes marker drops,
                // and triggers slow retry waves. MyMemory also has a 500-byte per-query limit.
                bool useMarkers = rowSegmentCount > 1 && request.Provider != OCRTranslationProvider.Google;
                string[]? markers = useMarkers ? CreateSegmentMarkers(rowSegmentCount) : null;
                string rowText = markers == null ? segments[start] : JoinMarkedSegments(segments, start, rowSegmentCount, markers);

                if (markers != null && request.Provider == OCRTranslationProvider.MyMemory &&
                    Encoding.UTF8.GetByteCount(rowText) > MyMemoryMaxQueryBytes)
                {
                    markers = null;
                }

                if (markers == null)
                {
                    for (int cell = start; cell < end; cell++)
                    {
                        translationUnits.Add(segments[cell]);
                        groups.Add((cell, 1, null));
                    }
                }
                else
                {
                    translationUnits.Add(rowText);
                    groups.Add((start, rowSegmentCount, markers));
                }

                index = end;
                continue;
            }

            while (index < segments.Count &&
                   !startsParagraph[index] &&
                   !isMultiColumnRow[index] &&
                   !string.IsNullOrWhiteSpace(segments[index]))
            {
                index++;
            }

            int count = index - start;
            translationUnits.Add(JoinSegmentsForContext(segments, start, count));
            groups.Add((start, count, null));
        }

        if (translationUnits.Count == 0)
        {
            return output;
        }

        IReadOnlyList<string> translatedUnits = await TranslateBatchAsync(translationUnits, request, cancellationToken);
        List<(int Start, int Count)> retryGroups = [];

        for (int groupIndex = 0; groupIndex < groups.Count; groupIndex++)
        {
            (int start, int count, string[]? markers) = groups[groupIndex];
            string translated = groupIndex < translatedUnits.Count ? translatedUnits[groupIndex] : translationUnits[groupIndex];

            if (markers != null)
            {
                if (TrySplitMarkedSegments(translated, markers, out string[] translatedCells))
                {
                    Array.Copy(translatedCells, 0, output, start, count);
                    continue;
                }

                // Defer failed marker groups so they are retried together in one batch call.
                retryGroups.Add((start, count));
                continue;
            }

            if (count == 1)
            {
                output[start] = translated;
                continue;
            }

            float[] weights = new float[count];
            for (int i = 0; i < count; i++)
            {
                float width = layoutWeights[start + i];
                weights[i] = float.IsFinite(width) ? Math.Max(1f, width) : Math.Max(1, segments[start + i].Length);
            }

            string[] translatedSegments = SplitTranslationByLayout(translated, weights);
            Array.Copy(translatedSegments, 0, output, start, count);
        }

        if (retryGroups.Count > 0)
        {
            List<string> retryTexts = [];
            foreach ((int start, int count) in retryGroups)
            {
                for (int cell = start; cell < start + count; cell++)
                {
                    retryTexts.Add(segments[cell]);
                }
            }

            IReadOnlyList<string> retryTranslations = await TranslateBatchAsync(retryTexts, request, cancellationToken);
            int cursor = 0;
            foreach ((int start, int count) in retryGroups)
            {
                for (int cell = 0; cell < count; cell++)
                {
                    output[start + cell] = cursor < retryTranslations.Count
                        ? retryTranslations[cursor]
                        : retryTexts[cursor];
                    cursor++;
                }
            }
        }

        return output;
    }

    private static string[] CreateSegmentMarkers(int segmentCount)
    {
        string requestId = Guid.NewGuid().ToString("N");
        string[] markers = new string[segmentCount + 1];
        for (int i = 0; i < markers.Length; i++)
        {
            markers[i] = $"QZX{requestId}X{i:X}XZQ";
        }
        return markers;
    }

    private static string JoinMarkedSegments(IReadOnlyList<string> segments, int start, int count, IReadOnlyList<string> markers)
    {
        StringBuilder joined = new();
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                joined.Append(' ');
            }

            joined.Append(markers[i]).Append(' ')
                .Append(segments[start + i].Trim()).Append(' ');
        }

        joined.Append(markers[count]);
        return joined.ToString();
    }

    private static bool TrySplitMarkedSegments(string translated, IReadOnlyList<string> markers, out string[] segments)
    {
        segments = new string[markers.Count - 1];
        int[] markerPositions = new int[markers.Count];
        for (int i = 0; i < markers.Count; i++)
        {
            int position = translated.IndexOf(markers[i], StringComparison.OrdinalIgnoreCase);
            if (position < 0 || translated.IndexOf(markers[i], position + markers[i].Length, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            markerPositions[i] = position;
        }

        int firstMarker = markerPositions[0];
        if (!string.IsNullOrWhiteSpace(translated[..firstMarker]))
        {
            return false;
        }

        for (int i = 0; i < segments.Length; i++)
        {
            int currentMarkerEnd = markerPositions[i] + markers[i].Length;
            int nextMarker = markerPositions[i + 1];
            if (nextMarker <= currentMarkerEnd)
            {
                return false;
            }

            string segment = translated[currentMarkerEnd..nextMarker].Trim();
            if (segment.Length == 0)
            {
                return false;
            }

            segments[i] = segment;
        }

        int cursor = markerPositions[^1] + markers[^1].Length;
        return string.IsNullOrWhiteSpace(translated[cursor..]);
    }

    private static string JoinSegmentsForContext(IReadOnlyList<string> segments, int start, int count)
    {
        StringBuilder joined = new();
        Rune lastRune = Rune.ReplacementChar;
        for (int i = start; i < start + count; i++)
        {
            string segment = segments[i].Trim();
            if (segment.Length == 0)
            {
                continue;
            }

            Rune firstRune = GetFirstRune(segment);
            if (joined.Length > 0 && !IsCjkOrFullwidth(lastRune) && !IsCjkOrFullwidth(firstRune))
            {
                joined.Append(' ');
            }

            joined.Append(segment);
            lastRune = GetLastRune(segment);
        }

        return joined.ToString();
    }

    private static Rune GetFirstRune(string text)
    {
        foreach (Rune rune in text.EnumerateRunes())
        {
            return rune;
        }

        return Rune.ReplacementChar;
    }

    private static Rune GetLastRune(string text)
    {
        Rune last = Rune.ReplacementChar;
        foreach (Rune rune in text.EnumerateRunes())
        {
            last = rune;
        }

        return last;
    }

    private static bool IsCjkOrFullwidth(Rune rune) =>
        rune.Value is (>= 0x3000 and <= 0x30FF) or (>= 0x3400 and <= 0x4DBF) or (>= 0x4E00 and <= 0x9FFF)
            or (>= 0xAC00 and <= 0xD7AF) or (>= 0xF900 and <= 0xFAFF) or (>= 0xFE30 and <= 0xFE4F)
            or (>= 0xFF00 and <= 0xFFEF) or (>= 0x20000 and <= 0x323AF);

    private static string[] SplitTranslationByLayout(string translated, IReadOnlyList<float> layoutWeights)
    {
        string[] output = new string[layoutWeights.Count];
        Array.Fill(output, string.Empty);
        string normalized = Regex.Replace(translated.Trim(), @"\s+", " ");
        if (normalized.Length == 0)
        {
            return output;
        }

        bool hasWordSeparators = normalized.Contains(' ');
        string tokenSeparator = hasWordSeparators ? " " : string.Empty;
        List<string> tokens = hasWordSeparators
            ? normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList()
            : GetTextElements(normalized);

        if (tokens.Count < layoutWeights.Count)
        {
            int widestIndex = 0;
            for (int i = 1; i < layoutWeights.Count; i++)
            {
                if (layoutWeights[i] > layoutWeights[widestIndex])
                {
                    widestIndex = i;
                }
            }

            output[widestIndex] = normalized;
            return output;
        }

        double[] tokenWidths = tokens.Select(GetTokenWidth).ToArray();
        double[] cumulativeTokenWidths = new double[tokenWidths.Length + 1];
        for (int i = 0; i < tokenWidths.Length; i++)
        {
            cumulativeTokenWidths[i + 1] = cumulativeTokenWidths[i] + tokenWidths[i];
        }

        double totalLayoutWeight = layoutWeights.Sum(weight => Math.Max(1f, weight));
        double totalTokenWidth = cumulativeTokenWidths[^1];
        double cumulativeLayoutWeight = 0;
        int firstToken = 0;

        for (int segmentIndex = 0; segmentIndex < layoutWeights.Count - 1; segmentIndex++)
        {
            cumulativeLayoutWeight += Math.Max(1f, layoutWeights[segmentIndex]);
            double targetWidth = totalTokenWidth * cumulativeLayoutWeight / totalLayoutWeight;
            int minEnd = firstToken + 1;
            int maxEnd = tokens.Count - (layoutWeights.Count - segmentIndex - 1);
            int bestEnd = minEnd;
            double bestDifference = double.MaxValue;

            for (int end = minEnd; end <= maxEnd; end++)
            {
                double difference = Math.Abs(cumulativeTokenWidths[end] - targetWidth);
                if (difference < bestDifference)
                {
                    bestDifference = difference;
                    bestEnd = end;
                }
            }

            output[segmentIndex] = string.Join(tokenSeparator, tokens.Skip(firstToken).Take(bestEnd - firstToken));
            firstToken = bestEnd;
        }

        output[^1] = string.Join(tokenSeparator, tokens.Skip(firstToken));
        return output;
    }

    private static List<string> GetTextElements(string text)
    {
        List<string> elements = [];
        TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            elements.Add((string)enumerator.Current!);
        }

        return elements;
    }

    private static double GetTokenWidth(string token) =>
        Math.Max(1, token.EnumerateRunes().Count(rune => !Rune.IsWhiteSpace(rune)));

    private static string PreserveStraightDoubleQuotes(string source, string translated)
    {
        if (!source.Contains('"') || string.IsNullOrEmpty(translated))
        {
            return translated;
        }

        return translated
            .Replace('“', '"')
            .Replace('”', '"')
            .Replace('„', '"')
            .Replace('‟', '"')
            .Replace('«', '"')
            .Replace('»', '"')
            .Replace('〝', '"')
            .Replace('〞', '"')
            .Replace('〟', '"')
            .Replace('「', '"')
            .Replace('」', '"')
            .Replace('『', '"')
            .Replace('』', '"')
            .Replace('＂', '"');
    }

    private static bool ContainsAny(string text, params string[] needles)
    {
        foreach (string needle in needles)
        {
            if (text.Contains(needle, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string CleanAPIKey(string? raw)
    {
        string trimmed = (raw ?? string.Empty).Trim().Trim('"', '\'');
        return BearerPrefixRegex().Replace(trimmed, string.Empty).Trim();
    }
}
