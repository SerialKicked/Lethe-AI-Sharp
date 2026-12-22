using System.Net;
using LetheAISharp.LLM;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace LetheAISharp.SearchAPI
{
    /// <summary>
    /// Brave Search API provider.
    /// </summary>
    public class BraveSearchProvider(HttpClient httpClient, string apiKey) : ISearchProvider
    {
        private const string EndpointBase = "https://api.search.brave.com/res/v1/web/search";

        // Polite pacing for Brave's free-tier 1 request/second limit.
        private static readonly SemaphoreSlim RateGate = new(1, 1);
        private static DateTime _lastRequestUtc = DateTime.MinValue;
        private static readonly TimeSpan MinRequestInterval = TimeSpan.FromMilliseconds(1050);

        public string ProviderName => "Brave";

        /// <summary>
        /// Runs a Brave web search query and returns structured results.
        /// Throws <see cref="WebSearchException"/> on missing/invalid API key, quota errors, or HTTP/network failures.
        /// </summary>
        public async Task<List<SearchResult>> SearchAsync(string query, int maxResults)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new WebSearchException(
                    "No Brave Search API key is configured. Open Settings -> Web Search and enter your Brave API key.",
                    HttpStatusCode.Unauthorized,
                    isAuthenticationError: true);
            }

            var url = $"{EndpointBase}?q={Uri.EscapeDataString(query.SanitizeSearchQuery())}&count={maxResults}";
            var content = await SendBraveRequestAsync(httpClient, url, apiKey, CancellationToken.None).ConfigureAwait(false);

            try
            {
                var searchResponse = JsonConvert.DeserializeObject<BraveSearchResponse>(content);
                return searchResponse?.Web?.Results?.Select(r => new SearchResult
                {
                    Title = r.Title ?? string.Empty,
                    Url = r.Url ?? string.Empty,
                    Description = r.Description ?? string.Empty,
                    Published = r.Published ?? string.Empty
                }).ToList() ?? [];
            }
            catch (JsonException ex)
            {
                LLMEngine.Logger?.LogError(ex, "[Brave Search] Failed to parse API response JSON.");
                throw new WebSearchException($"Brave Search returned an unreadable response: {ex.Message}", innerException: ex);
            }
        }

        /// <summary>
        /// Verifies that the supplied Brave Search API key is accepted by Brave's servers.
        /// Throws <see cref="WebSearchException"/> with a clear explanation if validation fails.
        /// </summary>
        public static async Task ValidateApiKeyAsync(HttpClient httpClient, string apiKey, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new WebSearchException(
                    "No Brave Search API key is configured. Open Settings -> Web Search and enter your Brave API key.",
                    HttpStatusCode.Unauthorized,
                    isAuthenticationError: true);
            }

            var url = $"{EndpointBase}?q=test&count=1";
            await SendBraveRequestAsync(httpClient, url, apiKey, ct).ConfigureAwait(false);
        }

        private static async Task<string> SendBraveRequestAsync(HttpClient client, string url, string key, CancellationToken ct)
        {
            var trimmedKey = key.Trim();

            await RateGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var elapsed = DateTime.UtcNow - _lastRequestUtc;
                if (elapsed < MinRequestInterval)
                    await Task.Delay(MinRequestInterval - elapsed, ct).ConfigureAwait(false);

                _lastRequestUtc = DateTime.UtcNow;

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("X-Subscription-Token", trimmedKey);
                request.Headers.TryAddWithoutValidation("Accept", "application/json");

                using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                    return body;

                ThrowForHttpError(response.StatusCode, response.ReasonPhrase, body);
                return string.Empty; // unreachable
            }
            catch (WebSearchException)
            {
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (TaskCanceledException ex)
            {
                LLMEngine.Logger?.LogWarning(ex, "[Brave Search] Request timed out.");
                throw new WebSearchException("Brave Search API request timed out. Check your internet connection and try again.", innerException: ex);
            }
            catch (HttpRequestException ex)
            {
                LLMEngine.Logger?.LogError(ex, "[Brave Search] HTTP request error: {Message}", ex.Message);
                throw new WebSearchException($"Could not reach Brave Search API: {ex.Message}", ex.StatusCode, innerException: ex);
            }
            finally
            {
                RateGate.Release();
            }
        }

        private static void ThrowForHttpError(HttpStatusCode status, string? reasonPhrase, string body)
        {
            var detail = ExtractBraveErrorDetail(body);
            var detailSuffix = string.IsNullOrWhiteSpace(detail) ? string.Empty : $" ({detail})";

            switch (status)
            {
                case HttpStatusCode.Unauthorized:
                case HttpStatusCode.Forbidden:
                    throw new WebSearchException(
                        $"Brave Search API key was rejected (HTTP {(int)status}). Check that your Brave Search API key is valid and active in Settings -> Web Search.{detailSuffix}",
                        status,
                        isAuthenticationError: true);

                case HttpStatusCode.UnprocessableEntity:
                    bool looksLikeTokenError =
                        body.Contains("token", StringComparison.OrdinalIgnoreCase) ||
                        body.Contains("subscription", StringComparison.OrdinalIgnoreCase) ||
                        body.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
                        body.Contains("key", StringComparison.OrdinalIgnoreCase);

                    throw new WebSearchException(
                        looksLikeTokenError
                            ? $"Brave Search rejected the API key format (HTTP 422). Verify your Brave Search API key in Settings -> Web Search.{detailSuffix}"
                            : $"Brave Search rejected the search request (HTTP 422).{detailSuffix}",
                        status,
                        isAuthenticationError: looksLikeTokenError);

                case HttpStatusCode.TooManyRequests:
                    throw new WebSearchException(
                        $"Brave Search API rate limit or monthly quota exceeded (HTTP 429). Wait a moment or check your Brave API plan.{detailSuffix}",
                        status,
                        isRateLimitError: true);

                default:
                    throw new WebSearchException(
                        $"Brave Search API returned HTTP {(int)status} {reasonPhrase ?? string.Empty}.{detailSuffix}".Trim(),
                        status);
            }
        }

        private static string ExtractBraveErrorDetail(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return string.Empty;

            try
            {
                var err = JsonConvert.DeserializeObject<BraveErrorEnvelope>(body);
                if (!string.IsNullOrWhiteSpace(err?.Error?.Detail))
                    return err.Error.Detail.Trim();
                if (!string.IsNullOrWhiteSpace(err?.Error?.Code))
                    return err.Error.Code.Trim();
                if (!string.IsNullOrWhiteSpace(err?.Message))
                    return err.Message.Trim();
            }
            catch
            {
                // Non-JSON error response; fall through safely.
            }

            return string.Empty;
        }

        private class BraveErrorEnvelope
        {
            [JsonProperty("error")]
            public BraveErrorInfo? Error { get; set; }

            [JsonProperty("message")]
            public string? Message { get; set; }
        }

        private class BraveErrorInfo
        {
            [JsonProperty("code")]
            public string? Code { get; set; }

            [JsonProperty("detail")]
            public string? Detail { get; set; }
        }

        private class BraveSearchResponse
        {
            [JsonProperty("web")]
            public WebResults? Web { get; set; }
        }

        private class WebResults
        {
            [JsonProperty("results")]
            public List<BraveResult>? Results { get; set; }
        }

        private class BraveResult
        {
            [JsonProperty("title")]
            public string? Title { get; set; }

            [JsonProperty("url")]
            public string? Url { get; set; }

            [JsonProperty("description")]
            public string? Description { get; set; }

            [JsonProperty("published")]
            public string? Published { get; set; }
        }
    }
}
