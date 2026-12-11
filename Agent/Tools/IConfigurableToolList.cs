using Newtonsoft.Json.Linq;

namespace LetheAISharp.Agent.Tools
{
    /// <summary>
    /// Implemented by a toolset whose owning tool library exposes user-editable settings.
    /// Multiple toolsets from the same library can return the same provider instance to share one settings page.
    /// </summary>
    public interface IConfigurableToolList
    {
        /// <summary>Gets the settings provider for the owning tool library.</summary>
        IToolSettingsProvider Settings { get; }
    }

    /// <summary>
    /// Supplies a UI-neutral settings schema, detached setting values, and validation/persistence for a tool library.
    /// </summary>
    public interface IToolSettingsProvider
    {
        /// <summary>Gets the human-readable name of the tool library.</summary>
        string DisplayName { get; }

        /// <summary>Returns the fields that a host application should present in its settings editor.</summary>
        IReadOnlyList<ToolSettingDefinition> GetSchema();

        /// <summary>Returns a detached JSON object containing the current values for the declared fields.</summary>
        JObject GetValues();

        /// <summary>Validates, persists, and applies the supplied values. Unknown JSON properties are left to the provider.</summary>
        /// <param name="values">Detached values for the declared fields.</param>
        ToolSettingsResult Apply(JObject values);
    }
}
