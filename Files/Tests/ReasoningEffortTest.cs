using LetheAISharp.LLM;
using Newtonsoft.Json.Linq;
using OpenAI;
using OpenAI.Chat;
using System;

namespace LetheAISharp.Files.Tests
{
    /// <summary>
    /// Manual tests for reasoning_effort chat template arguments. Call <see cref="RunAllTests"/> from a
    /// throwaway console project.
    /// </summary>
    public static class ReasoningEffortTest
    {
        private static int _failures;

        public static void RunAllTests()
        {
            _failures = 0;
            Console.WriteLine("=== Reasoning effort tests ===");

            var savedEffort = LLMEngine.Settings.ReasoningEffort;
            var savedDisableThinking = LLMEngine.Settings.DisableThinking;
            try
            {
                DefaultAndBlankValuesAreOmitted();
                StandardAndCustomValuesAreIncluded();
                DisabledThinkingOmitsEffort();
                EffortIsSerializedAsAString();
            }
            finally
            {
                LLMEngine.Settings.ReasoningEffort = savedEffort;
                LLMEngine.Settings.DisableThinking = savedDisableThinking;
            }

            Console.WriteLine(_failures == 0 ? "All reasoning effort tests passed." : $"{_failures} reasoning effort test(s) FAILED.");
        }

        private static void Check(bool condition, string name)
        {
            if (condition)
            {
                Console.WriteLine($"  OK   {name}");
            }
            else
            {
                _failures++;
                Console.WriteLine($"  FAIL {name}");
            }
        }

        private static void DefaultAndBlankValuesAreOmitted()
        {
            LLMEngine.Settings.DisableThinking = false;
            LLMEngine.Settings.ReasoningEffort = string.Empty;
            var kwargs = ChatPromptBuilder.CreateChatTemplateKwargs();
            Check(!kwargs.ContainsKey("reasoning_effort") && Equals(kwargs["enable_thinking"], true),
                "default omits effort and leaves thinking enabled");

            LLMEngine.Settings.ReasoningEffort = "   ";
            kwargs = ChatPromptBuilder.CreateChatTemplateKwargs();
            Check(!kwargs.ContainsKey("reasoning_effort"), "whitespace-only custom value is omitted");
        }

        private static void StandardAndCustomValuesAreIncluded()
        {
            LLMEngine.Settings.DisableThinking = false;
            foreach (var effort in new[] { "none", "off", "low", "medium", "high", "xhigh", "max" })
            {
                LLMEngine.Settings.ReasoningEffort = effort;
                var kwargs = ChatPromptBuilder.CreateChatTemplateKwargs();
                Check(kwargs.TryGetValue("reasoning_effort", out var value) && Equals(value, effort),
                    $"{effort} is included");
            }

            LLMEngine.Settings.ReasoningEffort = "  custom-effort  ";
            var custom = ChatPromptBuilder.CreateChatTemplateKwargs();
            Check(custom.TryGetValue("reasoning_effort", out var customValue) && Equals(customValue, "custom-effort"),
                "custom values are preserved and trimmed");
        }

        private static void DisabledThinkingOmitsEffort()
        {
            LLMEngine.Settings.DisableThinking = true;
            LLMEngine.Settings.ReasoningEffort = "high";
            var kwargs = ChatPromptBuilder.CreateChatTemplateKwargs();
            Check(!kwargs.ContainsKey("reasoning_effort") && Equals(kwargs["enable_thinking"], false),
                "disabled thinking omits effort and disables thinking");
        }

        private static void EffortIsSerializedAsAString()
        {
            LLMEngine.Settings.DisableThinking = false;
            LLMEngine.Settings.ReasoningEffort = "custom-effort";
            var request = new ChatRequest([new Message(Role.User, "Hello")])
            {
                chat_template_kwargs = ChatPromptBuilder.CreateChatTemplateKwargs()
            };
            var body = JObject.Parse(request.ToString());
            Check((string?)body["chat_template_kwargs"]?["reasoning_effort"] == "custom-effort",
                "request JSON contains the custom string in chat_template_kwargs");
        }
    }
}
