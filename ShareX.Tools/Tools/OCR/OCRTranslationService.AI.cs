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
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShareX.Tools;

public static partial class OCRTranslationService
{
    private static readonly (string Model, string ThinkingLevel)[] GeminiAutoChain =
    [
        ("gemini-3.5-flash-lite", "minimal"),
        ("gemini-3.1-flash-lite", "minimal"),
        ("gemini-3.6-flash", "minimal"),
        ("gemini-4-helium", "minimal"),
        ("gemini-4-hydrogen", "low")
    ];

    private static readonly ConcurrentDictionary<string, string?> ThinkingModeCache = new(StringComparer.OrdinalIgnoreCase);

    private sealed class NonRetryableAIException(string message) : InvalidOperationException(message);

    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ClosedThinkTagRegex();

    [GeneratedRegex(@"<think>.*$", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex OpenThinkTagRegex();

    [GeneratedRegex(@"-\d{4}-\d{2}-\d{2}$")]
    private static partial Regex DatedSnapshotSuffixRegex();

    public static IReadOnlyList<OCRAIModelOption> GetDefaultAIModels(OCRAIProvider provider) => provider switch
    {
        OCRAIProvider.Gemini =>
        [
            new(GeminiAutoModelId, Localization.Strings.OCRWindow_Gemini_Auto_model),
            new("gemini-3.5-flash-lite", "gemini-3.5-flash-lite"),
            new("gemini-3.1-flash-lite", "gemini-3.1-flash-lite"),
            new("gemini-3.6-flash", "gemini-3.6-flash"),
            new("gemini-4-helium", "gemini-4-helium"),
            new("gemini-4-hydrogen", "gemini-4-hydrogen"),
            new("gemini-2.5-flash-lite", "gemini-2.5-flash-lite"),
            new("gemini-2.5-flash", "gemini-2.5-flash"),
            new("gemini-2.5-pro", "gemini-2.5-pro")
        ],
        OCRAIProvider.OpenAI =>
        [
            new("gpt-4.1-mini", "gpt-4.1-mini"),
            new("gpt-4.1-nano", "gpt-4.1-nano"),
            new("gpt-4o-mini", "gpt-4o-mini"),
            new("gpt-5-mini", "gpt-5-mini"),
            new("gpt-5-nano", "gpt-5-nano"),
            new("gpt-4.1", "gpt-4.1"),
            new("gpt-4o", "gpt-4o"),
            new("gpt-5", "gpt-5")
        ],
        OCRAIProvider.OpenRouter =>
        [
            new("google/gemini-2.5-flash", "google/gemini-2.5-flash"),
            new("google/gemini-2.5-flash-lite", "google/gemini-2.5-flash-lite"),
            new("openai/gpt-4.1-mini", "openai/gpt-4.1-mini"),
            new("openai/gpt-4o-mini", "openai/gpt-4o-mini"),
            new("anthropic/claude-sonnet-4", "anthropic/claude-sonnet-4"),
            new("anthropic/claude-3.5-haiku", "anthropic/claude-3.5-haiku"),
            new("deepseek/deepseek-chat", "deepseek/deepseek-chat"),
            new("qwen/qwen3-32b", "qwen/qwen3-32b")
        ],
        OCRAIProvider.DeepSeek =>
        [
            new("deepseek-chat", "deepseek-chat")
        ],
        OCRAIProvider.Zai =>
        [
            new("glm-4.5-flash", "glm-4.5-flash"),
            new("glm-4.7-flash", "glm-4.7-flash"),
            new("glm-4.5-air", "glm-4.5-air"),
            new("glm-4.5", "glm-4.5"),
            new("glm-5-turbo", "glm-5-turbo")
        ],
        _ => []
    };

    public static string GetDefaultAIModelId(OCRAIProvider provider) => provider switch
    {
        OCRAIProvider.Gemini => GeminiAutoModelId,
        OCRAIProvider.OpenAI => "gpt-4.1-mini",
        OCRAIProvider.OpenRouter => "google/gemini-2.5-flash",
        OCRAIProvider.DeepSeek => "deepseek-chat",
        OCRAIProvider.Zai => "glm-4.5-flash",
        _ => string.Empty
    };

    public static string GetAIProviderDisplayName(OCRAIProvider provider)
    {
        foreach (OCRAIProviderOption option in SupportedAIProviders)
        {
            if (option.Provider == provider)
            {
                return option.DisplayName;
            }
        }

        return provider.ToString();
    }

    public static async Task<IReadOnlyList<OCRAIModelOption>> FetchAIModelsAsync(
        OCRAIProvider provider,
        string? rawApiKey,
        CancellationToken cancellationToken = default)
    {
        string apiKey = CleanAPIKey(rawApiKey);
        if (string.IsNullOrEmpty(apiKey))
        {
            throw new InvalidOperationException(Localization.Strings.OCRWindow_API_key_missing);
        }

        string title = GetAIProviderDisplayName(provider);
        HttpClient client = HttpClientFactory.Create();

        if (provider == OCRAIProvider.Gemini)
        {
            using HttpRequestMessage req = new(HttpMethod.Get, "https://generativelanguage.googleapis.com/v1beta/models");
            req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);

            using HttpResponseMessage resp = await client.SendAsync(req, cancellationToken);
            string body = await resp.Content.ReadAsStringAsync(cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(FormatAIErrorMessage(title, resp.StatusCode, body, apiKey));
            }

            List<string> candidates = [];
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("models", out JsonElement modelsArray) && modelsArray.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement modelEntry in modelsArray.EnumerateArray())
                {
                    if (!modelEntry.TryGetProperty("supportedGenerationMethods", out JsonElement methods) ||
                        methods.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    bool supportsGenerate = false;
                    foreach (JsonElement m in methods.EnumerateArray())
                    {
                        if (string.Equals(m.GetString(), "generateContent", StringComparison.Ordinal))
                        {
                            supportsGenerate = true;
                            break;
                        }
                    }

                    if (!supportsGenerate || !modelEntry.TryGetProperty("name", out JsonElement nameEl))
                    {
                        continue;
                    }

                    string mid = (nameEl.GetString() ?? string.Empty).Replace("models/", string.Empty, StringComparison.Ordinal).Trim();
                    string low = mid.ToLowerInvariant();
                    if (string.IsNullOrEmpty(mid) || IsExcludedGeminiModel(low))
                    {
                        continue;
                    }

                    candidates.Add(mid);
                }
            }

            Dictionary<string, int> priority = new(StringComparer.OrdinalIgnoreCase)
            {
                ["gemini-3.5-flash-lite"] = 0,
                ["gemini-3.1-flash-lite"] = 1,
                ["gemini-3.6-flash"] = 2,
                ["gemini-4-helium"] = 3,
                ["gemini-4-hydrogen"] = 4,
                ["gemini-2.5-flash-lite"] = 5,
                ["gemini-2.5-flash"] = 6,
                ["gemini-2.5-pro"] = 7
            };

            List<OCRAIModelOption> options = [new(GeminiAutoModelId, Localization.Strings.OCRWindow_Gemini_Auto_model)];
            foreach (string id in candidates
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(id => priority.TryGetValue(id, out int rank) ? rank : 99)
                .ThenByDescending(id => id, StringComparer.OrdinalIgnoreCase))
            {
                options.Add(new(id, id));
            }

            return options;
        }

        string endpoint = provider switch
        {
            OCRAIProvider.OpenAI => "https://api.openai.com/v1/models",
            OCRAIProvider.OpenRouter => "https://openrouter.ai/api/v1/models",
            OCRAIProvider.DeepSeek => "https://api.deepseek.com/models",
            OCRAIProvider.Zai => "https://api.z.ai/api/paas/v4/models",
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };

        using HttpRequestMessage listReq = new(HttpMethod.Get, endpoint);
        listReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using HttpResponseMessage listResp = await client.SendAsync(listReq, cancellationToken);
        string listBody = await listResp.Content.ReadAsStringAsync(cancellationToken);
        if (!listResp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(FormatAIErrorMessage(title, listResp.StatusCode, listBody, apiKey));
        }

        List<string> ids = [];
        using JsonDocument listDoc = JsonDocument.Parse(listBody);
        if (listDoc.RootElement.TryGetProperty("data", out JsonElement dataArray) && dataArray.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in dataArray.EnumerateArray())
            {
                if (!item.TryGetProperty("id", out JsonElement idEl))
                {
                    continue;
                }

                string mid = (idEl.GetString() ?? string.Empty).Trim();
                string low = mid.ToLowerInvariant();
                if (string.IsNullOrEmpty(mid) || IsExcludedModelForProvider(provider, low))
                {
                    continue;
                }

                ids.Add(mid);
            }
        }

        IEnumerable<string> ordered = OrderProviderModels(provider, ids);
        List<OCRAIModelOption> result = [.. ordered.Select(id => new OCRAIModelOption(id, id))];
        return result.Count > 0 ? result : GetDefaultAIModels(provider);
    }

    private static bool IsExcludedGeminiModel(string low) =>
        ContainsAny(low, "embedding", "imagen", "veo", "-tts", "aqa", "deep-research",
            "computer-use", "robotics", "lyria", "transcribe", "-image", "nano-banana",
            "customtools", "antigravity", "omni", "gemma-", "gemini-2.0-", "-live", "-audio", "learnlm", "exp-");

    private static bool IsExcludedModelForProvider(OCRAIProvider provider, string low) => provider switch
    {
        OCRAIProvider.OpenAI =>
            !(low.StartsWith("gpt-4o", StringComparison.Ordinal) ||
              low.StartsWith("gpt-4.1", StringComparison.Ordinal) ||
              low.StartsWith("gpt-5", StringComparison.Ordinal)) ||
            DatedSnapshotSuffixRegex().IsMatch(low) ||
            ContainsAny(low, "tts", "whisper", "dall-e", "embedding", "audio", "realtime",
                "transcribe", "image", "sora", "moderation", "search", "codex",
                "deep-research", "computer-use", "-pro", "chatgpt-"),
        OCRAIProvider.OpenRouter =>
            ContainsAny(low, "image", "embedding", "whisper", "tts", "audio", "video",
                "dall-e", "flux", "stable-diffusion", "lyria", "deep-research",
                "guard", "moderation", "ocr", "codex", "coder", "thinking",
                "-r1", "/o1", "/o3", "/o4", "sora", "-vl", "vl-", "vision",
                "nitro", "extended", ":floor") ||
            !(low.EndsWith(":free", StringComparison.Ordinal) ||
              low.StartsWith("google/gemini", StringComparison.Ordinal) ||
              low.StartsWith("openai/gpt-4", StringComparison.Ordinal) ||
              low.StartsWith("openai/gpt-5", StringComparison.Ordinal) ||
              low.StartsWith("anthropic/claude", StringComparison.Ordinal) ||
              low.StartsWith("deepseek/deepseek-chat", StringComparison.Ordinal) ||
              low.StartsWith("qwen/qwen", StringComparison.Ordinal) ||
              low.StartsWith("mistralai/mistral", StringComparison.Ordinal)),
        OCRAIProvider.DeepSeek => low.Contains("reasoner", StringComparison.Ordinal),
        OCRAIProvider.Zai => ContainsAny(low, "cogview", "cogvideo", "embedding", "image", "tts", "asr",
            "-legal", "ocr", "-v", "vision", "codegeex"),
        _ => false
    };

    private static IEnumerable<string> OrderProviderModels(OCRAIProvider provider, List<string> ids)
    {
        IEnumerable<string> distinct = ids.Distinct(StringComparer.OrdinalIgnoreCase);

        switch (provider)
        {
            case OCRAIProvider.OpenAI:
            {
                Dictionary<string, int> priority = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["gpt-4.1-mini"] = 0,
                    ["gpt-4.1-nano"] = 1,
                    ["gpt-4o-mini"] = 2,
                    ["gpt-5-mini"] = 3,
                    ["gpt-5-nano"] = 4,
                    ["gpt-4.1"] = 5,
                    ["gpt-4o"] = 6,
                    ["gpt-5"] = 7
                };
                return distinct.OrderBy(x => priority.TryGetValue(x, out int rank) ? rank : 99).ThenBy(x => x, StringComparer.OrdinalIgnoreCase);
            }
            case OCRAIProvider.OpenRouter:
            {
                Dictionary<string, int> priority = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["google/gemini-2.5-flash"] = 0,
                    ["google/gemini-2.5-flash-lite"] = 1,
                    ["openai/gpt-4.1-mini"] = 2,
                    ["openai/gpt-4o-mini"] = 3,
                    ["anthropic/claude-sonnet-4"] = 4,
                    ["anthropic/claude-3.5-haiku"] = 5,
                    ["deepseek/deepseek-chat"] = 6,
                    ["qwen/qwen3-32b"] = 7
                };
                return distinct
                    .OrderBy(x => priority.ContainsKey(x) ? 0 : (x.EndsWith(":free", StringComparison.OrdinalIgnoreCase) ? 1 : 2))
                    .ThenBy(x => priority.TryGetValue(x, out int rank) ? rank : 99)
                    .ThenBy(x => x, StringComparer.OrdinalIgnoreCase)
                    .Take(40);
            }
            case OCRAIProvider.DeepSeek:
                return distinct.OrderBy(x => x.Equals("deepseek-chat", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(x => x, StringComparer.OrdinalIgnoreCase);
            case OCRAIProvider.Zai:
            {
                List<string> withDefaults = [.. distinct];
                foreach (string glm in new[] { "glm-4.5-flash", "glm-4.7-flash" })
                {
                    if (!withDefaults.Contains(glm, StringComparer.OrdinalIgnoreCase))
                    {
                        withDefaults.Add(glm);
                    }
                }

                Dictionary<string, int> priority = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["glm-4.5-flash"] = 0,
                    ["glm-4.7-flash"] = 1,
                    ["glm-4.5-air"] = 2,
                    ["glm-4.5"] = 3,
                    ["glm-5-turbo"] = 4
                };
                return withDefaults
                    .OrderBy(x => priority.TryGetValue(x, out int rank) ? rank : (x.Contains("flash", StringComparison.OrdinalIgnoreCase) ? 10 : 50))
                    .ThenBy(x => x, StringComparer.OrdinalIgnoreCase);
            }
            default:
                return distinct.OrderBy(x => x, StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string ResolveRequestAIKey(OCRTranslationRequest request)
    {
        string direct = CleanAPIKey(request.AIAPIKey);
        if (!string.IsNullOrEmpty(direct))
        {
            return direct;
        }

        if (request.LegacyAIOptions == null)
        {
            return string.Empty;
        }

        return request.AIProvider switch
        {
            OCRAIProvider.Gemini => CleanAPIKey(request.LegacyAIOptions.GeminiAPIKey),
            OCRAIProvider.OpenAI => CleanAPIKey(request.LegacyAIOptions.OpenAIAPIKey),
            OCRAIProvider.OpenRouter => CleanAPIKey(request.LegacyAIOptions.OpenRouterAPIKey),
            _ => string.Empty
        };
    }

    private static async Task<IReadOnlyList<string>> TranslateAIBatchAsync(
        IReadOnlyList<string> texts,
        OCRTranslationRequest request,
        CancellationToken cancellationToken)
    {
        string apiKey = ResolveRequestAIKey(request);
        if (string.IsNullOrEmpty(apiKey))
        {
            throw new InvalidOperationException(Localization.Strings.OCRWindow_API_key_missing);
        }

        string model = string.IsNullOrWhiteSpace(request.AIModel)
            ? GetDefaultAIModelId(request.AIProvider)
            : request.AIModel.Trim();

        OCRTranslationLanguage lang = ResolveLanguage(request.TargetLanguage);
        string systemPrompt =
            $"Translate the OCR text into {lang.Name} (language code '{lang.Code}'), using surrounding text as context where relevant. " +
            $"Keep the same JSON array structure, item count ({texts.Count}), and order, and preserve internal line breaks. " +
            "Prefer concise, natural wording with a visual length close to the source when the meaning allows, so it is more likely to fit the original text area. " +
            "Do not omit meaning or use unnatural wording just to match the source length. " +
            "Return ONLY a valid JSON array of strings, with no markdown fences, thinking tags, or commentary.";
        string inputJson = JsonSerializer.Serialize(texts);

        string rawResponse = request.AIProvider switch
        {
            OCRAIProvider.Gemini => await CallGeminiWithAutoAsync(apiKey, model, systemPrompt, inputJson, cancellationToken),
            OCRAIProvider.OpenAI => await CallOpenAICompatibleAsync(OCRAIProvider.OpenAI, "https://api.openai.com/v1/chat/completions", apiKey, model, systemPrompt, inputJson, cancellationToken),
            OCRAIProvider.OpenRouter => await CallOpenAICompatibleAsync(OCRAIProvider.OpenRouter, "https://openrouter.ai/api/v1/chat/completions", apiKey, model, systemPrompt, inputJson, cancellationToken),
            OCRAIProvider.DeepSeek => await CallOpenAICompatibleAsync(OCRAIProvider.DeepSeek, "https://api.deepseek.com/chat/completions", apiKey, model, systemPrompt, inputJson, cancellationToken),
            OCRAIProvider.Zai => await CallOpenAICompatibleAsync(OCRAIProvider.Zai, "https://api.z.ai/api/paas/v4/chat/completions", apiKey, model, systemPrompt, inputJson, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(request))
        };

        return ParseAIJsonArrayResponse(CleanAIOutput(rawResponse), texts.Count);
    }

    private static async Task<string> CallGeminiWithAutoAsync(
        string apiKey,
        string model,
        string systemPrompt,
        string userText,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(model, GeminiAutoModelId, StringComparison.OrdinalIgnoreCase))
        {
            return await CallGeminiOnceAsync(apiKey, model, systemPrompt, userText, null, cancellationToken);
        }

        Exception? lastError = null;
        foreach ((string chainModel, string levelOverride) in GeminiAutoChain)
        {
            try
            {
                return await CallGeminiOnceAsync(apiKey, chainModel, systemPrompt, userText, levelOverride, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (NonRetryableAIException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw lastError ?? new InvalidOperationException(string.Format(Localization.Strings.OCRWindow_Provider_unexpected_response, GetAIProviderDisplayName(OCRAIProvider.Gemini)));
    }

    private static string? GetDefaultGeminiThinkingLevel(string model)
    {
        string low = model.ToLowerInvariant();
        if (low.StartsWith("gemini-2.5-flash", StringComparison.Ordinal))
        {
            return "budget:0";
        }

        if (low.StartsWith("gemini-3.5-flash-lite", StringComparison.Ordinal) ||
            low.StartsWith("gemini-3.1-flash-lite", StringComparison.Ordinal) ||
            low.StartsWith("gemini-3.6-flash", StringComparison.Ordinal) ||
            low.StartsWith("gemini-3-flash", StringComparison.Ordinal) ||
            low.StartsWith("gemini-4-helium", StringComparison.Ordinal) ||
            low.StartsWith("gemini-helium", StringComparison.Ordinal) ||
            low.StartsWith("gemini-flash-lite-latest", StringComparison.Ordinal))
        {
            return "minimal";
        }

        if (low.StartsWith("gemini-3", StringComparison.Ordinal) ||
            low.StartsWith("gemini-4", StringComparison.Ordinal) ||
            low.StartsWith("gemini-flash-latest", StringComparison.Ordinal) ||
            low.StartsWith("gemini-pro", StringComparison.Ordinal) ||
            low.StartsWith("gemini-2.5-pro", StringComparison.Ordinal))
        {
            return "low";
        }

        return null;
    }

    private static object BuildGeminiPayload(string systemPrompt, string userText, string? thinkingMode)
    {
        Dictionary<string, object?> generationConfig = new()
        {
            ["temperature"] = 0.1
        };

        if (string.Equals(thinkingMode, "budget:0", StringComparison.Ordinal))
        {
            generationConfig["thinkingConfig"] = new { thinkingBudget = 0 };
        }
        else if (!string.IsNullOrWhiteSpace(thinkingMode))
        {
            generationConfig["thinkingConfig"] = new { thinkingLevel = thinkingMode };
        }

        return new
        {
            system_instruction = new { parts = new[] { new { text = systemPrompt } } },
            contents = new[] { new { role = "user", parts = new[] { new { text = userText } } } },
            generationConfig
        };
    }

    private static async Task<string> CallGeminiOnceAsync(
        string apiKey,
        string modelId,
        string systemPrompt,
        string userText,
        string? levelOverride,
        CancellationToken cancellationToken)
    {
        string title = GetAIProviderDisplayName(OCRAIProvider.Gemini);
        string cacheKey = $"gemini:{modelId}";
        string? thinkingMode = ThinkingModeCache.TryGetValue(cacheKey, out string? cachedMode)
            ? cachedMode
            : (levelOverride ?? GetDefaultGeminiThinkingLevel(modelId));

        string url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(modelId)}:generateContent";
        HttpClient client = HttpClientFactory.Create();

        async Task<(HttpStatusCode Status, string Body)> PostAsync(string? mode)
        {
            using HttpRequestMessage req = new(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(BuildGeminiPayload(systemPrompt, userText, mode)), Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);

            using HttpResponseMessage resp = await client.SendAsync(req, cancellationToken);
            return (resp.StatusCode, await resp.Content.ReadAsStringAsync(cancellationToken));
        }

        (HttpStatusCode status, string body) = await PostAsync(thinkingMode);

        if (status == HttpStatusCode.BadRequest && thinkingMode != null && body.Contains("thinking", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(thinkingMode, "minimal", StringComparison.Ordinal))
            {
                (status, body) = await PostAsync("low");
                if (status == HttpStatusCode.OK)
                {
                    ThinkingModeCache[cacheKey] = "low";
                }
            }

            if (status == HttpStatusCode.BadRequest)
            {
                (status, body) = await PostAsync(null);
                if (status == HttpStatusCode.OK)
                {
                    ThinkingModeCache[cacheKey] = null;
                }
            }
        }

        if (status != HttpStatusCode.OK)
        {
            string message = FormatAIErrorMessage(title, status, body, apiKey);
            if (IsHardAIError(status, body))
            {
                throw new NonRetryableAIException(message);
            }

            throw new InvalidOperationException(message);
        }

        using JsonDocument doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("candidates", out JsonElement candidates) &&
            candidates.ValueKind == JsonValueKind.Array &&
            candidates.GetArrayLength() > 0 &&
            candidates[0].TryGetProperty("content", out JsonElement content) &&
            content.TryGetProperty("parts", out JsonElement parts) &&
            parts.ValueKind == JsonValueKind.Array)
        {
            StringBuilder sb = new();
            foreach (JsonElement part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("thought", out JsonElement thoughtEl) && thoughtEl.ValueKind == JsonValueKind.True)
                {
                    continue;
                }

                if (part.TryGetProperty("text", out JsonElement textEl))
                {
                    sb.Append(textEl.GetString());
                }
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        throw new InvalidOperationException(string.Format(Localization.Strings.OCRWindow_Provider_empty_response, title));
    }

    private static async Task<string> CallOpenAICompatibleAsync(
        OCRAIProvider provider,
        string url,
        string apiKey,
        string model,
        string systemPrompt,
        string userText,
        CancellationToken cancellationToken)
    {
        string title = GetAIProviderDisplayName(provider);
        string lowModel = model.ToLowerInvariant();
        string cacheKey = $"{provider}:{lowModel}";
        HttpClient client = HttpClientFactory.Create();

        async Task<(HttpStatusCode Status, string Body)> SendAsync(Dictionary<string, object?> payload)
        {
            using HttpRequestMessage req = new(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using HttpResponseMessage resp = await client.SendAsync(req, cancellationToken);
            return (resp.StatusCode, await resp.Content.ReadAsStringAsync(cancellationToken));
        }

        Dictionary<string, object?> BuildBasePayload(bool includeTemperature)
        {
            Dictionary<string, object?> payload = new()
            {
                ["model"] = model,
                ["messages"] = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userText }
                }
            };

            if (includeTemperature)
            {
                payload["temperature"] = 0.1;
            }

            return payload;
        }

        HttpStatusCode status;
        string body;

        if (provider == OCRAIProvider.OpenAI &&
            (lowModel.StartsWith("gpt-5", StringComparison.Ordinal) ||
             lowModel.StartsWith("o1", StringComparison.Ordinal) ||
             lowModel.StartsWith("o3", StringComparison.Ordinal) ||
             lowModel.StartsWith("o4", StringComparison.Ordinal)))
        {
            string? effort = ThinkingModeCache.TryGetValue(cacheKey, out string? cachedEffort)
                ? cachedEffort
                : (lowModel.StartsWith("gpt-5", StringComparison.Ordinal) ? "none" : "low");

            bool includeTemp = true;
            Dictionary<string, object?> payload = BuildBasePayload(includeTemp);
            if (effort != null)
            {
                payload["reasoning_effort"] = effort;
            }

            (status, body) = await SendAsync(payload);

            if (status == HttpStatusCode.BadRequest && body.Contains("temperature", StringComparison.OrdinalIgnoreCase))
            {
                includeTemp = false;
                payload.Remove("temperature");
                (status, body) = await SendAsync(payload);
            }

            if (status == HttpStatusCode.BadRequest && payload.ContainsKey("reasoning_effort") && body.Contains("reasoning", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string? fallbackEffort in new[] { "minimal", "low", null })
                {
                    if (string.Equals(fallbackEffort, effort, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    Dictionary<string, object?> retryPayload = BuildBasePayload(includeTemp);
                    if (fallbackEffort != null)
                    {
                        retryPayload["reasoning_effort"] = fallbackEffort;
                    }

                    (status, body) = await SendAsync(retryPayload);
                    if (status == HttpStatusCode.OK)
                    {
                        ThinkingModeCache[cacheKey] = fallbackEffort;
                        break;
                    }
                    if (status != HttpStatusCode.BadRequest)
                    {
                        break;
                    }
                }
            }
        }
        else if (provider == OCRAIProvider.OpenRouter)
        {
            string? mode = ThinkingModeCache.TryGetValue(cacheKey, out string? cachedMode) ? cachedMode : "disable";
            Dictionary<string, object?> payload = BuildBasePayload(true);
            if (mode == "disable")
            {
                payload["reasoning"] = new { enabled = false };
            }
            else if (mode == "low")
            {
                payload["reasoning"] = new { effort = "low" };
            }

            (status, body) = await SendAsync(payload);
            if (status == HttpStatusCode.BadRequest && payload.ContainsKey("reasoning") && body.Contains("reasoning", StringComparison.OrdinalIgnoreCase))
            {
                if (mode == "disable")
                {
                    payload["reasoning"] = new { effort = "low" };
                    (status, body) = await SendAsync(payload);
                    if (status == HttpStatusCode.OK)
                    {
                        ThinkingModeCache[cacheKey] = "low";
                    }
                }

                if (status == HttpStatusCode.BadRequest)
                {
                    payload.Remove("reasoning");
                    (status, body) = await SendAsync(payload);
                    if (status == HttpStatusCode.OK)
                    {
                        ThinkingModeCache[cacheKey] = null;
                    }
                }
            }
        }
        else if (provider == OCRAIProvider.Zai)
        {
            string? mode = ThinkingModeCache.TryGetValue(cacheKey, out string? cachedMode) ? cachedMode : "disable";
            Dictionary<string, object?> payload = BuildBasePayload(true);
            if (mode == "disable")
            {
                payload["thinking"] = new { type = "disabled" };
            }

            (status, body) = await SendAsync(payload);
            if (status == HttpStatusCode.BadRequest && payload.ContainsKey("thinking") && body.Contains("thinking", StringComparison.OrdinalIgnoreCase))
            {
                payload.Remove("thinking");
                (status, body) = await SendAsync(payload);
                if (status == HttpStatusCode.OK)
                {
                    ThinkingModeCache[cacheKey] = null;
                }
            }
        }
        else
        {
            (status, body) = await SendAsync(BuildBasePayload(true));
        }

        if (status != HttpStatusCode.OK)
        {
            throw new InvalidOperationException(FormatAIErrorMessage(title, status, body, apiKey));
        }

        ChatGPTLegacyResponse? parsed = JsonSerializer.Deserialize<ChatGPTLegacyResponse>(body);
        string text = parsed?.choices is { Length: > 0 } ? parsed.choices[0].message?.content ?? string.Empty : string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException(string.Format(Localization.Strings.OCRWindow_Provider_empty_response, title));
        }

        return text;
    }

    private static bool IsHardAIError(HttpStatusCode statusCode, string rawBody)
    {
        int code = (int)statusCode;
        if (code is 401 or 402 or 403)
        {
            return true;
        }

        string lower = rawBody.ToLowerInvariant();
        return code == 400 && (lower.Contains("api key not valid", StringComparison.Ordinal) ||
            lower.Contains("invalid api key", StringComparison.Ordinal));
    }

    private static string FormatAIErrorMessage(string providerTitle, HttpStatusCode statusCode, string rawBody, string? apiKey = null)
    {
        int code = (int)statusCode;
        string extracted = string.Empty;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.TryGetProperty("error", out JsonElement errorEl))
            {
                if (errorEl.ValueKind == JsonValueKind.Object && errorEl.TryGetProperty("message", out JsonElement msgEl))
                {
                    extracted = msgEl.GetString() ?? string.Empty;
                }
                else if (errorEl.ValueKind == JsonValueKind.String)
                {
                    extracted = errorEl.GetString() ?? string.Empty;
                }
            }
            else if (doc.RootElement.TryGetProperty("message", out JsonElement topMsg))
            {
                extracted = topMsg.GetString() ?? string.Empty;
            }
        }
        catch
        {
        }

        extracted = EndpointSecurityHelper.RedactSecrets(extracted.Trim(), apiKey);
        return FormatProviderStatusError(providerTitle, code, extracted);
    }

    private static string CleanAIOutput(string text)
    {
        string cleaned = ClosedThinkTagRegex().Replace(text ?? string.Empty, string.Empty);
        cleaned = OpenThinkTagRegex().Replace(cleaned, string.Empty);
        return cleaned.Trim();
    }

    private static IReadOnlyList<string> ParseAIJsonArrayResponse(string raw, int expectedCount)
    {
        string cleaned = (raw ?? string.Empty).Trim();
        if (cleaned.StartsWith("```", StringComparison.Ordinal))
        {
            int firstNewline = cleaned.IndexOf('\n');
            if (firstNewline >= 0)
            {
                cleaned = cleaned[(firstNewline + 1)..];
            }

            if (cleaned.EndsWith("```", StringComparison.Ordinal))
            {
                cleaned = cleaned[..^3];
            }
            cleaned = cleaned.Trim();
        }

        int arrayStart = cleaned.IndexOf('[');
        int arrayEnd = cleaned.LastIndexOf(']');
        if (arrayStart >= 0 && arrayEnd > arrayStart)
        {
            string jsonSlice = cleaned[arrayStart..(arrayEnd + 1)];
            try
            {
                string[]? parsed = JsonSerializer.Deserialize<string[]>(jsonSlice);
                if (parsed != null && parsed.Length == expectedCount)
                {
                    return parsed;
                }
            }
            catch
            {
            }
        }

        if (expectedCount == 1 && cleaned.Length > 0)
        {
            if (cleaned.StartsWith('"') && cleaned.EndsWith('"'))
            {
                try
                {
                    if (JsonSerializer.Deserialize<string>(cleaned) is string unwrapped)
                    {
                        return [unwrapped];
                    }
                }
                catch
                {
                }
            }

            if (!cleaned.StartsWith('[') && !cleaned.StartsWith('{'))
            {
                return [cleaned];
            }
        }

        throw new InvalidOperationException(Localization.Strings.OCRWindow_AI_unexpected_format);
    }

}
