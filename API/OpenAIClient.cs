using LetheAISharp.LLM;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Models;
using OpenAI.Responses;
using OpenAI.Threads;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace LetheAISharp.API
{

    public class OpenTokenResponse
    {
        public string Token { get; set; } = string.Empty;
        public string? FinishReason { get; set; } = string.Empty;
        /// <summary>
        /// Tool call records accumulated during any tool-calling rounds that preceded this completion.
        /// Populated only on the final completion event (when FinishReason is non-empty).
        /// </summary>
        public List<ToolCallRecord>? ToolCallRecords { get; set; }
        /// <summary>
        /// Chain-of-thought / reasoning content delivered in a separate streaming field
        /// (the <c>reasoning_content</c> JSON property emitted by llama.cpp / vLLM and other
        /// OpenAI-compatible backends). When non-empty, the engine routes it directly to
        /// the thinking channel rather than the visible response channel.
        /// </summary>
        public string? ReasoningToken { get; set; }
    }

    public class OpenAI_APIClient : HttpClientBase
    {
        protected OpenAIClient API { get; set; }

        /// <summary>
        /// Client bound to the dedicated inference connection (no wall-clock timeout), used for
        /// chat completions only: HttpClient.Timeout covers the whole response stream and would
        /// kill legitimate long generations. Control endpoints keep using <see cref="API"/>.
        /// </summary>
        protected OpenAIClient InferenceAPI { get; set; }
        protected HttpClient _inferenceClient;

        public int NetworkTimeoutSeconds
        {
            get => (int)_httpClient!.Timeout.TotalSeconds;
            set => _httpClient!.Timeout = TimeSpan.FromSeconds(value);
        }

        public event EventHandler<OpenTokenResponse>? StreamingMessageReceived;
        protected void RaiseOnStreamingResponse(OpenTokenResponse e) => StreamingMessageReceived?.Invoke(this, e);

        /// <summary>
        /// Raised when a tool call is about to execute and again when it has completed, so applications can
        /// show tool activity live instead of only after the whole turn.
        /// </summary>
        public event EventHandler<ToolActivityEventArgs>? ToolActivity;
        protected void RaiseToolActivity(ToolActivityEventArgs e) => ToolActivity?.Invoke(this, e);

        public OpenAI_APIClient(HttpClient httpclient, HttpClient? inferenceClient = null)
        {
            _httpClient = httpclient;
            _httpClient.DefaultRequestHeaders.ConnectionClose = false;
            _inferenceClient = inferenceClient ?? httpclient;
            var settings = new OpenAISettings(LLMEngine.Settings.BackendUrl);
            API = new OpenAIClient(new OpenAIAuthentication(LLMEngine.Settings.OpenAIKey), settings, _httpClient);
            InferenceAPI = ReferenceEquals(_inferenceClient, _httpClient)
                ? API
                : new OpenAIClient(new OpenAIAuthentication(LLMEngine.Settings.OpenAIKey), settings, _inferenceClient);
        }

        public virtual async Task<List<Model>> GetModelList()
        {
            var models = await API.ModelsEndpoint.GetModelsAsync().ConfigureAwait(false);
            var lst = new List<Model>(models);
            return lst;
        }

        public virtual async Task<Model> GetModelInfo(string? model = null)
        {
            if (model is null)
            {
                var models = await API.ModelsEndpoint.GetModelsAsync().ConfigureAwait(false);
                var lst = new List<Model>(models);
                if (lst.Count == 0)
                {
                    throw new Exception("No models found in the backend.");
                }
                return lst[0];
            }
            var info = await API.ModelsEndpoint.GetModelDetailsAsync(model).ConfigureAwait(false);
            return info;
        }

        public virtual async Task<string> GetBackendInfo()
        {
            return await Task.FromResult("OpenAI Compatible Backend").ConfigureAwait(false);
        }

        public virtual async Task StreamChatCompletion(ChatRequest request, CancellationToken cancellationToken = default)
        {
            var cumulativeDelta = string.Empty;
            //var nostopfix = true; // some backends don't return "stop" at the end of completion. It handles this case.
            var toolCallRecords = new List<ToolCallRecord>();
            var toolRound = 0;
            int maxToolRounds = LLMEngine.Settings.ToolCallLimit <= 0 ? int.MaxValue : LLMEngine.Settings.ToolCallLimit;
            var currentRequest = request;

            // The tool loop mutates the request in place (appended rounds, final-round switch, per-round budget).
            // The caller may keep it around (the prompt builder caches it for rerolls), so its original state is
            // restored once the turn is over: a reroll must not resend this turn's tool rounds or lose the tools.
            var originalMessages = request.Messages;
            var originalTools = request.Tools;
            var originalToolChoice = request.ToolChoice;
            var originalMaxTokens = request.MaxTokens;
            var originalMaxCompletionTokens = request.MaxCompletionTokens;

            // --- Per-round token budgeting for tool-calling chains ---
            // replyLimit is the limit meant for the final answer (what the application considers "the reply").
            // The first round of a turn uses it as-is (it may well be the final answer already). Later rounds
            // (after at least one tool result) are mid-chain rounds that produce reasoning + a tool call, so they
            // get the larger round ceiling and the conversation is scrolled to make room for it. Once the model
            // starts its answer (visible text, no tool call), the reply limit is enforced client-side.
            var replyLimit = request.MaxTokens ?? request.MaxCompletionTokens ?? 0;
            var toolsEnabled = request.Tools?.Count > 0;
            var roundCeiling = toolsEnabled && replyLimit > 0 ? LLMEngine.GetToolRoundBudget(replyLimit) : replyLimit;
            var retriedThisRound = false;

            // Applies the budget of the next generation round: scrolls old messages out so that
            // prompt + generation reservation fit in the context, and sets max_tokens accordingly.
            bool PrepareRound(List<OpenAI.Chat.Message> toadd, int roundMax)
            {
                var reserve = roundMax > 0 ? roundMax : LLMEngine.Settings.MaxReplyLength;
                // A generous margin absorbs the vagueness of the fast estimate.
                var trimMargin = Math.Max(LLMEngine.MaxContextLength / 8, 512);
                var maxContextTokens = LLMEngine.MaxContextLength - reserve - trimMargin;
                var overhead = currentRequest.Tools != null ? LLMEngine.ToolManager.EstimatedTokenCost() : 0;
                currentRequest.Messages = TokenTools.TrimToolContext(currentRequest.Messages, toadd, LLMEngine.Instruct, maxContextTokens, overhead, out var fits);
                if (roundMax > 0)
                {
                    currentRequest.MaxTokens = roundMax;
                    currentRequest.MaxCompletionTokens = roundMax;
                }
                return fits;
            }

            // Turns the next round into the final answer: no tools, normal reply limit.
            void ForceFinalRound()
            {
                currentRequest.Tools = null;
                currentRequest.ToolChoice = "none";
                PrepareRound([], replyLimit);
            }

            try
            {
                bool continueLoop = true;
                while (continueLoop)
                {
                    // A cancelled turn must not start another round (tool loop / retry loop).
                    cancellationToken.ThrowIfCancellationRequested();
                    continueLoop = false;
                    var reasoningChars = 0;
                    var contentChars = 0;
                    var sawToolCallDelta = false;
                    var truncatedRound = false;
                    // The client-side answer cap only applies to mid-chain rounds that still offer tools.
                    var clientCap = replyLimit > 0 && toolRound >= 1 && currentRequest.Tools != null;
                    await foreach (var partialResponse in InferenceAPI.ChatEndpoint.StreamCompletionEnumerableAsync(currentRequest, cancellationToken: cancellationToken))
                    {
                        // Chunks without a first choice (usage reports, content filter notices) carry nothing for us.
                        if (partialResponse.FirstChoice == null)
                            continue;

                        if (partialResponse.FirstChoice.Delta?.ToolCalls != null)
                            sawToolCallDelta = true;

                        // Flush any reasoning content that arrived in an assistant Message but was not streamed as deltas,
                        // so the engine can capture it in the thinking channel before we mutate the request and re-issue.
                        // The stream ends with the whole accumulated message (typically seen together with tool_calls):
                        // its reasoning contains everything already streamed, so only the part beyond that is new.
                        var pendingReasoning = partialResponse.FirstChoice.Message?.ReasoningContent;
                        if (!string.IsNullOrEmpty(pendingReasoning) && pendingReasoning.Length > reasoningChars)
                        {
                            RaiseOnStreamingResponse(new OpenTokenResponse
                            {
                                Token = string.Empty,
                                ReasoningToken = pendingReasoning[reasoningChars..]
                            });
                            reasoningChars = pendingReasoning.Length;
                        }

                        // Handle tool_calls
                        if (partialResponse.FirstChoice.FinishReason == "tool_calls" && partialResponse.FirstChoice.Message?.ToolCalls != null)
                        {
                            var toolmsgs = new List<OpenAI.Chat.Message>();
                            foreach (var toolcall in partialResponse.FirstChoice.Message.ToolCalls)
                            {
                                string functionResult;
                                bool success;
                                var sw = Stopwatch.StartNew();
                                // Live "tool starting" notification: the card can go up before the
                                // (potentially slow) confirmation prompt and execution.
                                RaiseToolActivity(new ToolActivityEventArgs(new ToolCallInfo
                                {
                                    CallId = toolcall.Id ?? string.Empty,
                                    FunctionName = toolcall.Function?.Name ?? string.Empty,
                                    ArgumentsJson = ArgumentsToText(toolcall.Function?.Arguments)
                                }));
                                try
                                {
                                    if (toolRound >= maxToolRounds)
                                    {
                                        // Checked before asking for confirmation: no point prompting the user for a call that will not run.
                                        functionResult = "Max amount of tool calls reached. You must finish your thoughts and produce the response now.";
                                        success = true;
                                    }
                                    else
                                    {
                                        var allowed = true;
                                        string? denialReason = null;
                                        if (LLMEngine.ToolCallConfirmation != null && (LLMEngine.ToolManager.RequiresConfirmation(toolcall.Function?.Name ?? string.Empty) || LLMEngine.Settings.ToolCallsAlwaysManualConfirm))
                                        {
                                            // that's an UI call, so no ConfigureAwait(false) here, otherwise we might crash things at the UI level
                                            var confirmation = await LLMEngine.ToolCallConfirmation(toolcall.Function?.Name ?? string.Empty, toolcall.Function?.Arguments?.ToJsonString() ?? string.Empty);
                                            allowed = confirmation.Allowed;
                                            denialReason = confirmation.DenialReason;
                                        }
                                        if (!allowed)
                                        {
                                            functionResult = string.IsNullOrWhiteSpace(denialReason) ? LLMEngine.DefaultToolCallDenialMessage : denialReason;
                                            success = false;
                                        }
                                        else
                                        {
                                            functionResult = (await toolcall.InvokeFunctionAsync<string>(cancellationToken)) ?? string.Empty;
                                            success = true;
                                        }
                                    }
                                }
                                catch (Exception ex)
                                {
                                    functionResult = $"Error: {ex.Message}";
                                    success = false;
                                }
                                sw.Stop();
                                LLMEngine.Logger?.LogInformation("[OpenAI API] Tool Call: {Name}", toolcall.Function?.Name);

                                // A tool may wrap image paths/URLs in a ToolMediaResult envelope. Unpack it here:
                                // images become image_url content parts on the tool result message (when the
                                // backend supports vision), the stripped JSON becomes the text the model sees,
                                // and the paths ride on the record for chat-log logging and later replay.
                                List<string>? toolImages = null;
                                if (success && !string.IsNullOrEmpty(functionResult))
                                {
                                    var media = ToolMediaResult.TryParse(functionResult);
                                    if (media?.Urls is { Count: > 0 } urls)
                                    {
                                        toolImages = urls;
                                        functionResult = ToolMediaResult.StripPayload(functionResult);
                                    }
                                }

                                var record = new ToolCallRecord
                                {
                                    CallId = toolcall.Id ?? string.Empty,
                                    FunctionName = toolcall.Function?.Name ?? string.Empty,
                                    // ToJsonString() would re-quote the accumulated arguments (the streamed
                                    // value is a string-valued node), producing double-encoded JSON. Store
                                    // the bare object text so the record matches what the API received.
                                    ArgumentsJson = ArgumentsToText(toolcall.Function?.Arguments),
                                    ResultJson = success ? functionResult : string.Empty,
                                    Error = success ? null : functionResult,
                                    Success = success,
                                    Images = toolImages,
                                    Duration = sw.Elapsed
                                };
                                toolCallRecords?.Add(record);
                                RaiseToolActivity(new ToolActivityEventArgs(
                                    new ToolCallInfo
                                    {
                                        CallId = record.CallId,
                                        FunctionName = record.FunctionName,
                                        ArgumentsJson = record.ArgumentsJson
                                    },
                                    record));

                                if (toolImages != null && LLMEngine.SupportsVision)
                                {
                                    var parts = new List<OpenAI.Content>();
                                    foreach (var image in toolImages)
                                    {
                                        var imageUrl = ToolMediaResult.ToImageUrl(image);
                                        if (imageUrl != null)
                                            parts.Add(new OpenAI.Content(imageUrl));
                                    }
                                    // Tool messages must carry a text part as well; fall back to a note
                                    // when the tool's result was images-only (nothing left after stripping).
                                    parts.Add(string.IsNullOrWhiteSpace(functionResult) ? "[Images attached by tool.]" : functionResult);
                                    toolmsgs.Add(new OpenAI.Chat.Message(toolcall, parts));
                                }
                                else
                                {
                                    toolmsgs.Add(new OpenAI.Chat.Message(toolcall, functionResult));
                                }
                            }

                            // Build updated message list: original messages + assistant tool-call message + tool results.
                            // The assistant message is included as-is (thinking/CoT content, if any, is preserved
                            // since Message properties are not publicly mutable in this library version).
                            var toadd = new List<OpenAI.Chat.Message>()
                            {
                                partialResponse.FirstChoice.Message
                            };
                            toadd.AddRange(toolmsgs);

                            // Final-round switch: once the round limit is hit the model is told to wrap up and gets no tools.
                            var finalRoundNext = toolRound >= maxToolRounds;
                            currentRequest.ToolChoice = finalRoundNext ? "none" : "auto";
                            if (finalRoundNext)
                                currentRequest.Tools = null;
                            LLMEngine.StreamingTextProgress.Clear();
                            // keep this here, otherwise the model doesn't receive a warning that tool calls have ended, and it'll imagine them instead.
                            toolRound++;
                            retriedThisRound = false;

                            // Budget of the next round: a mid-chain round (tools still offered) gets the round ceiling,
                            // the final answer round gets the normal reply limit. Older messages scroll out to make room.
                            var nextRoundMax = currentRequest.Tools != null ? roundCeiling : replyLimit;
                            if (!PrepareRound(toadd, nextRoundMax) && currentRequest.Tools != null)
                            {
                                LLMEngine.Logger?.LogWarning("[OpenAI API] Tool chain no longer fits in the context window, forcing the final answer.");
                                ForceFinalRound();
                            }
                            // --
                            continueLoop = true;
                            break; // exit foreach — re-enter while loop (or stop if limit reached)
                        }
                        else if (partialResponse.FirstChoice.FinishReason == "length" && replyLimit > 0 && currentRequest.Tools != null
                            && (sawToolCallDelta || (toolRound >= 1 && contentChars == 0)))
                        {
                            // The round was cut by max_tokens while it was still reasoning or writing a tool call: it is
                            // not a (too long) final answer. A truncated tool call is never executed.
                            truncatedRound = true;
                            break;
                        }
                        else if (partialResponse.FirstChoice.Delta?.Content != null || !string.IsNullOrEmpty(partialResponse.FirstChoice.Delta?.ReasoningContent))
                        {
                            var delta = partialResponse.FirstChoice.Delta!;
                            var hasFinishReason = !string.IsNullOrEmpty(partialResponse.FirstChoice.FinishReason) && partialResponse.FirstChoice.FinishReason != "null";
                            var finishReason = hasFinishReason ? partialResponse.FirstChoice.FinishReason : null;
                            var toolRecords = hasFinishReason && toolCallRecords?.Count > 0 ? toolCallRecords : null;
                            var hasReasoning = !string.IsNullOrEmpty(delta.ReasoningContent);
                            var hasContent = !string.IsNullOrEmpty(delta.Content);

                            reasoningChars += delta.ReasoningContent?.Length ?? 0;
                            contentChars += delta.Content?.Length ?? 0;

                            // The finish reason (and the tool records riding with it) must reach the engine exactly once,
                            // on the last event raised for this chunk: each event carrying it is a completion.

                            // Reasoning (thinking) content from the separate reasoning_content field.
                            // Routed directly to the engine's thinking channel — does NOT pass through
                            // the inline-tag splitter.
                            if (hasReasoning)
                            {
                                RaiseOnStreamingResponse(new OpenTokenResponse
                                {
                                    Token = string.Empty,
                                    ReasoningToken = delta.ReasoningContent,
                                    FinishReason = hasContent ? null : finishReason,
                                    ToolCallRecords = hasContent ? null : toolRecords
                                });
                            }

                            // Visible content from the content field.
                            if (hasContent)
                            {
                                cumulativeDelta += delta.Content;
                                RaiseOnStreamingResponse(new OpenTokenResponse
                                {
                                    Token = delta?.Content ?? string.Empty,
                                    FinishReason = finishReason,
                                    ToolCallRecords = toolRecords
                                });
                            }

                            // Finish chunk with an empty delta content (e.g. {"delta":{"content":""},"finish_reason":"stop"}):
                            // nothing was raised above, the completion still has to be.
                            if (hasFinishReason && !hasReasoning && !hasContent && (finishReason != "tool_calls" || toolRecords != null))
                            {
                                RaiseOnStreamingResponse(new OpenTokenResponse
                                {
                                    Token = string.Empty,
                                    FinishReason = finishReason,
                                    ToolCallRecords = toolRecords
                                });
                            }

                            // Same as below: records delivered with an intermediate "tool_calls" event are logged by the engine already.
                            if (finishReason == "tool_calls" && toolRecords != null)
                                toolCallRecords?.Clear();

                            if (hasFinishReason && (finishReason == "stop" || finishReason == "length"))
                                break;

                            // Mid-chain round that started writing its answer without calling a tool: this is the final
                            // message, so the reply limit applies to it. Consistent with the rest of the library, the
                            // reasoning of this very message counts toward the limit, but a floor guarantees that a long
                            // thought still leaves room for an answer.
                            if (!hasFinishReason && clientCap && !sawToolCallDelta && contentChars > 0)
                            {
                                var allowedAnswer = Math.Max(replyLimit - EstimateTokens(reasoningChars), replyLimit / 4);
                                if (EstimateTokens(contentChars) > allowedAnswer)
                                {
                                    LLMEngine.Logger?.LogInformation("[OpenAI API] Final answer reached the reply limit ({Limit} tokens), stopping generation.", replyLimit);
                                    RaiseOnStreamingResponse(new OpenTokenResponse
                                    {
                                        Token = string.Empty,
                                        FinishReason = "length",
                                        ToolCallRecords = toolCallRecords?.Count > 0 ? toolCallRecords : null
                                    });
                                    break;
                                }
                            }
                        }
                        else if (!string.IsNullOrEmpty(partialResponse.FirstChoice.FinishReason) && partialResponse.FirstChoice.FinishReason != "null")
                        {
                            if (partialResponse.FirstChoice.FinishReason != "tool_calls" || toolCallRecords?.Count > 0)
                            {
                                RaiseOnStreamingResponse(new OpenTokenResponse
                                {
                                    Token = "",
                                    FinishReason = partialResponse.FirstChoice.FinishReason,
                                    ToolCallRecords = toolCallRecords?.Count > 0 ? toolCallRecords : null
                                });
                                if (partialResponse.FirstChoice.FinishReason == "tool_calls" && toolCallRecords?.Count > 0)
                                {
                                    toolCallRecords.Clear();
                                }
                            }
                            if (partialResponse.FirstChoice.FinishReason == "stop" || partialResponse.FirstChoice.FinishReason == "length")
                                break;
                        }
                    }

                    if (truncatedRound)
                    {
                        // A mid-chain round was cut off by the token ceiling. Common practice: never run the half-written
                        // call, retry once with a larger budget, then fall back to wrapping up with a final answer.
                        LLMEngine.StreamingTextProgress.Clear();
                        var currentMax = currentRequest.MaxTokens ?? replyLimit;
                        var grown = Math.Min(Math.Max(currentMax * 2, roundCeiling), LLMEngine.MaxContextLength / 2);
                        var retried = false;
                        if (!retriedThisRound && grown > currentMax)
                        {
                            retriedThisRound = true;
                            LLMEngine.Logger?.LogWarning("[OpenAI API] Tool round was truncated at {Max} tokens, retrying with {Grown}.", currentMax, grown);
                            retried = PrepareRound([], grown);
                        }
                        if (!retried)
                        {
                            LLMEngine.Logger?.LogWarning("[OpenAI API] Tool round was truncated and cannot be retried, forcing the final answer.");
                            ForceFinalRound();
                        }
                        continueLoop = true;
                    }
                }
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested)
            {
                // Cancelled by the caller (any exception shape: OperationCanceledException, a disposed/aborted
                // stream, ...). Stay quiet: the engine reports the cancellation itself, nothing must be raised here.
                LLMEngine.Logger?.LogInformation("[OpenAI API] Message stream stopped by user: {Message}", ex.Message);
            }
            catch (System.Text.Json.JsonException ex)
            {
                RaiseOnStreamingResponse(new OpenTokenResponse
                {
                    Token = $" [Error Streaming Message: {ex.Message}] " + LLMEngine.NewLine + LLMEngine.NewLine + "This is likely an issue with the Jinja chat template used by this model. It might not support some of Lethe AI features (namely system messages in the prompt) or it can just be incorrect." + LLMEngine.NewLine + LLMEngine.NewLine + "You can either:" + LLMEngine.NewLine + "- Edit the Jinja chat template in your backend." + LLMEngine.NewLine + "- Use a different model." + LLMEngine.NewLine + "- Use a text completion backend like KoboldCpp.",
                    FinishReason = "error",
                    ToolCallRecords = toolCallRecords.Count > 0 ? toolCallRecords : null
                });
            }
            catch (OperationCanceledException ex)
            {
                // Not requested by the caller: the HttpClient timeout elapsed.
                LLMEngine.Logger?.LogError(ex, "[OpenAI API] Message stream timed out: {Message}", ex.Message);
                RaiseOnStreamingResponse(new OpenTokenResponse
                {
                    Token = "The request to the backend timed out.",
                    FinishReason = "error",
                    ToolCallRecords = toolCallRecords.Count > 0 ? toolCallRecords : null
                });
            }
            catch (Exception ex)
            {
                LLMEngine.Logger?.LogError(ex, "[OpenAI API] Error during streaming chat completion: {Message}", ex.Message);
                RaiseOnStreamingResponse(new OpenTokenResponse
                {
                    Token = $"Error during streaming chat completion: {ex.Message}",
                    FinishReason = "error",
                    ToolCallRecords = toolCallRecords.Count > 0 ? toolCallRecords : null
                });
            }
            finally
            {
                request.Messages = originalMessages;
                request.Tools = originalTools;
                request.ToolChoice = originalToolChoice;
                request.MaxTokens = originalMaxTokens;
                request.MaxCompletionTokens = originalMaxCompletionTokens;
            }

            // CA2254 fix: Use a constant message template and pass cumulativeDelta as an argument
            LLMEngine.Logger?.LogInformation("[OpenAI API] Final response: {CumulativeDelta}", cumulativeDelta);
        }

        /// <summary>
        /// Cheap token estimate (about 4 characters per token) used while streaming, where an exact count per chunk would be too costly.
        /// </summary>
        private static int EstimateTokens(int characters) => (characters + 3) / 4;

        public virtual async Task<Choice?> ChatCompletion(ChatRequest request, CancellationToken cancellationToken = default)
        {
            try
            {
                var response = await InferenceAPI.ChatEndpoint.GetCompletionAsync(request, cancellationToken).ConfigureAwait(false);
                return response?.FirstChoice;
            }
            catch (TaskCanceledException)
            {
                LLMEngine.Logger?.LogInformation("[OpenAI API] ChatCompletion Canceled");
                return null;
            }
            catch (Exception ex)
            {
                LLMEngine.Logger?.LogError(ex, "[OpenAI API] Error during chat completion: {Message}", ex.Message);
                throw;
            }
        }

        /// <summary>
        /// Extracts tool call arguments as bare JSON object text.
        /// </summary>
        /// <remarks>
        /// While streaming, argument fragments are accumulated into a <em>string-valued</em>
        /// <see cref="System.Text.Json.Nodes.JsonNode"/>. Calling <c>ToJsonString()</c> on such a node
        /// returns a quoted, escaped JSON string literal rather than the object text it wraps, which would
        /// leave the stored record double-encoded. <c>ToString()</c> gives us the unwrapped payload for
        /// string nodes; anything else (a backend that sends a real JSON object) is serialized normally.
        /// </remarks>
        private static string ArgumentsToText(System.Text.Json.Nodes.JsonNode? arguments)
        {
            if (arguments is null)
                return string.Empty;
            if (arguments is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text))
                return text ?? string.Empty;
            return arguments.ToJsonString();
        }

        /// <summary>
        /// Estimates the number of tokens in a string using a character-based approximation.
        /// </summary>
        /// <param name="text">Text to count tokens for</param>
        /// <returns>Estimated token count</returns>
        public virtual int CountTokens(string text)
        {
            return string.IsNullOrEmpty(text) ? 0 : TokenTools.CountTokens(text);
        }
    }
}
