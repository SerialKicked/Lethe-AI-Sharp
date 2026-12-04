using LetheAISharp.API;
using LetheAISharp.LLM;
using System;
using System.Linq;

namespace LetheAISharp.Files.Tests
{
    /// <summary>
    /// Manual tests for the chat-completion fallbacks that keep the engine working when the selected
    /// <see cref="InstructFormat"/> does not match the model served by a chat backend: chat-aware stop
    /// strings (<see cref="InstructFormat.GetChatStoppingStrings"/>) and the stuck-thinking safety net
    /// (<see cref="TextStreamReceiver.FlushStuckThinkingToText"/>). Call <see cref="RunAllTests"/> from
    /// a throwaway console project.
    /// </summary>
    public static class ChatCompletionFallbackTest
    {
        private static int _failures;

        public static void RunAllTests()
        {
            _failures = 0;
            Console.WriteLine("=== Chat completion fallback tests ===");

            var savedInstruct = LLMEngine.Instruct;
            var savedDisableThinking = LLMEngine.Settings.DisableThinking;
            try
            {
                ChatStopsAlwaysIncludeNameStops();
                ChatStopsExcludeRoleDelimiters();
                ChatStopsKeepUserDefinedStops();
                TextStopsAreUnchanged();
                StuckThinkingIsFlushedToText();
                MismatchedTemplateDegradesToVisibleText();
                ClosedThinkBlockIsNotTouched();
                FlushWithoutContentIsNoOp();
            }
            finally
            {
                LLMEngine.Instruct = savedInstruct;
                LLMEngine.Settings.DisableThinking = savedDisableThinking;
            }

            Console.WriteLine(_failures == 0 ? "All chat completion fallback tests passed." : $"{_failures} chat completion fallback test(s) FAILED.");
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

        private static InstructFormat ThinkInstruct() => new()
        {
            SystemStart = "<|im_start|>system\n",
            SystemEnd = "<|im_end|>\n",
            UserStart = "<|im_start|>user\n",
            UserEnd = "<|im_end|>\n",
            BotStart = "<|im_start|>assistant\n",
            BotEnd = "<|im_end|>\n",
            ThinkingStart = "<think>",
            ThinkingEnd = "</think>",
            StopSequence = "<|end_of_text|>",
            StopStrings = ["<|custom_stop|>"]
        };

        private static (BasePersona user, BasePersona bot) MakePersonas()
        {
            return (new BasePersona { Name = "User", IsUser = true }, new BasePersona { Name = "Bot", IsUser = false });
        }

        private static void ChatStopsAlwaysIncludeNameStops()
        {
            var (user, bot) = MakePersonas();
            // Legacy behavior quirk: with a think format, the text-completion list drops the name stops.
            var textStops = ThinkInstruct().GetStoppingStrings(user, bot);
            Check(!textStops.Contains(LLMEngine.NewLine + "User:"), "text stops drop name stops on think formats (legacy quirk preserved)");

            var chatStops = ThinkInstruct().GetChatStoppingStrings(user, bot);
            Check(chatStops.Contains(LLMEngine.NewLine + "User:") && chatStops.Contains(LLMEngine.NewLine + "Bot:"),
                "chat stops keep name stops even on think formats");
        }

        private static void ChatStopsExcludeRoleDelimiters()
        {
            var (user, bot) = MakePersonas();
            var instruct = ThinkInstruct();
            var chatStops = instruct.GetChatStoppingStrings(user, bot);
            Check(!chatStops.Contains(instruct.SystemStart) && !chatStops.Contains(instruct.SystemEnd)
                && !chatStops.Contains(instruct.UserStart) && !chatStops.Contains(instruct.UserEnd)
                && !chatStops.Contains(instruct.BotStart) && !chatStops.Contains(instruct.BotEnd),
                "chat stops exclude instruct role delimiters");
        }

        private static void ChatStopsKeepUserDefinedStops()
        {
            var (user, bot) = MakePersonas();
            var chatStops = ThinkInstruct().GetChatStoppingStrings(user, bot);
            Check(chatStops.Contains("<|end_of_text|>"), "chat stops keep StopSequence");
            Check(chatStops.Contains("<|custom_stop|>"), "chat stops keep custom StopStrings");
        }

        private static void TextStopsAreUnchanged()
        {
            var (user, bot) = MakePersonas();
            var instruct = ThinkInstruct();
            var legacy = instruct.GetStoppingStrings(user, bot);
            var viaOverload = instruct.GetStoppingStrings(user, bot, CompletionType.Text);
            Check(legacy.SequenceEqual(viaOverload), "CompletionType.Text returns the legacy list unchanged");
            Check(legacy.Contains(instruct.BotEnd) && legacy.Contains(instruct.UserStart),
                "text stops still include instruct role delimiters");
        }

        private static void StuckThinkingIsFlushedToText()
        {
            LLMEngine.Instruct = ThinkInstruct();
            LLMEngine.Settings.DisableThinking = false;
            var receiver = new TextStreamReceiver();
            // The chat-mode force-prepend case: the engine adds ThinkingStart, the model never closes the block.
            receiver.FeedToken(LLMEngine.Instruct.ThinkingStart + "the actual answer");
            Check(receiver.IsInThinkingBlock, "receiver is stuck inside the thinking block");
            Check(receiver.FlushStuckThinkingToText(), "flush reports moved content");
            var (think, talk) = receiver.GetCurrentBuffers();
            Check(think.Length == 0 && talk == "the actual answer", "stuck thinking becomes visible text");
        }

        private static void MismatchedTemplateDegradesToVisibleText()
        {
            LLMEngine.Instruct = ThinkInstruct();
            LLMEngine.Settings.DisableThinking = false;
            var receiver = new TextStreamReceiver();
            // The model uses different think tags than the selected instruct template.
            receiver.FeedToken("<|think|>some reasoning<|end|>the answer");
            Check(receiver.FlushStuckThinkingToText(), "mismatched stream is reported as stuck");
            var (think, talk) = receiver.GetCurrentBuffers();
            Check(think.Length == 0 && talk == "<|think|>some reasoning<|end|>the answer",
                "mismatched tags degrade to visible text instead of an empty reply");
        }

        private static void ClosedThinkBlockIsNotTouched()
        {
            LLMEngine.Instruct = ThinkInstruct();
            LLMEngine.Settings.DisableThinking = false;
            var receiver = new TextStreamReceiver();
            receiver.FeedToken("<think>reasoning</think>the answer");
            Check(!receiver.IsInThinkingBlock, "receiver left the thinking block after the closing tag");
            Check(!receiver.FlushStuckThinkingToText(), "flush is a no-op after a closed block");
            var (think, talk) = receiver.GetCurrentBuffers();
            Check(think == "reasoning" && talk == "the answer", "proper think/talk split is preserved");
        }

        private static void FlushWithoutContentIsNoOp()
        {
            LLMEngine.Instruct = ThinkInstruct();
            LLMEngine.Settings.DisableThinking = false;
            var receiver = new TextStreamReceiver();
            Check(!receiver.FlushStuckThinkingToText(), "flush on an empty receiver is a no-op");
            receiver.FeedToken("plain answer without any tag");
            Check(receiver.FlushStuckThinkingToText(), "untagged output is still rescued from the thinking buffer");
            var (_, talk) = receiver.GetCurrentBuffers();
            Check(talk == "plain answer without any tag", "untagged output ends up as visible text");
        }
    }
}
