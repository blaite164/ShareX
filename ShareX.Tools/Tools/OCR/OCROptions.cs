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
using ShareX.OCR;

namespace ShareX.Tools;

public enum OCREngineType
{
    PaddleOCR,
    WindowsOCR
}

public sealed record OCRLanguageOption(string DisplayName, string LanguageTag);

public enum OCRTranslationProvider
{
    Google,
    Bing,
    Yandex,
    MyMemory,
    DeepL,
    AI
}

public enum OCRAIProvider
{
    Gemini,
    OpenAI,
    OpenRouter,
    DeepSeek,
    Zai
}

public sealed class OCROptions
{
    public OCREngineType Engine { get; set; } = OCREngineType.PaddleOCR;
    public string PaddleLanguage { get; set; } = "auto";
    public string WindowsLanguage { get; set; } = "en";
    public bool SingleLine { get; set; }
    // Puts an empty line between paragraphs, which are found from the spacing and size of the lines in the image.
    public bool SeparateParagraphs { get; set; } = true;
    public bool Silent { get; set; }
    public bool AutoCopy { get; set; }
    public bool AutoTranslate { get; set; }
    public bool OverlayTranslationOnImage { get; set; } = true;
    public OCRTranslationProvider TranslationProvider { get; set; } = OCRTranslationProvider.Google;
    public string TranslationTargetLanguage { get; set; } = "en";
    [JsonEncrypt]
    public string DeepLAPIKey { get; set; } = string.Empty;
    public string DeepLCustomURL { get; set; } = string.Empty;
    public OCRAIProvider TranslationAIProvider { get; set; } = OCRAIProvider.Gemini;
    [JsonEncrypt]
    public string OCRAIGeminiAPIKey { get; set; } = string.Empty;
    [JsonEncrypt]
    public string OCRAIOpenAIAPIKey { get; set; } = string.Empty;
    [JsonEncrypt]
    public string OCRAIOpenRouterAPIKey { get; set; } = string.Empty;
    [JsonEncrypt]
    public string OCRAIDeepSeekAPIKey { get; set; } = string.Empty;
    [JsonEncrypt]
    public string OCRAIZaiAPIKey { get; set; } = string.Empty;
    public string OCRAIGeminiModel { get; set; } = OCRTranslationService.GeminiAutoModelId;
    public string OCRAIOpenAIModel { get; set; } = "gpt-4.1-mini";
    public string OCRAIOpenRouterModel { get; set; } = "google/gemini-2.5-flash";
    public string OCRAIDeepSeekModel { get; set; } = "deepseek-chat";
    public string OCRAIZaiModel { get; set; } = "glm-4.5-flash";
    public bool ClosePreviousWindow { get; set; }
    public WindowState WindowState { get; set; } = new();
    // Width of the result panel beside the image preview; 0 uses the default.
    public double ResultPanelWidth { get; set; }
}
