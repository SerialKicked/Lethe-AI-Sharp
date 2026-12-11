namespace LetheAISharp.LLM
{
    /// <summary>
    /// The application's decision about a requested tool call.
    /// </summary>
    /// <param name="allowed">Whether the tool call is allowed to execute.</param>
    /// <param name="denialReason">An optional message to send to the model when the call is denied.</param>
    public sealed class ToolCallConfirmationResult(bool allowed, string? denialReason = null)
    {
        /// <summary>Whether the tool call is allowed to execute.</summary>
        public bool Allowed { get; } = allowed;

        /// <summary>
        /// An optional message to send to the model when the call is denied. Null, empty, or whitespace-only
        /// values use <see cref="LLMEngine.DefaultToolCallDenialMessage"/>. Ignored when <see cref="Allowed"/> is true.
        /// </summary>
        public string? DenialReason { get; } = denialReason;
    }
}
