
using OpenAI;

namespace LetheAISharp.LLM
{
    public interface ILLMExtractableBase
    {
        Task<string> GetGrammar();
        string GetQuery();

        /// <summary>
        /// Optional custom JSON Schema for chat-completion structured output. Return null to fall back to
        /// reflection-based schema generation from the concrete type (used by static POCO extractables).
        /// Dynamic extractables whose properties are determined at runtime should override this.
        /// </summary>
        JsonSchema? GetJsonSchema() => null;
    }
}