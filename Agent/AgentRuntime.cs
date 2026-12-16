using LetheAISharp.Agent.Actions;
using LetheAISharp.Agent.Plugins;
using LetheAISharp.Files;
using LetheAISharp.LLM;
using LetheAISharp.Moods;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace LetheAISharp.Agent
{

    public class AgentConfig
    {
        public Dictionary<string, AgentTaskSetting> PluginSettings { get; set; } = [];
    }

    /// <summary>
    /// AgentLoop is responsible for managing the agent mode of a BasePersona.
    /// </summary>
    /// <param name="owner">persona tied to the agent</param>
    public class AgentRuntime(BasePersona owner)
    {
        public BasePersona Owner { get; private set; } = owner;
        public AgentConfig Config { get; set; } = new();

        private CancellationTokenSource? _cts = new();
        private DateTime _lastuseractivity = DateTime.Now;
        private bool _running;
        private Task? _loop;
        private readonly object _configLock = new();
        private static readonly ConcurrentDictionary<string, AgentRuntime> _activeRuntimes = [];
        private static readonly List<IAgentTask> _plugins = [];
        private static readonly Dictionary<string, Func<IAgentTask>> _pluginRegistry = [];
        private static readonly Dictionary<string, object> _actions = [];

        public string AbilitiesToString()
        {
            var list = new List<string>();
            foreach (var plugin in _plugins)
            {
                if (!list.Contains(plugin.Ability))
                    list.Add(plugin.Ability);
            }
            if (list.Count == 0)
                return string.Empty;
            var sb = new StringBuilder();
            foreach (var id in list)
            {
                if (sb.Length > 0)
                {
                    sb.Append(", ");
                }
                sb.Append(id.ToLowerInvariant());
            }
            return sb.Append('.').ToString();
        }

        /// <summary>
        /// Updates the timestamp of the most recent user activity. 
        /// Must be called by the app to notifiy the library of user activity, so the agent knows when not to interrupt
        /// </summary>
        public void NotifyUserActivity()
        {
            _lastuseractivity = DateTime.Now;
        }

        public void ForceRunLoop()
        {
            _lastuseractivity = DateTime.MinValue;
        }

        public void CancelWork()
        {
            NotifyUserActivity();
            _cts?.Cancel();
        }

        private void BuildNewToken()
        {
            _cts?.Dispose();
            _cts = new();
        }

        /// <summary>
        /// Waits for the given delay on the current cancellation token. A cancellation (CancelWork)
        /// is an interrupt, not a shutdown: the delay throws OperationCanceledException before the
        /// old recovery code could run, which used to kill the whole loop task. Instead, swallow it
        /// here, rebuild the token, and keep going. Returns false only when the runtime is closing.
        /// </summary>
        private async Task<bool> WaitOrRefresh(int delayMs)
        {
            try
            {
                await Task.Delay(delayMs, _cts!.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Interrupted by CancelWork (or Close): handled below.
            }
            if (!_running)
                return false;
            if (_cts == null || _cts.IsCancellationRequested)
                BuildNewToken();
            return true;
        }

        /// <summary>
        /// The main loop that runs the agent tasks based on user inactivity and agent mode status.
        /// </summary>
        private async Task MainLoop()
        {
            _running = true;
            // Initial delay to allow the system to settle. if the persona was just loaded, it means that the user is active, anyway.
            if (!await WaitOrRefresh(10000).ConfigureAwait(false))
                return;

            while (_running && !_cts!.Token.IsCancellationRequested)
            {
                // Skip this tick if the model is currently producing tokens for a live chat.
                if (LLMEngine.LLMBusy)
                {
                    if (!await WaitOrRefresh(5000).ConfigureAwait(false))
                        return;
                    continue;
                }
                // don't do anything if not in agent mode, or if user was active recently
                if (!Owner.AgentMode || (DateTime.Now - _lastuseractivity) < LLMEngine.Settings.BackgroundAgentMinInactivityTime || LLMEngine.Status == SystemStatus.NotInit)
                {
                    if (!await WaitOrRefresh(5000).ConfigureAwait(false))
                        return;
                    continue;
                }
                // Run through all plugins
                foreach (var plugin in _plugins)
                {
                    AgentTaskSetting? setting;
                    lock (_configLock)
                    {
                        if (!Config.PluginSettings.TryGetValue(plugin.Id, out setting))
                            continue;
                    }
                    try
                    {
                        var shouldrun = await plugin.Observe(Owner, setting, _cts.Token).ConfigureAwait(false);
                        if (shouldrun)
                        {
                            await plugin.Execute(Owner, setting, _cts.Token).ConfigureAwait(false);
                            SaveSettings();
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // gtfo
                        if (_running)
                            BuildNewToken();
                        break;
                    }
                    catch (Exception ex)
                    {
                        LLMEngine.Logger?.LogError(ex, "Error in plugin {PluginId}: {ex}", plugin.Id, ex.Message);
                    }
                    if (!_running || _cts.Token.IsCancellationRequested)
                    {
                        if (_running)
                            BuildNewToken();
                        break;
                    }
                }
            }
        }


        #region *** Start / Stop ***

        /// <summary>
        /// Intialize and start the agent loop. Should be called by BasePersona.BeginChat()
        /// </summary>
        /// <exception cref="InvalidOperationException"></exception>
        public void Init()
        {
            // Make sure it's not already running
            if (_loop != null && !_loop.IsCompleted)
                throw new InvalidOperationException("Agent mode is already running. This is most likely caused by switching to a new active persona without closing the previous one properly.");
            LoadSettings();
            LoadPlugins();
            if (!string.IsNullOrEmpty(Owner.UniqueName))
                _activeRuntimes[Owner.UniqueName] = this;
            if (_cts == null || _cts.IsCancellationRequested)
                _cts = new CancellationTokenSource();
            _loop = Task.Run(MainLoop);
        }

        /// <summary>
        /// Stop the agent loop and wait for it to finish. Should be called by BasePersona.EndChat()
        /// </summary>
        public void CloseSync()
        {
            Close().GetAwaiter().GetResult();
        }

        public async Task Close()
        {
            if (_loop == null)
                return;

            // Signal shutdown
            _running = false;
            _cts?.Cancel();

            try
            {
                // Wait for the loop to finish
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when cancellation happens
            }
            finally
            {
                if (!string.IsNullOrEmpty(Owner.UniqueName))
                    _activeRuntimes.TryRemove(new KeyValuePair<string, AgentRuntime>(Owner.UniqueName, this));
                _cts?.Dispose();
                _cts = null;
                _loop = null;
                SaveSettings();
            }
        }

        #endregion


        #region *** Settings ***

        private static string GetConfigPath(string uniqueName)
        {
            var selpath = LLMEngine.Settings.DataPath;
            if (!selpath.EndsWith('/') && !selpath.EndsWith('\\'))
                selpath += Path.DirectorySeparatorChar;
            return selpath + uniqueName + ".agent";
        }

        /// <summary>
        /// Loads the persisted <see cref="AgentConfig"/> for the persona identified by <paramref name="uniqueName"/>.
        /// Returns an empty configuration when no <c>.agent</c> file exists yet.
        /// </summary>
        public static AgentConfig LoadConfig(string uniqueName)
        {
            if (string.IsNullOrWhiteSpace(uniqueName))
                return new AgentConfig();
            var filepath = GetConfigPath(uniqueName);
            if (!File.Exists(filepath))
                return new AgentConfig();
            try
            {
                var content = File.ReadAllText(filepath);
                return JsonConvert.DeserializeObject<AgentConfig>(content) ?? new AgentConfig();
            }
            catch (Exception ex)
            {
                LLMEngine.Logger?.LogError(ex, "Failed to load agent config for {UniqueName}: {ex}", uniqueName, ex.Message);
                return new AgentConfig();
            }
        }

        /// <summary>
        /// Persists the <see cref="AgentConfig"/> for the persona identified by <paramref name="uniqueName"/> atomically.
        /// </summary>
        public static void SaveConfig(string uniqueName, AgentConfig config)
        {
            if (string.IsNullOrWhiteSpace(uniqueName))
                return;
            ArgumentNullException.ThrowIfNull(config);
            var filepath = GetConfigPath(uniqueName);
            var content = JsonConvert.SerializeObject(config, new JsonSerializerSettings { Formatting = Formatting.Indented });
            var dir = Path.GetDirectoryName(filepath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            FileTools.WriteAllTextAtomic(filepath, content);
        }

        /// <summary>
        /// Returns a detached copy of the current settings for a specific task in this runtime,
        /// or <see langword="null"/> when no settings are stored for that task yet.
        /// </summary>
        public AgentTaskSetting? GetTaskSetting(string taskId)
        {
            if (string.IsNullOrWhiteSpace(taskId))
                return null;
            lock (_configLock)
            {
                return Config.PluginSettings.TryGetValue(taskId, out var setting) ? setting.Clone() : null;
            }
        }

        /// <summary>
        /// Updates the live settings for a specific task in this runtime and persists the <c>.agent</c> file atomically.
        /// </summary>
        public void SetTaskSetting(string taskId, AgentTaskSetting setting)
        {
            if (string.IsNullOrWhiteSpace(taskId))
                throw new ArgumentException("Task ID cannot be null or empty.", nameof(taskId));
            ArgumentNullException.ThrowIfNull(setting);

            lock (_configLock)
            {
                var copy = setting.Clone();
                copy.PluginId = taskId;
                Config.PluginSettings[taskId] = copy;
                SaveConfig(Owner.UniqueName, Config);
            }
        }

        /// <summary>
        /// Gets a detached copy of the stored settings for a specific task on a persona, checking any active
        /// <see cref="AgentRuntime"/> first and falling back to the persisted <c>.agent</c> file.
        /// Returns <see langword="null"/> when no settings are stored for that task yet.
        /// </summary>
        public static AgentTaskSetting? LoadTaskSetting(string uniqueName, string taskId)
        {
            if (string.IsNullOrWhiteSpace(uniqueName) || string.IsNullOrWhiteSpace(taskId))
                return null;

            if (_activeRuntimes.TryGetValue(uniqueName, out var runtime))
                return runtime.GetTaskSetting(taskId);

            var config = LoadConfig(uniqueName);
            return config.PluginSettings.TryGetValue(taskId, out var setting) ? setting.Clone() : null;
        }

        /// <summary>
        /// Persists updated settings for a specific task on a persona, also updating any live
        /// <see cref="AgentRuntime"/> currently running for that persona.
        /// </summary>
        public static void SaveTaskSetting(string uniqueName, string taskId, AgentTaskSetting setting)
        {
            if (string.IsNullOrWhiteSpace(uniqueName))
                throw new ArgumentException("Persona unique name cannot be null or empty.", nameof(uniqueName));
            if (string.IsNullOrWhiteSpace(taskId))
                throw new ArgumentException("Task ID cannot be null or empty.", nameof(taskId));
            ArgumentNullException.ThrowIfNull(setting);

            if (_activeRuntimes.TryGetValue(uniqueName, out var runtime))
            {
                runtime.SetTaskSetting(taskId, setting);
                return;
            }

            var config = LoadConfig(uniqueName);
            var copy = setting.Clone();
            copy.PluginId = taskId;
            config.PluginSettings[taskId] = copy;
            SaveConfig(uniqueName, config);
        }

        private void SaveSettings()
        {
            if (string.IsNullOrEmpty(Owner.UniqueName))
                return;
            lock (_configLock)
            {
                SaveConfig(Owner.UniqueName, Config);
            }
        }

        private void LoadSettings()
        {
            if (string.IsNullOrEmpty(Owner.UniqueName))
                return;
            var cfg = LoadConfig(Owner.UniqueName);
            lock (_configLock)
            {
                Config = cfg;
            }
        }

        #endregion


        #region *** Plugin Management ***

        /// <summary>
        /// Creates an instance of a registered agent task plugin by identifier, regardless of whether it is enabled on a persona.
        /// </summary>
        /// <param name="id">The unique identifier of the task plugin.</param>
        /// <returns>An instance of the task plugin, or <see langword="null"/> when no plugin with that identifier is registered.</returns>
        public static IAgentTask? GetRegisteredPlugin(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return null;

            if (_pluginRegistry.TryGetValue(id, out var factory))
            {
                try
                {
                    return factory();
                }
                catch
                {
                    // If factory fails, fall through to hardcoded plugins
                }
            }

            return id switch
            {
                "ResearchTask" => new ResearchTask(),
                "ActiveResearchTask" => new ActiveResearchTask(),
                _ => null
            };
        }

        /// <summary>
        /// Loads and initializes plugins based on the distinct agent task identifiers.
        /// </summary>
        private void LoadPlugins()
        {
            _plugins.Clear();

            foreach (var id in Owner.AgentTasks.Distinct())
            {
                var plugin = GetRegisteredPlugin(id);
                if (plugin != null)
                    _plugins.Add(plugin);
            }
            // Now that everything is loaded check the config, and initialize new configs if needed
            lock (_configLock)
            {
                foreach (var plugin in _plugins)
                {
                    if (!Config.PluginSettings.ContainsKey(plugin.Id))
                    {
                        var defaults = plugin.GetDefaultSettings();
                        defaults.PluginId = plugin.Id;
                        Config.PluginSettings[plugin.Id] = defaults;
                    }
                }
            }
        }

        /// <summary>
        /// Register external plugin with the agent.
        /// </summary>
        /// <param name="id">The unique identifier for the plugin. This value cannot be null, empty, or consist only of whitespace.</param>
        /// <param name="plugin">class / interface of the plugin</param>
        public static void RegisterPlugin(string id, IAgentTask plugin)
        {
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("Plugin ID cannot be null or empty", nameof(id));
            ArgumentNullException.ThrowIfNull(plugin);

            _pluginRegistry[id] = () => plugin;
        }

        /// <summary>
        /// Registers a plugin with the specified identifier and factory method.
        /// </summary>
        /// <param name="id">The unique identifier for the plugin. This value cannot be null, empty, or consist only of whitespace.</param>
        /// <param name="factory">A factory method that creates an instance of the plugin. This value cannot be null.</param>
        public static void RegisterPlugin(string id, Func<IAgentTask> factory)
        {
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("Plugin ID cannot be null or empty", nameof(id));
            ArgumentNullException.ThrowIfNull(factory);

            _pluginRegistry[id] = factory;
        }

        /// <summary>
        /// Unregisters a plugin from the system using its unique identifier.
        /// </summary>
        /// <param name="id">The unique identifier of the plugin to unregister. Must not be null, empty, or consist only of whitespace.</param>
        public static void UnregisterPlugin(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return;

            _pluginRegistry.Remove(id);
        }

        /// <summary>
        /// List all registered plugin IDs.
        /// </summary>
        /// <returns></returns>
        public static IReadOnlyList<string> GetRegisteredPluginIds()
        {
            var lst = _pluginRegistry.Keys.ToList();
            lst.Add("ResearchTask");
            lst.Add("ActiveResearchTask");
            return lst.AsReadOnly();
        }

        /// <summary>
        /// Scans an already-loaded assembly and auto-discovers and registers all
        /// <see cref="IAgentTask"/> and <see cref="IAgentAction{TResult,TParam}"/> implementations.
        /// </summary>
        /// <param name="assembly">Assembly to scan for agent task/action plugin types.</param>
        public static void RegisterFromAssembly(Assembly assembly)
        {
            ArgumentNullException.ThrowIfNull(assembly);
            var dllName = assembly.GetName().Name ?? assembly.FullName ?? "unknown";

            // 1) Auto-discover IAgentTask implementations
            foreach (var type in assembly.GetTypes()
                         .Where(t => typeof(IAgentTask).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface))
            {
                var instance = (IAgentTask)Activator.CreateInstance(type)!;
                if (_pluginRegistry.ContainsKey(instance.Id))
                    continue;
                var capturedType = type;
                _pluginRegistry[instance.Id] = () => (IAgentTask)Activator.CreateInstance(capturedType)!;
                LLMEngine.Logger?.LogInformation("Auto-registered task plugin: {id} from {dll}", instance.Id, dllName);
            }

            // 2) Auto-discover IAgentAction<,> implementations
            foreach (var type in assembly.GetTypes()
                         .Where(t => !t.IsAbstract && !t.IsInterface
                                     && t.GetInterfaces().Any(i => i.IsGenericType
                                                                    && i.GetGenericTypeDefinition() == typeof(IAgentAction<,>))))
            {
                var instance = Activator.CreateInstance(type)!;
                var id = type.GetProperty("Id")?.GetValue(instance) as string;
                if (string.IsNullOrEmpty(id) || _actions.ContainsKey(id))
                    continue;
                _actions[id] = instance;
                LLMEngine.Logger?.LogInformation("Auto-registered action plugin: {id} from {dll}", id, dllName);
            }
        }

        /// <summary>
        /// Loads a plugin DLL.
        /// </summary>
        /// <param name="dllPath">Absolute path to the plugin DLL.</param>
        /// <exception cref="FileNotFoundException">Thrown when the DLL file does not exist.</exception>
        [Obsolete("Use LLMEngine.RegisterPlugin() instead.")]
        public static void RegisterDll(string dllPath)
        {
            LLMEngine.RegisterPlugin(dllPath);
        }

        /// <summary>
        /// Loads all plugin DLLs from a directory, calling <see cref="RegisterDll"/> for each match.
        /// Returns silently if the directory does not exist. Errors for individual DLLs are logged
        /// and do not prevent other DLLs from loading.
        /// </summary>
        /// <param name="directoryPath">Path to the plugins folder.</param>
        /// <param name="searchPattern">File search pattern; defaults to <c>*.dll</c>.</param>
        [Obsolete("Use LLMEngine.RegisterPluginsFromDirectory() instead.")]
        public static void RegisterPluginsFromDirectory(string directoryPath, string searchPattern = "*.dll")
        {
            LLMEngine.RegisterPluginsFromDirectory(directoryPath, searchPattern);
        }

        #endregion


        #region *** Action Management ***

        internal static void LoadDefaultActions()
        {
            RegisterAction(new CalendarUpdateAction());
            RegisterAction(new DeepSearchAction());
            RegisterAction(new FindResearchTopicsAction());
            RegisterAction(new FindSingleTopicSearchAction());
            RegisterAction(new MergeSearchResultsAction());
            RegisterAction(new SessionAnalysisAction());
            RegisterAction(new WebSearchAction());
        }

        public static void RegisterAction<TResult, TParam>(IAgentAction<TResult, TParam> action)
        {
            _actions[action.Id] = action;
        }

        public static IAgentAction<TResult, TParam>? GetAction<TResult, TParam>(string id)
        {
            if (_actions.TryGetValue(id, out var action))
                return action as IAgentAction<TResult, TParam>;
            return null;
        }

        public static bool IsActionRegistered(string id)
        {
            return _actions.ContainsKey(id);
        }

        public static void UnregisterAction(string id)
        {
            _actions.Remove(id);
        }

        #endregion

    }
}
