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
using Scripts.Scriptor.Conductor;

namespace Scripts
{
    /// <summary>
    /// Minimal Model Context Protocol (MCP) server over stdio (newline-delimited JSON-RPC 2.0).
    /// Exposes every discovered script routine as an MCP tool, plus playlist and reload tools.
    /// </summary>
    internal sealed class McpServer
    {
        private static readonly string[] SupportedProtocolVersions =
        {
            "2025-11-25",
            "2025-06-18",
            "2025-03-26",
            "2024-11-05",
        };

        private const string ListPlaylistsTool = "scriptor_list_playlists";
        private const string RunPlaylistTool = "scriptor_run_playlist";
        private const string ReloadScriptsTool = "scriptor_reload_scripts";
        private const int MaxToolNameLength = 64;
        private const int MaxOutputChars = 60_000;

        private static readonly string[] ReservedToolNames = { ListPlaylistsTool, RunPlaylistTool, ReloadScriptsTool };

        private readonly ScriptRuntimeService _runtime;
        private readonly string? _playlistFile;
        private readonly TextReader _input;
        private readonly TextWriter _output;
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly object _toolGate = new();
        private readonly ConcurrentDictionary<Task, byte> _inFlight = new();

        private ScriptRuntimeSnapshot? _mappedSnapshot;
        private List<RoutineTool> _routineTools = new();
        private volatile bool _initialized;

        public McpServer(ScriptRuntimeService runtime, string? playlistFile, TextReader input, TextWriter output)
        {
            _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
            _playlistFile = playlistFile;
            _input = input ?? throw new ArgumentNullException(nameof(input));
            _output = output ?? throw new ArgumentNullException(nameof(output));
        }

        public async Task<int> RunAsync(CancellationToken cancellationToken)
        {
            _runtime.ScriptsReloaded += OnScriptsReloaded;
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
                HandleNotification(method);
                return;
            }

            var parameters = obj["params"] as JsonObject;
            var task = Task.Run(() => HandleRequestAsync(id, method, parameters));
            _inFlight.TryAdd(task, 0);
            task.ContinueWith(t => _inFlight.TryRemove(t, out _), TaskScheduler.Default);
        }

        private void HandleNotification(string method)
        {
            switch (method)
            {
                case "notifications/initialized":
                    _initialized = true;
                    break;
                // notifications/cancelled: routines can't be interrupted mid-run, so it is ignored.
            }
        }

        private async Task HandleRequestAsync(JsonNode id, string method, JsonObject? parameters)
        {
            try
            {
                JsonNode result = method switch
                {
                    "initialize" => HandleInitialize(parameters),
                    "ping" => new JsonObject(),
                    "tools/list" => HandleToolsList(),
                    "tools/call" => await HandleToolCallAsync(parameters).ConfigureAwait(false),
                    _ => throw new McpException(-32601, $"Method not found: {method}"),
                };

                await SendResultAsync(id, result).ConfigureAwait(false);
            }
            catch (McpException ex)
            {
                await SendErrorAsync(id, ex.Code, ex.Message).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("MCP request '{0}' failed: {1}", method, ex);
                await SendErrorAsync(id, -32603, "Internal error: " + ex.Message).ConfigureAwait(false);
            }
        }

        private JsonObject HandleInitialize(JsonObject? parameters)
        {
            var requested = GetString(parameters, "protocolVersion");
            var version = requested != null && SupportedProtocolVersions.Contains(requested)
                ? requested
                : SupportedProtocolVersions[0];

            var serverVersion = typeof(McpServer).Assembly.GetName().Version?.ToString() ?? "1.0.0";

            return new JsonObject
            {
                ["protocolVersion"] = version,
                ["capabilities"] = new JsonObject
                {
                    ["tools"] = new JsonObject { ["listChanged"] = true },
                },
                ["serverInfo"] = new JsonObject
                {
                    ["name"] = "scriptor",
                    ["title"] = "Scriptor",
                    ["version"] = serverVersion,
                },
                ["instructions"] =
                    "Scriptor runs user-authored C# automation routines. Each routine is exposed as its own tool; " +
                    "its description names the script collection it belongs to. Routines can have side effects on the " +
                    "user's machine (files, processes, network), so only run them when the user asks. " +
                    $"Use {ListPlaylistsTool} / {RunPlaylistTool} for saved playlists and {ReloadScriptsTool} after script edits.",
            };
        }

        // ---------------------------------------------------------------- tools/list

        private JsonObject HandleToolsList()
        {
            var tools = new JsonArray();
            foreach (var tool in GetRoutineTools())
            {
                tools.Add(BuildRoutineToolDefinition(tool));
            }

            tools.Add(new JsonObject
            {
                ["name"] = ListPlaylistsTool,
                ["title"] = "List Scriptor playlists",
                ["description"] = "List saved Scriptor playlists and the routines each one runs.",
                ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
                ["annotations"] = new JsonObject { ["readOnlyHint"] = true },
            });

            tools.Add(new JsonObject
            {
                ["name"] = RunPlaylistTool,
                ["title"] = "Run a Scriptor playlist",
                ["description"] = "Run a saved Scriptor playlist by name. Sequential items run in order; parallel groups run concurrently.",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["name"] = new JsonObject { ["type"] = "string", ["description"] = "Playlist name (case-insensitive)." },
                    },
                    ["required"] = new JsonArray("name"),
                },
            });

            tools.Add(new JsonObject
            {
                ["name"] = ReloadScriptsTool,
                ["title"] = "Reload Scriptor scripts",
                ["description"] = "Recompile the scripts folder and refresh the routine tools. Returns compile diagnostics.",
                ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            });

            return new JsonObject { ["tools"] = tools };
        }

        private static JsonObject BuildRoutineToolDefinition(RoutineTool tool)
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

            var schema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
            };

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

            description.Append(" Routine id: ").Append(Program.GetRoutineKey(tool.Routine)).Append('.');

            return new JsonObject
            {
                ["name"] = tool.Name,
                ["title"] = tool.Routine.Name,
                ["description"] = description.ToString(),
                ["inputSchema"] = schema,
            };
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
            else if (type == typeof(int) || type == typeof(long))
            {
                schema["type"] = "integer";
            }
            else if (type == typeof(double) || type == typeof(float) || type == typeof(decimal))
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

            schema["title"] = GetDisplayName(parameter);

            var description = string.Join(" ", new[] { parameter.Description?.Trim() }
                .Concat(notes)
                .Where(s => !string.IsNullOrWhiteSpace(s)));
            if (!string.IsNullOrWhiteSpace(description))
            {
                schema["description"] = description;
            }

            var defaultNode = ToDefaultNode(type, parameter.DefaultValue);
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

                if (type == typeof(int) || type == typeof(long))
                {
                    return JsonValue.Create(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                }

                if (type == typeof(double) || type == typeof(float) || type == typeof(decimal))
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

        private async Task<JsonNode> HandleToolCallAsync(JsonObject? parameters)
        {
            var name = GetString(parameters, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new McpException(-32602, "Missing tool name.");
            }

            var arguments = parameters?["arguments"] as JsonObject ?? new JsonObject();
            var progressToken = parameters?["_meta"]?["progressToken"]?.DeepClone();

            switch (name)
            {
                case ListPlaylistsTool:
                    return ListPlaylists();
                case RunPlaylistTool:
                    return await RunPlaylistAsync(GetString(arguments, "name"), progressToken).ConfigureAwait(false);
                case ReloadScriptsTool:
                    return ReloadScripts();
            }

            var tool = GetRoutineTools().FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal));
            if (tool == null)
            {
                throw new McpException(-32602, $"Unknown tool: {name}");
            }

            return await RunRoutineAsync(tool, arguments, progressToken).ConfigureAwait(false);
        }

        private async Task<JsonNode> RunRoutineAsync(RoutineTool tool, JsonObject arguments, JsonNode? progressToken)
        {
            var routine = tool.Routine;
            var values = new List<object?>();
            var errors = new List<string>();

            for (var i = 0; i < routine.Parameters.Count; i++)
            {
                var parameter = routine.Parameters[i];
                var raw = TryGetArgument(arguments, tool.ParameterKeys[i], parameter, out var supplied)
                    ? supplied
                    : Convert.ToString(parameter.DefaultValue, CultureInfo.InvariantCulture) ?? string.Empty;

                if (!Program.TryConvert(parameter.ParameterType, raw, out var converted))
                {
                    errors.Add($"Invalid value '{raw}' for parameter '{tool.ParameterKeys[i]}' (expected {parameter.ParameterType.Name}).");
                    continue;
                }

                values.Add(converted);
            }

            if (errors.Count > 0)
            {
                return ToolResult(string.Join("\n", errors), isError: true);
            }

            var scopeId = Guid.NewGuid().ToString("N");
            using var capture = new LogCapture(scopeId, progressToken == null ? null : new Action<long, double, string>((n, p, m) => SendProgress(progressToken, n, p, m)));

            var result = await _runtime.ExecuteRoutineAsync(routine, values, scopeId).ConfigureAwait(false);
            var success = result.IsSuccess && result.Context.IsSuccess;

            var text = new StringBuilder();
            text.Append("Routine \"").Append(routine.Name).Append("\" ")
                .Append(success ? "succeeded" : "failed")
                .Append(" in ").Append(result.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)).Append("s.\n");
            AppendLog(text, capture.GetLines());
            if (result.Exception != null)
            {
                text.Append("\n--- Exception ---\n").Append(result.Exception);
            }

            return ToolResult(text.ToString(), isError: !success);
        }

        private JsonNode ListPlaylists()
        {
            var path = GetPlaylistPath();
            if (!File.Exists(path))
            {
                return ToolResult($"No playlists file found at {path}.");
            }

            var playlists = Program.LoadPlaylists(path);
            if (playlists.Count == 0)
            {
                return ToolResult($"No playlists found in {path}.");
            }

            var text = new StringBuilder();
            text.Append("Playlists file: ").Append(path).Append('\n');
            foreach (var playlist in playlists)
            {
                text.Append("\n- ").Append(playlist.Name).Append('\n');
                foreach (var item in playlist.Items)
                {
                    if (item.Type == Program.PlaylistItemType.ParallelGroup)
                    {
                        text.Append("    [parallel] ").Append(item.DisplayName).Append('\n');
                        foreach (var child in item.Children.Where(c => c.Type == Program.PlaylistItemType.Routine))
                        {
                            text.Append("        * ").Append(child.DisplayName).Append('\n');
                        }
                    }
                    else
                    {
                        text.Append("    * ").Append(item.DisplayName).Append('\n');
                    }
                }
            }

            return ToolResult(text.ToString());
        }

        private async Task<JsonNode> RunPlaylistAsync(string? playlistName, JsonNode? progressToken)
        {
            if (string.IsNullOrWhiteSpace(playlistName))
            {
                return ToolResult("Missing required argument 'name'.", isError: true);
            }

            var path = GetPlaylistPath();
            if (!File.Exists(path))
            {
                return ToolResult($"No playlists file found at {path}.", isError: true);
            }

            var playlist = Program.LoadPlaylists(path)
                .FirstOrDefault(p => string.Equals(p.Name, playlistName, StringComparison.OrdinalIgnoreCase));
            if (playlist == null)
            {
                return ToolResult($"Playlist '{playlistName}' not found in {path}. Use {ListPlaylistsTool} to see available playlists.", isError: true);
            }

            var snapshot = _runtime.CurrentSnapshot;
            var routinesById = new Dictionary<string, ScriptRoutineDescriptor>(StringComparer.OrdinalIgnoreCase);
            if (snapshot != null)
            {
                foreach (var routine in snapshot.Collections.SelectMany(c => c.Routines))
                {
                    routinesById[Program.GetRoutineKey(routine)] = routine;
                }
            }

            var scopeId = Guid.NewGuid().ToString("N");
            var summary = new ConcurrentQueue<string>();
            using var capture = new LogCapture(scopeId, progressToken == null ? null : new Action<long, double, string>((n, p, m) => SendProgress(progressToken, n, p, m)));

            var started = DateTimeOffset.Now;
            var success = true;
            foreach (var item in playlist.Items)
            {
                if (item.Type == Program.PlaylistItemType.ParallelGroup)
                {
                    var results = await Task.WhenAll(item.Children
                            .Where(c => c.Type == Program.PlaylistItemType.Routine)
                            .Select(child => RunPlaylistItemAsync(child, routinesById, scopeId, summary)))
                        .ConfigureAwait(false);
                    success &= results.All(r => r);
                }
                else
                {
                    success &= await RunPlaylistItemAsync(item, routinesById, scopeId, summary).ConfigureAwait(false);
                }
            }

            var text = new StringBuilder();
            text.Append("Playlist \"").Append(playlist.Name).Append("\" ")
                .Append(success ? "succeeded" : "failed")
                .Append(" in ").Append((DateTimeOffset.Now - started).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)).Append("s.\n");
            foreach (var line in summary)
            {
                text.Append(line).Append('\n');
            }

            AppendLog(text, capture.GetLines());
            return ToolResult(text.ToString(), isError: !success);
        }

        private async Task<bool> RunPlaylistItemAsync(
            Program.PlaylistItemDefinition item,
            IReadOnlyDictionary<string, ScriptRoutineDescriptor> routinesById,
            string scopeId,
            ConcurrentQueue<string> summary)
        {
            if (string.IsNullOrWhiteSpace(item.RoutineId) || !routinesById.TryGetValue(item.RoutineId, out var routine))
            {
                summary.Enqueue($"  [FAILED] {item.DisplayName}: routine not found ({item.RoutineId ?? "<null>"}).");
                return false;
            }

            var values = new List<object?>();
            foreach (var parameter in routine.Parameters)
            {
                var displayName = GetDisplayName(parameter);
                var raw = item.ParameterValues.TryGetValue(displayName, out var value)
                    ? value
                    : Convert.ToString(parameter.DefaultValue, CultureInfo.InvariantCulture) ?? string.Empty;

                if (!Program.TryConvert(parameter.ParameterType, raw, out var converted))
                {
                    summary.Enqueue($"  [FAILED] {item.DisplayName}: invalid value '{raw}' for parameter '{displayName}'.");
                    return false;
                }

                values.Add(converted);
            }

            var result = await _runtime.ExecuteRoutineAsync(routine, values, scopeId).ConfigureAwait(false);
            var ok = result.IsSuccess && result.Context.IsSuccess;
            summary.Enqueue(ok
                ? $"  [OK] {routine.Name} ({result.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s)"
                : $"  [FAILED] {routine.Name}: {result.Exception?.Message ?? "routine reported failure"}");
            return ok;
        }

        private JsonNode ReloadScripts()
        {
            var result = _runtime.ReloadScripts();
            var errors = result.Diagnostics
                .Where(d => string.Equals(d.Severity, "Error", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var text = new StringBuilder();
            var routineCount = _runtime.CurrentSnapshot?.Collections.Sum(c => c.Routines.Count) ?? 0;
            text.Append(result.Succeeded ? "Scripts reloaded. " : "Script compilation failed. ")
                .Append(routineCount).Append(" routine(s) available.\n");

            foreach (var diagnostic in errors.Take(50))
            {
                text.Append(diagnostic.Id).Append(": ").Append(diagnostic.Message);
                if (!string.IsNullOrWhiteSpace(diagnostic.FilePath))
                {
                    text.Append(" (").Append(diagnostic.FilePath).Append(':').Append(diagnostic.Line).Append(':').Append(diagnostic.Column).Append(')');
                }

                text.Append('\n');
            }

            return ToolResult(text.ToString(), isError: !result.Succeeded);
        }

        // ---------------------------------------------------------------- routine tool map

        private IReadOnlyList<RoutineTool> GetRoutineTools()
        {
            lock (_toolGate)
            {
                var snapshot = _runtime.CurrentSnapshot;
                if (!ReferenceEquals(snapshot, _mappedSnapshot))
                {
                    _routineTools = BuildRoutineTools(snapshot);
                    _mappedSnapshot = snapshot;
                }

                return _routineTools;
            }
        }

        private static List<RoutineTool> BuildRoutineTools(ScriptRuntimeSnapshot? snapshot)
        {
            var tools = new List<RoutineTool>();
            if (snapshot == null)
            {
                return tools;
            }

            var usedNames = new HashSet<string>(ReservedToolNames, StringComparer.OrdinalIgnoreCase);
            foreach (var collection in snapshot.Collections)
            {
                foreach (var routine in collection.Routines)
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

        private static bool TryGetArgument(JsonObject arguments, string key, ScriptParameterDescriptor parameter, out string value)
        {
            // Accept the schema key first, then the C# parameter name or the display name, case-insensitively.
            var candidates = new[] { key, parameter.Name, GetDisplayName(parameter) };
            foreach (var candidate in candidates)
            {
                foreach (var pair in arguments)
                {
                    if (!string.Equals(pair.Key, candidate, StringComparison.OrdinalIgnoreCase) || pair.Value == null)
                    {
                        continue;
                    }

                    if (pair.Value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var text))
                    {
                        value = text;
                        return true;
                    }

                    value = pair.Value.ToJsonString();
                    return true;
                }
            }

            value = string.Empty;
            return false;
        }

        private static string GetDisplayName(ScriptParameterDescriptor parameter)
        {
            return string.IsNullOrWhiteSpace(parameter.DisplayName) ? parameter.Name : parameter.DisplayName!;
        }

        private string GetPlaylistPath()
        {
            return string.IsNullOrWhiteSpace(_playlistFile)
                ? Path.Combine(_runtime.ScriptsRoot, ".scriptor", "playlists.json")
                : Path.GetFullPath(_playlistFile);
        }

        // ---------------------------------------------------------------- output helpers

        private static void AppendLog(StringBuilder text, IReadOnlyList<string> lines)
        {
            if (lines.Count == 0)
            {
                return;
            }

            var log = string.Join("\n", lines);
            if (log.Length > MaxOutputChars)
            {
                log = "... (earlier output truncated) ...\n" + log[^MaxOutputChars..];
            }

            text.Append("\n--- Log ---\n").Append(log).Append('\n');
        }

        private static JsonObject ToolResult(string text, bool isError = false)
        {
            return new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text,
                }),
                ["isError"] = isError,
            };
        }

        private void OnScriptsReloaded(object? sender, ScriptRuntimeSnapshot snapshot)
        {
            if (_initialized)
            {
                _ = WriteAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "notifications/tools/list_changed",
                });
            }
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

        private Task SendErrorAsync(JsonNode? id, int code, string message)
        {
            return WriteAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["error"] = new JsonObject
                {
                    ["code"] = code,
                    ["message"] = message,
                },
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
            public McpException(int code, string message)
                : base(message)
            {
                Code = code;
            }

            public int Code { get; }
        }

        /// <summary>Collects Logger output written inside one execution scope.</summary>
        private sealed class LogCapture : IDisposable
        {
            private readonly string _scopeId;
            private readonly Action<long, double, string>? _onProgress;
            private long _progressSequence;
            private readonly List<string> _lines = new();
            private readonly object _gate = new();

            public LogCapture(string scopeId, Action<long, double, string>? onProgress)
            {
                _scopeId = scopeId;
                _onProgress = onProgress;
                Logger.EntryWritten += OnEntry;
            }

            public IReadOnlyList<string> GetLines()
            {
                lock (_gate)
                {
                    return _lines.ToList();
                }
            }

            public void Dispose()
            {
                Logger.EntryWritten -= OnEntry;
            }

            private void OnEntry(Logger.LogEntry entry)
            {
                if (!string.Equals(entry.ScopeKey, _scopeId, StringComparison.Ordinal))
                {
                    return;
                }

                if (entry.IsProgress)
                {
                    _onProgress?.Invoke(Interlocked.Increment(ref _progressSequence), entry.ProgressValue ?? 0, entry.Message);
                    return;
                }

                var prefix = entry.Level switch
                {
                    Logger.LogLevel.Warning => "[warn] ",
                    Logger.LogLevel.Error => "[error] ",
                    _ => string.Empty,
                };

                lock (_gate)
                {
                    _lines.Add(prefix + entry.Message.TrimEnd('\r', '\n'));
                }
            }
        }
    }
}
