using CommunityToolkit.HighPerformance;
using LetheAISharp.LLM;
using Newtonsoft.Json;
using OpenAI;
using OpenAI.Chat;
using System.Text;
using System.Text.Json.Nodes;

namespace LetheAISharp.Files
{
    /// <summary>
    /// Represents a single message exchanged in a conversational context, including metadata such as the author role,
    /// timestamp, and associated personas.
    /// </summary>
    /// <remarks>This class encapsulates the details of a message, including its content, author role, and
    /// associated user or bot personas.  It provides methods to format the message for text-based or chat-based
    /// completions, and includes metadata such as the message's unique identifier,  creation date, and visibility
    /// status.</remarks>
    /// <param name="role"> AuthorRole of the message sender (e.g., User, Assistant, System) </param>
    /// <param name="date"> Timestamp of when the message was created </param>
    /// <param name="mess"> Content of the message </param>
    /// <param name="charID"> Character ID associated with the bot persona </param>
    /// <param name="userID"> User ID associated with the user persona </param>
    /// <param name="hidden"> Indicates if the message is hidden from standard views </param>
    public class SingleMessage(AuthorRole role, DateTime date, string mess, string charID, string userID, bool hidden = false, List<string>? imagePath = null, List<ToolCallRecord>? toolCalls = null)
    {
        public Guid Guid { get; set; } = Guid.NewGuid();
        public AuthorRole Role = role;
        public string ThinkBlock = string.Empty;
        public string Message = mess;
        public DateTime Date = date;
        public string CharID = charID;
        public string UserID = userID;
        public List<string> ImagePaths = imagePath ?? [];
        public bool Hidden = hidden;
        public string Note = string.Empty;
        public List<ToolCallRecord> ToolCalls { get; set; } = toolCalls ?? [];
        [JsonIgnore] public BasePersona User => 
            !string.IsNullOrEmpty(UserID) && LLMEngine.LoadedPersonas.TryGetValue(UserID, out var u) ? u : LLMEngine.User;
        [JsonIgnore] public BasePersona Bot => 
            !string.IsNullOrEmpty(CharID) && LLMEngine.LoadedPersonas.TryGetValue(CharID, out var c) ? c : LLMEngine.Bot;
        [JsonIgnore] public BasePersona? Sender => 
            Role == AuthorRole.User? User : Role == AuthorRole.Assistant ? Bot : null;

        public SingleMessage(AuthorRole role, string mess, List<string>? imgs = null, List<ToolCallRecord>? toolCalls = null) : 
            this(role, DateTime.Now, mess, LLMEngine.Bot.GetIdentifier(), LLMEngine.User.GetIdentifier(), false, imgs, toolCalls)
        { }

        public SingleMessage() : this(AuthorRole.User, DateTime.Now, "", "", "", false)
        {
        }

        public SingleMessage Clone()
        {
            return (SingleMessage)this.MemberwiseClone();
        }

        internal string ToTextCompletion()
        {
            return LLMEngine.Instruct.FormatSingleMessage(this);
        }

        internal string ToolCallToString()
        {
            if (ToolCalls.Count == 0) 
                return string.Empty;

            var tmsg = new StringBuilder("[Function Call History]");
            tmsg.AppendLinuxLine();
            foreach (var call in ToolCalls)
            {
                tmsg.AppendLinuxLine(call.ToString());
            }
            return tmsg.ToString();
        }

        /// <summary>
        /// Returns the macro-expanded text content of this message as it would appear in the "content"
        /// field of a /v1/chat/completions message (including any "Name: " prefix), without image or
        /// tool-call structure. Used for accurate chat-template token counting.
        /// </summary>
        internal string ToChatContentText()
        {
            var realprompt = Message;
            var addname = LLMEngine.NamesInPromptOverride ?? LLMEngine.Settings.AddNamesToPrompt;

            if (Bot is GroupPersonaBase)
                addname = true;

            if (Role != AuthorRole.Assistant && Role != AuthorRole.User)
                addname = false;

            if (addname || Bot != LLMEngine.Bot || User != LLMEngine.User)
            {
                if (Role == AuthorRole.Assistant)
                    realprompt = string.Format("{0}: {1}", Bot.Name, Message);
                else if (Role == AuthorRole.User)
                    realprompt = string.Format("{0}: {1}", User.Name, Message);
            }

            return Bot.ReplaceMacros(realprompt, User);
        }

        /// <summary>
        /// Returns the value this message would put in the "name" field of a /v1/chat/completions message,
        /// or null when no name is sent. Mirrors the naming decision in <see cref="ToChatCompletion"/> so
        /// chat-template token counting sees the same payload generation does.
        /// </summary>
        internal string? ToChatContentName()
        {
            var addname = LLMEngine.NamesInPromptOverride ?? LLMEngine.Settings.AddNamesToPrompt;

            if (Bot is GroupPersonaBase)
                addname = true;

            if (Role != AuthorRole.Assistant && Role != AuthorRole.User)
                addname = false;

            if (!addname && Bot == LLMEngine.Bot && User == LLMEngine.User)
                return null;

            return Role switch
            {
                AuthorRole.Assistant => Bot.Name,
                AuthorRole.User => User.Name,
                _ => null
            };
        }

        /// <summary>
        /// True when at least one of the message's images can be sent to the backend.
        /// Tool results may reference remote URLs, other messages only local files.
        /// </summary>
        internal bool HasSendableImage() =>
            ImagePaths.Count > 0 && ImagePaths.Any(Role == AuthorRole.Tool ? ToolMediaResult.Exists : File.Exists);

        /// <summary>
        /// Number of distinct images of this message that can be sent to the backend (see <see cref="HasSendableImage"/>).
        /// <see cref="ToChatCompletion"/> sends all of them.
        /// </summary>
        internal int SendableImageCount() =>
            ImagePaths.Count == 0 ? 0 : ImagePaths.Distinct().Count(Role == AuthorRole.Tool ? ToolMediaResult.Exists : File.Exists);

        /// <summary>
        /// Converts this message into a /v1/chat/completions message.
        /// </summary>
        /// <param name="includeImages">
        /// When false, attached images are left out entirely (they are not even loaded), as if the
        /// message had none. Used by the prompt builder to honor <see cref="LLMSettings.MaxImageCount"/>.
        /// </param>
        /// <param name="includeThinking">
        /// When true and this is an assistant message with a non-empty <see cref="ThinkBlock"/>,
        /// attaches it as <see cref="Message.ReasoningContent"/>. Used by the prompt builder to honor
        /// <see cref="LLMSettings.PreserveThinking"/> and <see cref="LLMSettings.PreserveThinkingCount"/>.
        /// </param>
        internal Message ToChatCompletion(bool includeImages = true, bool includeThinking = false)
        {
            var withImages = includeImages && LLMEngine.SupportsVision && ImagePaths.Count > 0;
            var reasoning = includeThinking && Role == AuthorRole.Assistant && !string.IsNullOrWhiteSpace(ThinkBlock)
                ? ThinkBlock
                : null;


            // Tool result messages: skip all name logic
            if (Role == AuthorRole.Tool && ToolCalls.Count > 0)
            {
                // The tool_call_id is required by strict backends (OpenAI 400s without it). Built
                // through the same Message(ToolCall, ...) constructors the live tool-call loop
                // uses, so replayed history has the identical shape (id + function name).
                var toolCall = ToolCalls[0].ToToolcall();

                // Images attached by the tool (see ToolMediaResult) are replayed as image_url content
                // parts, exactly like the live call. Images that no longer exist (a deleted file, or an
                // expired web cache entry) are skipped, leaving the plain text result.
                if (withImages)
                {
                    var parts = new List<Content>();
                    foreach (var image in ImagePaths.Distinct().Where(ToolMediaResult.Exists))
                    {
                        var imageUrl = ToolMediaResult.ToImageUrl(image);
                        if (imageUrl != null)
                            parts.Add(new Content(imageUrl));
                    }
                    if (parts.Count > 0)
                    {
                        // Tool messages must carry a text part as well.
                        parts.Add(string.IsNullOrWhiteSpace(Message) ? "[Images attached by tool.]" : Message);
                        return new Message(toolCall, parts);
                    }
                }
                return new Message(toolCall, Message);
            }

            // Assistant tool-call messages: skip all name/image logic. Always sent with their tool_calls, even if
            // the message somehow carries text: dropping them would orphan the tool results that follow, which
            // some chat templates (Gemma 4) then silently discard, images included.
            if (Role == AuthorRole.Assistant && ToolCalls?.Count > 0)
            {
                var calls = new List<ToolCall>();
                foreach (var toolCallRecord in ToolCalls)
                    calls.Add(toolCallRecord.ToToolcall());
                var toolCallMsg = new Message(OpenAI.Role.Assistant, calls, Message);
                if (reasoning is not null)
                    toolCallMsg.ReasoningContent = reasoning;
                return toolCallMsg;
            }

            var realprompt = Message;
            var addname = LLMEngine.NamesInPromptOverride ?? LLMEngine.Settings.AddNamesToPrompt;

            // In group conversations, ALWAYS add names so the LLM knows which persona is speaking
            if (Bot is GroupPersonaBase)
                addname = true;

            if (Role != AuthorRole.Assistant && Role != AuthorRole.User)
                addname = false;
            string? selname = null;
            if (addname || Bot != LLMEngine.Bot || User != LLMEngine.User)
            {
                if (Role == AuthorRole.Assistant)
                {
                    selname = Bot.Name;
                    realprompt = string.Format("{0}: {1}", Bot.Name, Message);
                }
                else if (Role == AuthorRole.User)
                {
                    selname = User.Name;
                    realprompt = string.Format("{0}: {1}", User.Name, Message);
                }
            }

            if (!withImages)
            {
                var textMsg = new Message(TokenTools.InternalRoleToChatRole(Role), Bot.ReplaceMacros(realprompt, User), selname);
                if (reasoning is not null)
                    textMsg.ReasoningContent = reasoning;
                return textMsg;
            }

            var content = new List<Content>();
            foreach (var ImagePath in ImagePaths.Distinct())
            {
                if (!File.Exists(ImagePath))
                    continue;

                // ImageToBase64 always re-encodes to PNG whatever the source format was, so the mime type
                // must always be image/png. Declaring the original extension would mislabel the payload.
                var data = ImageUtils.ImageToBase64(ImagePath, LLMEngine.Settings.ImageResolution);
                if (data is null)
                    continue;

                content.Add(new(ContentType.ImageUrl, $"data:image/png;base64,{data}"));
            }
            content.Add(Bot.ReplaceMacros(realprompt, User));

            var imgMsg = new Message(TokenTools.InternalRoleToChatRole(Role), content);
            if (reasoning is not null)
                imgMsg.ReasoningContent = reasoning;
            return imgMsg;
        }
    }
}
