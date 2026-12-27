using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinGovernor.Models;

namespace WinGovernor.Services.Storage
{
    /// <summary>
    /// Optional, off-by-default BYOK OpenAI-compatible client for explaining Unknown storage groups.
    /// Sends only aggregate metadata (relative label, owner, role, logical bytes, file count).
    /// Supports a single API key with no PAT pools or token rotation.
    /// </summary>
    internal sealed class StorageAiAdvisorService
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        private readonly HttpClient _httpClient;
        private readonly AdvisorSecretStore _secretStore;
        private readonly Func<StorageAdvisorSettings> _settingsProvider;

        public StorageAiAdvisorService(
            HttpClient httpClient,
            AdvisorSecretStore secretStore,
            Func<StorageAdvisorSettings>? settingsProvider = null)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
            _settingsProvider = settingsProvider ?? AppPreferences.BuildAdvisorSettings;
        }

        public static string BuildChatCompletionsUrl(string baseUrl)
        {
            string trimmed = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
            if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                return trimmed;
            return $"{trimmed}/chat/completions";
        }

        public static bool TryValidateBaseUrl(string? baseUrl, out Uri? endpointUri, out string error)
        {
            endpointUri = null;
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                error = "Base URL is required.";
                return false;
            }

            string candidate = BuildChatCompletionsUrl(baseUrl);
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? parsed))
            {
                error = "Base URL is not a valid absolute URL.";
                return false;
            }

            if (parsed.Scheme != Uri.UriSchemeHttps &&
                !(parsed.Scheme == Uri.UriSchemeHttp && parsed.IsLoopback))
            {
                error = "Base URL must use HTTPS (HTTP is allowed only for loopback addresses).";
                return false;
            }

            endpointUri = parsed;
            error = string.Empty;
            return true;
        }

        public static IReadOnlyList<StorageAdvisorGroupInput> CapGroups(
            IEnumerable<StorageClassificationItem> classifiedItems,
            int maxGroups,
            out int cappedCount)
        {
            int effectiveCap = Math.Clamp(
                maxGroups,
                StorageAdvisorConstants.MinGroupsPerRequest,
                StorageAdvisorConstants.MaxGroupsPerRequest);

            var unknowns = (classifiedItems ?? Array.Empty<StorageClassificationItem>())
                .Where(static i => i.Classification.Confidence == StorageConfidence.Unknown)
                .OrderByDescending(static i => i.LogicalBytes)
                .ToList();

            var selected = unknowns
                .Take(effectiveCap)
                .Select(static i => new StorageAdvisorGroupInput(
                    RelativeLabel: i.RelativeLabel,
                    Owner: i.Classification.Owner,
                    Role: i.Classification.Role,
                    LogicalBytes: i.LogicalBytes,
                    FileCount: i.FileCount))
                .ToList();

            cappedCount = Math.Max(0, unknowns.Count - selected.Count);
            return selected;
        }

        public async Task<StorageAdvisorResult> AnalyzeUnknownGroupsAsync(
            IEnumerable<StorageClassificationItem> classifiedItems,
            CancellationToken cancellationToken = default)
        {
            StorageAdvisorSettings settings = _settingsProvider();
            if (!settings.Enabled)
                return StorageAdvisorResult.Skip("AI Advisor is disabled.");

            if (!settings.ConsentAccepted)
                return StorageAdvisorResult.Skip("Consent disclosure must be accepted before making any outbound call.");

            string? apiKey = _secretStore.LoadApiKey();
            if (string.IsNullOrWhiteSpace(apiKey))
                return StorageAdvisorResult.Skip("No API key is configured.");

            if (!TryValidateBaseUrl(settings.BaseUrl, out Uri? endpointUri, out string urlError) || endpointUri == null)
                return StorageAdvisorResult.Fail(urlError);

            string model = settings.Model?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(model))
                return StorageAdvisorResult.Fail("Model name is required.");

            IReadOnlyList<StorageAdvisorGroupInput> payloadGroups = CapGroups(
                classifiedItems,
                settings.EffectiveMaxGroupsPerRequest,
                out int cappedCount);

            if (payloadGroups.Count == 0)
            {
                return new StorageAdvisorResult(
                    Succeeded: true,
                    Skipped: true,
                    Message: "No Unknown groups to analyze.",
                    SentCount: 0,
                    CappedCount: 0,
                    Suggestions: Array.Empty<StorageAdvisorSuggestion>());
            }

            string userPayload = JsonSerializer.Serialize(new
            {
                groups = payloadGroups.Select(static g => new
                {
                    label = g.RelativeLabel,
                    owner = g.Owner,
                    role = g.Role.ToString(),
                    logicalBytes = g.LogicalBytes,
                    fileCount = g.FileCount
                })
            }, JsonOptions);

            var requestBody = new
            {
                model,
                temperature = 0.0,
                messages = new[]
                {
                    new
                    {
                        role = "system",
                        content = "You are a read-only Windows storage metadata advisor. Explain what each Unknown directory group likely is and suggest safe inspection steps. Never recommend automatic deletion. Respond with JSON: {\"suggestions\":[{\"relativeLabel\":\"...\",\"summary\":\"...\",\"suggestedAction\":\"...\"}]}."
                    },
                    new
                    {
                        role = "user",
                        content = userPayload
                    }
                }
            };

            using var request = CreateAuthorizedPost(endpointUri, apiKey, requestBody);
            try
            {
                using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken);
                string body = await response.Content.ReadAsStringAsync(cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    return StorageAdvisorResult.Fail(
                        $"Endpoint returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase ?? "error"}).",
                        sentCount: payloadGroups.Count,
                        cappedCount: cappedCount);
                }

                IReadOnlyList<StorageAdvisorSuggestion> suggestions = ParseSuggestions(body, payloadGroups);
                string capNote = cappedCount > 0 ? $" ({cappedCount} additional Unknown groups capped.)" : string.Empty;
                return new StorageAdvisorResult(
                    Succeeded: true,
                    Skipped: false,
                    Message: $"Received {suggestions.Count} suggestion(s) for {payloadGroups.Count} Unknown group(s).{capNote}",
                    SentCount: payloadGroups.Count,
                    CappedCount: cappedCount,
                    Suggestions: suggestions);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return StorageAdvisorResult.Fail("AI Advisor request was cancelled.", payloadGroups.Count, cappedCount);
            }
            catch (TaskCanceledException)
            {
                return StorageAdvisorResult.Fail("AI Advisor request timed out.", payloadGroups.Count, cappedCount);
            }
            catch (HttpRequestException ex)
            {
                return StorageAdvisorResult.Fail($"Network error: {ex.Message}", payloadGroups.Count, cappedCount);
            }
            catch (Exception ex)
            {
                return StorageAdvisorResult.Fail($"Advisor error ({ex.GetType().Name}).", payloadGroups.Count, cappedCount);
            }
        }

        public async Task<StorageAdvisorTestResult> TestConnectionAsync(
            StorageAdvisorSettings? overrideSettings = null,
            string? overrideApiKey = null,
            CancellationToken cancellationToken = default)
        {
            StorageAdvisorSettings settings = overrideSettings ?? _settingsProvider();
            if (!settings.ConsentAccepted)
                return new StorageAdvisorTestResult(false, null, "Accept the data disclosure before testing the connection.");

            string? apiKey = overrideApiKey ?? _secretStore.LoadApiKey();
            if (string.IsNullOrWhiteSpace(apiKey))
                return new StorageAdvisorTestResult(false, null, "Enter and save an API key before testing.");

            if (!TryValidateBaseUrl(settings.BaseUrl, out Uri? endpointUri, out string urlError) || endpointUri == null)
                return new StorageAdvisorTestResult(false, null, urlError);

            string model = settings.Model?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(model))
                return new StorageAdvisorTestResult(false, null, "Model name is required.");

            var pingBody = new
            {
                model,
                max_tokens = 1,
                temperature = 0.0,
                messages = new[]
                {
                    new { role = "user", content = "ping" }
                }
            };

            using var request = CreateAuthorizedPost(endpointUri, apiKey, pingBody);
            try
            {
                using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken);
                int status = (int)response.StatusCode;
                if (!response.IsSuccessStatusCode)
                {
                    string hint = status switch
                    {
                        401 => "Unauthorized — check your API key.",
                        403 => "Forbidden — check endpoint permissions.",
                        404 => "Endpoint not found — verify the base URL.",
                        429 => "Rate limited by provider.",
                        _ => response.ReasonPhrase ?? "Request failed."
                    };
                    return new StorageAdvisorTestResult(false, status, $"HTTP {status}: {hint}");
                }

                return new StorageAdvisorTestResult(true, status, $"Connection succeeded (HTTP {status}).");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new StorageAdvisorTestResult(false, null, "Connection test cancelled.");
            }
            catch (TaskCanceledException)
            {
                return new StorageAdvisorTestResult(false, null, "Connection test timed out.");
            }
            catch (HttpRequestException ex)
            {
                return new StorageAdvisorTestResult(false, null, $"Network error: {ex.Message}");
            }
            catch (Exception ex)
            {
                return new StorageAdvisorTestResult(false, null, $"Connection test failed ({ex.GetType().Name}).");
            }
        }

        private static HttpRequestMessage CreateAuthorizedPost(Uri endpointUri, string apiKey, object body)
        {
            string json = JsonSerializer.Serialize(body, JsonOptions);
            var request = new HttpRequestMessage(HttpMethod.Post, endpointUri)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
            return request;
        }

        private static IReadOnlyList<StorageAdvisorSuggestion> ParseSuggestions(
            string responseBody,
            IReadOnlyList<StorageAdvisorGroupInput> fallbackGroups)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(responseBody);
                if (!doc.RootElement.TryGetProperty("choices", out JsonElement choices) ||
                    choices.ValueKind != JsonValueKind.Array ||
                    choices.GetArrayLength() == 0)
                {
                    return Array.Empty<StorageAdvisorSuggestion>();
                }

                string? content = choices[0]
                    .GetProperty("message")
                    .GetProperty("content")
                    .GetString();

                if (string.IsNullOrWhiteSpace(content))
                    return Array.Empty<StorageAdvisorSuggestion>();

                try
                {
                    using JsonDocument inner = JsonDocument.Parse(content);
                    if (inner.RootElement.TryGetProperty("suggestions", out JsonElement arr) &&
                        arr.ValueKind == JsonValueKind.Array)
                    {
                        var results = new List<StorageAdvisorSuggestion>();
                        foreach (JsonElement item in arr.EnumerateArray())
                        {
                            string label = item.TryGetProperty("relativeLabel", out JsonElement l) ? l.GetString() ?? "" : "";
                            string summary = item.TryGetProperty("summary", out JsonElement s) ? s.GetString() ?? "" : "";
                            string action = item.TryGetProperty("suggestedAction", out JsonElement a) ? a.GetString() ?? "" : "";
                            if (!string.IsNullOrWhiteSpace(label) || !string.IsNullOrWhiteSpace(summary))
                                results.Add(new StorageAdvisorSuggestion(label, summary, action));
                        }
                        if (results.Count > 0)
                            return results;
                    }
                }
                catch (JsonException)
                {
                    // Fall back to returning the plain text response once for the first group.
                }

                string fallbackLabel = fallbackGroups.Count > 0 ? fallbackGroups[0].RelativeLabel : "Unknown";
                return new[]
                {
                    new StorageAdvisorSuggestion(
                        fallbackLabel,
                        content.Trim(),
                        "Inspect manually before making any changes.")
                };
            }
            catch (Exception)
            {
                return Array.Empty<StorageAdvisorSuggestion>();
            }
        }
    }
}
