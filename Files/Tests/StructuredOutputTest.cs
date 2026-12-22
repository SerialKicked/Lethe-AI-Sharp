using LetheAISharp.GBNF;
using LetheAISharp.LLM;
using Newtonsoft.Json.Linq;
using OpenAI;
using OpenAI.Chat;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace LetheAISharp.Files.Tests
{
    /// <summary>
    /// Manual tests for chat-completion structured output request construction and JSON schema generation.
    /// Call <see cref="RunAllTests"/> from a throwaway console project.
    /// </summary>
    public static class StructuredOutputTest
    {
        private static int _failures;

        private sealed class RecursiveNode
        {
            [Required]
            public string Name { get; set; } = string.Empty;

            public List<RecursiveNode> Children { get; set; } = [];
        }

        private sealed class CustomSchemaExtractable : ILLMExtractableBase
        {
            public Task<string> GetGrammar() => Task.FromResult(string.Empty);
            public string GetQuery() => string.Empty;
            public JsonSchema? GetJsonSchema()
            {
                var schema = new System.Text.Json.Nodes.JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["Happiness"] = new System.Text.Json.Nodes.JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "How {{mchar}} feels toward {{user}}.",
                            ["enum"] = new System.Text.Json.Nodes.JsonArray("None", "SmallIncrease")
                        }
                    },
                    ["required"] = new System.Text.Json.Nodes.JsonArray("Happiness"),
                    ["additionalProperties"] = false
                };
                return new JsonSchema("CustomMood", schema);
            }
        }

        public static void RunAllTests()
        {
            _failures = 0;
            Console.WriteLine("=== Structured output tests ===");

            var savedSampler = LLMEngine.Sampler;
            var savedDisableThinking = LLMEngine.Settings.DisableThinking;
            var savedStopOnFirstParagraph = LLMEngine.Settings.StopGenerationOnFirstParagraph;
            var savedAddGenOverride = LLMEngine.AddGenerationPromptOverride;
            try
            {
                LLMEngine.Sampler = new SamplerSettings
                {
                    Temperature = 0.85,
                    Top_p = 1.0,
                    Min_p = 0.0,
                    Xtc_probability = 0.33,
                    Dry_multiplier = 0.8,
                    Dynatemp_range = 0.5,
                    Mirostat = 2,
                    Typical = 0.9,
                    Bypass_eos = true
                };
                LLMEngine.Settings.DisableThinking = false;
                LLMEngine.Settings.StopGenerationOnFirstParagraph = true;
                LLMEngine.AddGenerationPromptOverride = null;

                StructuredChatRequestLeavesGenerationPromptEnabledAndNeutralizesSamplers();
                TopicLookupSchemaIsInlinedAndBounded();
                SessionMetaInfoSchemaHasBoundsAndNoMacros();
                RecursiveSchemaStillUsesRef();
                SetStructuredOutputAcceptsTypeAndInstance();
                CustomDynamicSchemaIsUsedInChatMode();
                FitToContextKeepsUserMessageOnTwoMessagePrompt();
                ExtractJsonObjectHandlesFencesAndBareJson();
            }
            finally
            {
                LLMEngine.Sampler = savedSampler;
                LLMEngine.Settings.DisableThinking = savedDisableThinking;
                LLMEngine.Settings.StopGenerationOnFirstParagraph = savedStopOnFirstParagraph;
                LLMEngine.AddGenerationPromptOverride = savedAddGenOverride;
            }

            Console.WriteLine(_failures == 0 ? "All structured output tests passed." : $"{_failures} structured output test(s) FAILED.");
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

        private static void StructuredChatRequestLeavesGenerationPromptEnabledAndNeutralizesSamplers()
        {
            var pb = new ChatPromptBuilder();
            pb.AddMessage(AuthorRole.System, "You are an analyzer.");
            pb.AddMessage(AuthorRole.User, "Return JSON.");
            pb.SetStructuredOutput(new TopicLookup()).GetAwaiter().GetResult();

            var req = (ChatRequest)pb.PromptToQuery(AuthorRole.Assistant, 0.75, 1024);
            var body = JObject.Parse(req.ToString());

            Check(body["add_generation_prompt"] == null, "top-level add_generation_prompt is omitted (server default true)");
            Check(body["chat_template_kwargs"]?["add_generation_prompt"] == null, "chat_template_kwargs.add_generation_prompt is omitted");
            Check(body["chat_template_kwargs"]?["enable_thinking"]?.Value<bool>() == false, "enable_thinking is false");
            Check(body["stop"] == null, "chat/paragraph stop strings are omitted for structured output");
            Check(body["xtc_probability"]?.Value<double>() == 0.0, "xtc_probability is zeroed");
            Check(body["dry_multiplier"]?.Value<double>() == 0.0, "dry_multiplier is zeroed");
            Check(body["dynatemp_range"]?.Value<double>() == 0.0, "dynatemp_range is zeroed");
            Check(body["mirostat"]?.Value<int>() == 0, "mirostat is zeroed");
            Check(body["typical_p"]?.Value<double>() == 1.0, "typical_p is reset to 1");
            Check(body["ignore_eos"]?.Value<bool>() == false, "ignore_eos is false");
            Check(body["min_p"]?.Value<double>() >= 0.05 - 1e-6, "min_p has a safe floor when unset");
            Check(body["temperature"]?.Value<double>() <= 0.5 + 1e-6, "temperature is capped at <= 0.5");
            Check(body["top_p"]?.Value<double>() <= 0.95 + 1e-6, "top_p is capped at <= 0.95");
            Check(LLMEngine.Settings.DisableThinking == false, "DisableThinking is restored after PromptToQuery");
        }

        private static void TopicLookupSchemaIsInlinedAndBounded()
        {
            var pb = new ChatPromptBuilder();
            pb.AddMessage(AuthorRole.System, "System");
            pb.AddMessage(AuthorRole.User, "User");
            pb.SetStructuredOutput(new TopicLookup()).GetAwaiter().GetResult();

            var req = (ChatRequest)pb.PromptToQuery(AuthorRole.Assistant, 0.5, 1024);
            var body = JObject.Parse(req.ToString());
            var schema = body["response_format"]?["json_schema"]?["schema"] as JObject;

            Check(schema != null, "response_format.json_schema.schema is present");
            Check(schema?["definitions"] == null, "TopicLookup schema has no definitions block");
            var topics = schema?["properties"]?["Unfamiliar_Topics"] as JObject;
            Check(topics?["minItems"]?.Value<int>() == 0 && topics?["maxItems"]?.Value<int>() == 3, "Unfamiliar_Topics has minItems=0 and maxItems=3");
            Check(!string.IsNullOrWhiteSpace(topics?["description"]?.Value<string>()), "Unfamiliar_Topics has description");

            var items = topics?["items"] as JObject;
            Check(items?["$ref"] == null && items?["type"]?.Value<string>() == "object", "TopicSearch item schema is inlined without $ref");

            var urgency = items?["properties"]?["Urgency"] as JObject;
            Check(urgency?["minimum"]?.Value<int>() == 1 && urgency?["maximum"]?.Value<int>() == 10, "Urgency has minimum=1 and maximum=10");

            var queries = items?["properties"]?["SearchQueries"] as JObject;
            Check(queries?["minItems"]?.Value<int>() == 1 && queries?["maxItems"]?.Value<int>() == 2, "SearchQueries has minItems=1 and maxItems=2");
        }

        private static void SessionMetaInfoSchemaHasBoundsAndNoMacros()
        {
            var pb = new ChatPromptBuilder();
            pb.AddMessage(AuthorRole.System, "System");
            pb.AddMessage(AuthorRole.User, "User");
            pb.SetStructuredOutput(new SessionMetaInfo()).GetAwaiter().GetResult();

            var req = (ChatRequest)pb.PromptToQuery(AuthorRole.Assistant, 0.5, 1024);
            var body = JObject.Parse(req.ToString());
            var schema = body["response_format"]?["json_schema"]?["schema"] as JObject;

            Check(schema?["properties"]?["Schema"] == null, "static/ignored Schema property is excluded");
            var keywords = schema?["properties"]?["Keywords"] as JObject;
            Check(keywords?["minItems"]?.Value<int>() == 4 && keywords?["maxItems"]?.Value<int>() == 6, "Keywords has minItems=4 and maxItems=6");
            var relevance = schema?["properties"]?["Relevance"] as JObject;
            Check(relevance?["minimum"]?.Value<int>() == 1 && relevance?["maximum"]?.Value<int>() == 10, "Relevance has minimum=1 and maximum=10");
            Check(!(schema?.ToString().Contains("{{mchar}}") ?? true) && !(schema?.ToString().Contains("{{user}}") ?? true), "schema descriptions have macros expanded");
        }

        private static void RecursiveSchemaStillUsesRef()
        {
            OpenAI.JsonSchema schema = typeof(RecursiveNode);
            var obj = JObject.Parse(schema.Schema.ToJsonString());
            var itemsRef = obj["properties"]?["Children"]?["items"]?["$ref"]?.Value<string>();
            Check(itemsRef == "#", "self-recursive root type emits $ref to '#'");
        }

        private static void SetStructuredOutputAcceptsTypeAndInstance()
        {
            var pb = new ChatPromptBuilder();
            pb.AddMessage(AuthorRole.System, "System");
            pb.AddMessage(AuthorRole.User, "User");
            pb.SetStructuredOutput((object)typeof(TopicSearch)).GetAwaiter().GetResult();

            var req = (ChatRequest)pb.PromptToQuery(AuthorRole.Assistant, 0.5, 1024);
            var body = JObject.Parse(req.ToString());
            var name = body["response_format"]?["json_schema"]?["name"]?.Value<string>();
            Check(name == nameof(TopicSearch), "SetStructuredOutput(object) handles Type argument");
        }

        private static void CustomDynamicSchemaIsUsedInChatMode()
        {
            var pb = new ChatPromptBuilder();
            pb.AddMessage(AuthorRole.System, "System");
            pb.AddMessage(AuthorRole.User, "User");
            pb.SetStructuredOutput(new CustomSchemaExtractable()).GetAwaiter().GetResult();

            var req = (ChatRequest)pb.PromptToQuery(AuthorRole.Assistant, 0.5, 512);
            var body = JObject.Parse(req.ToString());
            var schema = body["response_format"]?["json_schema"]?["schema"] as JObject;
            var happiness = schema?["properties"]?["Happiness"] as JObject;
            Check(happiness?["type"]?.Value<string>() == "string", "custom ILLMExtractableBase.GetJsonSchema() is used in chat mode");
            Check(!(happiness?["description"]?.Value<string>()?.Contains("{{mchar}}") ?? true), "custom schema descriptions have macros expanded");
        }

        private static void FitToContextKeepsUserMessageOnTwoMessagePrompt()
        {
            var pb = new ChatPromptBuilder();
            // Build a 2-message prompt that intentionally exceeds MaxContextLength
            var huge = new string('a', Math.Max(40000, LLMEngine.MaxContextLength * 8));
            pb.AddMessage(AuthorRole.System, huge);
            pb.AddMessage(AuthorRole.User, "Important user task instructions");

            var req = (ChatRequest)pb.PromptToQuery(AuthorRole.Assistant, 0.5, 512);
            Check(req.Messages.Count == 2 && req.Messages[1].Role == Role.User, "FitToContext preserves the final user message on a 2-message prompt");
        }

        private static void ExtractJsonObjectHandlesFencesAndBareJson()
        {
            var fenced = "```json\n{\"Topic\": \"Test\"}\n```";
            Check(fenced.ExtractJsonObject() == "{\"Topic\": \"Test\"}", "ExtractJsonObject strips markdown fences");

            var bare = "  {\"a\": 1}  ";
            Check(bare.ExtractJsonObject() == "{\"a\": 1}", "ExtractJsonObject preserves bare JSON");
        }
    }
}
