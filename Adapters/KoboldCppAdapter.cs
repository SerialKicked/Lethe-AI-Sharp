using LetheAISharp.Files;
using LetheAISharp.LLM;
using LetheAISharp.SearchAPI;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Schema.Generation;
using System;
using System.Text;

namespace LetheAISharp.API
{

    /// <summary>
    /// Adapter for KoboldCpp backend
    /// </summary>
    public class KoboldCppAdapter : ILLMServiceClient
    {
        private readonly KoboldCppClient _client;
        private readonly HttpClient _httpClient;
        private readonly HttpClient _inferenceClient;
        private readonly WebSearchAPI webSearchClient;
        private readonly JSchemaGenerator schemaGenerator = new();
        private bool koboldDDGAvailable = false;

        public event EventHandler<LLMTokenStreamingEventArgs>? TokenReceived;

        public KoboldCppAdapter(HttpClient httpClient, HttpClient? inferenceClient = null)
        {
            _httpClient = httpClient;
            _httpClient.BaseAddress = new Uri(LLMEngine.Settings.BackendUrl);
            _inferenceClient = inferenceClient ?? httpClient;
            _inferenceClient.BaseAddress = _httpClient.BaseAddress;
            _client = new KoboldCppClient(httpClient, _inferenceClient);
            webSearchClient = new WebSearchAPI();

            // Hook into the KoboldCpp streaming event and adapt it to our interface's event
            _client.StreamingMessageReceived += (sender, e) =>
            {
                TokenReceived?.Invoke(this, new LLMTokenStreamingEventArgs(
                    e.Data.token,
                    e.Data.finish_reason
                ));
            };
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

        public CompletionType CompletionType { get; set; } = CompletionType.Text;
        public List<CompletionType> AvailCompletionTypes => [ CompletionType.Text ];

        public void UpdateSearchProvider()
        {
            webSearchClient.SwitchProvider(LLMEngine.Settings.WebSearchAPI, LLMEngine.Settings.WebSearchBraveAPIKey);
        }

        public async Task<int> GetMaxContextLength()
        {
            var result = await _client.TrueMaxContextLengthAsync().ConfigureAwait(false);
            return result.Value;
        }

        public async Task<string> GetModelInfo()
        {
            var info = await _client.ModelAsync().ConfigureAwait(false);
            var index = info.Result.IndexOf('/');
            return index > 0 ? info.Result[(index + 1)..] : info.Result;
        }

        public async Task<string> GetBackendInfo()
        {
            var engine = await _client.ExtraVersionAsync().ConfigureAwait(false);
            if (engine?.result == null)
                return "Engine Not Supported";
            SupportsTTS = engine.tts;
            SupportsVision = engine.vision;
            koboldDDGAvailable = engine.websearch;
            return $"{engine.result} {engine.version}";
        }

        public async Task<string> GenerateText(object parameters, CancellationToken ct = default)
        {
            if (parameters is not GenerationInput input)
                throw new ArgumentException("Parameters must be of type GenerationInput");
            try
            {
                var result = await _client.GenerateAsync(input, ct).ConfigureAwait(false);
                if (result is null)
                    return string.Empty;
                return string.Join("", result.Results.Select(r => r.Text));
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return string.Empty;
            }
        }

        public async Task GenerateTextStreaming(object parameters, CancellationToken ct = default)
        {
            if (parameters is not GenerationInput input)
                throw new ArgumentException("Parameters must be of type GenerationInput");
            try
            {
                await _client.GenerateTextStreamAsync(input, ct).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                // Cancelled: the engine reports it, and also asks the server to abort (AbortGenerationSync).
            }
            catch (Exception ex)
            {
                LLMEngine.Logger?.LogError(ex, "Error during generation: {ex}", ex.Message);
            }
        }

        public async Task<bool> AbortGeneration()
        {
            var result = await _client.AbortAsync(new GenkeyData()).ConfigureAwait(false);
            return result.Success;
        }

        public async Task<int> CountTokens(string text)
        {
            var result = await _client.TokencountAsync(new KcppPrompt { Prompt = text }).ConfigureAwait(false);
            return result.Value;
        }

        public int CountTokensSync(string text)
        {
            return _client.TokencountSync(new KcppPrompt { Prompt = text }).Value;
        }

        public async Task<byte[]> TextToSpeech(string text, string voice)
        {
            if (!SupportsTTS)
                return [];
            return await _client.TextToSpeechAsync(new TextToSpeechInput { Input = text, Voice = voice }).ConfigureAwait(false);
        }

        public async Task<string> WebSearch(string query)
        {
            if (!SupportsWebSearch)
                return string.Empty;
            if (LLMEngine.Settings.WebSearchAPI == BackendSearchAPI.Brave || (LLMEngine.Settings.WebSearchAPI == BackendSearchAPI.DuckDuckGo && !koboldDDGAvailable))
            {
                var res = await webSearchClient.SearchAndEnrichAsync(query, LLMEngine.Settings.WebSearchResultsPerQuery, LLMEngine.Settings.WebSearchDetailedResults).ConfigureAwait(false);
                return JsonConvert.SerializeObject(res);
            }
            else
            {
                var res = await _client.WebQueryAsync(new WebQuery { q = query }).ConfigureAwait(false);
                foreach (var item in res)
                {
                    if (!string.IsNullOrEmpty(item.Url) && string.IsNullOrEmpty(item.FullContent))
                    {
                        item.FullContent = await webSearchClient.ExtractContentLocallyAsync(item.Url).ConfigureAwait(false);
                    }
                    item.ContentExtracted = !string.IsNullOrEmpty(item.FullContent);
                }
                return JsonConvert.SerializeObject(res);
            }
        }

        public async Task<string> ImageCaption(byte[] imageData)
        {
            var base64Image = Convert.ToBase64String(imageData);
            var result = await _client.InterrogateAsync(new KcppCaptionQuery { Image = base64Image }).ConfigureAwait(false);
            return result.Caption;
        }

        public bool AbortGenerationSync()
        {
            return  _client.AbortSync(new GenkeyData()).Success;
        }

        public async Task<bool> CheckBackend()
        {
            try
            {
                var res = await _client.ExtraVersionAsync().ConfigureAwait(false);
                return res != null;

            }
            catch (Exception)
            {
                // Handle the exception
                return false;
            }
        }

        public IPromptBuilder GetPromptBuilder()
        {
            return new TextPromptBuilder();
        }

        public async Task<bool> SaveKVState(int value)
        {
            var res = await _client.SaveKVState(value).ConfigureAwait(false);
            return res.success;
        }

        public async Task<bool> LoadKVState(int value)
        {
            var res = await _client.LoadKVState(value).ConfigureAwait(false);
            return res.success;
        }

        public async Task<bool> ClearKVStates()
        {
            var res = await _client.ClearKVState().ConfigureAwait(false);
            return res.success;
        }

        public async Task<string> SchemaToGrammar(Type jsonclass)
        {
            if (LLMEngine.Settings.ForceInternalGrammar)
            {
                var gram = GbnfConverter.Convert(jsonclass);
                return await Task.FromResult(gram);
            }

            // Using NewtonSoft
            var schemanewton = schemaGenerator.Generate(jsonclass);
            var jsonnewton = schemanewton.ToString(); // <- note it returns a json, it's not the default tostring.
            var apiPayloadNewton = new GrammarQuery
            {
                schema = JObject.Parse(jsonnewton!)
            };

            var res = await _client.SchemaToGrammar(apiPayloadNewton).ConfigureAwait(false);
            if (res.success)
            {
                return res.result;
            }
            else
            {
                throw new Exception($"Failed to convert schema to grammar");
            }
        }

        public int CountMessageTokens(List<SingleMessage> messages)
        {
            var totalstring = new StringBuilder();
            foreach (var message in messages)
                totalstring.Append(message.ToTextCompletion());
            var full = totalstring.ToString();
            return string.IsNullOrEmpty(full) ? 0 : CountTokensSync(full);
        }

        public bool SupportsStreaming => true;
        public bool SupportsTTS { get; private set; } = false;
        public bool SupportsVision { get; private set; } = false;
        public bool SupportsWebSearch { get; private set; } = true;
        public bool SupportsStateSave { get; private set; } = true;
        public bool SupportsSchema { get; private set; } = true;
        public bool SupportsToolCalls { get; private set; } = false;
        public bool SupportParallelToolCall => false;
        public bool SupportPreserveReasoning => false;
        public bool AllowPrefill => true;
    }
}