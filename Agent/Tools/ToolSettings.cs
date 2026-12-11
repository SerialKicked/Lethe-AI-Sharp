using Newtonsoft.Json.Linq;

namespace LetheAISharp.Agent.Tools
{
    /// <summary>Identifies the editor a host application should use for a tool setting.</summary>
    public enum ToolSettingEditor
    {
        Text,
        MultilineText,
        Boolean,
        Integer,
        Number,
        Choice,
        FilePath,
        FolderPath,
        Password
    }

    /// <summary>Describes one selectable value for a <see cref="ToolSettingEditor.Choice"/> setting.</summary>
    public sealed record ToolSettingChoice(string Value, string DisplayName);

    /// <summary>Describes one user-editable tool-library setting.</summary>
    public sealed class ToolSettingDefinition
    {
        /// <summary>Gets the stable JSON property name used to persist this setting.</summary>
        public required string Key { get; init; }

        /// <summary>Gets the human-readable field label.</summary>
        public required string DisplayName { get; init; }

        /// <summary>Gets an optional explanation shown by the host application.</summary>
        public string? Description { get; init; }

        /// <summary>Gets the editor requested by the tool library.</summary>
        public required ToolSettingEditor Editor { get; init; }

        /// <summary>Gets the value used when the persisted JSON does not contain this field.</summary>
        public JToken? DefaultValue { get; init; }

        /// <summary>Gets the optional inclusive minimum for numeric fields.</summary>
        public decimal? Minimum { get; init; }

        /// <summary>Gets the optional inclusive maximum for numeric fields.</summary>
        public decimal? Maximum { get; init; }

        /// <summary>Gets whether a non-empty value is required.</summary>
        public bool Required { get; init; }

        /// <summary>Gets whether a non-empty file or folder path must already exist.</summary>
        public bool MustExist { get; init; }

        /// <summary>Gets the available values for a choice field.</summary>
        public IReadOnlyList<ToolSettingChoice> Choices { get; init; } = [];
    }

    /// <summary>Reports the outcome of validating or applying tool-library settings.</summary>
    public sealed class ToolSettingsResult
    {
        private ToolSettingsResult(bool isSuccess, string? errorMessage, string? settingKey)
        {
            IsSuccess = isSuccess;
            ErrorMessage = errorMessage;
            SettingKey = settingKey;
        }

        /// <summary>Gets whether the operation succeeded.</summary>
        public bool IsSuccess { get; }

        /// <summary>Gets a user-readable error when the operation failed.</summary>
        public string? ErrorMessage { get; }

        /// <summary>Gets the schema key associated with the error, when available.</summary>
        public string? SettingKey { get; }

        /// <summary>Creates a successful result.</summary>
        public static ToolSettingsResult Success() => new(true, null, null);

        /// <summary>Creates a failed result with a user-readable error.</summary>
        public static ToolSettingsResult Failure(string errorMessage, string? settingKey = null) =>
            new(false, errorMessage, settingKey);
    }

    /// <summary>Provides common validation for schema-driven tool settings.</summary>
    public static class ToolSettingsValidation
    {
        /// <summary>Validates declared values against their types, ranges, choices, and path requirements.</summary>
        public static ToolSettingsResult Validate(IReadOnlyList<ToolSettingDefinition> schema, JObject? values)
        {
            if (values is null)
                return ToolSettingsResult.Failure("No settings values were supplied.");

            foreach (var field in schema)
            {
                if (!values.TryGetValue(field.Key, out var token) || token is null || token.Type == JTokenType.Null)
                {
                    if (field.Required)
                        return ToolSettingsResult.Failure($"'{field.DisplayName}' is required.", field.Key);
                    continue;
                }

                switch (field.Editor)
                {
                    case ToolSettingEditor.Text:
                    case ToolSettingEditor.MultilineText:
                    case ToolSettingEditor.FilePath:
                    case ToolSettingEditor.FolderPath:
                    case ToolSettingEditor.Password:
                        if (token.Type != JTokenType.String)
                            return ToolSettingsResult.Failure($"'{field.DisplayName}' must be text.", field.Key);
                        break;
                    case ToolSettingEditor.Boolean:
                        if (token.Type != JTokenType.Boolean)
                            return ToolSettingsResult.Failure($"'{field.DisplayName}' must be true or false.", field.Key);
                        break;
                    case ToolSettingEditor.Integer:
                        if (token.Type != JTokenType.Integer)
                            return ToolSettingsResult.Failure($"'{field.DisplayName}' must be a whole number.", field.Key);
                        break;
                    case ToolSettingEditor.Number:
                        if (token.Type != JTokenType.Integer && token.Type != JTokenType.Float)
                            return ToolSettingsResult.Failure($"'{field.DisplayName}' must be a number.", field.Key);
                        break;
                    case ToolSettingEditor.Choice:
                        var choice = token.Type == JTokenType.String ? token.Value<string>() : null;
                        if (choice is null || !field.Choices.Any(c => string.Equals(c.Value, choice, StringComparison.Ordinal)))
                            return ToolSettingsResult.Failure($"'{field.DisplayName}' has an invalid selection.", field.Key);
                        break;
                }

                if (token.Type == JTokenType.String)
                {
                    var text = token.Value<string>() ?? string.Empty;
                    if (field.Required && string.IsNullOrWhiteSpace(text))
                        return ToolSettingsResult.Failure($"'{field.DisplayName}' is required.", field.Key);
                    if (field.MustExist && !string.IsNullOrWhiteSpace(text))
                    {
                        var exists = field.Editor switch
                        {
                            ToolSettingEditor.FolderPath => Directory.Exists(text),
                            ToolSettingEditor.FilePath => File.Exists(text),
                            _ => true
                        };
                        if (!exists)
                            return ToolSettingsResult.Failure($"The path in '{field.DisplayName}' does not exist.", field.Key);
                    }
                }

                if (field.Editor == ToolSettingEditor.Integer || field.Editor == ToolSettingEditor.Number)
                {
                    decimal number;
                    try
                    {
                        number = token.Value<decimal>();
                    }
                    catch (Exception)
                    {
                        return ToolSettingsResult.Failure($"'{field.DisplayName}' is outside the supported numeric range.", field.Key);
                    }
                    if (field.Minimum.HasValue && number < field.Minimum.Value)
                        return ToolSettingsResult.Failure($"'{field.DisplayName}' must be at least {field.Minimum.Value}.", field.Key);
                    if (field.Maximum.HasValue && number > field.Maximum.Value)
                        return ToolSettingsResult.Failure($"'{field.DisplayName}' must be at most {field.Maximum.Value}.", field.Key);
                }
            }
            return ToolSettingsResult.Success();
        }
    }
}
