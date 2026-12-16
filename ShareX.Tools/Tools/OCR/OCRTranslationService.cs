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

using ShareX.HelpersLib;
using System.Globalization;
using System.Text.RegularExpressions;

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
