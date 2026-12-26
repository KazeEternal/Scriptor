#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Scripts.Scriptor;
using Scripts.Scriptor.Attributor;
using Scripts.Scriptor.Conductor;
using Scripts.Scriptor.Historator;

namespace Scripts
{
    /// <summary>
    /// Minimal Model Context Protocol (MCP) server over stdio (newline-delimited JSON-RPC 2.0).
    /// Exposes script routines as MCP tools, plus tools for playlists, background runs, history and script files.
    /// Serves both clients that open with an initialize handshake (2025-11-25 and earlier) and clients that send
    /// their protocol version with every request (2026-07-28).
    /// </summary>
    internal sealed partial class McpServer
    {
        private const string ModernProtocolVersion = "2026-07-28";
        private const string MetaPrefix = "io.modelcontextprotocol/";

        private static readonly string[] LegacyProtocolVersions =
        {
            "2025-11-25",
            "2025-06-18",
            "2025-03-26",
            "2024-11-05",
        };

        private const int MaxToolNameLength = 64;
        private const int MaxOutputChars = 60_000;

        private readonly ScriptRuntimeService _runtime;
        private readonly string? _playlistFile;
        private readonly TextReader _input;
        private readonly TextWriter _output;
        private readonly TimeSpan _maxWait;
        private readonly McpRuns _runs = new();
        private readonly ConcurrentDictionary<string, McpRun> _runsByRequest = new();
        private readonly ConcurrentDictionary<string, byte> _canceledRequests = new();
        private readonly ConcurrentDictionary<string, JsonNode> _subscriptions = new();
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly object _toolGate = new();
        private readonly ConcurrentDictionary<Task, byte> _inFlight = new();

        private ScriptRuntimeSnapshot? _mappedSnapshot;
        private RoutineOptions _options;
        private List<RoutineTool> _routineTools = new();
        private volatile bool _initialized;

        /// <param name="maxWait">How long a tool call may take before it returns a run id and carries on in the background.</param>
        public McpServer(ScriptRuntimeService runtime, string? playlistFile, TextReader input, TextWriter output, TimeSpan? maxWait = null)
        {
            _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
            _playlistFile = playlistFile;
            _input = input ?? throw new ArgumentNullException(nameof(input));
            _output = output ?? throw new ArgumentNullException(nameof(output));
            _maxWait = maxWait ?? DefaultMaxWait;
            _options = RoutineOptions.Load(runtime.ScriptsRoot);
        }

        public async Task<int> RunAsync(CancellationToken cancellationToken)
        {
            _runtime.ScriptsReloaded += OnScriptsReloaded;
            using var optionsWatcher = WatchOptions();
            Console.Error.WriteLine("Scriptor MCP server listening on stdio. Scripts root: {0}", _runtime.ScriptsRoot);

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    string? line;
                    try
                    {
                        line = await _input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    if (line == null)
                    {
                        break; // client closed stdin
                    }

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    JsonNode? message;
                    try
                    {
                        message = JsonNode.Parse(line);
                    }
                    catch (JsonException)
                    {
                        await SendErrorAsync(null, -32700, "Parse error").ConfigureAwait(false);
                        continue;
                    }

                    Dispatch(message);
                }
            }
            finally
            {
                _runtime.ScriptsReloaded -= OnScriptsReloaded;
                try
                {
                    await Task.WhenAll(_inFlight.Keys.ToArray()).ConfigureAwait(false);

                    // Exiting now would kill background runs halfway through.
                    await _runs.WhenAllFinished().ConfigureAwait(false);
                    foreach (var id in _subscriptions.Values)
                    {
                        await SendResultAsync(id, new JsonObject
                        {
                            ["resultType"] = "complete",
                            ["_meta"] = new JsonObject { [MetaPrefix + "subscriptionId"] = id.DeepClone() },
                        }).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // individual request failures were already reported to the client
                }
            }

            return 0;
        }

        // ---------------------------------------------------------------- dispatch

        private void Dispatch(JsonNode? message)
        {
            if (message is not JsonObject obj)
            {
                _ = SendErrorAsync(null, -32600, "Invalid Request: expected a JSON-RPC object.");
                return;
            }

            var method = GetString(obj, "method");
            var id = obj["id"]?.DeepClone();

            if (method == null)
            {
                // A response to a server->client request. This server sends none, so ignore it.
                return;
            }

            if (id == null)
            {
                HandleNotification(method, obj["params"] as JsonObject);
                return;
            }

            var parameters = obj["params"] as JsonObject;
            var task = Task.Run(() => HandleRequestAsync(id, method, parameters));
            _inFlight.TryAdd(task, 0);
            task.ContinueWith(t => _inFlight.TryRemove(t, out _), TaskScheduler.Default);
        }

        private void HandleNotification(string method, JsonObject? parameters)
        {
            switch (method)
            {
                case "notifications/initialized":
                    _initialized = true;
                    break;

                case "notifications/cancelled":
                    var key = parameters?["requestId"]?.ToJsonString();
                    if (key == null || _subscriptions.TryRemove(key, out _))
                    {
                        break;
                    }

                    if (_runsByRequest.TryGetValue(key, out var run))
                    {
                        _canceledRequests[key] = 0;
                        run.Stop();
                    }

                    break;
            }
        }

        private async Task HandleRequestAsync(JsonNode id, string method, JsonObject? parameters)
        {
            var key = id.ToJsonString();
            try
            {
                var modern = IsModern(parameters);
                if (method == "subscriptions/listen")
                {
                    await ListenAsync(id, parameters).ConfigureAwait(false);
                    return;
                }

                JsonNode result = method switch
                {
                    "initialize" => HandleInitialize(parameters),
                    "server/discover" => HandleDiscover(),
                    "ping" => new JsonObject(),
                    "tools/list" => HandleToolsList(),
                    "tools/call" => await HandleToolCallAsync(key, parameters).ConfigureAwait(false),
                    "resources/list" => HandleResourcesList(),
                    "resources/templates/list" => HandleResourceTemplatesList(),
                    "resources/read" => HandleResourceRead(parameters),
                    _ => throw new McpException(-32601, $"Method not found: {method}"),
                };

                if (_canceledRequests.ContainsKey(key))
                {
                    return; // the client has stopped listening for this answer
                }

                if ((modern || method == "server/discover") && result is JsonObject body)
                {
                    AddModernFields(body, method);
                }

                await SendResultAsync(id, result).ConfigureAwait(false);
            }
            catch (McpException ex)
            {
                await SendErrorAsync(id, ex.Code, ex.Message, ex.Details).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("MCP request '{0}' failed: {1}", method, ex);
                await SendErrorAsync(id, -32603, "Internal error: " + ex.Message).ConfigureAwait(false);
            }
            finally
            {
                _runsByRequest.TryRemove(key, out _);
                _canceledRequests.TryRemove(key, out _);
            }
        }

        /// <summary>True when the request carries its own protocol version, as 2026-07-28 clients do.</summary>
        private bool IsModern(JsonObject? parameters)
        {
            var meta = parameters?["_meta"] as JsonObject;
            var requested = GetString(meta, MetaPrefix + "protocolVersion");
            if (requested == null)
            {
                return false;
            }

            if (requested != ModernProtocolVersion && !LegacyProtocolVersions.Contains(requested))
            {
                throw new McpException(-32022, "Unsupported protocol version", new JsonObject
                {
                    ["supported"] = SupportedVersions(),
                    ["requested"] = requested,
                });
            }

            SetClient(meta?[MetaPrefix + "clientInfo"] as JsonObject);
            return requested == ModernProtocolVersion;
        }

        private static JsonArray SupportedVersions()
        {
            var versions = new JsonArray(ModernProtocolVersion);
            foreach (var version in LegacyProtocolVersions)
            {
                versions.Add(version);
            }

            return versions;
        }

        private void SetClient(JsonObject? clientInfo)
        {
            var name = GetString(clientInfo, "title") ?? GetString(clientInfo, "name");
            if (!string.IsNullOrWhiteSpace(name))
            {
                _runtime.RunSource = name.Length > 40 ? name[..40] : name;
            }
        }

        private static JsonObject ServerInfo() => new()
        {
            ["name"] = "scriptor",
            ["title"] = "Scriptor",
            ["version"] = typeof(McpServer).Assembly.GetName().Version?.ToString() ?? "1.0.0",
        };

        private static JsonObject Capabilities() => new()
        {
            ["tools"] = new JsonObject { ["listChanged"] = true },
            ["resources"] = new JsonObject(),
        };

        private static void AddModernFields(JsonObject result, string method)
        {
            result["resultType"] = "complete";
            result["_meta"] = new JsonObject { [MetaPrefix + "serverInfo"] = ServerInfo() };
            if (method is "server/discover" or "tools/list" or "resources/list" or "resources/templates/list" or "resources/read")
            {
                result["ttlMs"] = method == "server/discover" ? 3_600_000 : method == "tools/list" ? 5_000 : 0;
                result["cacheScope"] = "private";
            }
        }

        private JsonObject HandleDiscover() => new()
        {
            ["supportedVersions"] = SupportedVersions(),
            ["capabilities"] = Capabilities(),
            ["instructions"] = Instructions(),
        };

        private async Task ListenAsync(JsonNode id, JsonObject? parameters)
        {
            var honored = new JsonObject();
            var wantsTools = (parameters?["notifications"] as JsonObject)?["toolsListChanged"] is JsonValue value
                && value.TryGetValue<bool>(out var wanted) && wanted;
            if (wantsTools)
            {
                honored["toolsListChanged"] = true;
            }

            await WriteAsync(Notification("notifications/subscriptions/acknowledged", new JsonObject
            {
                ["_meta"] = new JsonObject { [MetaPrefix + "subscriptionId"] = id.DeepClone() },
                ["notifications"] = honored,
            })).ConfigureAwait(false);

            if (wantsTools)
            {
                _subscriptions[id.ToJsonString()] = id.DeepClone();
            }
        }

        private static JsonObject Notification(string method, JsonObject? parameters = null)
        {
            var notification = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
            if (parameters != null)
            {
                notification["params"] = parameters;
            }

            return notification;
        }

        private JsonObject HandleInitialize(JsonObject? parameters)
        {
            var requested = GetString(parameters, "protocolVersion");
            var version = requested != null && LegacyProtocolVersions.Contains(requested)
                ? requested
                : LegacyProtocolVersions[0];
            SetClient(parameters?["clientInfo"] as JsonObject);

            return new JsonObject
            {
                ["protocolVersion"] = version,
                ["capabilities"] = Capabilities(),
                ["serverInfo"] = ServerInfo(),
                ["instructions"] = Instructions(),
            };
        }

        private string Instructions()
        {
            var text =
                "Scriptor runs user-authored C# automation routines. Each routine is exposed as its own tool; " +
                "its description names the script collection it belongs to. Routines can have side effects on the " +
                "user's machine (files, processes, network), so only run them when the user asks. " +
                $"A call that takes longer than {_maxWait.TotalSeconds:0} seconds returns a runId and keeps running: follow it with " +
                $"{GetRunTool}, or end it with {CancelRunTool}. Don't start the routine again while it is running. " +
                $"{ListVariablesTool} shows the user's variables; write {{Name}} in an argument to use one. " +
                $"{ListRunsTool} shows earlier runs. {ListPlaylistsTool} and {RunPlaylistTool} work with saved playlists.";
            return _options.AllowMcpScriptEditing
                ? text + $" To write a routine, look at an existing script with {ListScriptsTool} and {ReadScriptTool}, then save with {WriteScriptTool}, which refuses code that doesn't compile."
                : text;
        }

        // ---------------------------------------------------------------- tools/list

        private JsonObject HandleToolsList()
        {
            var tools = new JsonArray();
            foreach (var tool in GetRoutineTools())
            {
                tools.Add(BuildRoutineToolDefinition(tool));
            }

            foreach (var tool in BuildBuiltInTools())
            {
                tools.Add(tool);
            }

            return new JsonObject { ["tools"] = tools };
        }

        private JsonObject BuildRoutineToolDefinition(RoutineTool tool)
        {
            var properties = new JsonObject();
            var required = new JsonArray();

            for (var i = 0; i < tool.Routine.Parameters.Count; i++)
            {
                var parameter = tool.Routine.Parameters[i];
                var key = tool.ParameterKeys[i];
                properties[key] = BuildParameterSchema(parameter);

                if (IsRequired(parameter))
                {
                    required.Add(key);
                }
            }

            var schema = Schema(properties);
            if (required.Count > 0)
            {
                schema["required"] = required;
            }

            var description = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(tool.Routine.Description))
            {
                description.Append(tool.Routine.Description.Trim()).Append("\n\n");
            }

            description.Append("Scriptor routine \"").Append(tool.Routine.Name).Append("\" from collection \"")
                .Append(tool.CollectionName).Append("\".");
            if (!string.IsNullOrWhiteSpace(tool.CollectionDescription))
            {
                description.Append(' ').Append(tool.CollectionDescription!.Trim());
            }

            var definition = new JsonObject
            {
                ["name"] = tool.Name,
                ["title"] = tool.Routine.Name,
                ["description"] = description.ToString(),
                ["inputSchema"] = schema,
            };

            switch (_options.GetSafety(tool.Routine))
            {
                case RoutineSafety.ReadOnly:
                    definition["annotations"] = new JsonObject { ["readOnlyHint"] = true };
                    break;
                case RoutineSafety.Normal:
                    definition["annotations"] = new JsonObject { ["readOnlyHint"] = false, ["destructiveHint"] = false };
                    break;
                case RoutineSafety.Destructive:
                    definition["annotations"] = new JsonObject { ["readOnlyHint"] = false, ["destructiveHint"] = true };
                    break;
            }

            return definition;
        }

        private static JsonObject BuildParameterSchema(ScriptParameterDescriptor parameter)
        {
            var type = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
            var schema = new JsonObject();
            var notes = new List<string>();

            if (type == typeof(bool))
            {
                schema["type"] = "boolean";
            }
            else if (ParameterValues.IsInteger(type))
            {
                schema["type"] = "integer";
            }
            else if (ParameterValues.IsNumeric(type))
            {
                schema["type"] = "number";
            }
            else if (type.IsEnum)
            {
                schema["type"] = "string";
                var values = new JsonArray();
                foreach (var name in Enum.GetNames(type))
                {
                    values.Add(name);
                }

                schema["enum"] = values;
            }
            else
            {
                schema["type"] = "string";
                if (type == typeof(FileInfo))
                {
                    notes.Add("Absolute path to a file.");
                }
                else if (type == typeof(DirectoryInfo))
                {
                    notes.Add("Absolute path to a folder.");
                }
            }

            if (ParameterValues.IsNumeric(type) && ParameterValues.TryGetSlider(parameter.Usage, out var min, out var max, out _))
            {
                schema["minimum"] = min;
                schema["maximum"] = max;
            }

            if (parameter.IsSecret())
            {
                schema["writeOnly"] = true;
                notes.Add(parameter.GetDefaultText().Length > 0
                    ? "Secret. The script has its own value, so leave this out unless the user gives a different one."
                    : "Secret. Ask the user for it; never guess.");
            }

            schema["title"] = parameter.GetDisplayName();

            var description = string.Join(" ", new[] { parameter.Description?.Trim() }
                .Concat(notes)
                .Where(s => !string.IsNullOrWhiteSpace(s)));
            if (!string.IsNullOrWhiteSpace(description))
            {
                schema["description"] = description;
            }

            var defaultNode = parameter.IsSecret() ? null : ToDefaultNode(type, parameter.DefaultValue);
            if (defaultNode != null)
            {
                schema["default"] = defaultNode;
            }

            return schema;
        }

        private static JsonNode? ToDefaultNode(Type type, object? value)
        {
            if (value == null)
            {
                return null;
            }

            try
            {
                if (type == typeof(bool))
                {
                    return JsonValue.Create(Convert.ToBoolean(value, CultureInfo.InvariantCulture));
                }

                if (ParameterValues.IsInteger(type))
                {
                    return JsonValue.Create(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                }

                if (ParameterValues.IsNumeric(type))
                {
                    return JsonValue.Create(Convert.ToDouble(value, CultureInfo.InvariantCulture));
                }

                return JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture));
            }
            catch
            {
                return null;
            }
        }

        private static bool IsRequired(ScriptParameterDescriptor parameter)
        {
            if (parameter.DefaultValue != null)
            {
                return false;
            }

            // Value types (int, bool, enums, ...) can't be converted from an empty string, so they must be supplied.
            var type = parameter.ParameterType;
            return type.IsValueType && Nullable.GetUnderlyingType(type) == null;
        }

        // ---------------------------------------------------------------- tools/call

        private async Task<JsonNode> HandleToolCallAsync(string requestKey, JsonObject? parameters)
        {
            var name = GetString(parameters, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new McpException(-32602, "Missing tool name.");
            }

            var arguments = parameters?["arguments"] as JsonObject ?? new JsonObject();
            var progressToken = parameters?["_meta"]?["progressToken"]?.DeepClone();

            var tool = GetRoutineTools().FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal));
            if (tool != null)
            {
                return TryStartRoutine(tool, arguments, out var run, out var error)
                    ? await WaitForRunAsync(requestKey, run!, progressToken).ConfigureAwait(false)
                    : error!;
            }

            return await CallBuiltInToolAsync(name, requestKey, arguments, progressToken).ConfigureAwait(false)
                ?? throw new McpException(-32602, $"Unknown tool: {name}");
        }

        private bool TryStartRoutine(RoutineTool tool, JsonObject arguments, out McpRun? run, out JsonNode? error)
        {
            run = null;
            error = null;
            var routine = tool.Routine;

            // Ignoring a misspelled argument could run the routine without, say, its dry-run switch.
            var unknown = arguments.Select(pair => pair.Key)
                .Where(key => !routine.Parameters.Where((parameter, i) => Matches(key, tool.ParameterKeys[i], parameter)).Any())
                .ToList();
            if (unknown.Count > 0)
            {
                error = ToolResult(
                    $"Nothing was run. Unknown argument(s): {string.Join(", ", unknown)}. " +
                    (tool.ParameterKeys.Count == 0 ? "This routine takes no arguments." : $"Valid arguments: {string.Join(", ", tool.ParameterKeys)}."),
                    isError: true);
                return false;
            }

            // A secret may fill the field it is meant for. Anywhere else it could end up in a file, a web address or a message.
            var leak = arguments.Where(pair => pair.Value != null)
                .SelectMany(pair => ScriptVariables.FindReferences(pair.Value!.ToString()).Select(name => (pair.Key, name)))
                .FirstOrDefault(use => _runtime.Variables.IsSecret(use.name)
                    && !routine.Parameters.Where((parameter, i) => Matches(use.Key, tool.ParameterKeys[i], parameter)).First().IsSecret());
            if (leak.name != null)
            {
                error = ToolResult($"Nothing was run. {leak.name} is a secret, so it can only be used in a password field, not in {leak.Key}.", isError: true);
                return false;
            }

            var keys = routine.Parameters.Select((parameter, i) => (parameter, key: tool.ParameterKeys[i])).ToDictionary(p => p.parameter, p => p.key);
            if (!routine.TryBindArguments(parameter => GetArgument(arguments, keys[parameter], parameter), out var values, out var problems, _runtime.Variables.GetValues()))
            {
                error = ToolResult("Nothing was run. " + string.Join("\n", problems), isError: true);
                return false;
            }

            run = _runs.Start(routine.Name, "routine", async (current, token) =>
            {
                var result = await _runtime.ExecuteRoutineAsync(routine, values, current.Id, token).ConfigureAwait(false);
                var text = new StringBuilder(current.GetOutput(MaxOutputChars));
                if (result.Exception != null && !result.IsCanceled)
                {
                    text.Append("\n--- Exception ---\n").Append(Logger.Hide(result.Exception.ToString()));
                }

                return new McpRunOutcome(result.Status, text.ToString(), result.ErrorMessage == null ? null : Logger.Hide(result.ErrorMessage), result.Duration);
            });
            return true;
        }

        // ---------------------------------------------------------------- routine tool map

        private IReadOnlyList<RoutineTool> GetRoutineTools()
        {
            lock (_toolGate)
            {
                var snapshot = _runtime.CurrentSnapshot;
                if (!ReferenceEquals(snapshot, _mappedSnapshot))
                {
                    _routineTools = BuildRoutineTools(snapshot, _options);
                    _mappedSnapshot = snapshot;
                }

                return _routineTools;
            }
        }

        private static List<RoutineTool> BuildRoutineTools(ScriptRuntimeSnapshot? snapshot, RoutineOptions options)
        {
            var tools = new List<RoutineTool>();
            if (snapshot == null)
            {
                return tools;
            }

            var usedNames = new HashSet<string>(ReservedToolNames, StringComparer.OrdinalIgnoreCase);
            // Ordering by type name keeps tool names and their order the same between compiles.
            foreach (var collection in snapshot.Collections.OrderBy(c => c.CollectionType.FullName, StringComparer.Ordinal))
            {
                foreach (var routine in collection.Routines.Where(routine => !options.IsHiddenFromMcp(collection, routine)))
                {
                    var baseName = Sanitize(routine.Name, lowerCase: true, fallback: "routine", maxLength: MaxToolNameLength);
                    var name = baseName;
                    var counter = 2;
                    while (!usedNames.Add(name))
                    {
                        var suffix = "_" + counter++;
                        name = baseName[..Math.Min(baseName.Length, MaxToolNameLength - suffix.Length)] + suffix;
                    }

                    var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var keys = new List<string>();
                    foreach (var parameter in routine.Parameters)
                    {
                        var baseKey = Sanitize(parameter.Name, lowerCase: false, fallback: "arg", maxLength: 60);
                        var key = baseKey;
                        var keyCounter = 2;
                        while (!usedKeys.Add(key))
                        {
                            key = baseKey + "_" + keyCounter++;
                        }

                        keys.Add(key);
                    }

                    tools.Add(new RoutineTool(name, routine, collection.Name, collection.Description, keys));
                }
            }

            return tools;
        }

        /// <summary>Restricts a name to [A-Za-z0-9_] so it is a valid MCP tool name / JSON schema key for every client.</summary>
        private static string Sanitize(string? value, bool lowerCase, string fallback, int maxLength)
        {
            var builder = new StringBuilder();
            var lastWasSeparator = false;
            foreach (var ch in value ?? string.Empty)
            {
                if (ch < 128 && char.IsLetterOrDigit(ch))
                {
                    builder.Append(lowerCase ? char.ToLowerInvariant(ch) : ch);
                    lastWasSeparator = false;
                }
                else if (!lastWasSeparator && builder.Length > 0)
                {
                    builder.Append('_');
                    lastWasSeparator = true;
                }
            }

            var result = builder.ToString().Trim('_');
            if (result.Length == 0)
            {
                result = fallback;
            }

            return result.Length > maxLength ? result[..maxLength].TrimEnd('_') : result;
        }

        /// <summary>Accepts the schema key, the C# parameter name or the display name, in any case.</summary>
        private static bool Matches(string supplied, string key, ScriptParameterDescriptor parameter)
        {
            return string.Equals(supplied, key, StringComparison.OrdinalIgnoreCase)
                || string.Equals(supplied, parameter.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(supplied, parameter.GetDisplayName(), StringComparison.OrdinalIgnoreCase);
        }

        private static string? GetArgument(JsonObject arguments, string key, ScriptParameterDescriptor parameter)
        {
            var value = arguments.FirstOrDefault(pair => Matches(pair.Key, key, parameter)).Value;
            return value is JsonValue text && text.TryGetValue<string>(out var str) ? str : value?.ToJsonString();
        }

        private string GetPlaylistPath()
        {
            return string.IsNullOrWhiteSpace(_playlistFile)
                ? Path.Combine(_runtime.ScriptsRoot, ".scriptor", "playlists.json")
                : Path.GetFullPath(_playlistFile);
        }

        // ---------------------------------------------------------------- output helpers

        private static JsonObject ToolResult(string text, bool isError = false, JsonObject? structured = null)
        {
            var result = new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text,
                }),
                ["isError"] = isError,
            };
            if (structured != null)
            {
                result["structuredContent"] = structured;
            }

            return result;
        }

        private void OnScriptsReloaded(object? sender, ScriptRuntimeSnapshot snapshot) => NotifyToolsChanged();

        private void NotifyToolsChanged()
        {
            if (_initialized)
            {
                _ = WriteAsync(Notification("notifications/tools/list_changed"));
            }

            foreach (var id in _subscriptions.Values)
            {
                _ = WriteAsync(Notification("notifications/tools/list_changed", new JsonObject
                {
                    ["_meta"] = new JsonObject { [MetaPrefix + "subscriptionId"] = id.DeepClone() },
                }));
            }
        }

        /// <summary>Picks up changes made in the GUI while the server is running.</summary>
        private FileSystemWatcher WatchOptions()
        {
            var path = RoutineOptions.GetPath(_runtime.ScriptsRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path));
            FileSystemEventHandler reload = (_, _) =>
            {
                lock (_toolGate)
                {
                    _options = RoutineOptions.Load(_runtime.ScriptsRoot);
                    _mappedSnapshot = null;
                }

                NotifyToolsChanged();
            };
            watcher.Changed += reload;
            watcher.Created += reload;
            watcher.Renamed += (sender, e) => reload(sender, e);
            watcher.EnableRaisingEvents = true;
            return watcher;
        }

        private void SendProgress(JsonNode progressToken, long sequence, double percent, string message)
        {
            // MCP requires progress to increase with every notification, but routine percentages can reset
            // (playlists, parallel channels), so send a running counter and put the percentage in the message.
            var notification = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/progress",
                ["params"] = new JsonObject
                {
                    ["progressToken"] = progressToken.DeepClone(),
                    ["progress"] = sequence,
                    ["message"] = $"{message} ({percent.ToString("0", CultureInfo.InvariantCulture)}%)",
                },
            };

            _ = WriteAsync(notification);
        }

        private Task SendResultAsync(JsonNode id, JsonNode result)
        {
            return WriteAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id.DeepClone(),
                ["result"] = result,
            });
        }

        private Task SendErrorAsync(JsonNode? id, int code, string message, JsonObject? details = null)
        {
            var error = new JsonObject { ["code"] = code, ["message"] = message };
            if (details != null)
            {
                error["data"] = details;
            }

            return WriteAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["error"] = error,
            });
        }

        private async Task WriteAsync(JsonObject message)
        {
            var json = message.ToJsonString(); // compact: a single line, as the stdio transport requires
            await _writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await _output.WriteAsync(json + "\n").ConfigureAwait(false);
                await _output.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("MCP write failed: {0}", ex.Message);
            }
            finally
            {
                _writeGate.Release();
            }
        }

        private static string? GetString(JsonObject? obj, string property)
        {
            if (obj != null && obj[property] is JsonValue value && value.TryGetValue<string>(out var text))
            {
                return text;
            }

            return null;
        }

        // ---------------------------------------------------------------- nested types

        private sealed record RoutineTool(
            string Name,
            ScriptRoutineDescriptor Routine,
            string CollectionName,
            string? CollectionDescription,
            IReadOnlyList<string> ParameterKeys);

        private sealed class McpException : Exception
        {
            public McpException(int code, string message, JsonObject? details = null)
                : base(message)
            {
                Code = code;
                Details = details;
            }

            public JsonObject? Details { get; }

            public int Code { get; }
        }
    }
}
