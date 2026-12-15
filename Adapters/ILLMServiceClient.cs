using LetheAISharp.Files;
using LetheAISharp.LLM;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LetheAISharp.API
{

    public enum CompletionType { Text, Chat }

    /// <summary>
    /// Arguments for text token streaming events
    /// </summary>
    public class LLMTokenStreamingEventArgs(string token, string? finishReason, List<ToolCallRecord>? toolCallRecords = null, string? reasoningToken = null) : EventArgs
    {
        /// <summary>
        /// The visible token text that was generated.
        /// </summary>
        public string Token { get; } = token;

        /// <summary>
        /// Chain-of-thought / reasoning content delivered through a separate streaming field
        /// (e.g. the <c>reasoning_content</c> property emitted by llama.cpp / vLLM and other
        /// OpenAI-compatible backends). When populated, the engine routes it directly into
        /// the thinking channel without running the inline-tag parser.
        /// </summary>
        public string? ReasoningToken { get; } = reasoningToken;

        /// <summary>
        /// Reason why generation finished (null/empty during streaming, "stop"/"length" when complete)
        /// </summary>
        public string? FinishReason { get; } = finishReason;

        /// <summary>
        /// Tool call records accumulated during any tool-calling rounds that preceded this completion.
        /// Populated only on the final completion event (when <see cref="IsComplete"/> is true).
        /// </summary>
        public List<ToolCallRecord>? ToolCallRecords { get; } = toolCallRecords;

        /// <summary>
        /// Whether this is the final streaming event
        /// </summary>
        public bool IsComplete => !string.IsNullOrEmpty(FinishReason) && FinishReason != "null";
    }

    /// <summary>
    /// Live notification about a tool call a tool-capable client is executing mid-turn. Raised once when the
    /// call is about to run (<see cref="Record"/> null) and once when it has finished (<see cref="Record"/>
    /// populated). Lets an application render tool activity as it happens instead of discovering the calls
    /// from the completion's <see cref="LLMTokenStreamingEventArgs.ToolCallRecords"/> after the fact.
    /// </summary>
    public class ToolActivityEventArgs(ToolCallInfo call, ToolCallRecord? record = null) : EventArgs
    {
        /// <summary> The call this notification is about. </summary>
        public ToolCallInfo Call { get; } = call;

        /// <summary> The finished call record (result included); null while the call is still executing. </summary>
        public ToolCallRecord? Record { get; } = record;

        /// <summary> True when the tool has finished executing, false when it is about to start. </summary>
        public bool IsCompletion => Record is not null;
    }

    /// <summary>
    /// Abstract interface for LLM services that unifies different backend APIs
    /// </summary>
    public interface ILLMServiceClient
    {
        // Event for streaming tokens
        event EventHandler<LLMTokenStreamingEventArgs> TokenReceived;

        /// <summary>
        /// Raised by tool-capable clients when a tool call starts and when it completes. Clients without tool
        /// support get the default no-op implementation and never raise it.
        /// </summary>
        event EventHandler<ToolActivityEventArgs>? ToolActivity { add { } remove { } }

        // Connection properties
        string BaseUrl { get; set; }

        // The type of completion this backend supports (text or chat)
        CompletionType CompletionType { get; protected set;  } // Text or Chat completion
        List<CompletionType> AvailCompletionTypes { get; }

        // Information about capabilities
        bool SupportsStreaming { get; }
        bool SupportsTTS { get; }
        bool SupportsVision { get; }
        bool SupportsWebSearch { get; }
        bool SupportsStateSave { get; }
        bool SupportsSchema { get; }
        bool SupportsToolCalls { get; }
        bool SupportParallelToolCall { get; }
        bool AllowPrefill { get; }
        public bool SupportPreserveReasoning { get; }


        /// <summary>
        /// True when the loaded backend/model supports thinking / chain-of-thought reasoning.
        /// Chat backends detect this from server capabilities rather than text-completion instruct templates.
        /// </summary>
        bool SupportsThinking => false;

        bool SelectCompletionType(CompletionType type)
        {
            if (!AvailCompletionTypes.Contains(type))
                return false;
            CompletionType = type;
            return true;
        }

        // Core operations every backend needs to support
        Task<bool> CheckBackend();
        Task<int> GetMaxContextLength();
        Task<string> GetModelInfo();
        Task<string> GetBackendInfo();
        IPromptBuilder GetPromptBuilder();

        // Text generation (common to all LLMs)

        /// <summary>
        /// Runs a non-streaming generation. The token is linked to the adapter's own abort mechanism, so either
        /// cancelling it or calling <see cref="AbortGenerationSync"/> stops the request. Passing a token (rather than
        /// relying on <see cref="AbortGenerationSync"/> alone) guarantees a cancel requested just before the call
        /// starts is not lost.
        /// </summary>
        Task<string> GenerateText(object parameters, CancellationToken ct = default);

        /// <summary>
        /// Runs a streaming generation, raising <see cref="TokenReceived"/>. A cancelled call must end quietly: it must
        /// not synthesize error/completion tokens of its own, the engine reports the cancellation.
        /// </summary>
        Task GenerateTextStreaming(object parameters, CancellationToken ct = default);
        Task<bool> AbortGeneration();
        bool AbortGenerationSync();

        int CountMessageTokens(List<SingleMessage> messages);

        /// <summary>
        /// True when the backend can return the exact prompt token count of a fully-built generation
        /// request (chat template, tool definitions and images included), rather than an estimate
        /// derived from raw message text. See <see cref="CountRequestTokensSync"/>.
        /// </summary>
        bool SupportsRequestTokenCount => false;

        /// <summary>
        /// Counts the exact number of prompt tokens the backend would process for a fully-built
        /// generation request (the same request object that <see cref="GenerateTextStreaming(object, CancellationToken)"/>
        /// would receive). Only called when <see cref="SupportsRequestTokenCount"/> is true;
        /// the default implementation throws.
        /// </summary>
        /// <param name="parameters">The built generation request (e.g. a ChatRequest for chat backends).</param>
        /// <returns>Exact prompt token count as computed by the backend itself.</returns>
        int CountRequestTokensSync(object parameters) => throw new NotSupportedException();

        // Token counting
        Task<int> CountTokens(string text);
        int CountTokensSync(string text);

        // Optional capabilities (may not be supported by all backends)
        Task<byte[]> TextToSpeech(string text, string voice);
        Task<string> WebSearch(string query);
        Task<string> SchemaToGrammar(Type jsonclass);

        void UpdateSearchProvider();

        // KV State management (if supported)
        Task<bool> SaveKVState(int value);
        Task<bool> LoadKVState(int value);
        Task<bool> ClearKVStates();
    }
}