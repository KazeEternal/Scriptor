using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using GUI.ViewModel;
using Scripts.Scriptor;
using Scripts.Scriptor.Attributor;
using Scripts.Scriptor.Conductor;
using Scripts.Scriptor.Historator;

namespace GUI
{
    /// <summary>Running things, stopping them, and the list of runs.</summary>
    public sealed partial class MainWindow
    {
        private const uint MessageBeepInformation = 0x00000040;
        private const int ShownHistory = 200;

        private readonly List<RunView> _runs = new();
        private readonly ObservableCollection<RunView> _shownRuns = new();
        private readonly ConcurrentQueue<Logger.LogEntry> _pendingEntries = new();
        private readonly DispatcherTimer _runsTimer = new() { Interval = TimeSpan.FromMilliseconds(80) };
        private IReadOnlyList<RunRecord> _history = Array.Empty<RunRecord>();
        private FileSystemWatcher? _historyWatcher;
        private int _historyReads;

        private void InitializeRuns()
        {
            RunsList.ItemsSource = _shownRuns;
            RunsList.SelectionChanged += (_, _) => ShowRun(RunsList.SelectedItem as RunView);
            FailedOnlyBox.IsCheckedChanged += (_, _) => RefreshRuns();
            ClearRunsButton.Click += (_, _) => Do(() => ClearRunsAsync());
            CopyRunButton.Click += (_, _) => Do(() => CopyRunAsync());
            RunAgainButton.Click += (_, _) => Do(() => RunAgainAsync());
            StopRunButton.Click += (_, _) => StopRun(RunsList.SelectedItem as RunView);
            RunLines.KeyDown += async (_, e) =>
            {
                if (e.Key == Avalonia.Input.Key.C && e.KeyModifiers == Avalonia.Input.KeyModifiers.Control && RunLines.SelectedItems?.Count > 0)
                {
                    e.Handled = true;
                    var chosen = RunLines.SelectedItems.OfType<LogLine>().ToHashSet(ReferenceEqualityComparer.Instance);
                    await (Clipboard?.SetTextAsync(string.Join("\n", ((RunView)RunDetails.DataContext!).Lines.Where(chosen.Contains).Select(line => line.Text))) ?? Task.CompletedTask);
                }
            };
            RunButton.Click += (_, _) => Do(() => RunSelectedAsync());
            StopSelectedButton.Click += (_, _) => StopSelected();
            StopAllButton.Click += (_, _) => _runs.ForEach(StopRun);
            FavoriteButton.Click += (_, _) =>
            {
                if (_selectedNode?.Routine is { } routine)
                {
                    SetFavorite(routine, FavoriteButton.IsChecked == true);
                }
            };
            EditItemButton.Click += (_, _) => Do(() => _selectedNode?.Kind is ScriptNodeKind.Routine or ScriptNodeKind.Collection
                ? EditScriptAsync(_selectedNode.Collection!, _selectedNode.Routine)
                : _selectedNode?.Kind is ScriptNodeKind.Command or ScriptNodeKind.CommandsRoot
                ? ShowCommandEditorAsync(_selectedNode.Command)
                : ShowPlaylistEditorAsync(_selectedNode?.Playlist));
            _runsTimer.Tick += (_, _) => UpdateRuns();
            _runsTimer.Start();
        }

        // ---------------------------------------------------------------- running

        private async Task RunSelectedAsync()
        {
            if (_selectedNode is not { } node)
            {
                return;
            }

            if (node.Kind == ScriptNodeKind.Command)
            {
                await RunCommandAsync(node.Command!);
            }
            else if (node.Kind == ScriptNodeKind.Playlist)
            {
                await RunPlaylistAsync(node.Playlist!);
            }
            else if (_currentRoutine is { } routine)
            {
                // The form shows which value is wrong, right under it.
                if (_parameters.FirstOrDefault(parameter => parameter.HasError) is { } wrong)
                {
                    await Dialogs.ShowMessageAsync(this, $"Check {wrong.Name}", wrong.Error!);
                    return;
                }

                SaveCurrentValues();
                var values = _parameters.ToDictionary(parameter => parameter.Parameter, parameter => parameter.Value);
                if (routine.TryBindArguments(parameter => values[parameter], out var arguments, out _, _variables.GetValues())
                    && await ConfirmDestructiveAsync(new[] { routine }, DescribeArguments(routine, arguments)))
                {
                    await RunRoutineAsync(routine, arguments);
                }
            }
        }

        private async Task<ScriptExecutionResult> RunRoutineAsync(
            ScriptRoutineDescriptor routine,
            IReadOnlyList<object?> arguments,
            PlaylistDefinition? playlist = null,
            CancellationTokenSource? stop = null)
        {
            var run = new RunView
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = routine.Name,
                RoutineId = routine.Id,
                Playlist = playlist?.Name,
                Parameters = DescribeArguments(routine, arguments),
                Stop = stop ?? new CancellationTokenSource(),
            };
            AddRun(run, select: playlist == null);

            var result = await _runtime.ExecuteRoutineAsync(routine, arguments, run.Id, run.Stop.Token, playlist?.Name);
            FinishRun(run, result.Status, result.ErrorMessage == null ? null : Logger.Hide(result.ErrorMessage), result.Duration);
            if (result.Exception != null && !result.IsCanceled)
            {
                run.AddLine(new LogLine(Logger.Hide(result.Exception.ToString()), Logger.LogLevel.Error, DateTimeOffset.Now));
                FollowOutput(run);
            }

            if (playlist == null)
            {
                PlayCompletionChime();
            }

            return result;
        }

        private async Task RunPlaylistAsync(PlaylistDefinition playlist)
        {
            SaveCurrentValues();
            var destructive = playlist.Routines()
                .Select(item => item.RoutineId != null && _routinesById.TryGetValue(item.RoutineId, out var routine) ? routine : null)
                .OfType<ScriptRoutineDescriptor>()
                .Where(routine => _options.GetSafety(routine) == RoutineSafety.Destructive)
                .Distinct()
                .ToList();
            if (destructive.Count > 0 && !await ConfirmDestructiveAsync(destructive, new Dictionary<string, string>()))
            {
                return;
            }

            var run = new RunView { Id = Guid.NewGuid().ToString("N"), Name = playlist.Name, Source = "App", Stop = new CancellationTokenSource() };
            AddRun(run, select: true);
            var total = playlist.Routines().Count();
            var done = 0;
            run.Report("Playlist", 0, $"0 of {total} done", DateTimeOffset.Now);

            // The runner calls back from other threads.
            var result = await PlaylistRunner.RunAsync(
                playlist,
                _routinesById,
                (_, routine, arguments, _) => Dispatcher.UIThread.InvokeAsync(() => RunRoutineAsync(routine, arguments, playlist, run.Stop)),
                item => Dispatcher.UIThread.Post(() =>
                {
                    done++;
                    run.Report("Playlist", 100.0 * done / total, $"{done} of {total} done", DateTimeOffset.Now);
                    run.AddLine(new LogLine(
                        item.Status == RunStatus.Succeeded ? $"{item.Item.DisplayName}: succeeded" : $"{item.Item.DisplayName}: {item.Error}",
                        item.Status == RunStatus.Succeeded ? Logger.LogLevel.Event : item.Status == RunStatus.Failed ? Logger.LogLevel.Error : Logger.LogLevel.Warning,
                        DateTimeOffset.Now));
                }),
                run.Stop.Token,
                _variables);

            var failures = result.Items.Count(item => item.Status == RunStatus.Failed);
            FinishRun(run, result.Status, failures == 0 ? null : $"{failures} of {result.Items.Count} failed.", result.Duration);
            PlayCompletionChime();
        }

        private async Task<bool> ConfirmDestructiveAsync(IReadOnlyList<ScriptRoutineDescriptor> routines, IReadOnlyDictionary<string, string> values)
        {
            if (!routines.Any(routine => _options.GetSafety(routine) == RoutineSafety.Destructive))
            {
                return true;
            }

            return routines.Count == 1 && values.Count > 0
                ? await Dialogs.ConfirmAsync(this, $"Run {routines[0].Name}?", "This can erase or overwrite data. Check the values first:", "Run", danger: true, values.Select(pair => $"{pair.Key}: {pair.Value}"))
                : await Dialogs.ConfirmAsync(this, routines.Count == 1 ? $"Run {routines[0].Name}?" : "Run this playlist?", "This can erase or overwrite data.", "Run", danger: true, routines.Count == 1 ? null : routines.Select(routine => routine.Name));
        }

        private static Dictionary<string, string> DescribeArguments(ScriptRoutineDescriptor routine, IReadOnlyList<object?> arguments)
        {
            return routine.Parameters.Zip(arguments).ToDictionary(
                pair => pair.First.GetDisplayName(),
                pair => ParameterValues.Format(pair.Second) is { Length: > 0 } text ? pair.First.IsSecret() ? RunHistory.Redacted : Logger.Hide(text) : string.Empty);
        }

        private async Task RunAgainAsync()
        {
            if (RunsList.SelectedItem is not RunView { RoutineId: { } id } run)
            {
                return;
            }

            if (!_routinesById.TryGetValue(id, out var routine))
            {
                await Dialogs.ShowMessageAsync(this, $"{run.Name} is gone", "The scripts folder no longer has this routine.");
                return;
            }

            var hidden = run.Parameters.Where(pair => pair.Value.Contains(RunHistory.Redacted, StringComparison.Ordinal)).Select(pair => pair.Key).ToList();
            var known = run.Parameters.Where(pair => !pair.Value.Contains(RunHistory.Redacted, StringComparison.Ordinal)).ToDictionary(pair => pair.Key, pair => pair.Value);
            var valid = routine.TryBindArguments(parameter => known.TryGetValue(parameter.GetDisplayName(), out var value) ? value : null, out var arguments, out _, _variables.GetValues());
            if (hidden.Count == 0 && valid)
            {
                if (await ConfirmDestructiveAsync(new[] { routine }, DescribeArguments(routine, arguments)))
                {
                    await RunRoutineAsync(routine, arguments);
                }

                return;
            }

            // Passwords aren't kept, and a parameter may have changed since. Fill in the rest and leave it to the user.
            if (SelectRoutine(routine))
            {
                foreach (var name in hidden)
                {
                    known[name] = string.Empty;
                }

                ShowParameters(routine, null, known);
                _valuesChanged = false;
                await Dialogs.ShowMessageAsync(this, "Some values are needed", hidden.Count > 0
                    ? $"The other values are filled in. Enter {string.Join(" and ", hidden)}, then run it."
                    : "This routine has changed since that run. Check the values, then run it.");
            }
            else
            {
                await Dialogs.ShowMessageAsync(this, "Some values are needed", $"{run.Name} is hidden from the sidebar. Bring it back with More, Hidden and deleted, then fill in its values.");
            }
        }

        // ---------------------------------------------------------------- stopping

        private void StopRun(RunView? run)
        {
            if (run?.CanStop == true)
            {
                run.StopRequested = true;
                foreach (var other in _runs.Where(other => other.IsRunning && ReferenceEquals(other.Stop, run.Stop)))
                {
                    other.StopRequested = true;
                }

                var stop = run.Stop!;
                Task.Run(stop.Cancel); // handlers registered by a script can take a while
                UpdateStopButtons();
            }
        }

        private IEnumerable<RunView> RunningForSelection() => _runs.Where(run => run.IsRunning && _selectedNode != null &&
            (_selectedNode.Kind == ScriptNodeKind.Playlist ? run.RoutineId == null && run.Name == _selectedNode.Playlist!.Name : run.RoutineId != null && run.RoutineId == _currentRoutine?.Id));

        private void StopSelected() => RunningForSelection().ToList().ForEach(StopRun);

        private void UpdateStopButtons()
        {
            StopSelectedButton.IsVisible = RunningForSelection().Any();
            StopSelectedButton.IsEnabled = RunningForSelection().Any(run => run.CanStop);
            var running = _runs.Count(run => run.IsRunning && run.RoutineId != null);
            RunningText.Text = running == 0 ? string.Empty : $"{running} running";
            StopAllButton.IsVisible = _runs.Any(run => run.IsRunning);
            Title = running == 0 ? "Scriptor" : $"Scriptor ({running} running)";
            TitleText.Text = Title;
        }

        // ---------------------------------------------------------------- the list

        private void AddRun(RunView run, bool select)
        {
            _runs.Insert(0, run);
            RefreshRuns();
            if (select)
            {
                if (!_shownRuns.Contains(run))
                {
                    FailedOnlyBox.IsChecked = false;
                }

                RunsList.SelectedItem = run;
                RunsList.ScrollIntoView(run);
                BottomTabs.SelectedIndex = 0;
            }

            UpdateStopButtons();
        }

        private void FinishRun(RunView run, RunStatus status, string? error, TimeSpan duration)
        {
            DrainEntries();
            run.Duration = duration;
            run.Error = error;
            run.Status = status;
            UpdateStopButtons();
            if (FailedOnlyBox.IsChecked == true)
            {
                RefreshRuns();
            }
        }

        private void RefreshRuns()
        {
            var selected = (RunsList.SelectedItem as RunView)?.Id;
            var live = _runs.Select(run => run.Id).ToHashSet();
            var existing = _shownRuns.ToDictionary(run => run.Id);
            var all = _runs
                .Concat(_history.Where(record => !live.Contains(record.Id)).Take(ShownHistory).Select(record => existing.TryGetValue(record.Id, out var shown) ? shown : RunView.FromRecord(record)))
                .Where(run => FailedOnlyBox.IsChecked != true || run.IsBad)
                .OrderByDescending(run => run.StartedAt)
                .ToList();
            if (!all.SequenceEqual(_shownRuns))
            {
                _shownRuns.Clear();
                all.ForEach(_shownRuns.Add);
                RunsList.SelectedItem = all.FirstOrDefault(run => run.Id == selected);
            }

            NoRuns.IsVisible = all.Count == 0;
            NoRuns.Text = FailedOnlyBox.IsChecked == true
                ? "No failed runs."
                : "Runs appear here, with their output. That includes runs started from the command line and by AI assistants.";
        }

        private void Task_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (sender is Control { DataContext: ProgressChannelView channel } && RunDetails.DataContext is RunView run)
            {
                run.SelectTask(channel);
                FollowOutput(run);
            }
        }

        private void ShowRun(RunView? run)
        {
            RunDetails.IsVisible = run != null;
            RunDetails.DataContext = run;
            if (run == null)
            {
                return;
            }

            if (run.NeedsOutput)
            {
                run.NeedsOutput = false;
                if (_runtime.History.ReadDetails(run.Id) is { } details)
                {
                    foreach (var line in details)
                    {
                        run.Add(line);
                    }
                }
                else
                {
                    // Runs from before the details were kept have only text.
                    foreach (var line in (_runtime.History.ReadOutput(run.Id) ?? "The output of this run is no longer kept.").Split('\n'))
                    {
                        run.AddLine(LogLine.Parse(line));
                    }
                }
            }

            if (run.Lines.Count > 0)
            {
                Dispatcher.UIThread.Post(() => RunLines.ScrollIntoView(run.Lines.Count - 1), DispatcherPriority.Background);
            }
        }

        private async Task ClearRunsAsync()
        {
            if (await Dialogs.ConfirmAsync(this, "Clear finished runs?", "This deletes the history and saved output of every finished run, including those started by AI assistants and the command line.", "Clear", danger: true))
            {
                _runtime.History.Clear();
                _runs.RemoveAll(run => !run.IsRunning);
                _history = Array.Empty<RunRecord>();
                RefreshRuns();
                RebuildTree();
            }
        }

        private async Task CopyRunAsync()
        {
            if (RunsList.SelectedItem is RunView run && Clipboard != null)
            {
                await Clipboard.SetTextAsync(run.GetText());
                CopyRunButton.Content = "Copied";
                await Task.Delay(1500);
                CopyRunButton.Content = "Copy";
            }
        }

        // ---------------------------------------------------------------- history

        private void ConfigureHistoryWatcher()
        {
            _historyWatcher?.Dispose();
            var history = _runtime.History;
            Directory.CreateDirectory(history.Folder);
            _historyWatcher = new FileSystemWatcher(history.Folder, Path.GetFileName(history.FilePath)) { EnableRaisingEvents = true };
            _historyWatcher.Changed += (_, _) => ReadHistory();
            _historyWatcher.Created += (_, _) => ReadHistory();
            _historyWatcher.Renamed += (_, _) => ReadHistory();
            ReadHistory();
        }

        private void ReadHistory()
        {
            var history = _runtime.History;
            var read = Interlocked.Increment(ref _historyReads);
            Task.Run(async () =>
            {
                await Task.Delay(150); // several changes in a row need only one read
                if (read != Volatile.Read(ref _historyReads))
                {
                    return;
                }

                var records = history.Read();
                Dispatcher.UIThread.Post(() =>
                {
                    if (!ReferenceEquals(history, _runtime.History))
                    {
                        return;
                    }

                    var before = RecentIds(_history);
                    _history = records;
                    RefreshRuns();
                    if (!before.SequenceEqual(RecentIds(_history)) && string.IsNullOrEmpty(SearchBox.Text))
                    {
                        RebuildRecent();
                    }
                });
            });
        }

        private static List<string> RecentIds(IEnumerable<RunRecord> history) =>
            history.Where(record => record.Source == "App" && record.Playlist == null).Select(record => record.RoutineId).Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToList();

        private IEnumerable<(ScriptCollectionDescriptor Collection, ScriptRoutineDescriptor Routine)> RecentRoutines(IReadOnlyList<ScriptCollectionDescriptor> collections)
        {
            foreach (var id in RecentIds(_history))
            {
                foreach (var collection in collections)
                {
                    if (collection.Routines.FirstOrDefault(routine => string.Equals(routine.Id, id, StringComparison.OrdinalIgnoreCase)) is { } routine)
                    {
                        yield return (collection, routine);
                        break;
                    }
                }
            }
        }

        /// <summary>Changes only the Recent section, so a finishing run can't disturb a form that is being filled in.</summary>
        private void RebuildRecent()
        {
            var nodes = RecentRoutines(VisibleCollections())
                .Select(pair => RoutineNode(pair.Collection, pair.Routine, "recent")).ToList();
            var root = _treeNodes.FirstOrDefault(node => node.Kind == ScriptNodeKind.RecentRoot);
            var selectedKey = _selectedNode?.Key;
            _rebuildingTree = true;
            if (root == null && nodes.Count > 0)
            {
                root = new ScriptNode { Name = "Recent", Kind = ScriptNodeKind.RecentRoot };
                TrackExpansion(root, nameof(ScriptNodeKind.RecentRoot), string.Empty);
                _treeNodes.Insert(_treeNodes.Count(node => node.Kind == ScriptNodeKind.FavoritesRoot), root);
            }

            root?.Children.Clear();
            nodes.ForEach(node => root!.Children.Add(node));
            if (selectedKey != null && !ReferenceEquals(CollectionsTree.SelectedItem, _selectedNode))
            {
                CollectionsTree.SelectedItem = FindNode(_treeNodes, node => node.Key == selectedKey);
            }

            _rebuildingTree = false;
            if (WelcomeView.IsVisible)
            {
                ShowWelcome();
            }
        }

        // ---------------------------------------------------------------- live output

        private void Logger_EntryWritten(Logger.LogEntry entry) => _pendingEntries.Enqueue(entry);

        private void UpdateRuns()
        {
            DrainEntries();
            foreach (var run in _runs.Where(run => run.IsRunning))
            {
                run.Duration = DateTimeOffset.Now - run.StartedAt;
            }
        }

        /// <summary>Adds waiting output in one go, so a routine that writes thousands of lines doesn't freeze the window.</summary>
        private void DrainEntries()
        {
            var shown = RunDetails.DataContext as RunView;
            var follow = shown != null && IsAtEnd(shown);
            var added = false;
            for (var i = 0; i < 5000 && _pendingEntries.TryDequeue(out var entry); i++)
            {
                if (string.IsNullOrWhiteSpace(entry.ScopeKey) || _runs.FirstOrDefault(run => run.Id == entry.ScopeKey) is not { } run)
                {
                    AddMessage(entry.Message, entry.Level);
                }
                else
                {
                    var before = run.Lines.Count;
                    run.Add(new RunLine(entry.Timestamp, entry.Level, entry.Message, entry.IsProgress ? entry.ProgressKey ?? "progress" : entry.ProgressKey, entry.IsProgress ? entry.ProgressValue ?? 0 : null));
                    added |= ReferenceEquals(run, shown) && run.Lines.Count != before;
                }
            }

            if (added && follow)
            {
                RunLines.ScrollIntoView(shown!.Lines.Count - 1);
            }
        }

        private bool IsAtEnd(RunView run) => run.Lines.Count == 0 || RunLines.ContainerFromIndex(run.Lines.Count - 1) != null;

        private void FollowOutput(RunView run)
        {
            if (ReferenceEquals(RunDetails.DataContext, run) && run.Lines.Count > 0)
            {
                RunLines.ScrollIntoView(run.Lines.Count - 1);
            }
        }

        private void PlayCompletionChime()
        {
            if (OperatingSystem.IsWindows() && _settingsService.GetValue(ChimeSetting) != "off")
            {
                MessageBeep(MessageBeepInformation);
            }
        }

        [DllImport("user32.dll")]
        private static extern bool MessageBeep(uint type);
    }
}
