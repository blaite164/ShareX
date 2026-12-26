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
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShareX.Tools;

public static partial class OCRTranslationService
{
    private const string BingDelimiter = "<<<SX_SEG>>>";
    private const int MyMemoryMaxQueryBytes = 450;

    private sealed record BingSession(string IG, string IID, string Key, string Token, DateTimeOffset ExpiresAt);

    private static readonly SemaphoreSlim BingSessionLock = new(1, 1);
    private static BingSession? _bingSession;

    [GeneratedRegex(@"IG:""([^""]+)""")]
    private static partial Regex BingIGRegex();

    [GeneratedRegex(@"data-iid=""([^""]+)""")]
    private static partial Regex BingIIDRegex();

    [GeneratedRegex(@"params_AbusePreventionHelper\s*=\s*\[(\d+),""([^""]+)""")]
    private static partial Regex BingAbuseParamsRegex();

    private static async Task<IReadOnlyList<string>> TranslateGoogleBatchAsync(
        IReadOnlyList<string> texts,
        string targetLanguage,
        CancellationToken cancellationToken)
    {
        List<List<string>> chunks = [];
        List<(int OutputIndex, string[] Pieces)> oversized = [];
        List<int> chunkOutputIndices = [];
        int outputCount = 0;
        int index = 0;

        while (index < texts.Count)
        {
            string current = texts[index];
            if (Uri.EscapeDataString(current).Length + 3 > 1600)
            {
                oversized.Add((outputCount++, SplitTextByCharBudget(current, 450).ToArray()));
                index++;
                continue;
            }

            List<string> chunk = [];
            int queryBudget = 1600;

            while (index < texts.Count && chunk.Count < 25)
            {
                string encoded = Uri.EscapeDataString(texts[index]);
                int paramLen = encoded.Length + 3;
                if (chunk.Count > 0 && paramLen > queryBudget)
                {
                    break;
                }

                chunk.Add(texts[index]);
                queryBudget -= paramLen;
                index++;
            }

            chunkOutputIndices.Add(outputCount);
            outputCount += chunk.Count;
            chunks.Add(chunk);
        }

        string[] results = new string[outputCount];
        Task[] tasks = new Task[chunks.Count + oversized.Count];

        for (int c = 0; c < chunks.Count; c++)
        {
            List<string> chunk = chunks[c];
            int outStart = chunkOutputIndices[c];
            tasks[c] = Task.Run(async () =>
            {
                IReadOnlyList<string> chunkTranslated = await TranslateGoogleChunkAsync(chunk, targetLanguage, cancellationToken);
                for (int i = 0; i < chunkTranslated.Count; i++)
                {
                    results[outStart + i] = chunkTranslated[i];
                }
            }, cancellationToken);
        }

        for (int o = 0; o < oversized.Count; o++)
        {
            (int outIndex, string[] pieces) = oversized[o];
            tasks[chunks.Count + o] = Task.Run(async () =>
            {
                string[] translatedPieces = new string[pieces.Length];
                await Task.WhenAll(Enumerable.Range(0, pieces.Length).Select(async p =>
                {
                    IReadOnlyList<string> part = await TranslateGoogleChunkAsync([pieces[p]], targetLanguage, cancellationToken);
                    translatedPieces[p] = part.Count > 0 ? part[0] : string.Empty;
                }));

                StringBuilder combined = new();
                foreach (string piece in translatedPieces)
                {
                    if (piece.Length == 0)
                    {
                        continue;
                    }
                    if (combined.Length > 0 && !char.IsWhiteSpace(combined[^1]) && !char.IsWhiteSpace(piece[0]))
                    {
                        combined.Append(' ');
                    }
                    combined.Append(piece);
                }
                results[outIndex] = combined.ToString();
            }, cancellationToken);
        }

        await Task.WhenAll(tasks);
        return results;
    }

    private static async Task<IReadOnlyList<string>> TranslateGoogleChunkAsync(
        IReadOnlyList<string> chunk,
        string targetLanguage,
        CancellationToken cancellationToken)
    {
        try
        {
            return await TranslateGoogleClients5Async(chunk, targetLanguage, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw;
        }
        catch
        {
            string[] fallbackResults = new string[chunk.Count];
            await Task.WhenAll(Enumerable.Range(0, chunk.Count).Select(async i =>
            {
                fallbackResults[i] = await TranslateGoogleGtxSingleAsync(chunk[i], targetLanguage, cancellationToken);
            }));
            return fallbackResults;
        }
    }

    private static async Task<IReadOnlyList<string>> TranslateGoogleClients5Async(
        IReadOnlyList<string> chunk,
        string targetLanguage,
        CancellationToken cancellationToken)
    {
        StringBuilder url = new($"https://clients5.google.com/translate_a/t?client=dict-chrome-ex&sl=auto&tl={Uri.EscapeDataString(targetLanguage)}");
        foreach (string item in chunk)
        {
            url.Append("&q=").Append(Uri.EscapeDataString(item));
        }

        HttpClient client = HttpClientFactory.Create();
        using HttpRequestMessage req = new(HttpMethod.Get, url.ToString());
        req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);

        using HttpResponseMessage resp = await client.SendAsync(req, cancellationToken);
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(cancellationToken);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException(string.Format(Localization.Strings.OCRWindow_Provider_unexpected_response, "Google Translate"));
        }

        List<string> results = new(chunk.Count);

        if (chunk.Count == 1 && root.GetArrayLength() >= 1 && root[0].ValueKind == JsonValueKind.String)
        {
            results.Add(root[0].GetString() ?? string.Empty);
            return results;
        }

        foreach (JsonElement item in root.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                results.Add(item.GetString() ?? string.Empty);
            }
            else if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() > 0 && item[0].ValueKind == JsonValueKind.String)
            {
                results.Add(item[0].GetString() ?? string.Empty);
            }
        }

        if (results.Count != chunk.Count)
        {
            throw new InvalidOperationException(string.Format(Localization.Strings.OCRWindow_Provider_unexpected_response, "Google Translate"));
        }

        return results;
    }

    private static async Task<string> TranslateGoogleGtxSingleAsync(
        string text,
        string targetLanguage,
        CancellationToken cancellationToken)
    {
        string url = $"https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl={Uri.EscapeDataString(targetLanguage)}&dt=t&q={Uri.EscapeDataString(text)}";
        HttpClient client = HttpClientFactory.Create();
        using HttpRequestMessage req = new(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);

        using HttpResponseMessage resp = await client.SendAsync(req, cancellationToken);
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(cancellationToken);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0 || root[0].ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException(string.Format(Localization.Strings.OCRWindow_Provider_unexpected_response, "Google Translate"));
        }

        StringBuilder sb = new();
        foreach (JsonElement sentence in root[0].EnumerateArray())
        {
            if (sentence.ValueKind == JsonValueKind.Array && sentence.GetArrayLength() > 0 && sentence[0].ValueKind == JsonValueKind.String)
            {
                sb.Append(sentence[0].GetString());
            }
        }

        return sb.ToString();
    }

    private static async Task<IReadOnlyList<string>> TranslateBingBatchAsync(
        IReadOnlyList<string> texts,
        string targetLanguage,
        CancellationToken cancellationToken)
    {
        string bingLang = MapBingLanguage(targetLanguage);
        List<string> results = new(texts.Count);
        int index = 0;

        while (index < texts.Count)
        {
            if (texts[index].Length > 900)
            {
                StringBuilder combined = new();
                foreach (string piece in SplitTextByCharBudget(texts[index], 900))
                {
                    string part = await TranslateBingSingleAsync(piece, bingLang, cancellationToken);
                    if (combined.Length > 0 && !char.IsWhiteSpace(combined[^1]) && part.Length > 0 && !char.IsWhiteSpace(part[0]))
                    {
                        combined.Append(' ');
                    }
                    combined.Append(part);
                }
                results.Add(combined.ToString());
                index++;
                continue;
            }

            List<string> chunk = [];
            int charBudget = 900;

            while (index < texts.Count && chunk.Count < 15)
            {
                int cost = texts[index].Length + BingDelimiter.Length + 2;
                if (chunk.Count > 0 && cost > charBudget)
                {
                    break;
                }

                chunk.Add(texts[index]);
                charBudget -= cost;
                index++;
            }

            if (chunk.Count == 1)
            {
                results.Add(await TranslateBingSingleAsync(chunk[0], bingLang, cancellationToken));
                continue;
            }

            string joined = string.Join($"\n{BingDelimiter}\n", chunk);
            string translatedJoined = await TranslateBingSingleAsync(joined, bingLang, cancellationToken);
            string[] split = translatedJoined.Split(BingDelimiter, StringSplitOptions.None);

            if (split.Length == chunk.Count)
            {
                foreach (string part in split)
                {
                    results.Add(part.Trim('\r', '\n'));
                }
            }
            else
            {
                foreach (string item in chunk)
                {
                    results.Add(await TranslateBingSingleAsync(item, bingLang, cancellationToken));
                }
            }
        }

        return results;
    }

    private static async Task<string> TranslateBingSingleAsync(string text, string bingLang, CancellationToken cancellationToken)
    {
        HttpStatusCode? lastStatusCode = null;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            BingSession session = await GetBingSessionAsync(forceRefresh: attempt > 0, cancellationToken);
            string url = $"https://www.bing.com/ttranslatev3?isVertical=1&IG={Uri.EscapeDataString(session.IG)}&IID={Uri.EscapeDataString(session.IID)}";
            string body = $"fromLang=auto-detect&text={Uri.EscapeDataString(text)}&to={Uri.EscapeDataString(bingLang)}&token={Uri.EscapeDataString(session.Token)}&key={Uri.EscapeDataString(session.Key)}&tryFetchingGenderDebiasedTranslations=true";

            HttpClient client = HttpClientFactory.Create();
            using HttpRequestMessage req = new(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded")
            };
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
            req.Headers.TryAddWithoutValidation("Referer", "https://www.bing.com/translator");

            using HttpResponseMessage resp = await client.SendAsync(req, cancellationToken);
            string payload = await resp.Content.ReadAsStringAsync(cancellationToken);
            lastStatusCode = resp.StatusCode;

            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                break;
            }

            if (resp.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(payload) && payload.TrimStart().StartsWith('['))
            {
                using JsonDocument doc = JsonDocument.Parse(payload);
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                {
                    JsonElement first = doc.RootElement[0];
                    if (first.TryGetProperty("translations", out JsonElement translations) &&
                        translations.ValueKind == JsonValueKind.Array &&
                        translations.GetArrayLength() > 0 &&
                        translations[0].TryGetProperty("text", out JsonElement translatedText))
                    {
                        return translatedText.GetString() ?? string.Empty;
                    }
                }
            }
        }

        if (lastStatusCode is HttpStatusCode statusCode && ((int)statusCode < 200 || (int)statusCode >= 300))
        {
            throw new InvalidOperationException(FormatProviderStatusError("Bing Translator", (int)statusCode));
        }

        throw new InvalidOperationException(string.Format(Localization.Strings.OCRWindow_Provider_unexpected_response, "Bing Translator"));
    }

    private static async Task<BingSession> GetBingSessionAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh && _bingSession is { } existing && existing.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return existing;
        }

        await BingSessionLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && _bingSession is { } cached && cached.ExpiresAt > DateTimeOffset.UtcNow)
            {
                return cached;
            }

            HttpClient client = HttpClientFactory.Create();
            using HttpRequestMessage req = new(HttpMethod.Get, "https://www.bing.com/translator");
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);

            using HttpResponseMessage resp = await client.SendAsync(req, cancellationToken);
            resp.EnsureSuccessStatusCode();
            string html = await resp.Content.ReadAsStringAsync(cancellationToken);

            string ig = BingIGRegex().Match(html).Groups[1].Value;
            string iid = BingIIDRegex().Match(html).Groups[1].Value;
            Match abuseMatch = BingAbuseParamsRegex().Match(html);
            string key = abuseMatch.Groups[1].Value;
            string token = abuseMatch.Groups[2].Value;

            if (string.IsNullOrEmpty(ig) || string.IsNullOrEmpty(key) || string.IsNullOrEmpty(token))
            {
                throw new InvalidOperationException(string.Format(Localization.Strings.OCRWindow_Provider_unexpected_response, "Bing Translator"));
            }

            if (string.IsNullOrEmpty(iid))
            {
                iid = "translator.5023";
            }

            _bingSession = new BingSession(ig, iid, key, token, DateTimeOffset.UtcNow.AddMinutes(8));
            return _bingSession;
        }
        finally
        {
            BingSessionLock.Release();
        }
    }

    private static async Task<IReadOnlyList<string>> TranslateYandexBatchAsync(
        IReadOnlyList<string> texts,
        string targetLanguage,
        CancellationToken cancellationToken)
    {
        string yandexLang = MapYandexLanguage(targetLanguage);
        List<string> results = new(texts.Count);
        int index = 0;

        while (index < texts.Count)
        {
            List<string> chunk = [];
            int bodyBudget = 2400;

            while (index < texts.Count && chunk.Count < 25)
            {
                string encoded = Uri.EscapeDataString(texts[index]);
                int cost = encoded.Length + 6;
                if (chunk.Count > 0 && cost > bodyBudget)
                {
                    break;
                }

                chunk.Add(texts[index]);
                bodyBudget -= cost;
                index++;
            }

            string id = $"{Guid.NewGuid():N}-0-0";
            string url = $"https://translate.yandex.net/api/v1/tr.json/translate?id={id}&srv=android&lang={Uri.EscapeDataString(yandexLang)}";

            StringBuilder body = new();
            foreach (string item in chunk)
            {
                if (body.Length > 0)
                {
                    body.Append('&');
                }
                body.Append("text=").Append(Uri.EscapeDataString(item));
            }

            HttpClient client = HttpClientFactory.Create();
            using HttpRequestMessage req = new(HttpMethod.Post, url)
            {
                Content = new StringContent(body.ToString(), Encoding.UTF8, "application/x-www-form-urlencoded")
            };
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);

            using HttpResponseMessage resp = await client.SendAsync(req, cancellationToken);
            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync(cancellationToken);

            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("text", out JsonElement textArray) ||
                textArray.ValueKind != JsonValueKind.Array ||
                textArray.GetArrayLength() != chunk.Count)
            {
                throw new InvalidOperationException(string.Format(Localization.Strings.OCRWindow_Provider_unexpected_response, "Yandex Translate"));
            }

            foreach (JsonElement item in textArray.EnumerateArray())
            {
                results.Add(item.GetString() ?? string.Empty);
            }
        }

        return results;
    }

    private static async Task<IReadOnlyList<string>> TranslateMyMemoryBatchAsync(
        IReadOnlyList<string> texts,
        string targetLanguage,
        CancellationToken cancellationToken)
    {
        string mmLang = MapMyMemoryLanguage(targetLanguage);
        string[] results = new string[texts.Count];
        using SemaphoreSlim gate = new(3, 3);

        async Task TranslateOneAsync(int idx)
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                string text = texts[idx];
                if (Encoding.UTF8.GetByteCount(text) <= MyMemoryMaxQueryBytes)
                {
                    results[idx] = await TranslateMyMemorySingleAsync(text, mmLang, cancellationToken);
                    return;
                }

                // MyMemory limits q to 500 UTF-8 bytes, not 500 characters. Leave some room below the limit.
                StringBuilder combined = new();
                foreach (string chunk in SplitMyMemoryText(text))
                {
                    string part = await TranslateMyMemorySingleAsync(chunk, mmLang, cancellationToken);
                    if (combined.Length > 0 && !char.IsWhiteSpace(combined[^1]) && part.Length > 0 && !char.IsWhiteSpace(part[0]))
                    {
                        combined.Append(' ');
                    }
                    combined.Append(part);
                }
                results[idx] = combined.ToString();
            }
            finally
            {
                gate.Release();
            }
        }

        await Task.WhenAll(Enumerable.Range(0, texts.Count).Select(TranslateOneAsync));
        return results;
    }

    private static IReadOnlyList<string> SplitMyMemoryText(string text)
    {
        List<string> chunks = [];
        int offset = 0;

        while (offset < text.Length)
        {
            int end = offset;
            int byteCount = 0;

            while (end < text.Length)
            {
                int charCount = char.IsHighSurrogate(text[end]) && end + 1 < text.Length && char.IsLowSurrogate(text[end + 1]) ? 2 : 1;
                int nextBytes = Encoding.UTF8.GetByteCount(text.AsSpan(end, charCount));
                if (byteCount + nextBytes > MyMemoryMaxQueryBytes)
                {
                    break;
                }

                byteCount += nextBytes;
                end += charCount;
            }

            if (end < text.Length)
            {
                int searchStart = Math.Max(offset, end - 120);
                int separatorIndex = text.LastIndexOfAny(['\n', ' ', '。', '.', '!', '?', '，', ',', '；', ';'], end - 1, end - searchStart);
                if (separatorIndex >= searchStart)
                {
                    end = separatorIndex + 1;
                }
            }

            // Every Unicode scalar needs at most four UTF-8 bytes, so the 450-byte budget always advances.
            chunks.Add(text[offset..end]);
            offset = end;
        }

        return chunks;
    }

    private static async Task<string> TranslateMyMemorySingleAsync(string text, string mmLang, CancellationToken cancellationToken)
    {
        string url = $"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(text)}&langpair={Uri.EscapeDataString($"autodetect|{mmLang}")}";
        HttpClient client = HttpClientFactory.Create();
        using HttpRequestMessage req = new(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);

        using HttpResponseMessage resp = await client.SendAsync(req, cancellationToken);
        string json = await resp.Content.ReadAsStringAsync(cancellationToken);

        JsonDocument? doc = null;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            resp.EnsureSuccessStatusCode();
            throw;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            string details = root.TryGetProperty("responseDetails", out JsonElement detailsElement) && detailsElement.ValueKind == JsonValueKind.String
                ? WebUtility.HtmlDecode(detailsElement.GetString() ?? string.Empty)
                : string.Empty;
            bool quotaFinished = root.TryGetProperty("quotaFinished", out JsonElement quotaElement) && quotaElement.ValueKind == JsonValueKind.True;
            int? responseStatus = root.TryGetProperty("responseStatus", out JsonElement statusElement) && statusElement.TryGetInt32(out int status)
                ? status
                : null;

            if (quotaFinished || ((responseStatus == 403 || resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests) && details.Contains("quota", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(string.Format(Localization.Strings.OCRWindow_TranslationError_QuotaExceeded, "MyMemory"));
            }

            if (responseStatus is int apiStatus && (apiStatus < 200 || apiStatus >= 300))
            {
                throw new InvalidOperationException(FormatProviderStatusError("MyMemory", apiStatus, details));
            }

            resp.EnsureSuccessStatusCode();

            if (root.TryGetProperty("responseData", out JsonElement data) &&
                data.TryGetProperty("translatedText", out JsonElement translated))
            {
                string raw = translated.GetString() ?? string.Empty;
                if (raw.Contains("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase) &&
                    (raw.Contains("QUOTA", StringComparison.OrdinalIgnoreCase) || raw.Contains("LIMIT", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException(string.Format(Localization.Strings.OCRWindow_TranslationError_QuotaExceeded, "MyMemory"));
                }
                return WebUtility.HtmlDecode(raw);
            }
        }

        throw new InvalidOperationException(string.Format(Localization.Strings.OCRWindow_Provider_unexpected_response, "MyMemory"));
    }

    public static async Task ValidateDeepLAPIKeyAsync(
        string? rawApiKey,
        string? customUrl = null,
        CancellationToken cancellationToken = default)
    {
        string apiKey = CleanAPIKey(rawApiKey);
        if (string.IsNullOrEmpty(apiKey))
        {
            throw new InvalidOperationException(Localization.Strings.OCRWindow_API_key_missing);
        }

        string url = NormalizeDeepLEndpointUrl(customUrl, apiKey, "usage");

        HttpClient client = HttpClientFactory.Create();
        using HttpRequestMessage req = new(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("DeepL-Auth-Key", apiKey);

        using HttpResponseMessage resp = await client.SendAsync(req, cancellationToken);
        string responseText = await resp.Content.ReadAsStringAsync(cancellationToken);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(FormatAIErrorMessage("DeepL", resp.StatusCode, responseText, apiKey));
        }
    }

    private static string NormalizeDeepLEndpointUrl(string? customUrl, string apiKey, string operation)
    {
        if (string.IsNullOrWhiteSpace(customUrl))
        {
            return apiKey.EndsWith(":fx", StringComparison.OrdinalIgnoreCase)
                ? $"https://api-free.deepl.com/v2/{operation}"
                : $"https://api.deepl.com/v2/{operation}";
        }

        string url = customUrl.Trim().TrimEnd('/');
        if (url.EndsWith("/translate", StringComparison.OrdinalIgnoreCase))
        {
            url = url[..^"/translate".Length] + "/" + operation;
        }
        else if (url.EndsWith("/usage", StringComparison.OrdinalIgnoreCase))
        {
            url = url[..^"/usage".Length] + "/" + operation;
        }
        else if (url.EndsWith("/v2", StringComparison.OrdinalIgnoreCase))
        {
            url = $"{url}/{operation}";
        }
        else
        {
            url = URLHelpers.CombineURL(url, $"v2/{operation}");
        }

        return EndpointSecurityHelper.ValidateEndpointUrl(url);
    }

    private static IReadOnlyList<string> SplitTextByCharBudget(string text, int maxChars)
    {
        List<string> chunks = [];
        int offset = 0;

        while (offset < text.Length)
        {
            int end = Math.Min(text.Length, offset + maxChars);
            if (end < text.Length && char.IsHighSurrogate(text[end - 1]))
            {
                end--;
            }

            if (end < text.Length)
            {
                int searchStart = Math.Max(offset, end - Math.Min(120, maxChars / 2));
                int separatorIndex = text.LastIndexOfAny(['\n', ' ', '。', '.', '!', '?', '，', ',', '；', ';'], end - 1, end - searchStart);
                if (separatorIndex >= searchStart)
                {
                    end = separatorIndex + 1;
                }
            }

            if (end <= offset)
            {
                end = Math.Min(text.Length, offset + maxChars);
            }

            chunks.Add(text[offset..end]);
            offset = end;
        }

        return chunks;
    }

    private static async Task<IReadOnlyList<string>> TranslateDeepLBatchAsync(
        IReadOnlyList<string> texts,
        OCRTranslationRequest request,
        CancellationToken cancellationToken)
    {
        string apiKey = CleanAPIKey(request.DeepLAPIKey);
        if (string.IsNullOrEmpty(apiKey))
        {
            throw new InvalidOperationException(Localization.Strings.OCRWindow_API_key_missing);
        }

        string url = NormalizeDeepLEndpointUrl(request.DeepLCustomURL, apiKey, "translate");
        string targetLang = MapDeepLLanguage(request.TargetLanguage);
        HttpClient client = HttpClientFactory.Create();
        List<string> results = new(texts.Count);

        const int maxSegmentsPerBatch = 50;
        const int maxUtf8BytesPerBatch = 96_000;
        int index = 0;

        while (index < texts.Count)
        {
            List<string> batch = [];
            int batchBytes = 0;

            while (index < texts.Count && batch.Count < maxSegmentsPerBatch)
            {
                int segBytes = Encoding.UTF8.GetByteCount(texts[index]) + 16;
                if (batch.Count > 0 && batchBytes + segBytes > maxUtf8BytesPerBatch)
                {
                    break;
                }

                batch.Add(texts[index]);
                batchBytes += segBytes;
                index++;
            }

            var payload = new
            {
                text = batch,
                target_lang = targetLang
            };

            string jsonPayload = JsonSerializer.Serialize(payload);
            using HttpRequestMessage req = new(HttpMethod.Post, url)
            {
                Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("DeepL-Auth-Key", apiKey);

            using HttpResponseMessage resp = await client.SendAsync(req, cancellationToken);
            string responseText = await resp.Content.ReadAsStringAsync(cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(FormatAIErrorMessage("DeepL", resp.StatusCode, responseText, apiKey));
            }

            using JsonDocument doc = JsonDocument.Parse(responseText);
            if (!doc.RootElement.TryGetProperty("translations", out JsonElement translations) ||
                translations.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException(string.Format(Localization.Strings.OCRWindow_Provider_unexpected_response, "DeepL"));
            }

            foreach (JsonElement item in translations.EnumerateArray())
            {
                results.Add(item.TryGetProperty("text", out JsonElement t) ? t.GetString() ?? string.Empty : string.Empty);
            }
        }

        return results;
    }


    private static string MapBingLanguage(string code) => code switch
    {
        "zh-CN" => "zh-Hans",
        "zh-TW" => "zh-Hant",
        "no" => "nb",
        _ => code
    };

    private static string MapYandexLanguage(string code) => code switch
    {
        "zh-CN" or "zh-TW" => "zh",
        _ => code
    };

    private static string MapMyMemoryLanguage(string code) => code switch
    {
        "no" => "nb",
        _ => code
    };

    private static string MapDeepLLanguage(string code) => code switch
    {
        "zh-CN" => "ZH-HANS",
        "zh-TW" => "ZH-HANT",
        "en" => "EN",
        "pt" => "PT-BR",
        "no" => "NB",
        _ => code.ToUpperInvariant()
    };
}
