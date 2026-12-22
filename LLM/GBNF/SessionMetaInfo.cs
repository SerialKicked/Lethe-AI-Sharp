using LetheAISharp.Agent;
using LetheAISharp.LLM;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Threading.Tasks;

namespace LetheAISharp.GBNF
{

    public class SessionMetaInfo : LLMExtractableBase<SessionMetaInfo>
    {
        [JsonIgnore] protected static string Schema { get; set; } = string.Empty;


        [Required][Description("A title for this chat session.")]
        public string Title { get; set; } = string.Empty;
        
        [Required][Description("A detailed summary of this chat session, it should be at least 2 paragraphs long, focus on the important topics, actions, and the mental space of the participants.")]
        public string Summary { get; set; } = string.Empty;
        
        [Required][Description("A boolean to say if this chat correspond to a roleplay session or a normal chat (roleplay sessions have physical actions and a lot of *narrative text in asterisks like this*). Only mark a session as roleplay if it's practically entirely roleplay.")]
        public bool IsRoleplaySession { get; set; } = false;
        
        [MinLength(0)][MaxLength(5)][Description("An optional list of short-term plans and goals set during the discussion. It can contain anywhere from 0 to 5 elements, and can be empty if no particular goals were set during the session. Each item should explicitely state who is meant to complete the goal.")]
        public List<string> FutureGoals { get; set; } = [];

        [Required][MinLength(4)][MaxLength(6)][Description("A list of 4 to 6 keywords for this chat session, used for filtering and searching.")]
        public List<string> Keywords { get; set; } = [];

        [MaxLength(10)][Description("An optional list of concise, single-sentence facts about {{user}} learned or confirmed during this session. Each fact should be self-contained and specific (e.g. '{{user}} works as a night-shift nurse', '{{user}} dislikes crowded places'). Include 0 to 10 facts, or an empty list if no new personal facts were established.")]
        public List<string> ExtractedFacts { get; set; } = [];

        // Note: Due to LLM bias, relevance will be converted to 1-5 value
        [Required][Range(1, 10)][Description("A value between 1 and 10 determining how important and meaningful this session is to {{mchar}}. Ranging from 1 (not important) to 10 (critical importance). Make your judgement based on {{mchar}}'s personality and the session's overal tone.")]
        public int Relevance { get; set; } = 1;

        public override async Task<string> GetGrammar()
        {
            if (Schema == string.Empty)
            {
                Schema = await base.GetGrammar().ConfigureAwait(false);
            }
            return Schema;
        }

        /// <summary>
        /// Due to LLM bias, relevance is converted to 1-5 value
        /// </summary>
        public void ClampRelevance()
        {
            float shifted = Math.Clamp(Relevance - 3, 0, 7);
            shifted = (shifted / 7) * 4 + 1;
            Relevance = (int)Math.Round(shifted);
        }
    }
}
