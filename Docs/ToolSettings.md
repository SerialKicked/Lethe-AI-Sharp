# Tool library settings

Tool libraries can expose user-editable settings without referencing a UI framework. The host application reads a provider's schema, creates the appropriate editors, and returns a detached JSON value object when the user confirms the edit.

## Opting in

Implement `IConfigurableToolList` on each toolset that should open the settings page. Return the same `IToolSettingsProvider` instance from every toolset in a DLL when those toolsets share one configuration.

```csharp
internal sealed class ReadTools : IToolList, IConfigurableToolList
{
    public IToolSettingsProvider Settings => ExamplePlugin.SettingsProvider;

    // Existing IToolList members...
}
```

Toolsets that do not implement `IConfigurableToolList` remain unchanged and simply have no Configure action in the host.

## Overriding the system prompt instruction

A configurable toolset can declare a string setting with the exact key `SystemInstruction` to replace its `IToolList.SystemPromptInstruction` when the system prompt is built. `ToolSettingEditor.MultilineText` is suitable for longer instructions:

```csharp
new ToolSettingDefinition
{
    Key = "SystemInstruction",
    DisplayName = "System instruction",
    Description = "Instructions added to the system prompt while this toolset is active.",
    Editor = ToolSettingEditor.MultilineText,
    DefaultValue = new JValue("Use these tools when they are relevant to the user's request.")
}
```

An empty string suppresses the toolset's contribution to the Tool-use Notes section. Toolsets without settings, or whose values do not contain a string `SystemInstruction` field, continue to use their existing `SystemPromptInstruction`.

## JSON-backed provider

Derive from `JsonToolSettingsProvider` to store settings in one JSON object. The base class handles default creation, detached values, common validation, saving, and preservation of undeclared JSON properties.

```csharp
internal sealed class ExampleSettingsProvider(string filePath)
    : JsonToolSettingsProvider(filePath)
{
    private static readonly IReadOnlyList<ToolSettingDefinition> Schema =
    [
        new()
        {
            Key = "BaseFolder",
            DisplayName = "Base folder",
            Description = "Root folder exposed by the example tools.",
            Editor = ToolSettingEditor.FolderPath,
            DefaultValue = new JValue(string.Empty),
            MustExist = true
        },
        new()
        {
            Key = "MaxResults",
            DisplayName = "Maximum results",
            Editor = ToolSettingEditor.Integer,
            DefaultValue = new JValue(100),
            Minimum = 1,
            Maximum = 1000
        }
    ];

    public override string DisplayName => "Example Tools";
    public override IReadOnlyList<ToolSettingDefinition> GetSchema() => Schema;

    protected override void ApplyToRuntime(JObject values)
    {
        ExamplePlugin.Current.BaseFolder = values.Value<string>("BaseFolder") ?? string.Empty;
        ExamplePlugin.Current.MaxResults = values.Value<int>("MaxResults");
    }
}
```

Call `Load()` during `IPluginEntry.Register()`, before automatic tool discovery calls `LoadTools()`. A typical DLL-adjacent path is:

```csharp
Path.Combine(
    Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? AppContext.BaseDirectory,
    "ExamplePlugin.json")
```

The provider writes indented JSON using Newtonsoft.Json. Missing declared values use their schema defaults. Undeclared properties, including runtime state owned by the plugin, are not exposed or intentionally modified. The provider refreshes the document before editing so external updates to those properties are preserved.

## Editors and validation

`ToolSettingEditor` supports text, multiline text, booleans, integers, general numbers, choices, files, folders, and passwords. The host decides how to render these hints.

Common validation covers JSON types, required values, numeric ranges, choice values, and optional file/folder existence checks. A blank optional folder or file value is allowed even when `MustExist` is true; a non-empty path must exist.

Override `ValidateValues` for domain-specific rules. Override `CreateDocument` when first-run creation needs additional properties or migration from an older settings file. `ApplyToRuntime` should update live settings without performing unrelated maintenance or expensive background work.

`Apply` returns a `ToolSettingsResult`. Failed validation or persistence does not report success to the host. The host can use `SettingKey` to focus the relevant editor.

## Lifecycle guidance

- Settings needed by `LoadTools()` must be loaded before registering the toolset.
- Keep registration and settings providers independent of WinForms or WPF.
- Apply changes to live settings for subsequent tool calls where practical.
- Do not automatically rebuild indexes, delete runtime state, or perform other expensive work from `ApplyToRuntime` unless that behavior is explicitly part of the setting's purpose.
- If several toolsets share a DLL configuration, expose one provider instance rather than independent copies.
