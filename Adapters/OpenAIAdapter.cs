using LetheAISharp.Files;
using LetheAISharp.LLM;
using LetheAISharp.SearchAPI;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using OpenAI.Chat;
using System.Text;

namespace LetheAISharp.API
{
    /// <summary>
    /// Adapter for OpenAI-compatible backends (we'll see later)
    /// </summary>
    public class OpenAIAdapter : ILLMServiceClient, IDisposable
    {
        public event EventHandler<LLMTokenStreamingEventArgs>? TokenReceived;
        public event EventHandler<ToolActivityEventArgs>? ToolActivity;

        private readonly OpenAI_APIClient _client;
        private readonly HttpClient _httpClient;
        private readonly HttpClient _inferenceClient;
        private readonly WebSearchAPI webSearchClient;
        private CancellationTokenSource? cts;
        private readonly Lock _ctsLock = new();

        public CompletionType CompletionType { get; set; } = CompletionType.Chat;
        public List<CompletionType> AvailCompletionTypes => [ CompletionType.Chat ];

        public bool SupportsStreaming => true;
        public bool SupportsTTS => false;
        public bool SupportsVision => true;
        public bool SupportsWebSearch => true;
        public bool SupportsStateSave => false;
        public bool SupportsSchema => true;
        public bool SupportsToolCalls { get; private set; } = true;
        public bool SupportParallelToolCall => LLMEngine.Settings.BackendParallelToolCalls ?? false;
        public bool SupportsThinking => true;
        public bool SupportPreserveReasoning => true;

        public bool AllowPrefill => LLMEngine.Settings.BackendChatAllowPrefill ?? true;

        public OpenAIAdapter(HttpClient httpClient, HttpClient? inferenceClient = null)
        {
            _httpClient = httpClient;
            _httpClient.BaseAddress = new Uri(LLMEngine.Settings.BackendUrl);
            _inferenceClient = inferenceClient ?? httpClient;
            _inferenceClient.BaseAddress = _httpClient.BaseAddress;
            _client = new OpenAI_APIClient(_httpClient, _inferenceClient);
            webSearchClient = new WebSearchAPI();

            //Hook into the OpenAI streaming event and adapt it to our interface's event
            _client.StreamingMessageReceived += (sender, e) =>
            {
                TokenReceived?.Invoke(this, new LLMTokenStreamingEventArgs(e.Token, e.FinishReason, e.ToolCallRecords, e.ReasoningToken));
            };
            _client.ToolActivity += (sender, e) => ToolActivity?.Invoke(this, e);
}

        public string BaseUrl
        {
            get => LLMEngine.Settings.BackendUrl;
            set
            {
                LLMEngine.Settings.BackendUrl = value;
                _httpClient.BaseAddress = new Uri(LLMEngine.Settings.BackendUrl);
                _inferenceClient.BaseAddress = _httpClient.BaseAddress;
            }
        }

        public void UpdateSearchProvider()
        {
            webSearchClient.SwitchProvider(LLMEngine.Settings.WebSearchAPI, LLMEngine.Settings.WebSearchBraveAPIKey);
        }

        public async Task<int> GetMaxContextLength()
        {
            // OpenAI doesn't have a direct endpoint for this
            // Use model info to determine context length
            // var modelInfo = await _client.GetModelInfo("default").ConfigureAwait(false);
            // Parse context length from model info or use a default
            LLMEngine.Logger?.LogWarning("GetMaxContextLength is not implemented for OpenAIAdapter, returning default {MaxTotalTokens}", LLMEngine.Settings.MaxTotalTokens);
            return await Task.FromResult(LLMEngine.Settings.MaxTotalTokens).ConfigureAwait(false);
        }

        /// <summary>
        /// Get the default model info (first one if multiple loaded)
        /// </summary>
        /// <returns></returns>
        public async Task<string> GetModelInfo()
        {
            var info = await _client.GetModelInfo().ConfigureAwait(false);
            return info.Id;
        }

        public async Task<string> GetBackendInfo()
        {
            return await _client.GetBackendInfo().ConfigureAwait(false);
        }

        /// <summary>
        /// Starts a new abortable call. The returned token is linked to <paramref name="external"/>, so it is cancelled
        /// either by <see cref="AbortGenerationSync"/> or by the caller's token (already cancelled stays cancelled).
        /// </summary>
        private CancellationToken BeginCall(CancellationToken external)
        {
            lock (_ctsLock)
            {
                cts?.Dispose(); // Dispose old token source
                cts = CancellationTokenSource.CreateLinkedTokenSource(external);
                return cts.Token;
            }
        }

        public async Task<string> GenerateText(object parameters, CancellationToken ct = default)
        {
            if (parameters is not ChatRequest input)
                throw new ArgumentException("Parameters must be of type ChatRequest");
            var token = BeginCall(ct);
            var param = input;
            try
            {
                var result = await _client.ChatCompletion(param, token).ConfigureAwait(false);
                var res = result?.Message?.Content?.ToString();
                if (!string.IsNullOrEmpty(result?.Message?.ReasoningContent))
                {
                    LLMEngine.Logger?.LogInformation("[OpenAI API] Reasoning content: {Reasoning}", result.Message.ReasoningContent.RemoveNewLines());
                }
                if (string.Equals(result?.FinishReason, "length", StringComparison.OrdinalIgnoreCase))
                {
                    LLMEngine.Logger?.LogWarning("[OpenAI API] Chat completion hit max_tokens ({MaxTokens}); output may be truncated.", param.MaxTokens);
                }
                return res ?? string.Empty;
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                LLMEngine.Logger?.LogInformation("[OpenAI API] GenerateText cancelled.");
                return string.Empty;
            }
            catch (Exception ex)
            {
                LLMEngine.Logger?.LogError(ex, "[OpenAI API] Error during GenerateText: {Message}", ex.Message);
                return string.Empty;
            }
        }

        public async Task GenerateTextStreaming(object parameters, CancellationToken ct = default)
        {
            if (parameters is not ChatRequest input)
                throw new ArgumentException("Parameters must be of type ChatRequest");
            var token = BeginCall(ct);
            await _client.StreamChatCompletion(input, token).ConfigureAwait(false);
        }

        public IPromptBuilder GetPromptBuilder()
        {
            return new ChatPromptBuilder();
        }

        public async Task<bool> AbortGeneration()
        {
            return await Task.FromResult(AbortGenerationSync());
        }

        public bool AbortGenerationSync()
        {
            lock (_ctsLock)
            {
                if (cts != null && !cts.IsCancellationRequested)
                {
                    cts.Cancel();
                    return true;
                }
                return false;
            }
        }

        public async Task<int> CountTokens(string text)
        {
            return await Task.FromResult(_client.CountTokens(text));
        }

        public int CountTokensSync(string text)
        {
            return _client.CountTokens(text);
        }

        public int CountMessageTokens(List<SingleMessage> messages)
        {
            var thinkingLeft = ChatPromptBuilder.GetPreserveThinkingBudget();
            var totalstring = new StringBuilder();
            for (int i = messages.Count - 1; i >= 0; i--)
            {
                var message = messages[i];
                totalstring.Append(message.ToTextCompletion());
                if (thinkingLeft > 0 && message.Role == AuthorRole.Assistant && !string.IsNullOrWhiteSpace(message.ThinkBlock))
                {
                    totalstring.Append(message.ThinkBlock);
                    thinkingLeft--;
                }
            }
            var full = totalstring.ToString();
            return string.IsNullOrEmpty(full) ? 0 : CountTokensSync(full) + (messages.Count * 8);
        }

        public async Task<byte[]> TextToSpeech(string text, string voice)
        {
            // OpenAI does not support TTS directly
            return await Task.FromResult(Array.Empty<byte>());
        }

        public async Task<string> WebSearch(string query)
        {
            if (!SupportsWebSearch)
                return string.Empty;
            var res = await webSearchClient.SearchAndEnrichAsync(query, LLMEngine.Settings.WebSearchResultsPerQuery, LLMEngine.Settings.WebSearchDetailedResults).ConfigureAwait(false);
            // Convert results to a common format
            return JsonConvert.SerializeObject(res);
        }

        public async Task<bool> CheckBackend()
        {
            try
            {
                var res = await _client.GetModelList().ConfigureAwait(false);
                return res != null;

            }
            catch (Exception)
            {
                // Handle the exception
                return false;
            }
        }

        public Task<bool> SaveKVState(int value)
        {
            throw new NotSupportedException("OpenAI API does not support KV cache manipulation");
        }

        public Task<bool> LoadKVState(int value)
        {
            throw new NotSupportedException("OpenAI API does not support KV cache manipulation");
        }
         
        public Task<bool> ClearKVStates()
        {
            throw new NotSupportedException("OpenAI API does not support KV cache manipulation");
        }

        public async Task<string> SchemaToGrammar(Type jsonclass)
        {
            OpenAI.JsonSchema jsonSchema = jsonclass;
            var res = jsonSchema.Schema.ToJsonString();
            return await Task.FromResult(res!).ConfigureAwait(false);
        }

        public void Dispose()
        {
            cts?.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}