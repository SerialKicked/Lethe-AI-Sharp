using LetheAISharp.LLM;

namespace LetheAISharp.Agent
{
    public interface IAgentTask
    {
        string Id { get; }
        string Ability { get; }
        string Description { get; }
        Task<bool> Observe(BasePersona owner, AgentTaskSetting cfg, CancellationToken ct);
        Task Execute(BasePersona owner, AgentTaskSetting cfg, CancellationToken ct);
        AgentTaskSetting GetDefaultSettings();

    }
}
