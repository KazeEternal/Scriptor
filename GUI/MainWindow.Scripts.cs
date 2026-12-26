using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using GUI.ViewModel;
using Scripts.Scriptor;
using Scripts.Scriptor.Conductor;

namespace GUI
{
    /// <summary>Grouping, hiding, deleting, writing and debugging scripts.</summary>
    public sealed partial class MainWindow
    {
        // ---------------------------------------------------------------- groups

        private IEnumerable<ScriptCollectionDescriptor> AllCollections => _runtime?.CurrentSnapshot?.Collections ?? Array.Empty<ScriptCollectionDescriptor>();

        private MenuItem CreateGroupMenu(ScriptCollectionDescriptor collection)
        {
            var current = _options.GetGroup(collection);
            var menu = new MenuItem { Header = "Group" };
            foreach (var name in AllCollections.Select(_options.GetGroup).OfType<string>().Distinct(StringComparer.CurrentCultureIgnoreCase).OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase))
            {
                menu.Items.Add(CreateChoice(name, string.Equals(name, current, StringComparison.CurrentCultureIgnoreCase), () => SetGroup(collection, name)));
            }

            menu.Items.Add(CreateChoice("None", current == null, () => SetGroup(collection, null)));
            menu.Items.Add(CreateMenuItem("New group...", () => Do(async () =>
            {
                if (await Dialogs.AskTextAsync(this, "New group", string.Empty, "Create") is { } name)
                {
                    SetGroup(collection, name);
                }
            })));
            return menu;
        }

        private void SetGroup(ScriptCollectionDescriptor collection, string? group)
        {
            if (group != null)
            {
                _expandedNodes.Add(GroupKey(group)); // so that the collection doesn't seem to vanish
            }

            SaveOptions(() => _options.SetGroup(collection, group));
        }

        private async Task RenameGroupAsync(string group)
        {
            if (await Dialogs.AskTextAsync(this, "Rename group", group, "Rename") is { } name && name != group)
            {
                MoveGroup(group, name);
            }
        }

        private void MoveGroup(string group, string? name)
        {
            if (name != null)
            {
                _expandedNodes.Add(GroupKey(name));
            }

            SaveOptions(() =>
            {
                foreach (var collection in AllCollections.Where(collection => string.Equals(_options.GetGroup(collection), group, StringComparison.CurrentCultureIgnoreCase)).ToList())
                {
                    _options.SetGroup(collection, name);
                }
            });
        }

        private static string GroupKey(string group) => new ScriptNode { Name = group, Kind = ScriptNodeKind.Group, Parent = group }.Key;

        // ---------------------------------------------------------------- hiding and deleting

        /// <summary>Without what was hidden. Playlists still find those, since they look routines up by id.</summary>
        private IReadOnlyList<ScriptCollectionDescriptor> VisibleCollections() => AllCollections
            .Where(collection => !_options.IsHiddenFromSidebar(RoutineOptions.GetCollectionKey(collection)))
            .Select(collection => collection.Routines.Any(routine => _options.IsHiddenFromSidebar(routine.Id))
                ? collection with { Routines = collection.Routines.Where(routine => !_options.IsHiddenFromSidebar(routine.Id)).ToList() }
                : collection)
            .Where(collection => collection.Routines.Count > 0)
            .ToList();

        private void HideFromSidebar(string key, string name)
        {
            SaveOptions(() => _options.SetHiddenFromSidebar(key, true));
            AddMessage($"Hid {name}. It still runs in playlists. Bring it back with More, Hidden and deleted.");
        }

        private async Task DeleteScriptAsync(ScriptCollectionDescriptor shown, ScriptRoutineDescriptor? routine = null)
        {
            // The sidebar's copy leaves out hidden routines, and those would be deleted too.
            var collection = AllCollections.FirstOrDefault(candidate => candidate.CollectionType == shown.CollectionType) ?? shown;
            var remover = new ScriptRemover(_runtime);
            var plan = await Task.Run(() => routine == null ? remover.PlanCollection(collection) : remover.PlanRoutine(collection, routine));
            if (plan.Problem != null)
            {
                await Dialogs.ShowMessageAsync(this, $"{plan.Name} can't be deleted", plan.Problem);
                return;
            }

            var ids = plan.Routines.Select(gone => gone.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var affected = _playlists.Where(playlist => playlist.Routines().Any(item => item.RoutineId != null && ids.Contains(item.RoutineId))).Select(playlist => playlist.Name).ToList();
            var file = System.IO.Path.GetRelativePath(_scriptsRoot, plan.FilePath);
            var message = (plan.NewContent == null ? $"This deletes the file {file}." : $"This removes its code from {file} and leaves the rest of the file.")
                + " You can bring it back with More, Hidden and deleted."
                + (affected.Count == 0 ? string.Empty : $" It is used in {(affected.Count == 1 ? "the playlist" : "these playlists")} {string.Join(", ", affected)}, which will fail at that step.");
            if (!await Dialogs.ConfirmAsync(this, $"Delete {plan.Name}?", message, "Delete", danger: true, routine == null ? plan.Routines.Select(gone => gone.Name) : null))
            {
                return;
            }

            await Task.Run(() => remover.Apply(plan));
            AddMessage($"Deleted {plan.Name}.");
            RefreshScripts();
        }

        private async Task ShowHiddenAsync()
        {
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var collection in AllCollections)
            {
                names[RoutineOptions.GetCollectionKey(collection)] = collection.Name;
                foreach (var routine in collection.Routines)
                {
                    names[routine.Id] = $"{routine.Name} ({collection.Name})";
                }
            }

            var remover = new ScriptRemover(_runtime);
            await new HiddenWindow(
                _options.HiddenFromSidebar.Where(names.ContainsKey).Select(key => (key, names[key])).OrderBy(pair => pair.Item2, StringComparer.CurrentCultureIgnoreCase).ToList(),
                remover.ListDeleted(),
                key => SaveOptions(() => _options.SetHiddenFromSidebar(key, false)),
                record =>
                {
                    var problem = remover.Restore(record);
                    if (problem == null)
                    {
                        AddMessage($"Restored {record.Name}.");
                        RefreshScripts();
                    }

                    return problem;
                }).ShowDialog(this);
        }

        // ---------------------------------------------------------------- Visual Studio

        private async Task NewScriptAsync()
        {
            if (await Dialogs.AskTextAsync(this, "New script", "My routines", "Create") is not { } name)
            {
                return;
            }

            var path = await Task.Run(() => ScriptProjectGenerator.CreateScript(_scriptsRoot, name));
            AddMessage($"Created {path}. It loads each time you save it.");
            RefreshScripts();
            await UseVisualStudioAsync(VisualStudio.Open, path, "1");
        }

        private async Task EditScriptAsync(ScriptCollectionDescriptor collection, ScriptRoutineDescriptor? routine = null)
        {
            var runtime = _runtime;
            if (await Task.Run(() => new ScriptRemover(runtime).Locate(collection, routine)) is not { } place)
            {
                await Dialogs.ShowMessageAsync(this, "The script wasn't found", $"No file in {_scriptsRoot} has {collection.Name}. It may have been changed since it was loaded.");
                return;
            }

            await UseVisualStudioAsync(VisualStudio.Open, place.Path, place.Line.ToString());
        }

        private Task OpenVisualStudioAsync() => UseVisualStudioAsync(VisualStudio.Show);

        private async Task AttachDebuggerAsync()
        {
            if (System.Diagnostics.Debugger.IsAttached)
            {
                AddMessage("A debugger is already attached. Breakpoints in your scripts stop when you run them here.");
                return;
            }

            if (!_runtime.CompileForDebugging)
            {
                _runtime.CompileForDebugging = true;
                RefreshScripts();
                AddMessage("Compiling scripts for debugging until Scriptor closes. Settings has a switch to keep it on.");
            }

            if (await UseVisualStudioAsync(VisualStudio.Attach, Environment.ProcessId.ToString()))
            {
                AddMessage("Visual Studio is attached. Set a breakpoint in a script, then run it here.");
            }
        }

        private async Task<bool> UseVisualStudioAsync(string action, params string[] arguments)
        {
            var runtime = _runtime;
            StatusText.Text = "Waiting for Visual Studio...";
            try
            {
                var solution = await Task.Run(() => ScriptProjectGenerator.EnsureVisualStudioProject(
                    runtime.ScriptsRoot,
                    runtime.CurrentSnapshot?.PackageDependencies ?? Array.Empty<ScriptPackageDependency>(),
                    typeof(Logger).Assembly.Location,
                    VisualStudio.ScriptorExecutable));
                var problem = await VisualStudio.RunAsync(action, solution, arguments);
                if (problem != null)
                {
                    AddMessage(problem, Logger.LogLevel.Error);
                    await Dialogs.ShowMessageAsync(this, action == VisualStudio.Attach ? "The debugger isn't attached" : "Visual Studio didn't open", problem);
                }

                return problem == null;
            }
            finally
            {
                UpdateStatus();
            }
        }
    }
}
