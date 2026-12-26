using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Scripts.Scriptor;
using Scripts.Scriptor.Conductor;
using Scripts.Scriptor.Historator;

namespace Scripts
{
    /// <summary>The tools and resources that Scriptor provides itself, as opposed to the user's routines.</summary>
    internal sealed partial class McpServer
    {
        private const string ListPlaylistsTool = "scriptor_list_playlists";
        private const string RunPlaylistTool = "scriptor_run_playlist";
        private const string ReloadScriptsTool = "scriptor_reload_scripts";
        private const string StartRoutineTool = "scriptor_start_routine";
        private const string GetRunTool = "scriptor_get_run";
        private const string CancelRunTool = "scriptor_cancel_run";
        private const string ListRunsTool = "scriptor_list_runs";
        private const string ListVariablesTool = "scriptor_list_variables";
        private const string ListScriptsTool = "scriptor_list_scripts";
        private const string ReadScriptTool = "scriptor_read_script";
        private const string CheckScriptTool = "scriptor_check_script";
        private const string WriteScriptTool = "scriptor_write_script";

        private const string DiagnosticsUri = "scriptor://diagnostics";
        private const string HistoryUri = "scriptor://history";
        private const string RunUriPrefix = "scriptor://runs/";

        private static readonly string[] ReservedToolNames =
        {
            ListPlaylistsTool, RunPlaylistTool, ReloadScriptsTool, StartRoutineTool, GetRunTool, CancelRunTool, ListRunsTool,
            ListVariablesTool, ListScriptsTool, ReadScriptTool, CheckScriptTool, WriteScriptTool,
        };

        /// <summary>Clients commonly give up on a tool call after 60 seconds, so answer before that.</summary>
        private static readonly TimeSpan DefaultMaxWait = TimeSpan.FromSeconds(50);

        private IEnumerable<JsonObject> BuildBuiltInTools()
        {
            yield return Tool(ListPlaylistsTool, "List playlists", "List saved Scriptor playlists and the routines each one runs.", readOnly: true);
            yield return Tool(
                RunPlaylistTool,
                "Run a playlist",
                "Run a saved Scriptor playlist by name. Items run in order; the items in a parallel group run together.",
                destructive: true,
                required: new[] { "name" },
                properties: new()
                {
                    ["name"] = Text("Playlist name, in any case."),
                    ["background"] = Flag("Return a runId straight away instead of waiting."),
                });
            yield return Tool(
                StartRoutineTool,
                "Start a routine in the background",
                $"Start a routine and return its runId straight away. Use it for work known to be slow, then follow it with {GetRunTool}. " +
                "Destructive routines can't be started this way: call their own tool.",
                required: new[] { "tool" },
                properties: new()
                {
                    ["tool"] = Text("The routine's tool name, for example hello_to_a_person."),
                    ["arguments"] = new JsonObject { ["type"] = "object", ["description"] = "The arguments that tool takes." },
                });
            yield return Tool(
                GetRunTool,
                "Check on a run",
                "Get the status and output of a run by its runId, whether it is still going or finished earlier.",
                readOnly: true,
                required: new[] { "runId" },
                properties: new()
                {
                    ["runId"] = Text("The runId from an earlier result."),
                    ["waitSeconds"] = new JsonObject
                    {
                        ["type"] = "integer", ["minimum"] = 0, ["maximum"] = (int)_maxWait.TotalSeconds, ["default"] = 0,
                        ["description"] = "Wait up to this long for it to finish before answering.",
                    },
                });
            yield return Tool(
                CancelRunTool,
                "Stop a run",
                "Ask a running routine or playlist to stop. Routines that don't check for this run to the end; the result says so.",
                required: new[] { "runId" },
                properties: new() { ["runId"] = Text("The runId to stop.") });
            yield return Tool(
                ListRunsTool,
                "List runs",
                "List runs in progress and recent finished runs, newest first, including ones started from the Scriptor app or command line.",
                readOnly: true,
                properties: new()
                {
                    ["limit"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 100, ["default"] = 20 },
                    ["routine"] = Text("Only runs of routines whose name contains this."),
                    ["failedOnly"] = Flag("Only runs that failed."),
                });
            yield return Tool(
                ListVariablesTool,
                "List variables",
                "List the user's named values, such as DevHome. Write {DevHome} in any argument to use one. Secret values aren't shown, and work only in password fields.",
                readOnly: true);
            yield return Tool(
                ReloadScriptsTool,
                "Reload scripts",
                "Recompile the scripts folder and refresh the routine tools. Returns compile errors. Scripts also reload by themselves when a file changes.",
                destructive: false);

            if (!_options.AllowMcpScriptEditing)
            {
                yield break;
            }

            yield return Tool(ListScriptsTool, "List script files", "List the C# script files and the routines each one defines.", readOnly: true);
            yield return Tool(
                ReadScriptTool,
                "Read a script file",
                "Read one script file.",
                readOnly: true,
                required: new[] { "path" },
                properties: new() { ["path"] = Text("Path relative to the scripts folder.") });
            yield return Tool(
                CheckScriptTool,
                "Check a script",
                "Compile a script together with the others, without saving it or running anything. Returns errors and warnings.",
                readOnly: true,
                required: new[] { "path", "content" },
                properties: new() { ["path"] = Text("Path relative to the scripts folder."), ["content"] = Text("The whole file.") });
            yield return Tool(
                WriteScriptTool,
                "Save a script file",
                "Create or replace a script file. Code that doesn't compile isn't saved. The version it replaces is kept in .scriptor/backups. " +
                "The routines become tools as soon as it is saved, but are not run.",
                destructive: true,
                required: new[] { "path", "content" },
                properties: new()
                {
                    ["path"] = Text("Path relative to the scripts folder, ending in .cs."),
                    ["content"] = Text("The whole file."),
                    ["overwrite"] = Flag("Must be true to replace a file that exists."),
                });
        }

        private async Task<JsonNode?> CallBuiltInToolAsync(string name, string requestKey, JsonObject arguments, JsonNode? progressToken)
        {
            switch (name)
            {
                case ListPlaylistsTool:
                    return ListPlaylists();
                case RunPlaylistTool:
                    return await RunPlaylistAsync(requestKey, arguments, progressToken).ConfigureAwait(false);
                case ListVariablesTool:
                    return ListVariables();
                case ReloadScriptsTool:
                    return ReloadScripts();
                case StartRoutineTool:
                    return StartRoutine(arguments);
                case GetRunTool:
                    return await GetRunAsync(requestKey, arguments).ConfigureAwait(false);
                case CancelRunTool:
                    return CancelRun(arguments);
                case ListRunsTool:
                    return ListRuns(arguments);
                case ListScriptsTool or ReadScriptTool or CheckScriptTool or WriteScriptTool when !_options.AllowMcpScriptEditing:
                    return ToolResult("Script editing is turned off. The user can allow it in Scriptor under Settings, AI access.", isError: true);
                case ListScriptsTool:
                    return ListScripts();
                case ReadScriptTool:
                    return ReadScript(arguments);
                case CheckScriptTool:
                    return CheckScript(arguments);
                case WriteScriptTool:
                    return WriteScript(arguments);
                default:
                    return null;
            }
        }

        // ---------------------------------------------------------------- runs

        /// <summary>Waits for the run, but answers with its id if it takes longer than a client will wait.</summary>
        private async Task<JsonNode> WaitForRunAsync(string requestKey, McpRun run, JsonNode? progressToken)
        {
            _runsByRequest[requestKey] = run;
            long sequence = 0;
            void Forward(Logger.LogEntry entry)
            {
                if (entry.IsProgress && run.Owns(entry.ScopeKey))
                {
                    SendProgress(progressToken!, Interlocked.Increment(ref sequence), entry.ProgressValue ?? 0, entry.Message);
                }
            }

            if (progressToken != null)
            {
                Logger.EntryWritten += Forward;
            }

            try
            {
                await Task.WhenAny(run.Completion, Task.Delay(_maxWait)).ConfigureAwait(false);
            }
            finally
            {
                Logger.EntryWritten -= Forward;
            }

            return DescribeRun(run);
        }

        private static JsonNode DescribeRun(McpRun run)
        {
            if (!run.Completion.IsCompleted)
            {
                var elapsed = DateTimeOffset.Now - run.StartedAt;
                var running = new StringBuilder();
                running.Append('"').Append(run.Name).Append("\" is still running after ").Append(Seconds(elapsed))
                    .Append(run.StopRequested ? ", and has been asked to stop" : string.Empty)
                    .Append(". runId: ").Append(run.Id).Append("\nCall ").Append(GetRunTool).Append(" to follow it, or ")
                    .Append(CancelRunTool).Append(" to stop it. Don't start it again.\n");
                if (run.Progress != null)
                {
                    running.Append("Progress: ").Append(run.Progress).Append('\n');
                }

                AppendLog(running, run.GetOutput(4_000));
                return ToolResult(running.ToString(), structured: Structured(run.Id, run.Name, RunStatus.Running, elapsed, null));
            }

            var outcome = run.Completion.Result;
            var text = new StringBuilder();
            text.Append(run.Kind == "playlist" ? "Playlist" : "Routine").Append(" \"").Append(run.Name).Append("\" ")
                .Append(Describe(outcome.Status)).Append(" in ").Append(Seconds(outcome.Duration)).Append(". runId: ").Append(run.Id).Append('\n');
            if (outcome.Error != null)
            {
                text.Append(outcome.Error).Append('\n');
            }

            AppendLog(text, outcome.Text);
            return ToolResult(text.ToString(), outcome.Status != RunStatus.Succeeded, Structured(run.Id, run.Name, outcome.Status, outcome.Duration, outcome.Error));
        }

        private JsonNode StartRoutine(JsonObject arguments)
        {
            var name = GetString(arguments, "tool");
            var tool = GetRoutineTools().FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
            if (tool == null)
            {
                return ToolResult($"There is no routine tool named '{name}'.", isError: true);
            }

            // A client may allow this tool once for everything. A destructive routine has to be allowed by its own name.
            if (_options.GetSafety(tool.Routine) == Scripts.Scriptor.Attributor.RoutineSafety.Destructive)
            {
                return ToolResult($"\"{tool.Routine.Name}\" is marked destructive, so it wasn't started. Call {tool.Name} directly.", isError: true);
            }

            return TryStartRoutine(tool, arguments["arguments"] as JsonObject ?? new JsonObject(), out var run, out var error)
                ? DescribeRun(run!)
                : error!;
        }

        private async Task<JsonNode> GetRunAsync(string requestKey, JsonObject arguments)
        {
            var id = GetString(arguments, "runId") ?? string.Empty;
            if (_runs.Find(id) is { } run)
            {
                var wait = Math.Clamp(GetInt(arguments, "waitSeconds", 0), 0, (int)_maxWait.TotalSeconds);
                await Task.WhenAny(run.Completion, Task.Delay(TimeSpan.FromSeconds(wait))).ConfigureAwait(false);
                return DescribeRun(run);
            }

            if (_runtime.History.Find(id) is not { } record)
            {
                return ToolResult($"No run has the id '{id}'. {ListRunsTool} shows the ones that are kept.", isError: true);
            }

            var text = new StringBuilder();
            text.Append('"').Append(record.RoutineName).Append("\" ").Append(Describe(record.Status)).Append(" in ")
                .Append(Seconds(TimeSpan.FromSeconds(record.DurationSeconds))).Append(", started ")
                .Append(record.StartedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(" from ").Append(record.Source).Append(".\n");
            if (record.Error != null)
            {
                text.Append(record.Error).Append('\n');
            }

            foreach (var pair in record.Parameters)
            {
                text.Append(pair.Key).Append(": ").Append(pair.Value).Append('\n');
            }

            AppendLog(text, _runtime.History.ReadOutput(id) ?? string.Empty);

            // Not an error: the call worked, whatever the run it describes did.
            return ToolResult(text.ToString(), structured: Structured(record.Id, record.RoutineName, record.Status, TimeSpan.FromSeconds(record.DurationSeconds), record.Error));
        }

        private JsonNode CancelRun(JsonObject arguments)
        {
            var id = GetString(arguments, "runId") ?? string.Empty;
            if (_runs.Find(id) is not { } run)
            {
                return ToolResult($"No run started from here has the id '{id}'.", isError: true);
            }

            if (run.Completion.IsCompleted)
            {
                return ToolResult($"\"{run.Name}\" had already finished.");
            }

            run.Stop();
            run.Completion.Wait(TimeSpan.FromSeconds(2));
            return run.Completion.IsCompleted
                ? ToolResult($"Stopped \"{run.Name}\".")
                : ToolResult($"Asked \"{run.Name}\" to stop, but it is still running. It may finish its current step first, or run to the end if it doesn't check for stop requests.");
        }

        private JsonNode ListRuns(JsonObject arguments)
        {
            var limit = Math.Clamp(GetInt(arguments, "limit", 20), 1, 100);
            var filter = GetString(arguments, "routine");
            var failedOnly = GetBool(arguments, "failedOnly");
            bool Shown(string name) => string.IsNullOrWhiteSpace(filter) || name.Contains(filter, StringComparison.OrdinalIgnoreCase);

            var text = new StringBuilder();
            var rows = new JsonArray();
            if (!failedOnly)
            {
                foreach (var run in _runs.Active.Where(run => Shown(run.Name)))
                {
                    text.Append("running    ").Append(run.Name).Append(", ").Append(Seconds(DateTimeOffset.Now - run.StartedAt)).Append(" so far. runId: ").Append(run.Id).Append('\n');
                    rows.Add(Structured(run.Id, run.Name, RunStatus.Running, DateTimeOffset.Now - run.StartedAt, null));
                }
            }

            foreach (var record in _runtime.History.Read()
                .Where(record => Shown(record.RoutineName) && (!failedOnly || record.Status == RunStatus.Failed))
                .Take(limit))
            {
                text.Append(record.Status.ToString().ToLowerInvariant().PadRight(11))
                    .Append(record.StartedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append("  ")
                    .Append(record.RoutineName).Append(" (").Append(Seconds(TimeSpan.FromSeconds(record.DurationSeconds))).Append(", ").Append(record.Source).Append(')')
                    .Append(record.Error == null ? string.Empty : ": " + FirstLine(record.Error))
                    .Append(". runId: ").Append(record.Id).Append('\n');
                rows.Add(Structured(record.Id, record.RoutineName, record.Status, TimeSpan.FromSeconds(record.DurationSeconds), record.Error));
            }

            return ToolResult(rows.Count == 0 ? "No runs found." : text.ToString(), structured: new JsonObject { ["runs"] = rows });
        }

        private static JsonObject Structured(string id, string name, RunStatus status, TimeSpan duration, string? error)
        {
            var result = new JsonObject
            {
                ["runId"] = id,
                ["name"] = name,
                ["status"] = status.ToString().ToLowerInvariant(),
                ["durationSeconds"] = Math.Round(duration.TotalSeconds, 1),
            };
            if (error != null)
            {
                result["error"] = error;
            }

            return result;
        }

        private JsonNode ListVariables()
        {
            var values = _runtime.Variables.GetValues();
            return ToolResult(values.Count == 0
                ? "No variables are set. The user can add them in Scriptor under Settings, Variables."
                : string.Join("\n", values.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(pair => $"{pair.Key} = {(_runtime.Variables.IsSecret(pair.Key) ? "(secret)" : pair.Value)}")));
        }

        // ---------------------------------------------------------------- playlists

        private JsonNode ListPlaylists()
        {
            var playlists = PlaylistStore.Load(GetPlaylistPath());
            if (playlists.Count == 0)
            {
                return ToolResult($"No playlists found in {GetPlaylistPath()}.");
            }

            var text = new StringBuilder();
            foreach (var playlist in playlists)
            {
                text.Append("\n- ").Append(playlist.Name).Append(playlist.StopOnFailure ? " (stops at the first failure)" : string.Empty).Append('\n');
                foreach (var item in playlist.Items)
                {
                    Append(item, 1);
                }
            }

            return ToolResult(text.ToString().TrimStart('\n'));

            void Append(PlaylistItemDefinition item, int depth)
            {
                text.Append(' ', depth * 4).Append(item.Type == PlaylistItemType.ParallelGroup ? "[parallel] " : "* ").Append(item.DisplayName).Append('\n');
                foreach (var child in item.Children)
                {
                    Append(child, depth + 1);
                }
            }
        }

        private async Task<JsonNode> RunPlaylistAsync(string requestKey, JsonObject arguments, JsonNode? progressToken)
        {
            var name = GetString(arguments, "name") ?? string.Empty;
            var playlist = PlaylistStore.Find(PlaylistStore.Load(GetPlaylistPath()), name);
            if (playlist == null)
            {
                return ToolResult($"There is no playlist named '{name}'. {ListPlaylistsTool} shows the ones there are.", isError: true);
            }

            var snapshot = _runtime.CurrentSnapshot;
            var hidden = (snapshot?.Collections ?? Array.Empty<ScriptCollectionDescriptor>())
                .SelectMany(collection => collection.Routines.Where(routine => _options.IsHiddenFromMcp(collection, routine)))
                .Select(routine => routine.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var blocked = playlist.Routines().FirstOrDefault(item => item.RoutineId != null && hidden.Contains(item.RoutineId));
            if (blocked != null)
            {
                return ToolResult($"Nothing was run. This playlist includes \"{blocked.DisplayName}\", which the user has hidden from AI clients.", isError: true);
            }

            var routinesById = snapshot.RoutinesById();
            var run = _runs.Start(playlist.Name, "playlist", async (current, token) =>
            {
                using var scope = Logger.BeginScope(current.Id);
                var result = await PlaylistRunner.RunAsync(
                    playlist,
                    routinesById,
                    (item, routine, values, itemToken) => _runtime.ExecuteRoutineAsync(routine, values, current.NewScope(), itemToken, playlist.Name),
                    item => Logger.WriteLine(
                        item.Status == RunStatus.Failed ? Logger.LogLevel.Error : Logger.LogLevel.Event,
                        "{0}: {1}",
                        item.Item.DisplayName,
                        item.Error == null ? $"{Describe(item.Status)} in {Seconds(item.Duration)}" : $"{Describe(item.Status)}. {item.Error}"),
                    token,
                    _runtime.Variables).ConfigureAwait(false);

                var text = new StringBuilder(current.GetOutput(MaxOutputChars));
                foreach (var item in result.Items.Where(item => item.RunId != null))
                {
                    var output = _runtime.History.ReadOutput(item.RunId!);
                    if (!string.IsNullOrWhiteSpace(output))
                    {
                        text.Append("\n\n--- ").Append(item.Item.DisplayName).Append(" ---\n").Append(output);
                    }
                }

                var failures = result.Items.Count(item => item.Status == RunStatus.Failed);
                return new McpRunOutcome(result.Status, text.ToString(), failures == 0 ? null : $"{failures} of {result.Items.Count} items failed.", result.Duration);
            });

            return GetBool(arguments, "background") ? DescribeRun(run) : await WaitForRunAsync(requestKey, run, progressToken).ConfigureAwait(false);
        }

        // ---------------------------------------------------------------- scripts

        private JsonNode ReloadScripts()
        {
            var result = _runtime.ReloadScripts();
            var errors = result.Diagnostics.Where(IsError).ToList();
            var count = _runtime.CurrentSnapshot?.Collections.Sum(c => c.Routines.Count) ?? 0;
            var summary = !result.Succeeded ? $"The scripts didn't compile, so the {count} routine(s) loaded before are still in use."
                : errors.Count > 0 ? $"Reloaded with {count} routine(s), but some files were left out because they don't compile."
                : $"Reloaded. {count} routine(s) available.";
            return ToolResult(summary + "\n" + DescribeDiagnostics(errors), isError: !result.Succeeded);
        }

        private JsonNode ListScripts()
        {
            var routines = (_runtime.CurrentSnapshot?.Collections ?? Array.Empty<ScriptCollectionDescriptor>()).ToList();
            var text = new StringBuilder();
            foreach (var file in _runtime.EnumerateScriptFiles().OrderBy(file => file, StringComparer.OrdinalIgnoreCase))
            {
                var source = File.ReadAllText(file);
                var defined = routines.Where(collection => source.Contains("class " + collection.CollectionType.Name, StringComparison.Ordinal)).ToList();
                text.Append(Path.GetRelativePath(_runtime.ScriptsRoot, file)).Append(" (").Append(source.Length.ToString("N0", CultureInfo.InvariantCulture)).Append(" characters)");
                if (defined.Count > 0)
                {
                    text.Append(": ").AppendJoin("; ", defined.Select(collection => collection.Name + " - " + string.Join(", ", collection.Routines.Select(routine => routine.Name))));
                }

                text.Append('\n');
            }

            return ToolResult(text.Length == 0 ? "The scripts folder has no .cs files." : text.ToString());
        }

        private JsonNode ReadScript(JsonObject arguments)
        {
            return !TryGetScriptPath(arguments, out var path, out var error) ? error!
                : !File.Exists(path) ? ToolResult($"There is no such file. {ListScriptsTool} shows the ones there are.", isError: true)
                : ToolResult(File.ReadAllText(path));
        }

        private JsonNode CheckScript(JsonObject arguments)
        {
            if (!TryGetScriptPath(arguments, out var path, out var error))
            {
                return error!;
            }

            var diagnostics = _runtime.CheckScript(path, GetString(arguments, "content") ?? string.Empty);
            return ToolResult(
                diagnostics.Any(IsError) ? "It doesn't compile.\n" + DescribeDiagnostics(diagnostics) : "It compiles.\n" + DescribeDiagnostics(diagnostics),
                isError: diagnostics.Any(IsError));
        }

        private JsonNode WriteScript(JsonObject arguments)
        {
            if (!TryGetScriptPath(arguments, out var path, out var error))
            {
                return error!;
            }

            var content = GetString(arguments, "content");
            if (string.IsNullOrWhiteSpace(content))
            {
                return ToolResult("Not saved: content is empty.", isError: true);
            }

            var exists = File.Exists(path);
            if (exists && !GetBool(arguments, "overwrite"))
            {
                return ToolResult("Not saved: the file exists. Read it first, then set overwrite to true to replace it.", isError: true);
            }

            var errors = _runtime.CheckScript(path, content).Where(IsError).ToList();
            if (errors.Count > 0)
            {
                return ToolResult("Not saved, because it doesn't compile.\n" + DescribeDiagnostics(errors), isError: true);
            }

            if (exists)
            {
                // Not named .cs, so it is never compiled.
                var backups = Path.Combine(_runtime.ScriptsRoot, ".scriptor", "backups");
                Directory.CreateDirectory(backups);
                File.Copy(path, Path.Combine(backups, $"{Path.GetFileNameWithoutExtension(path)}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.cs.bak"));
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            var reload = _runtime.ReloadScripts();
            return ToolResult(
                $"Saved {Path.GetRelativePath(_runtime.ScriptsRoot, path)}. {_runtime.CurrentSnapshot?.Collections.Sum(c => c.Routines.Count) ?? 0} routine(s) available.\n" +
                DescribeDiagnostics(reload.Diagnostics.Where(IsError)));
        }

        /// <summary>Accepts only .cs files that are really inside the scripts folder.</summary>
        private bool TryGetScriptPath(JsonObject arguments, out string path, out JsonNode? error)
        {
            path = string.Empty;
            error = null;
            var relative = GetString(arguments, "path") ?? string.Empty;
            try
            {
                var root = Path.GetFullPath(_runtime.ScriptsRoot);
                path = Path.GetFullPath(Path.Combine(root, relative));
                var inside = Path.GetRelativePath(root, path);
                var parts = inside.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var allowed = relative.Length > 0
                    && !Path.IsPathRooted(inside)
                    && parts[0] != ".."
                    && !parts.Any(part => part is ".scriptor" or "bin" or "obj" || part.Contains(':'))
                    && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    && !IsThroughLink(root, path);
                if (allowed)
                {
                    return true;
                }
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
            {
                // Not a usable path; same answer as below.
            }

            error = ToolResult("The path must be a .cs file inside the scripts folder, given relative to it.", isError: true);
            return false;
        }

        private static bool IsThroughLink(string root, string path)
        {
            for (var current = path; current != null && current.Length > root.Length; current = Path.GetDirectoryName(current))
            {
                if ((File.Exists(current) || Directory.Exists(current)) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                {
                    return true;
                }
            }

            return false;
        }

        // ---------------------------------------------------------------- resources

        private JsonObject HandleResourcesList()
        {
            var resources = new JsonArray(
                new JsonObject { ["uri"] = DiagnosticsUri, ["name"] = "compile-diagnostics", ["title"] = "Compile errors", ["description"] = "Errors and warnings from the latest compile.", ["mimeType"] = "text/plain" },
                new JsonObject { ["uri"] = HistoryUri, ["name"] = "run-history", ["title"] = "Run history", ["description"] = "Recent runs as JSON, newest first.", ["mimeType"] = "application/json" });
            return new JsonObject { ["resources"] = resources };
        }

        private static JsonObject HandleResourceTemplatesList() => new()
        {
            ["resourceTemplates"] = new JsonArray(new JsonObject
            {
                ["uriTemplate"] = RunUriPrefix + "{runId}/output",
                ["name"] = "run-output",
                ["title"] = "Run output",
                ["description"] = "Everything one run wrote to its log.",
                ["mimeType"] = "text/plain",
            }),
        };

        private JsonObject HandleResourceRead(JsonObject? parameters)
        {
            var uri = GetString(parameters, "uri") ?? string.Empty;
            string? text = null;
            var type = "text/plain";
            if (uri == DiagnosticsUri)
            {
                text = DescribeDiagnostics(_runtime.LastDiagnostics);
                text = text.Length == 0 ? "No errors or warnings." : text;
            }
            else if (uri == HistoryUri)
            {
                type = "application/json";
                text = System.Text.Json.JsonSerializer.Serialize(_runtime.History.Read(100));
            }
            else if (uri.StartsWith(RunUriPrefix, StringComparison.Ordinal) && uri.EndsWith("/output", StringComparison.Ordinal))
            {
                var id = uri[RunUriPrefix.Length..^"/output".Length];
                text = _runs.Find(id) is { Completion.IsCompleted: false } run ? run.GetOutput(MaxOutputChars) : _runtime.History.ReadOutput(id);
            }

            if (text == null)
            {
                throw new McpException(-32602, "Resource not found", new JsonObject { ["uri"] = uri });
            }

            return new JsonObject
            {
                ["contents"] = new JsonArray(new JsonObject { ["uri"] = uri, ["mimeType"] = type, ["text"] = text }),
            };
        }

        // ---------------------------------------------------------------- helpers

        private static JsonObject Tool(
            string name,
            string title,
            string description,
            bool readOnly = false,
            bool? destructive = null,
            string[]? required = null,
            JsonObject? properties = null)
        {
            var schema = Schema(properties ?? new JsonObject());
            if (required != null)
            {
                schema["required"] = new JsonArray(required.Select(item => (JsonNode)item!).ToArray());
            }

            var annotations = new JsonObject { ["readOnlyHint"] = readOnly };
            if (destructive != null)
            {
                annotations["destructiveHint"] = destructive.Value;
            }

            return new JsonObject
            {
                ["name"] = name,
                ["title"] = title,
                ["description"] = description,
                ["inputSchema"] = schema,
                ["annotations"] = annotations,
            };
        }

        private static JsonObject Schema(JsonObject properties) => new()
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["additionalProperties"] = false,
        };

        private static JsonObject Text(string description) => new() { ["type"] = "string", ["description"] = description };

        private static JsonObject Flag(string description) => new() { ["type"] = "boolean", ["default"] = false, ["description"] = description };

        private static int GetInt(JsonObject arguments, string name, int fallback)
        {
            return int.TryParse(arguments[name]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;
        }

        private static bool GetBool(JsonObject arguments, string name)
        {
            return bool.TryParse(arguments[name]?.ToString(), out var value) && value;
        }

        private static bool IsError(ScriptCompilationDiagnostic diagnostic)
        {
            return string.Equals(diagnostic.Severity, "Error", StringComparison.OrdinalIgnoreCase);
        }

        private string DescribeDiagnostics(IEnumerable<ScriptCompilationDiagnostic> diagnostics)
        {
            return string.Join("\n", diagnostics.Take(50).Select(diagnostic =>
                $"{diagnostic.Severity} {diagnostic.Id}: {diagnostic.Message}" +
                (string.IsNullOrWhiteSpace(diagnostic.FilePath) ? string.Empty : $" ({Path.GetRelativePath(_runtime.ScriptsRoot, diagnostic.FilePath)}:{diagnostic.Line}:{diagnostic.Column})")));
        }

        private static void AppendLog(StringBuilder text, string log)
        {
            if (string.IsNullOrWhiteSpace(log))
            {
                return;
            }

            if (log.Length > MaxOutputChars)
            {
                log = "... (earlier output left out) ...\n" + log[^MaxOutputChars..];
            }

            text.Append("\n--- Log ---\n").Append(log).Append('\n');
        }

        private static string Describe(RunStatus status) => status switch
        {
            RunStatus.Succeeded => "succeeded",
            RunStatus.Failed => "failed",
            RunStatus.Canceled => "was stopped",
            RunStatus.Skipped => "was skipped",
            _ => "is running",
        };

        private static string Seconds(TimeSpan duration) => duration.TotalMinutes < 2
            ? duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "s"
            : $"{(int)duration.TotalMinutes}m {duration.Seconds}s";

        private static string FirstLine(string text) => text.Split('\n')[0].Trim();
    }
}
