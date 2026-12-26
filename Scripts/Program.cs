using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Scripts.Scriptor;
using Scripts.Scriptor.Conductor;

namespace Scripts
{
    internal static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            // In MCP mode stdout carries the JSON-RPC protocol, so claim the raw stdio streams first and send
            // everything else (logger output, Console.WriteLine calls inside scripts) to stderr. Scripts that read
            // from the console get an empty stdin instead of swallowing protocol messages.
            TextReader? mcpInput = null;
            TextWriter? mcpOutput = null;
            if (args.Any(arg => arg.Equals("--mcp", StringComparison.OrdinalIgnoreCase)))
            {
                var utf8 = new UTF8Encoding(false);
                mcpInput = new StreamReader(Console.OpenStandardInput(), utf8);
                mcpOutput = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = false };
                Console.SetOut(Console.Error);
                Console.SetIn(TextReader.Null);
            }

            Logger.Event += Logger_Event;
            Logger.Warning += Logger_Warning;
            Logger.Error += Logger_Error;

            var options = ParseArgs(args);
            if (options.ShowHelp)
            {
                PrintHelp();
                return 0;
            }

            var scriptsRoot = ResolveScriptsRoot(options);
            Logger.ConfigureFileLogging(scriptsRoot);
            using var runtime = new ScriptRuntimeService(scriptsRoot);
            runtime.ScriptsReloaded += (_, snapshot) =>
            {
                Logger.WriteLine(Logger.LogLevel.Event, "Loaded {0} script collections.", snapshot.Collections.Count);
            };
            runtime.CompilationFailed += (_, diagnostics) =>
            {
                foreach (var diagnostic in diagnostics)
                {
                    Logger.WriteLine(Logger.LogLevel.Error, "{0}: {1} ({2}:{3})", diagnostic.Id, diagnostic.Message, diagnostic.Line, diagnostic.Column);
                }
            };

            runtime.RunSource = "CLI";
            foreach (var pair in options.Variables)
            {
                runtime.Variables.Overrides[pair.Key] = pair.Value;
            }

            runtime.StartWatching();
            runtime.ReloadScripts();

            if (args.Any(arg => arg.Equals("--gen-project", StringComparison.OrdinalIgnoreCase) ||
                                arg.Equals("--generate-project", StringComparison.OrdinalIgnoreCase)))
            {
                var commonProjectPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "ScriptorCommon", "ScriptorCommon.csproj"));
                if (!File.Exists(commonProjectPath))
                {
                    commonProjectPath = null;
                }

                var commonAssemblyPath = typeof(Logger).Assembly.Location;
                var snapshot = runtime.CurrentSnapshot ?? new ScriptRuntimeSnapshot(Array.Empty<ScriptCollectionDescriptor>(), Array.Empty<ScriptPackageDependency>());
                var result = ScriptProjectGenerator.EnsureScriptProject(
                    scriptsRoot,
                    snapshot.PackageDependencies,
                    commonProjectPath,
                    commonAssemblyPath);

                foreach (var message in result.Messages)
                {
                    Logger.WriteLine(Logger.LogLevel.Event, message);
                }

                var solution = ScriptProjectGenerator.EnsureVisualStudioProject(scriptsRoot, snapshot.PackageDependencies, commonAssemblyPath, scriptorExecutable: null);
                Console.WriteLine("To write scripts in Visual Studio, open {0}", solution);
                return result.Succeeded ? 0 : 1;
            }

            if (mcpInput != null && mcpOutput != null)
            {
                var server = new McpServer(runtime, options.PlaylistFile, mcpInput, mcpOutput, options.McpWait);
                return await server.RunAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (options.ListRoutines)
            {
                ListRoutines(runtime.CurrentSnapshot);
                return 0;
            }

            if (options.ListPlaylists)
            {
                ListPlaylists(options, runtime.ScriptsRoot);
                return 0;
            }

            if (!string.IsNullOrWhiteSpace(options.RunPlaylist) || !string.IsNullOrWhiteSpace(options.RunRoutine))
            {
                var nonInteractiveResult = await RunNonInteractiveAsync(runtime, scriptsRoot, options).ConfigureAwait(false);
                return nonInteractiveResult ? 0 : 1;
            }

            bool isRunning = true;
            while (isRunning)
            {
                var snapshot = runtime.CurrentSnapshot;
                if (snapshot == null || snapshot.Collections.Count == 0)
                {
                    Logger.WriteLine(Logger.LogLevel.Warning, "No scripts found in {0}", scriptsRoot);
                    Console.WriteLine("Press ENTER to retry or type 'q' to quit.");
                    if (string.Equals(Console.ReadLine(), "q", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    runtime.ReloadScripts();
                    continue;
                }

                Console.WriteLine("Select a script collection:");
                for (var i = 0; i < snapshot.Collections.Count; i++)
                {
                    var collection = snapshot.Collections[i];
                    Console.WriteLine("{0}) {1} - {2}", i + 1, collection.Name, collection.Description ?? string.Empty);
                }

                if (!TryReadSelection(snapshot.Collections.Count, out var collectionIndex))
                {
                    continue;
                }

                var selectedCollection = snapshot.Collections[collectionIndex];
                Console.Clear();
                Console.WriteLine("Select a script routine from {0}:", selectedCollection.Name);

                for (var i = 0; i < selectedCollection.Routines.Count; i++)
                {
                    var routine = selectedCollection.Routines[i];
                    Console.WriteLine("{0}) {1}", i + 1, routine.Name);
                    if (!string.IsNullOrWhiteSpace(routine.Description))
                    {
                        Console.WriteLine("    {0}", routine.Description);
                    }
                }

                if (!TryReadSelection(selectedCollection.Routines.Count, out var routineIndex))
                {
                    continue;
                }

                var selectedRoutine = selectedCollection.Routines[routineIndex];
                var arguments = new List<object?>();

                Console.Clear();
                Console.WriteLine("--- Setup for {0} ---", selectedRoutine.Name);
                foreach (var parameter in selectedRoutine.Parameters)
                {
                    var displayName = parameter.DisplayName ?? parameter.Name;
                    var defaultText = parameter.DefaultValue == null ? null : parameter.GetDefaultText();
                    var prompt = defaultText == null
                        ? $"->{displayName}: "
                        : $"->{displayName} ({(parameter.IsSecret() ? "hidden" : defaultText)}): ";

                    if (!TryReadParameterValue(parameter.ParameterType, prompt, defaultText, runtime.Variables.GetValues(), out var value))
                    {
                        Console.WriteLine("Invalid value for {0}", parameter.ParameterType.Name);
                        arguments.Clear();
                        break;
                    }

                    arguments.Add(value);
                }

                if (arguments.Count != selectedRoutine.Parameters.Count)
                {
                    continue;
                }

                var result = await runtime.ExecuteRoutineAsync(selectedRoutine, arguments).ConfigureAwait(false);
                Console.Write("Completed {0}: ", result.Context.Name);
                Console.ForegroundColor = result.IsSuccess ? ConsoleColor.Green : ConsoleColor.Red;
                Console.WriteLine(result.IsSuccess ? "[SUCCESS]" : "[FAILED]");
                Console.ResetColor();

                if (result.Exception != null)
                {
                    Logger.WriteLine(Logger.LogLevel.Error, "{0}", result.Exception);
                }

                Console.WriteLine("Start Over (Y/n)? ");
                var response = Console.ReadLine();
                if (!string.IsNullOrEmpty(response) && response.Equals("n", StringComparison.OrdinalIgnoreCase))
                {
                    isRunning = false;
                }

                Console.Clear();
            }

            return 0;
        }

        private static async Task<bool> RunNonInteractiveAsync(ScriptRuntimeService runtime, string scriptsRoot, CliOptions options)
        {
            var snapshot = runtime.CurrentSnapshot;
            if (snapshot == null || snapshot.Collections.Count == 0)
            {
                Logger.WriteLine(Logger.LogLevel.Error, "No scripts found in {0}", scriptsRoot);
                return false;
            }

            // Ctrl+C asks the routine to stop. Pressing it again ends the program.
            using var cancellation = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = !cancellation.IsCancellationRequested;
                cancellation.Cancel();
            };

            var routinesById = snapshot.RoutinesById();
            if (!string.IsNullOrWhiteSpace(options.RunPlaylist))
            {
                return await RunPlaylistAsync(runtime, options, routinesById, cancellation.Token).ConfigureAwait(false);
            }

            return await RunRoutineAsync(runtime, options, routinesById.Values.ToList(), cancellation.Token).ConfigureAwait(false);
        }

        private static void ListRoutines(ScriptRuntimeSnapshot? snapshot)
        {
            if (snapshot == null || snapshot.Collections.Count == 0)
            {
                Logger.WriteLine(Logger.LogLevel.Warning, "No script collections found.");
                return;
            }

            foreach (var collection in snapshot.Collections)
            {
                Console.WriteLine($"[{collection.Name}]");
                if (!string.IsNullOrWhiteSpace(collection.Description))
                {
                    Console.WriteLine($"  {collection.Description}");
                }

                foreach (var routine in collection.Routines)
                {
                    Console.WriteLine($"  - {routine.Name}");
                    Console.WriteLine($"      Id: {routine.Id}");
                    if (!string.IsNullOrWhiteSpace(routine.Description))
                    {
                        Console.WriteLine($"      Description: {routine.Description}");
                    }
                }

                Console.WriteLine();
            }
        }

        private static void ListPlaylists(CliOptions options, string scriptsRoot)
        {
            var playlistPath = string.IsNullOrWhiteSpace(options.PlaylistFile)
                ? Path.Combine(scriptsRoot, ".scriptor", "playlists.json")
                : Path.GetFullPath(options.PlaylistFile);

            if (!File.Exists(playlistPath))
            {
                Logger.WriteLine(Logger.LogLevel.Warning, "Playlist file not found: {0}", playlistPath);
                return;
            }

            var playlists = PlaylistStore.Load(playlistPath);
            if (playlists.Count == 0)
            {
                Logger.WriteLine(Logger.LogLevel.Warning, "No playlists found in {0}", playlistPath);
                return;
            }

            Console.WriteLine($"Playlists file: {playlistPath}");
            foreach (var playlist in playlists)
            {
                Console.WriteLine($"- {playlist.Name} ({playlist.Items.Count} items)");
            }
        }

        private static async Task<bool> RunPlaylistAsync(
            ScriptRuntimeService runtime,
            CliOptions options,
            IReadOnlyDictionary<string, ScriptRoutineDescriptor> routinesById,
            CancellationToken cancellationToken)
        {
            var playlistPath = string.IsNullOrWhiteSpace(options.PlaylistFile)
                ? Path.Combine(runtime.ScriptsRoot, ".scriptor", "playlists.json")
                : Path.GetFullPath(options.PlaylistFile);

            if (!File.Exists(playlistPath))
            {
                Logger.WriteLine(Logger.LogLevel.Error, "Playlist file not found: {0}", playlistPath);
                return false;
            }

            var playlists = PlaylistStore.Load(playlistPath);
            var playlist = playlists.FirstOrDefault(p => string.Equals(p.Name, options.RunPlaylist, StringComparison.OrdinalIgnoreCase));
            if (playlist == null)
            {
                Logger.WriteLine(Logger.LogLevel.Error, "Playlist '{0}' not found in {1}", options.RunPlaylist, playlistPath);
                return false;
            }

            Logger.WriteLine(Logger.LogLevel.Event, "Running playlist: {0}", playlist.Name);
            var result = await PlaylistRunner.RunAsync(
                playlist,
                routinesById,
                (item, routine, arguments, token) => runtime.ExecuteRoutineAsync(routine, arguments, null, token, playlist.Name),
                item => Logger.WriteLine(
                    item.Status == RunStatus.Failed ? Logger.LogLevel.Error : Logger.LogLevel.Event,
                    "{0}: {1}{2}",
                    item.Item.DisplayName,
                    item.Status,
                    item.Error == null ? string.Empty : ". " + item.Error),
                cancellationToken,
                runtime.Variables).ConfigureAwait(false);
            return result.Status == RunStatus.Succeeded;
        }

        private static async Task<bool> RunRoutineAsync(
            ScriptRuntimeService runtime,
            CliOptions options,
            IReadOnlyList<ScriptRoutineDescriptor> allRoutines,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(options.RunRoutine))
            {
                Logger.WriteLine(Logger.LogLevel.Error, "Missing --run-routine value.");
                return false;
            }

            var routine = ResolveRoutine(allRoutines, options.RunRoutine);
            if (routine == null)
            {
                Logger.WriteLine(Logger.LogLevel.Error, "Routine '{0}' not found.", options.RunRoutine);
                return false;
            }

            // The file first, so that --set can override single values from it.
            var parameterValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(options.ParametersFile))
            {
                if (!File.Exists(options.ParametersFile))
                {
                    Logger.WriteLine(Logger.LogLevel.Error, "Parameter file not found: {0}", Path.GetFullPath(options.ParametersFile));
                    return false;
                }

                foreach (var pair in LoadParameterFile(options.ParametersFile))
                {
                    parameterValues[pair.Key] = pair.Value;
                }
            }

            foreach (var pair in options.Parameters)
            {
                parameterValues[pair.Key] = pair.Value;
            }

            var unknown = parameterValues.Keys
                .Where(key => !routine.Parameters.Any(parameter =>
                    key.Equals(parameter.Name, StringComparison.OrdinalIgnoreCase) || key.Equals(parameter.GetDisplayName(), StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (unknown.Count > 0)
            {
                Logger.WriteLine(Logger.LogLevel.Error, "'{0}' has no parameter named: {1}", routine.Name, string.Join(", ", unknown));
                return false;
            }

            if (!routine.TryBindArguments(
                    parameter => parameterValues.TryGetValue(parameter.GetDisplayName(), out var value) || parameterValues.TryGetValue(parameter.Name, out value) ? value : null,
                    out var arguments,
                    out var errors,
                    runtime.Variables.GetValues()))
            {
                foreach (var error in errors)
                {
                    Logger.WriteLine(Logger.LogLevel.Error, "{0}", error);
                }

                return false;
            }

            var result = await runtime.ExecuteRoutineAsync(routine, arguments, null, cancellationToken).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                Logger.WriteLine(Logger.LogLevel.Error, "Routine {0}: {1}", result.IsCanceled ? "stopped" : "failed", routine.Name);
                if (result.Exception != null)
                {
                    Logger.WriteLine(Logger.LogLevel.Error, "{0}", result.Exception);
                }
                return false;
            }

            Logger.WriteLine(Logger.LogLevel.Event, "Routine succeeded: {0}", routine.Name);
            return true;
        }

        private static ScriptRoutineDescriptor? ResolveRoutine(IReadOnlyList<ScriptRoutineDescriptor> allRoutines, string runRoutine)
        {
            var byId = allRoutines.FirstOrDefault(r => string.Equals(r.Id, runRoutine, StringComparison.OrdinalIgnoreCase));
            if (byId != null)
            {
                return byId;
            }

            var byName = allRoutines.Where(r => string.Equals(r.Name, runRoutine, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byName.Count == 1)
            {
                return byName[0];
            }

            return null;
        }

        private static Dictionary<string, string> LoadParameterFile(string filePath)
        {
            // JsonElement rather than string, so that numbers and true/false don't need quotes.
            var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(filePath)) ?? new();
            return values.ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        }

        private static string ResolveScriptsRoot(CliOptions options)
        {
            if (!string.IsNullOrWhiteSpace(options.ScriptsRoot))
            {
                return Path.GetFullPath(options.ScriptsRoot);
            }

            var settings = new SettingsService(SettingsService.GetDefaultSettingsPath());
            if (!string.IsNullOrWhiteSpace(settings.ScriptsRoot))
            {
                return Path.GetFullPath(settings.ScriptsRoot);
            }

            return Path.Combine(AppContext.BaseDirectory, "Scripts");
        }

        private static CliOptions ParseArgs(string[] args)
        {
            var options = new CliOptions();

            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                var next = i + 1 < args.Length ? args[i + 1] : null;

                if (arg.Equals("--scripts-root", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(next))
                {
                    options.ScriptsRoot = next;
                    i++;
                    continue;
                }

                if (arg.Equals("--run-playlist", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(next))
                {
                    options.RunPlaylist = next;
                    i++;
                    continue;
                }

                if (arg.Equals("--playlist-file", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(next))
                {
                    options.PlaylistFile = next;
                    i++;
                    continue;
                }

                if (arg.Equals("--run-routine", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(next))
                {
                    options.RunRoutine = next;
                    i++;
                    continue;
                }

                if (arg.Equals("--params-file", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(next))
                {
                    options.ParametersFile = next;
                    i++;
                    continue;
                }

                if (arg.Equals("--set", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(next))
                {
                    var separatorIndex = next.IndexOf('=');
                    if (separatorIndex > 0 && separatorIndex < next.Length - 1)
                    {
                        var key = next[..separatorIndex].Trim();
                        var value = next[(separatorIndex + 1)..].Trim();
                        if (!string.IsNullOrWhiteSpace(key))
                        {
                            options.Parameters[key] = value;
                        }
                    }

                    i++;
                    continue;
                }

                if (arg.Equals("--var", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(next))
                {
                    var separatorIndex = next.IndexOf('=');
                    if (separatorIndex > 0 && separatorIndex < next.Length - 1)
                    {
                        var key = next[..separatorIndex].Trim();
                        var value = next[(separatorIndex + 1)..].Trim();
                        if (!string.IsNullOrWhiteSpace(key))
                        {
                            options.Variables[key] = value;
                        }
                    }

                    i++;
                    continue;
                }

                if (arg.Equals("--list-routines", StringComparison.OrdinalIgnoreCase))
                {
                    options.ListRoutines = true;
                    continue;
                }

                if (arg.Equals("--list-playlists", StringComparison.OrdinalIgnoreCase))
                {
                    options.ListPlaylists = true;
                    continue;
                }

                if (arg.Equals("--mcp-wait", StringComparison.OrdinalIgnoreCase) && int.TryParse(next, out var seconds) && seconds > 0)
                {
                    options.McpWait = TimeSpan.FromSeconds(seconds);
                    i++;
                    continue;
                }

                if (arg.Equals("--mcp", StringComparison.OrdinalIgnoreCase))
                {
                    options.Mcp = true;
                    continue;
                }

                if (arg.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("-h", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("/?", StringComparison.OrdinalIgnoreCase))
                {
                    options.ShowHelp = true;
                }
            }

            return options;
        }

        private static void PrintHelp()
        {
            Console.WriteLine("Scriptor CLI (.NET 10)");
            Console.WriteLine();
            Console.WriteLine("Usage:");
            Console.WriteLine("  dotnet run --project Scripts -- [options]");
            Console.WriteLine();
            Console.WriteLine("General:");
            Console.WriteLine("  --help | -h | /?                 Show this help output.");
            Console.WriteLine("  --scripts-root <path>            Override scripts root folder.");
            Console.WriteLine("  --gen-project | --generate-project");
            Console.WriteLine("                                   Generate debuggable script project/solution.");
            Console.WriteLine();
            Console.WriteLine("Discovery:");
            Console.WriteLine("  --list-routines                  List collections/routines and routine ids.");
            Console.WriteLine("  --list-playlists                 List playlists in playlists file.");
            Console.WriteLine("  --playlist-file <path>           Override playlists.json path.");
            Console.WriteLine();
            Console.WriteLine("Run routine:");
            Console.WriteLine("  --run-routine <name-or-id>       Run one routine by display name or routine id.");
            Console.WriteLine("  --params-file <path>             JSON object of parameter values.");
            Console.WriteLine("  --set <key=value>                Set one parameter (repeatable). Overrides --params-file.");
            Console.WriteLine("  --var <name=value>               Set a variable for this run (repeatable). Also works for playlists.");
            Console.WriteLine();
            Console.WriteLine("Run playlist:");
            Console.WriteLine("  --run-playlist <playlist-name>   Run one playlist by name.");
            Console.WriteLine("  --playlist-file <path>           Override playlists.json path.");
            Console.WriteLine();
            Console.WriteLine("MCP server:");
            Console.WriteLine("  --mcp                            Run as a Model Context Protocol server over stdio.");
            Console.WriteLine("                                   Each routine becomes a tool; playlists and reload are tools too.");
            Console.WriteLine("                                   Combine with --scripts-root and --playlist-file as needed.");
            Console.WriteLine("  --mcp-wait <seconds>             How long a tool call waits before it carries on in the background (50).");
            Console.WriteLine();
            Console.WriteLine("Examples:");
            Console.WriteLine("  dotnet run --project Scripts -- --list-routines");
            Console.WriteLine("  dotnet run --project Scripts -- --run-routine \"Hello to a Person\" --set \"Person Name=CI Runner\"");
            Console.WriteLine("  dotnet run --project Scripts -- --run-routine Scripts.Scripting.HelloWorldScripts.HelloWorlder --params-file .\\ci\\params.json");
            Console.WriteLine("  dotnet run --project Scripts -- --run-playlist \"Nightly Build Playlist\"");
            Console.WriteLine("  Scripts.exe --mcp --scripts-root D:\\Scripts\\User_Defined_Scripts");
        }

        private static void Logger_Error(string format, params object[] args)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine(args.Length == 0 ? format : string.Format(format, args));
            Console.ResetColor();
        }

        private static void Logger_Warning(string format, params object[] args)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine(args.Length == 0 ? format : string.Format(format, args));
            Console.ResetColor();
        }

        private static void Logger_Event(string format, params object[] args)
        {
            Console.WriteLine(args.Length == 0 ? format : string.Format(format, args));
        }

        private static bool TryReadSelection(int maxValue, out int index)
        {
            Console.Write("Enter Selection: ");
            if (int.TryParse(Console.ReadLine(), out var selection) && selection > 0 && selection <= maxValue)
            {
                index = selection - 1;
                return true;
            }

            index = -1;
            return false;
        }

        private static bool TryReadParameterValue(Type parameterType, string prompt, string? defaultValue, ScriptVariables variables, out object? value)
        {
            Console.Write(prompt);
            var input = Console.ReadLine();
            if (string.IsNullOrWhiteSpace(input))
            {
                input = defaultValue;
            }

            return ParameterValues.TryConvert(parameterType, variables.Expand(input), out value);
        }

        private sealed class CliOptions
        {
            public string? ScriptsRoot { get; set; }
            public string? RunPlaylist { get; set; }
            public string? PlaylistFile { get; set; }
            public string? RunRoutine { get; set; }
            public string? ParametersFile { get; set; }
            public Dictionary<string, string> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> Parameters { get; } = new(StringComparer.OrdinalIgnoreCase);
            public bool ListRoutines { get; set; }
            public bool ListPlaylists { get; set; }
            public bool Mcp { get; set; }
            public TimeSpan? McpWait { get; set; }
            public bool ShowHelp { get; set; }
        }
    }
}
