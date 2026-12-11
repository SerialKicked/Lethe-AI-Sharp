using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LetheAISharp.Agent.Tools
{
    /// <summary>
    /// Base implementation for a tool-library settings provider backed by one JSON object.
    /// Only fields declared by <see cref="GetSchema"/> are edited; all other JSON properties are preserved.
    /// </summary>
    public abstract class JsonToolSettingsProvider : IToolSettingsProvider
    {
        private readonly object _sync = new();
        private JObject _document = [];
        private bool _loaded;

        /// <summary>Initializes a provider for the specified JSON file.</summary>
        protected JsonToolSettingsProvider(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("A settings file path is required.", nameof(filePath));
            FilePath = Path.GetFullPath(filePath);
        }

        /// <summary>Gets the absolute path of the backing JSON file.</summary>
        public string FilePath { get; }

        /// <inheritdoc/>
        public abstract string DisplayName { get; }

        /// <inheritdoc/>
        public abstract IReadOnlyList<ToolSettingDefinition> GetSchema();

        /// <summary>Loads or reloads the backing file, creating it from schema defaults when it does not exist.</summary>
        public void Load()
        {
            lock (_sync)
                LoadCore();
        }

        /// <inheritdoc/>
        public virtual JObject GetValues()
        {
            lock (_sync)
            {
                EnsureLoaded();
                RefreshDocumentCore();
                return GetValuesCore();
            }
        }

        /// <inheritdoc/>
        public virtual ToolSettingsResult Apply(JObject values)
        {
            lock (_sync)
            {
                try
                {
                    EnsureLoaded();
                    RefreshDocumentCore();
                    var effective = GetValuesCore();
                    foreach (var field in GetSchema())
                    {
                        if (values is not null && values.TryGetValue(field.Key, out var supplied))
                            effective[field.Key] = supplied?.DeepClone() ?? JValue.CreateNull();
                    }

                    var validation = ValidateValues(effective);
                    if (!validation.IsSuccess)
                        return validation;

                    var previous = GetValuesCore();
                    var updated = (JObject)_document.DeepClone();
                    foreach (var property in effective.Properties())
                        updated[property.Name] = property.Value.DeepClone();

                    try
                    {
                        ApplyToRuntime(effective);
                        SaveDocument(updated);
                        _document = updated;
                    }
                    catch
                    {
                        try
                        {
                            ApplyToRuntime(previous);
                        }
                        catch
                        {
                            // Preserve the original failure. The next explicit Load() can restore runtime state from disk.
                        }
                        throw;
                    }
                    return ToolSettingsResult.Success();
                }
                catch (Exception ex)
                {
                    return ToolSettingsResult.Failure($"Unable to apply '{DisplayName}' settings: {ex.Message}");
                }
            }
        }

        /// <summary>Creates a new persisted document from the declared default values.</summary>
        protected virtual JObject CreateDocument()
        {
            var document = new JObject();
            foreach (var field in GetSchema())
            {
                if (field.DefaultValue is not null)
                    document[field.Key] = field.DefaultValue.DeepClone();
            }
            return document;
        }

        /// <summary>Performs schema validation and can be overridden to add tool-specific validation.</summary>
        protected virtual ToolSettingsResult ValidateValues(JObject values) =>
            ToolSettingsValidation.Validate(GetSchema(), values);

        /// <summary>Applies a complete set of declared values to the live tool-library state.</summary>
        protected abstract void ApplyToRuntime(JObject values);

        private void EnsureLoaded()
        {
            if (!_loaded)
                LoadCore();
        }

        private void LoadCore()
        {
            var document = File.Exists(FilePath)
                ? JObject.Parse(File.ReadAllText(FilePath))
                : CreateDocument();
            if (!File.Exists(FilePath))
                SaveDocument(document);

            _document = document;
            ApplyToRuntime(GetValuesCore());
            _loaded = true;
        }

        private void RefreshDocumentCore()
        {
            if (File.Exists(FilePath))
                _document = JObject.Parse(File.ReadAllText(FilePath));
        }

        private JObject GetValuesCore()
        {
            var values = new JObject();
            foreach (var field in GetSchema())
            {
                values[field.Key] = _document.TryGetValue(field.Key, out var value) && value is not null
                    ? value.DeepClone()
                    : field.DefaultValue?.DeepClone() ?? JValue.CreateNull();
            }
            return values;
        }

        private void SaveDocument(JObject document)
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.WriteAllText(FilePath, document.ToString(Formatting.Indented));
        }
    }
}
