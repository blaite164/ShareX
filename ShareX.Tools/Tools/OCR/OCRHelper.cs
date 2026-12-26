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
using SkiaSharp;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using Bitmap = SkiaSharp.SKBitmap;
using ImageFormat = SkiaSharp.SKEncodedImageFormat;

namespace ShareX.Tools;

public static class OCRHelper
{
    private const string SupportedWindowsVersion = "10.0.18362.0";
    private const int SmallImageHeight = 64;
    private const int ImagePadding = 24;

    public static readonly OCRLanguageOption[] AvailablePaddleLanguages =
    [
        new("Auto (All languages)", "auto"),
        new("Arabic (العربية)", "ar"),
        new("Belarusian (Беларуская)", "be"),
        new("Bulgarian (Български)", "bg"),
        new("Chinese (中文)", "zh"),
        new("Croatian (Hrvatski)", "hr"),
        new("Czech (Čeština)", "cs"),
        new("Danish (Dansk)", "da"),
        new("Dutch (Nederlands)", "nl"),
        new("English", "en"),
        new("Estonian (Eesti)", "et"),
        new("Finnish (Suomi)", "fi"),
        new("French (Français)", "fr"),
        new("German (Deutsch)", "de"),
        new("Greek (Ελληνικά)", "el"),
        new("Hindi (हिन्दी)", "hi"),
        new("Hungarian (Magyar)", "hu"),
        new("Indonesian (Bahasa Indonesia)", "id"),
        new("Italian (Italiano)", "it"),
        new("Japanese (日本語)", "ja"),
        new("Korean (한국어)", "ko"),
        new("Latvian (Latviešu)", "lv"),
        new("Lithuanian (Lietuvių)", "lt"),
        new("Marathi (मराठी)", "mr"),
        new("Nepali (नेपाली)", "ne"),
        new("Norwegian (Norsk)", "no"),
        new("Persian (فارسی)", "fa"),
        new("Polish (Polski)", "pl"),
        new("Portuguese (Português)", "pt"),
        new("Romanian (Română)", "ro"),
        new("Russian (Русский)", "ru"),
        new("Slovak (Slovenčina)", "sk"),
        new("Spanish (Español)", "es"),
        new("Swedish (Svenska)", "sv"),
        new("Thai (ไทย)", "th"),
        new("Turkish (Türkçe)", "tr"),
        new("Ukrainian (Українська)", "uk"),
        new("Urdu (اردو)", "ur"),
        new("Vietnamese (Tiếng Việt)", "vi")
    ];

    public static OCRScriptMode ResolvePaddleScriptMode(string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            return OCRScriptMode.Auto;
        }

        string norm = languageCode.Trim().Split('-', '_')[0].ToLowerInvariant();
        return norm switch
        {
            "auto" => OCRScriptMode.Auto,
            "zh" or "ja" or "cjk" => OCRScriptMode.Cjk,
            "uk" or "ru" or "be" or "bg" or "eastslavic" => OCRScriptMode.EastSlavic,
            "ar" or "fa" or "ur" or "ps" or "arabic" => OCRScriptMode.Arabic,
            "ko" or "korean" => OCRScriptMode.Korean,
            "el" or "greek" => OCRScriptMode.Greek,
            "hi" or "mr" or "ne" or "sa" or "devanagari" => OCRScriptMode.Devanagari,
            "th" or "thai" => OCRScriptMode.Thai,
            "en" or "de" or "fr" or "es" or "pt" or "it" or "pl" or "cs" or "sk" or "nl"
                or "ro" or "tr" or "hu" or "vi" or "hr" or "da" or "sv" or "no" or "fi"
                or "et" or "lv" or "lt" or "id" or "latin" => OCRScriptMode.Latin,
            _ => OCRScriptMode.Auto
        };
    }

    public static bool IsWindowsOCRSupported => Helpers.OSVersion >= new Version(SupportedWindowsVersion);

    public static OCRLanguageOption[] AvailableWindowsLanguages
    {
        get
        {
            if (!IsWindowsOCRSupported)
            {
                return [];
            }

            try
            {
                return OcrEngine.AvailableRecognizerLanguages
                    .Select(x => new OCRLanguageOption(x.DisplayName, x.LanguageTag))
                    .OrderBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                    .ToArray();
            }
            catch
            {
                return [];
            }
        }
    }

    public static Task WarmUpAsync()
    {
        return Task.Run(() =>
        {
            if (PaddleOCREngine.HasRequiredModels(PaddleOCREngine.DefaultModelsFolder))
            {
                PaddleOCREngine.Shared.WarmUpCommonModels();
            }
        });
    }

    public static async Task<OCRResult> Recognize(Bitmap bitmap, OCROptions? options = null)
    {
        if (options?.Engine == OCREngineType.WindowsOCR)
        {
            return await RecognizeWindowsOCRAsync(bitmap, options.WindowsLanguage);
        }

        OCRScriptMode scriptMode = ResolvePaddleScriptMode(options?.PaddleLanguage);
        OCRResult result = await Task.Run(() => PaddleOCREngine.Shared.Recognize(bitmap, scriptMode: scriptMode));

        if (scriptMode is OCRScriptMode.Auto or OCRScriptMode.Cjk && IsWindowsOCRSupported)
        {
            OCRResult? assisted = await TryWindowsCjkAssistAsync(bitmap, result, options?.PaddleLanguage);
            if (assisted != null)
            {
                return assisted;
            }
        }

        return result;
    }

    private static async Task<OCRResult?> TryWindowsCjkAssistAsync(Bitmap bitmap, OCRResult paddleResult, string? paddleLanguage)
    {
        if (paddleResult.Regions.Count < 2 || !HasSuspiciousCjkLayout(paddleResult, out bool hasKana))
        {
            return null;
        }

        string? preferredPrefix = paddleLanguage?.Trim().Split('-', '_')[0].ToLowerInvariant() switch
        {
            "ja" => "ja",
            "zh" => "zh",
            _ => hasKana ? "ja" : "zh"
        };

        OCRLanguageOption? winLang = AvailableWindowsLanguages.FirstOrDefault(
            l => l.LanguageTag.StartsWith(preferredPrefix, StringComparison.OrdinalIgnoreCase));
        if (winLang == null)
        {
            return null;
        }

        try
        {
            OCRResult winResult = await RecognizeWindowsOCRAsync(bitmap, winLang.LanguageTag);
            if (winResult.Regions.Count < 2)
            {
                return null;
            }

            int paddleCjk = paddleResult.Regions.Sum(r => r.Text.Count(IsCjkChar));
            int winCjk = winResult.Regions.Sum(r => r.Text.Count(IsCjkChar));
            if (winCjk < paddleCjk)
            {
                return null;
            }

            bool winIsCleanVertical = winResult.Regions.All(r => r.Bounds.Height >= r.Bounds.Width * 1.4f);
            bool winHasNoSuspicion = !HasSuspiciousCjkLayout(winResult, out _);
            if (winIsCleanVertical && winHasNoSuspicion)
            {
                return winResult;
            }
        }
        catch
        {
            // Keep PaddleOCR result if optional Windows OCR assist fails.
        }

        return null;
    }

    private static bool HasSuspiciousCjkLayout(OCRResult result, out bool hasKana)
    {
        hasKana = false;
        int cjkCount = 0;
        int totalNonSpace = 0;
        int horCount = 0;
        int vertCount = 0;
        bool hasLowScore = false;
        bool hasBadStart = false;

        foreach (OCRTextRegion r in result.Regions)
        {
            string txt = r.Text.Trim();
            if (r.Score < 0.80f)
            {
                hasLowScore = true;
            }

            foreach (char ch in txt)
            {
                if (!char.IsWhiteSpace(ch))
                {
                    totalNonSpace++;
                    if (IsCjkChar(ch))
                    {
                        cjkCount++;
                    }
                    if (ch is (>= '\u3040' and <= '\u30FF'))
                    {
                        hasKana = true;
                    }
                }
            }

            if (r.Bounds.Width >= r.Bounds.Height * 1.15f)
            {
                horCount++;
                if (txt.Length > 0 && txt[0] is 'っ' or 'ッ' or 'ー' or '―' or 'ゃ' or 'ゅ' or 'ょ' or 'ャ' or 'ュ' or 'ョ')
                {
                    hasBadStart = true;
                }
            }
            else if (r.Bounds.Height >= r.Bounds.Width * 1.35f)
            {
                vertCount++;
            }
        }

        if (totalNonSpace == 0 || cjkCount / (float)totalNonSpace < 0.65f)
        {
            return false;
        }

        bool hasMixedOrient = horCount >= 1 && vertCount >= 1 &&
            result.Regions.Count(r => r.Bounds.Width >= r.Bounds.Height * 2.5f && r.Text.Length >= 7) == 0;
        return hasMixedOrient || hasBadStart || (horCount >= 2 && hasLowScore);
    }

    private static bool IsCjkChar(char ch) =>
        ch is (>= '\u3040' and <= '\u30FF') or (>= '\u3400' and <= '\u4DBF') or (>= '\u4E00' and <= '\u9FFF');

    public static async Task<string> OCR(Bitmap bitmap, bool singleLine = false, bool separateParagraphs = true)
    {
        OCRResult result = await Recognize(bitmap);
        return result.GetText(singleLine, separateParagraphs);
    }

    public static async Task<string> OCR(Bitmap bitmap, OCROptions? options, bool? singleLine = null, bool? separateParagraphs = null)
    {
        OCRResult result = await Recognize(bitmap, options);
        return result.GetText(singleLine ?? options?.SingleLine ?? false, separateParagraphs ?? options?.SeparateParagraphs ?? true);
    }

    private static async Task<OCRResult> RecognizeWindowsOCRAsync(Bitmap bitmap, string? languageTag)
    {
        if (!IsWindowsOCRSupported)
        {
            throw new InvalidOperationException($"Windows OCR requires Windows 10 version {SupportedWindowsVersion} or newer.");
        }

        return await Task.Run(async () =>
        {
            OcrEngine? engine = CreateWindowsEngine(languageTag, out Language? resolvedLanguage);
            if (engine == null)
            {
                throw new InvalidOperationException("No Windows OCR language packs are available on this system.");
            }

            float maxScale = GetMaxScaleFactor(bitmap);
            float scale = bitmap.Height < SmallImageHeight
                ? Math.Min(Math.Max(1f, 64f / Math.Max(1, bitmap.Height)), maxScale)
                : 1f;

            using Bitmap prepared = PrepareWindowsOCRImage(bitmap, scale);
            using InMemoryRandomAccessStream stream = new();
            Stream writeStream = stream.AsStream();
            prepared.Save(writeStream, ImageFormat.Png);
            writeStream.Flush();
            stream.Seek(0);

            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
            using SoftwareBitmap softwareBitmap = await decoder.GetSoftwareBitmapAsync();
            OcrResult winResult = await engine.RecognizeAsync(softwareBitmap);

            string tag = resolvedLanguage?.LanguageTag ?? languageTag ?? string.Empty;
            bool isCjk = tag.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ||
                tag.StartsWith("ja", StringComparison.OrdinalIgnoreCase);
            bool isRtl = resolvedLanguage?.LayoutDirection == LanguageLayoutDirection.Rtl;

            List<OCRTextRegion> regions = [];
            foreach (OcrLine line in winResult.Lines)
            {
                string text;
                if (isCjk)
                {
                    text = string.Concat(line.Words.Select(w => w.Text));
                }
                else if (isRtl)
                {
                    text = string.Join(" ", line.Words.Reverse().Select(w => w.Text));
                }
                else
                {
                    text = line.Text;
                }

                text = text.Trim();
                if (text.Length == 0 || line.Words.Count == 0)
                {
                    continue;
                }

                double left = line.Words.Min(w => w.BoundingRect.X);
                double top = line.Words.Min(w => w.BoundingRect.Y);
                double right = line.Words.Max(w => w.BoundingRect.X + w.BoundingRect.Width);
                double bottom = line.Words.Max(w => w.BoundingRect.Y + w.BoundingRect.Height);

                float x0 = Math.Clamp((float)((left - ImagePadding) / scale), 0f, bitmap.Width);
                float y0 = Math.Clamp((float)((top - ImagePadding) / scale), 0f, bitmap.Height);
                float x1 = Math.Clamp((float)((right - ImagePadding) / scale), 0f, bitmap.Width);
                float y1 = Math.Clamp((float)((bottom - ImagePadding) / scale), 0f, bitmap.Height);

                SKPoint[] box =
                [
                    new SKPoint(x0, y0),
                    new SKPoint(x1, y0),
                    new SKPoint(x1, y1),
                    new SKPoint(x0, y1)
                ];

                regions.Add(new OCRTextRegion(box, text, 1f));
            }

            return new OCRResult(regions);
        });
    }

    private static OcrEngine? CreateWindowsEngine(string? languageTag, out Language? resolvedLanguage)
    {
        resolvedLanguage = null;
        if (!string.IsNullOrWhiteSpace(languageTag))
        {
            try
            {
                Language requested = new(languageTag);
                if (OcrEngine.IsLanguageSupported(requested))
                {
                    OcrEngine? engine = OcrEngine.TryCreateFromLanguage(requested);
                    if (engine != null)
                    {
                        resolvedLanguage = requested;
                        return engine;
                    }
                }
            }
            catch
            {
            }
        }

        OcrEngine? profileEngine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (profileEngine != null)
        {
            resolvedLanguage = profileEngine.RecognizerLanguage;
            return profileEngine;
        }

        Language? firstAvailable = OcrEngine.AvailableRecognizerLanguages.FirstOrDefault();
        if (firstAvailable != null)
        {
            resolvedLanguage = firstAvailable;
            return OcrEngine.TryCreateFromLanguage(firstAvailable);
        }

        return null;
    }

    private static float GetMaxScaleFactor(Bitmap bitmap)
    {
        int maxDimension = (int)OcrEngine.MaxImageDimension - (ImagePadding * 2);
        float maxScale = (float)maxDimension / Math.Max(1, Math.Max(bitmap.Width, bitmap.Height));
        return Math.Max(maxScale, 1f);
    }

    private static Bitmap PrepareWindowsOCRImage(Bitmap bitmap, float scaleFactor)
    {
        int width = Math.Max(1, (int)Math.Round(bitmap.Width * scaleFactor));
        int height = Math.Max(1, (int)Math.Round(bitmap.Height * scaleFactor));

        Bitmap result = SkiaImageHelpers.CreateBitmap(width + (ImagePadding * 2), height + (ImagePadding * 2));
        using SKCanvas canvas = new(result);
        canvas.Clear(GetBackgroundColor(bitmap));
        canvas.DrawBitmap(bitmap, new SKRect(ImagePadding, ImagePadding, ImagePadding + width, ImagePadding + height));
        return result;
    }

    private static SKColor GetBackgroundColor(Bitmap bitmap)
    {
        Dictionary<SKColor, int> counts = [];

        void Count(int x, int y)
        {
            SKColor color = bitmap.GetPixel(x, y).WithAlpha(255);
            counts[color] = counts.GetValueOrDefault(color) + 1;
        }

        for (int x = 0; x < bitmap.Width; x++)
        {
            Count(x, 0);
            Count(x, bitmap.Height - 1);
        }

        for (int y = 1; y < bitmap.Height - 1; y++)
        {
            Count(0, y);
            Count(bitmap.Width - 1, y);
        }

        return counts.Count > 0 ? counts.MaxBy(pair => pair.Value).Key : SKColors.White;
    }
}
