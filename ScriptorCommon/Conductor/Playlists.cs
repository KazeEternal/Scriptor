using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Scripts.Scriptor.Conductor
{
    public enum PlaylistItemType
    {
        Routine,
        ParallelGroup,
    }

    public sealed class PlaylistItemDefinition
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string DisplayName { get; set; } = string.Empty;
        public PlaylistItemType Type { get; set; } = PlaylistItemType.Routine;
        public string? RoutineId { get; set; }
        public Dictionary<string, string> ParameterValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<PlaylistItemDefinition> Children { get; set; } = new();
    }

    public sealed class PlaylistDefinition
    {
        public string Name { get; set; } = string.Empty;
        public DateTimeOffset? LastEditedAt { get; set; }

        /// <summary>Skip the remaining items once one fails. Playlists saved before this existed keep going, as they always did.</summary>
        public bool StopOnFailure { get; set; }

        public List<PlaylistItemDefinition> Items { get; set; } = new();
    }

    public static class PlaylistStore
    {
        public static string GetPath(string scriptsRoot) => Path.Combine(scriptsRoot, ".scriptor", "playlists.json");

        public static List<PlaylistDefinition> Load(string path)
        {
            var playlists = JsonFile.Read<List<PlaylistDefinition>>(path) ?? new List<PlaylistDefinition>();
            foreach (var item in playlists.SelectMany(playlist => playlist.Items))
            {
                Normalize(item);
            }

            return playlists;
        }

        public static void Save(string path, List<PlaylistDefinition> playlists) => JsonFile.Write(path, playlists);

        public static PlaylistDefinition? Find(IEnumerable<PlaylistDefinition> playlists, string name)
        {
            return playlists.FirstOrDefault(playlist => string.Equals(playlist.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Every routine item in the playlist, including those inside parallel groups.</summary>
        public static IEnumerable<PlaylistItemDefinition> Routines(this PlaylistDefinition playlist)
        {
            return playlist.Items.SelectMany(Flatten);
        }

        internal static IEnumerable<PlaylistItemDefinition> Flatten(PlaylistItemDefinition item)
        {
            return item.Type == PlaylistItemType.ParallelGroup ? item.Children.SelectMany(Flatten) : new[] { item };
        }

        private static void Normalize(PlaylistItemDefinition item)
        {
            // Deserializing replaces the case-insensitive dictionary with a case-sensitive one.
            item.ParameterValues = new Dictionary<string, string>(item.ParameterValues ?? new(), StringComparer.OrdinalIgnoreCase);
            item.Children ??= new();
            foreach (var child in item.Children)
            {
                Normalize(child);
            }
        }
    }

    public sealed record PlaylistItemResult(PlaylistItemDefinition Item, RunStatus Status, string? Error, TimeSpan Duration, string? RunId);

    public sealed record PlaylistRunResult(RunStatus Status, IReadOnlyList<PlaylistItemResult> Items, TimeSpan Duration);

    /// <summary>Runs a playlist the same way for the GUI, the CLI and the MCP server.</summary>
    public static class PlaylistRunner
    {
        /// <param name="execute">Runs one routine. The caller supplies it so it can show progress its own way.</param>
        /// <param name="onItemFinished">Called for every item, including ones that never started.</param>
        public static async Task<PlaylistRunResult> RunAsync(
            PlaylistDefinition playlist,
            IReadOnlyDictionary<string, ScriptRoutineDescriptor> routinesById,
            Func<PlaylistItemDefinition, ScriptRoutineDescriptor, IReadOnlyList<object?>, CancellationToken, Task<ScriptExecutionResult>> execute,
            Action<PlaylistItemResult>? onItemFinished = null,
            CancellationToken cancellationToken = default,
            VariableStore? variables = null)
        {
            var started = DateTimeOffset.Now;
            var results = new List<PlaylistItemResult>();
            var failed = false;

            foreach (var step in playlist.Items)
            {
                var items = PlaylistStore.Flatten(step).ToList();
                PlaylistItemResult[] stepResults;
                if (cancellationToken.IsCancellationRequested)
                {
                    stepResults = items.Select(item => new PlaylistItemResult(item, RunStatus.Canceled, "Stopped before it started.", TimeSpan.Zero, null)).ToArray();
                }
                else if (failed && playlist.StopOnFailure)
                {
                    stepResults = items.Select(item => new PlaylistItemResult(item, RunStatus.Skipped, "Skipped because an earlier item failed.", TimeSpan.Zero, null)).ToArray();
                }
                else
                {
                    results.AddRange(await Task.WhenAll(items.Select(RunAndReportAsync)).ConfigureAwait(false));
                    failed = results.Any(result => result.Status == RunStatus.Failed);
                    continue;
                }

                foreach (var result in stepResults)
                {
                    onItemFinished?.Invoke(result);
                }

                results.AddRange(stepResults);
            }

            var status = results.Any(result => result.Status == RunStatus.Canceled) ? RunStatus.Canceled
                : failed ? RunStatus.Failed
                : RunStatus.Succeeded;
            return new PlaylistRunResult(status, results, DateTimeOffset.Now - started);

            async Task<PlaylistItemResult> RunAndReportAsync(PlaylistItemDefinition item)
            {
                var result = await RunItemAsync(item).ConfigureAwait(false);
                onItemFinished?.Invoke(result);
                return result;
            }

            async Task<PlaylistItemResult> RunItemAsync(PlaylistItemDefinition item)
            {
                if (string.IsNullOrWhiteSpace(item.RoutineId) || !routinesById.TryGetValue(item.RoutineId, out var routine))
                {
                    return new PlaylistItemResult(item, RunStatus.Failed, $"Routine not found ({item.RoutineId ?? "no id"}).", TimeSpan.Zero, null);
                }

                if (!routine.TryBindArguments(
                        parameter => item.ParameterValues.TryGetValue(parameter.GetDisplayName(), out var text) ? text : null,
                        out var arguments,
                        out var errors,
                        variables?.GetValues()))
                {
                    return new PlaylistItemResult(item, RunStatus.Failed, string.Join(" ", errors), TimeSpan.Zero, null);
                }

                var result = await execute(item, routine, arguments, cancellationToken).ConfigureAwait(false);
                return new PlaylistItemResult(item, result.Status, result.ErrorMessage, result.Duration, result.ExecutionScopeId);
            }
        }
    }
}
