using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using GUI.ViewModel;
using Scripts.Scriptor;
using Scripts.Scriptor.Attributor;
using Scripts.Scriptor.Conductor;

namespace GUI
{
    /// <summary>Loading scripts, the sidebar, and what the page shows. The other parts are in the files beside this one.</summary>
    public sealed partial class MainWindow : Window
    {
        private const string ThemeSetting = "theme";
        private const string ChimeSetting = "chime";
        private const string DebugScriptsSetting = "debug-scripts";
        private const int MaxMessages = 2000;

        private readonly SettingsService _settingsService;
        private readonly VariableStore _variables = new();
        private readonly GlobalHotKey _quickCommandHotKey = new();
        private readonly ObservableCollection<ScriptNode> _treeNodes = new();
        private readonly ObservableCollection<LogLine> _messages = new();
        private readonly List<PlaylistDefinition> _playlists = new();
        private readonly List<CommandDefinition> _commands = new();
        private readonly HashSet<string> _expandedNodes = new() { nameof(ScriptNodeKind.FavoritesRoot), nameof(ScriptNodeKind.RecentRoot), nameof(ScriptNodeKind.CollectionsRoot), nameof(ScriptNodeKind.PlaylistsRoot) };
        private Dictionary<string, ScriptRoutineDescriptor> _routinesById = new(StringComparer.OrdinalIgnoreCase);
        private RoutineOptions _options = new();
        private ScriptRuntimeService _runtime = null!;
        private QuickCommandWindow? _quickCommandWindow;
        private ScriptNode? _selectedNode;
        private string _scriptsRoot;
        private bool _rebuildingTree;

        public MainWindow(bool startMinimized = false)
        {
            _settingsService = new SettingsService(SettingsService.GetDefaultSettingsPath());
            _scriptsRoot = Path.GetFullPath(ResolveScriptsRoot(_settingsService.Current));
            ApplyTheme();
            InitializeComponent();
            InitializeGlass();

            RestoreWindowState();
            if (startMinimized)
            {
                WindowState = WindowState.Minimized;
            }

            ReloadButton.Click += (_, _) => RefreshScripts();
            SettingsButton.Click += (_, _) => Do(() => ShowSettingsAsync());
            QuickCommandItem.Click += (_, _) => ShowQuickCommandWindow();
            NewPlaylistItem.Click += (_, _) => CreatePlaylist();
            EditPlaylistsItem.Click += (_, _) => Do(() => ShowPlaylistEditorAsync(_selectedNode?.Playlist));
            EditCommandsItem.Click += (_, _) => Do(() => ShowCommandEditorAsync());
            OpenFolderItem.Click += (_, _) => OpenScriptsFolder();
            NewScriptItem.Click += (_, _) => Do(NewScriptAsync);
            OpenVisualStudioItem.Click += (_, _) => Do(OpenVisualStudioAsync);
            AttachDebuggerItem.Click += (_, _) => Do(AttachDebuggerAsync);
            HiddenItem.Click += (_, _) => Do(ShowHiddenAsync);
            ShowErrorsButton.Click += (_, _) => BottomTabs.SelectedIndex = 1;
            SearchBox.TextChanged += (_, _) => RebuildTree();
            SearchBox.KeyDown += SearchBox_KeyDown;
            CollectionsTree.ItemsSource = _treeNodes;
            CollectionsTree.SelectionChanged += CollectionsTree_SelectionChanged;
            MessagesList.ItemsSource = _messages;
            InitializeRuns();
            InitializeParameters();

            // Handled before the focused control sees it, so F5 also works while typing a value.
            AddHandler(KeyDownEvent, MainWindow_KeyDown, RoutingStrategies.Tunnel);
            _settingsService.SettingsChanged += SettingsService_SettingsChanged;
            Logger.EntryWritten += Logger_EntryWritten;
            _commandsReloadTimer.Tick += CommandsReloadTimer_Tick;
            _quickCommandHotKey.Pressed += QuickCommandHotKey_Pressed;
            Opened += MainWindow_Opened;

            InitializeRuntime(_scriptsRoot);
        }

        // ---------------------------------------------------------------- scripts

        private void InitializeRuntime(string scriptsRoot)
        {
            var normalizedScriptsRoot = Path.GetFullPath(scriptsRoot);
            Directory.CreateDirectory(normalizedScriptsRoot);

            if (_runtime != null)
            {
                _runtime.ScriptsReloaded -= Runtime_ScriptsReloaded;
                _runtime.CompilationFailed -= Runtime_CompilationFailed;
                _runtime.Dispose();
            }

            _scriptsRoot = normalizedScriptsRoot;
            Logger.ConfigureFileLogging(_scriptsRoot);
            _options = RoutineOptions.Load(_scriptsRoot);
            _selectedNode = null;
            ShowWelcome();

            _runtime = new ScriptRuntimeService(_scriptsRoot, _variables) { CompileForDebugging = _settingsService.GetValue(DebugScriptsSetting) != "off" };
            _runtime.ScriptsReloaded += Runtime_ScriptsReloaded;
            _runtime.CompilationFailed += Runtime_CompilationFailed;
            _runtime.StartWatching();
            ConfigureCommandsWatcher();
            ConfigureHistoryWatcher();
            StatusText.Text = "Loading scripts...";
            RefreshScripts();
        }

        /// <summary>Compiles away from the UI thread: with many scripts it takes long enough to notice.</summary>
        private void RefreshScripts()
        {
            var runtime = _runtime;
            ReloadButton.IsEnabled = false;
            Task.Run(() =>
            {
                try
                {
                    runtime.ReloadScripts();
                }
                catch (ObjectDisposedException)
                {
                    // The scripts folder was changed while this was compiling.
                }
                catch (Exception exception)
                {
                    Logger.WriteLine(Logger.LogLevel.Error, "Reloading failed: {0}", exception);
                }
                finally
                {
                    Dispatcher.UIThread.Post(() => ReloadButton.IsEnabled = true);
                }
            });
        }

        private void Runtime_ScriptsReloaded(object? sender, ScriptRuntimeSnapshot snapshot)
        {
            // CompilationFailed comes first when only some files compiled, and its warning has to stay up.
            var complete = !_runtime.LastDiagnostics.Any(IsError);
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(sender, _runtime))
                {
                    return;
                }

                SaveCurrentValues(); // before the playlists they may belong to are read again
                _routinesById = snapshot.RoutinesById();
                _playlists.Clear();
                _playlists.AddRange(PlaylistStore.Load(PlaylistStore.GetPath(_scriptsRoot)));
                _commands.Clear();
                _commands.AddRange(LoadCommands());
                RebuildTree();
                _ = CacheCommandIconsAsync();
                UpdateStatus();
                if (complete)
                {
                    CompilationWarningBanner.IsVisible = false;
                }

                AddMessage($"Loaded {Count(_routinesById.Count, "routine")} from {Count(snapshot.Collections.Count, "collection")}.");
            });
        }

        private void Runtime_CompilationFailed(object? sender, IReadOnlyList<ScriptCompilationDiagnostic> diagnostics)
        {
            Dispatcher.UIThread.Post(() =>
            {
                var excluded = diagnostics
                    .Where(d => d.Id == "SCRIPT_EXCLUDED" && !string.IsNullOrWhiteSpace(d.FilePath))
                    .Select(d => Path.GetFileName(d.FilePath!))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var names = string.Join(", ", excluded.Take(3)) + (excluded.Count > 3 ? $" and {excluded.Count - 3} more" : string.Empty);
                CompilationWarningBannerText.Text = excluded.Count > 0
                    ? $"{names} didn't compile, so {(excluded.Count == 1 ? "its" : "their")} routines are missing. Everything else loaded."
                    : diagnostics.Any(d => d.Id == "SCRIPT0001")
                        ? "There are no scripts in this folder yet."
                        : "The scripts didn't compile. The routines loaded before are still here.";
                CompilationWarningBanner.IsVisible = true;
                UpdateStatus();

                foreach (var diagnostic in diagnostics.Where(d => d.Id != "SCRIPT_EXCLUDED" && (IsError(d) || d.Severity == "Warning")))
                {
                    var place = string.IsNullOrWhiteSpace(diagnostic.FilePath) ? string.Empty : $"{Path.GetFileName(diagnostic.FilePath)}, line {diagnostic.Line}: ";
                    AddMessage($"{place}{diagnostic.Message} ({diagnostic.Id})", IsError(diagnostic) ? Logger.LogLevel.Error : Logger.LogLevel.Warning);
                }
            });
        }

        private static bool IsError(ScriptCompilationDiagnostic diagnostic) =>
            string.Equals(diagnostic.Severity, "Error", StringComparison.OrdinalIgnoreCase);

        private void OpenScriptsFolder()
        {
            try
            {
                Process.Start(new ProcessStartInfo(_scriptsRoot) { UseShellExecute = true });
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                AddMessage($"Couldn't open {_scriptsRoot}: {exception.Message}", Logger.LogLevel.Error);
            }
        }

        private void SettingsService_SettingsChanged(object? sender, AppSettings settings)
        {
            Dispatcher.UIThread.Post(() =>
            {
                var resolvedRoot = ResolveScriptsRoot(settings);
                var normalized = Path.GetFullPath(resolvedRoot);
                if (string.Equals(_scriptsRoot, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                InitializeRuntime(normalized);
                AddMessage($"Updated scripts path to: {normalized}");
            });
        }

        private static string ResolveScriptsRoot(AppSettings settings)
        {
            var configuredPath = settings.ScriptsRoot;
            if (!string.IsNullOrWhiteSpace(configuredPath))
            {
                return configuredPath;
            }

            var outputScripts = Path.Combine(AppContext.BaseDirectory, "Scripts");

            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (var i = 0; i < 8 && dir != null; i++)
            {
                var candidate = Path.Combine(dir.FullName, "User_Defined_Scripts");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }

                dir = dir.Parent;
            }

            return outputScripts;
        }

        private void SaveWindowState()
        {
            try
            {
                var state = new WindowSessionState
                {
                    WindowState = WindowState.ToString(),
                    Width = Bounds.Width,
                    Height = Bounds.Height,
                    Expanded = _expandedNodes.ToList(),
                    Collapsed = new[] { nameof(ScriptNodeKind.FavoritesRoot), nameof(ScriptNodeKind.RecentRoot), nameof(ScriptNodeKind.CollectionsRoot), nameof(ScriptNodeKind.PlaylistsRoot) }.Except(_expandedNodes).ToList(),
                };

                if (WindowState == WindowState.Normal)
                {
                    state.X = Position.X;
                    state.Y = Position.Y;
                }

                var path = GetWindowStatePath();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(path, json);
            }
            catch
            {
            }
        }

        private void ApplyScriptsPathSetting(string selectedScriptsPath)
        {
            if (string.IsNullOrWhiteSpace(selectedScriptsPath))
            {
                return;
            }

            var normalized = Path.GetFullPath(selectedScriptsPath);
            if (string.Equals(_scriptsRoot, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _settingsService.ScriptsRoot = normalized;
        }

        // ---------------------------------------------------------------- sidebar

        private void RebuildTree(string? selectKey = null)
        {
            var filter = SearchBox.Text?.Trim() ?? string.Empty;
            var wanted = selectKey ?? _selectedNode?.Key;
            var collections = VisibleCollections();

            _rebuildingTree = true;
            _treeNodes.Clear();
            var favorites = collections.SelectMany(c => c.Routines.Where(_options.IsFavorite).Select(r => (c, r))).OrderBy(p => p.r.Name, StringComparer.CurrentCultureIgnoreCase);
            AddRoot(ScriptNodeKind.FavoritesRoot, "Favorites", favorites.Select(p => RoutineNode(p.c, p.r, "favorites")), filter, showEmpty: false);
            if (filter.Length == 0)
            {
                AddRoot(ScriptNodeKind.RecentRoot, "Recent", RecentRoutines(collections).Select(p => RoutineNode(p.Collection, p.Routine, "recent")), filter, showEmpty: false);
            }

            AddRoot(ScriptNodeKind.PlaylistsRoot, "Playlists", _playlists.Select(PlaylistNode), filter);
            AddRoot(ScriptNodeKind.CommandsRoot, "Commands", _commands.Select(CommandNode), filter);

            // Last, because it is by far the longest.
            AddRoot(ScriptNodeKind.CollectionsRoot, "Collections", GroupNodes(collections), filter);

            NoMatches.IsVisible = filter.Length > 0 && _treeNodes.Count == 0;
            NoMatches.Text = $"Nothing matches \"{filter}\".";
            var selected = wanted == null ? null : FindNode(_treeNodes, node => node.Key == wanted);
            CollectionsTree.SelectedItem = selected;
            _rebuildingTree = false;

            if (selected != null)
            {
                // After a reload the node points at newly compiled code, so show it again.
                ShowNode(selected);
            }
            else if (filter.Length == 0 && _selectedNode != null)
            {
                _selectedNode = null;
                ShowWelcome();
            }
            else if (_selectedNode == null)
            {
                ShowWelcome();
            }
        }

        private void RefreshTree(string? selectPlaylistName = null, string? selectPlaylistItemId = null)
        {
            var playlist = _playlists.FirstOrDefault(p => string.Equals(p.Name, selectPlaylistName, StringComparison.OrdinalIgnoreCase));
            var item = playlist?.Items.SelectMany(i => i.Children.Prepend(i)).FirstOrDefault(i => i.Id == selectPlaylistItemId);
            if (playlist != null)
            {
                _expandedNodes.Add(PlaylistNode(playlist).Key);
            }

            RebuildTree(item != null ? PlaylistItemNode(playlist!, item).Key : playlist != null ? PlaylistNode(playlist).Key : null);
        }

        private void AddRoot(ScriptNodeKind kind, string name, IEnumerable<ScriptNode> children, string filter, bool showEmpty = true)
        {
            var root = new ScriptNode { Name = name, Kind = kind };
            foreach (var child in children)
            {
                if (filter.Length == 0 || Filter(child, filter))
                {
                    root.Children.Add(child);
                }
            }

            if (root.Children.Count == 0 && (filter.Length > 0 || !showEmpty))
            {
                return;
            }

            TrackExpansion(root, kind.ToString(), filter);
            _treeNodes.Add(root);
        }

        private void TrackExpansion(ScriptNode node, string key, string filter)
        {
            node.IsExpanded = filter.Length > 0 || _expandedNodes.Contains(key);
            if (filter.Length == 0)
            {
                node.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(ScriptNode.IsExpanded) && !_rebuildingTree)
                    {
                        _ = node.IsExpanded ? _expandedNodes.Add(key) : _expandedNodes.Remove(key);
                    }
                };
            }

            foreach (var child in node.Children.Where(child => child.Children.Count > 0))
            {
                TrackExpansion(child, child.Key, filter);
            }
        }

        /// <summary>Keeps a node when it matches, or when something in it does. Every word has to match.</summary>
        private static bool Filter(ScriptNode node, string filter)
        {
            var words = filter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (MatchesName(node, filter))
            {
                return true;
            }

            foreach (var child in node.Children.Where(child => !Filter(child, filter)).ToList())
            {
                node.Children.Remove(child);
            }

            return node.Children.Count > 0
                || node.Kind is ScriptNodeKind.Routine or ScriptNodeKind.Command
                    && words.All(word => (node.Name + " " + node.Description).Contains(word, StringComparison.CurrentCultureIgnoreCase));
        }

        private static ScriptNode? FindNode(IEnumerable<ScriptNode> nodes, Func<ScriptNode, bool> predicate)
        {
            foreach (var node in nodes)
            {
                if (predicate(node))
                {
                    return node;
                }

                if (FindNode(node.Children, predicate) is { } child)
                {
                    return child;
                }
            }

            return null;
        }

        private Geometry? FindIcon(string name) => this.TryFindResource(name, out var icon) ? icon as Geometry : null;

        private ScriptNode RoutineNode(ScriptCollectionDescriptor collection, ScriptRoutineDescriptor routine, string parent = "") => new()
        {
            Name = routine.Name,
            Description = routine.Description ?? string.Empty,
            Kind = ScriptNodeKind.Routine,
            Collection = collection,
            Routine = routine,
            Parent = parent,
            IsDestructive = _options.GetSafety(routine) == RoutineSafety.Destructive,
        };

        private ScriptNode CollectionNode(ScriptCollectionDescriptor collection)
        {
            var node = new ScriptNode
            {
                Name = collection.Name,
                Description = collection.Description ?? string.Empty,
                Kind = ScriptNodeKind.Collection,
                Collection = collection,
                Icon = FindIcon("PageIcon"),
                Count = collection.Routines.Count.ToString(),
            };
            foreach (var routine in collection.Routines)
            {
                node.Children.Add(RoutineNode(collection, routine));
            }

            return node;
        }

        /// <summary>Groups first, then the collections that aren't in one.</summary>
        private IEnumerable<ScriptNode> GroupNodes(IEnumerable<ScriptCollectionDescriptor> collections)
        {
            var sorted = collections.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            foreach (var group in sorted.Where(c => _options.GetGroup(c) != null).GroupBy(c => _options.GetGroup(c)!, StringComparer.CurrentCultureIgnoreCase).OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
            {
                var node = new ScriptNode
                {
                    Name = group.Key,
                    Kind = ScriptNodeKind.Group,
                    Parent = group.Key,
                    Icon = FindIcon("GroupIcon"),
                    Count = group.Sum(c => c.Routines.Count).ToString(),
                };
                foreach (var collection in group)
                {
                    node.Children.Add(CollectionNode(collection));
                }

                yield return node;
            }

            foreach (var collection in sorted.Where(c => _options.GetGroup(c) == null))
            {
                yield return CollectionNode(collection);
            }
        }

        private ScriptNode PlaylistNode(PlaylistDefinition playlist)
        {
            var node = new ScriptNode
            {
                Name = playlist.Name,
                Kind = ScriptNodeKind.Playlist,
                Playlist = playlist,
                Icon = FindIcon("PlaylistIcon"),
                Count = playlist.Routines().Count().ToString(),
            };
            foreach (var item in playlist.Items)
            {
                node.Children.Add(PlaylistItemNode(playlist, item));
            }

            return node;
        }

        private ScriptNode PlaylistItemNode(PlaylistDefinition playlist, PlaylistItemDefinition item)
        {
            var routine = item.RoutineId != null && _routinesById.TryGetValue(item.RoutineId, out var found) ? found : null;
            var group = item.Type == PlaylistItemType.ParallelGroup;
            var node = new ScriptNode
            {
                Name = group && string.IsNullOrWhiteSpace(item.DisplayName) ? "Together" : routine?.Name ?? item.DisplayName,
                Description = group ? "These run at the same time." : routine?.Description ?? "This routine is no longer in the scripts folder.",
                Kind = group ? ScriptNodeKind.PlaylistParallelGroup : ScriptNodeKind.PlaylistRoutine,
                Playlist = playlist,
                PlaylistItem = item,
                Routine = routine,
                Icon = group ? FindIcon("ParallelIcon") : routine == null ? FindIcon("CrossIcon") : null,
                IsDestructive = routine != null && _options.GetSafety(routine) == RoutineSafety.Destructive,
            };
            foreach (var child in item.Children)
            {
                node.Children.Add(PlaylistItemNode(playlist, child));
            }

            return node;
        }

        private ScriptNode CommandNode(CommandDefinition command)
        {
            var node = new ScriptNode
            {
                Name = command.Name,
                Description = command.Description,
                Kind = ScriptNodeKind.Command,
                Command = command,
                Icon = FindIcon("CommandIcon"),
            };
            if (ResolveCommandIconPath(command) is { } path)
            {
                node.SetPicture(LoadCommandIcon(path));
            }

            return node;
        }

        private void CollectionsTree_SelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (!_rebuildingTree && CollectionsTree.SelectedItem is ScriptNode node)
            {
                ShowNode(node);
            }
        }

        private void SearchBox_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                SearchBox.Text = string.Empty;
                e.Handled = true;
            }
            else if (e.Key is Key.Enter or Key.Down
                && (FindNode(_treeNodes, node => IsRunnable(node) && MatchesName(node, SearchBox.Text ?? string.Empty))
                    ?? FindNode(_treeNodes, node => node.Kind is ScriptNodeKind.Routine or ScriptNodeKind.Command)) is { } first)
            {
                CollectionsTree.SelectedItem = first;
                CollectionsTree.Focus();
                e.Handled = true;
            }
        }

        private static bool IsRunnable(ScriptNode node) => node.Kind is ScriptNodeKind.Routine or ScriptNodeKind.Playlist or ScriptNodeKind.Command;

        /// <summary>A playlist is also listed when only a routine in it matches; Enter must not pick that one.</summary>
        private static bool MatchesName(ScriptNode node, string filter) =>
            filter.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word => node.Name.Contains(word, StringComparison.CurrentCultureIgnoreCase));

        private async void TreeItem_DoubleTapped(object? sender, TappedEventArgs e)
        {
            if (e.Source is Control { DataContext: ScriptNode { Kind: ScriptNodeKind.Command, Command: { } command } })
            {
                e.Handled = true;
                await RunCommandAsync(command);
            }
        }

        private ContextMenu? CreateTreeContextMenu(ScriptNode node)
        {
            var menu = new ContextMenu();
            switch (node.Kind)
            {
                case ScriptNodeKind.Routine when node.Routine is { } routine:
                    menu.Items.Add(CreateMenuItem("Run", () => Do(() => RunSelectedAsync())));
                    menu.Items.Add(CreateMenuItem(_options.IsFavorite(routine) ? "Remove from favorites" : "Add to favorites", () => SetFavorite(routine, !_options.IsFavorite(routine))));
                    menu.Items.Add(new Separator());

                    var addToPlaylist = new MenuItem { Header = "Add to playlist" };
                    foreach (var playlist in _playlists.OrderByDescending(p => p.LastEditedAt ?? DateTimeOffset.MinValue).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        addToPlaylist.Items.Add(CreateMenuItem(playlist.Name, () => AddRoutineToPlaylist(routine, playlist)));
                    }

                    addToPlaylist.Items.Add(CreateMenuItem("New playlist...", () => Do(() => AddRoutineToNewPlaylistAsync(routine))));
                    menu.Items.Add(addToPlaylist);

                    var safety = new MenuItem { Header = "What it does" };
                    foreach (var (value, label) in SafetyLabels)
                    {
                        safety.Items.Add(CreateChoice(label, _options.GetSafety(routine) == value, () => SaveOptions(() => _options.SetSafety(routine, value))));
                    }

                    menu.Items.Add(safety);
                    menu.Items.Add(CreateMenuItem("Edit script", () => Do(() => EditScriptAsync(node.Collection!, routine))));
                    menu.Items.Add(new Separator());
                    AddAccessItem(menu, routine.Id, node.Collection != null && _options.IsHiddenFromMcp(node.Collection, routine), routine.HiddenFromMcp || (node.Collection != null && _options.IsHiddenFromMcp(node.Collection)));
                    menu.Items.Add(CreateMenuItem("Hide from sidebar", () => HideFromSidebar(routine.Id, routine.Name)));
                    menu.Items.Add(CreateMenuItem("Delete...", () => Do(() => DeleteScriptAsync(node.Collection!, routine))));
                    return menu;

                case ScriptNodeKind.Collection when node.Collection is { } collection:
                    menu.Items.Add(CreateMenuItem("Edit script", () => Do(() => EditScriptAsync(collection))));
                    menu.Items.Add(CreateGroupMenu(collection));
                    menu.Items.Add(new Separator());
                    AddAccessItem(menu, RoutineOptions.GetCollectionKey(collection), _options.IsHiddenFromMcp(collection), false);
                    menu.Items.Add(CreateMenuItem("Hide from sidebar", () => HideFromSidebar(RoutineOptions.GetCollectionKey(collection), collection.Name)));
                    menu.Items.Add(CreateMenuItem("Delete...", () => Do(() => DeleteScriptAsync(collection))));
                    return menu;

                case ScriptNodeKind.Group:
                    menu.Items.Add(CreateMenuItem("Rename", () => Do(() => RenameGroupAsync(node.Name))));
                    menu.Items.Add(CreateMenuItem("Ungroup", () => MoveGroup(node.Name, null)));
                    return menu;

                case ScriptNodeKind.CollectionsRoot:
                    menu.Items.Add(CreateMenuItem("New script", () => Do(NewScriptAsync)));
                    menu.Items.Add(CreateMenuItem("Hidden and deleted", () => Do(ShowHiddenAsync)));
                    return menu;

                case ScriptNodeKind.Playlist when node.Playlist is { } playlist:
                    menu.Items.Add(CreateMenuItem("Run", () => Do(() => RunSelectedAsync())));
                    menu.Items.Add(CreateMenuItem("Edit", () => Do(() => ShowPlaylistEditorAsync(playlist))));
                    menu.Items.Add(CreateMenuItem("Rename", () => Do(() => RenamePlaylistAsync(playlist))));
                    menu.Items.Add(CreateMenuItem("Delete", () => Do(() => RemovePlaylistAsync(playlist))));
                    return menu;

                case ScriptNodeKind.PlaylistRoutine or ScriptNodeKind.PlaylistParallelGroup when node.Playlist != null && node.PlaylistItem != null:
                    menu.Items.Add(CreateMenuItem("Remove from playlist", () => RemovePlaylistItem(node.Playlist, node.PlaylistItem)));
                    return menu;

                case ScriptNodeKind.PlaylistsRoot:
                    menu.Items.Add(CreateMenuItem("New playlist", CreatePlaylist));
                    menu.Items.Add(CreateMenuItem("Edit playlists", () => Do(() => ShowPlaylistEditorAsync(null))));
                    return menu;

                case ScriptNodeKind.Command when node.Command is { } command:
                    menu.Items.Add(CreateMenuItem("Run", () => Do(() => RunCommandAsync(command))));
                    menu.Items.Add(CreateMenuItem("Edit", () => Do(() => ShowCommandEditorAsync(command))));
                    return menu;

                case ScriptNodeKind.CommandsRoot:
                    menu.Items.Add(CreateMenuItem("Edit commands", () => Do(() => ShowCommandEditorAsync())));
                    return menu;

                default:
                    return null;
            }
        }

        private static readonly (RoutineSafety Value, string Label)[] SafetyLabels =
        {
            (RoutineSafety.ReadOnly, "Only looks, changes nothing"),
            (RoutineSafety.Normal, "Changes things"),
            (RoutineSafety.Destructive, "Can destroy data: ask before running"),
            (RoutineSafety.Unspecified, "As the script says"),
        };

        private void AddAccessItem(ContextMenu menu, string key, bool hidden, bool fixedElsewhere)
        {
            var item = CreateChoice("Hide from AI assistants", hidden, () => SaveOptions(() => _options.SetHiddenFromMcp(key, !hidden)));
            item.IsEnabled = !fixedElsewhere;
            menu.Items.Add(item);
        }

        private static MenuItem CreateMenuItem(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            return item;
        }

        private static MenuItem CreateChoice(string header, bool isChecked, Action action)
        {
            var item = CreateMenuItem(header, action);
            item.ToggleType = MenuItemToggleType.CheckBox;
            item.IsChecked = isChecked;
            return item;
        }

        private void SetFavorite(ScriptRoutineDescriptor routine, bool value) => SaveOptions(() => _options.SetFavorite(routine, value));

        private void SaveOptions(Action change)
        {
            change();
            _options.Save(_scriptsRoot);
            RebuildTree();
        }

        // ---------------------------------------------------------------- the page

        private void ShowNode(ScriptNode node)
        {
            SaveCurrentValues();
            _selectedNode = node;
            var routine = node.Kind is ScriptNodeKind.Routine or ScriptNodeKind.PlaylistRoutine ? node.Routine : null;
            var runnable = routine != null || node.Kind is ScriptNodeKind.Playlist or ScriptNodeKind.Command;
            WelcomeView.IsVisible = false;
            DetailsView.IsVisible = true;
            ItemTitle.Text = node.Name;
            ItemContext.Text = node.Kind switch
            {
                ScriptNodeKind.Routine => node.Collection?.Name,
                ScriptNodeKind.PlaylistRoutine => $"In the playlist {node.Playlist?.Name}. Changes here apply only to this playlist.",
                ScriptNodeKind.PlaylistParallelGroup => $"In the playlist {node.Playlist?.Name}",
                ScriptNodeKind.Playlist => Count(node.Playlist!.Routines().Count(), "routine") + (node.Playlist!.StopOnFailure ? ", stops at the first failure" : ", keeps going after a failure"),
                ScriptNodeKind.Command => node.Command!.Type == CommandType.Url ? "Opens a web page" : "Starts a program",
                ScriptNodeKind.Collection => Count(node.Collection!.Routines.Count, "routine"),
                ScriptNodeKind.Group => $"{Count(node.Children.Count, "collection")}, {Count(node.Children.Sum(child => child.Children.Count), "routine")}",
                _ => null,
            };
            ItemContext.IsVisible = !string.IsNullOrEmpty(ItemContext.Text);
            ItemDescription.Text = node.Kind == ScriptNodeKind.Command
                ? $"{node.Description}\n{node.Command!.Target} {node.Command.Arguments}".Trim()
                : node.Kind switch
                {
                    ScriptNodeKind.Playlist when node.Playlist!.Items.Count == 0 => "It's empty. Press Edit to add routines, or right-click a routine in the sidebar.",
                    ScriptNodeKind.FavoritesRoot => "Routines you starred.",
                    ScriptNodeKind.RecentRoot => "The routines you ran last.",
                    ScriptNodeKind.CollectionsRoot => $"Every routine in {_scriptsRoot}, grouped as in the scripts.",
                    ScriptNodeKind.PlaylistsRoot => "Several routines run with one press, in order or at the same time.",
                    ScriptNodeKind.CommandsRoot => "Shortcuts to web pages and programs. They also work from quick commands.",
                    _ => node.Description,
                };
            ItemDescription.IsVisible = !string.IsNullOrWhiteSpace(ItemDescription.Text);

            RunButton.IsVisible = runnable && node.Playlist?.Items.Count != 0;
            var verb = node.Kind == ScriptNodeKind.Command ? "Open" : "Run";
            ToolTip.SetTip(RunButton, verb + " (F5)");
            Avalonia.Automation.AutomationProperties.SetName(RunButton, verb);
            FavoriteButton.IsVisible = node.Kind == ScriptNodeKind.Routine;
            FavoriteButton.IsChecked = routine != null && _options.IsFavorite(routine);
            EditItemButton.IsVisible = node.Kind is ScriptNodeKind.Playlist or ScriptNodeKind.Command or ScriptNodeKind.PlaylistsRoot or ScriptNodeKind.CommandsRoot
                or ScriptNodeKind.Routine or ScriptNodeKind.Collection;
            EditItemButton.Content = node.Collection != null ? "Edit script" : "Edit";
            ShowParameters(routine, node.PlaylistItem);
            UpdateStopButtons();
        }

        private void ShowWelcome()
        {
            SaveCurrentValues();
            ShowParameters(null, null);
            DetailsView.IsVisible = false;
            WelcomeView.IsVisible = true;
            WelcomeText.Text = _routinesById.Count == 0
                ? $"Put .cs files with your routines in {_scriptsRoot}. They load as soon as they are saved."
                : OperatingSystem.IsWindows()
                    ? "Pick a routine, playlist or command on the left, or press Ctrl+F to search. Windows+Alt+S opens quick commands from anywhere."
                    : "Pick a routine, playlist or command on the left, or press Ctrl+F to search.";
            WelcomeRecent.Children.Clear();
            foreach (var (_, routine) in RecentRoutines(VisibleCollections()))
            {
                var button = new Button { Content = routine.Name, Margin = new Thickness(0, 3) };
                button.Classes.Add("link");
                button.Click += (_, _) => SelectRoutine(routine);
                WelcomeRecent.Children.Add(button);
            }
        }

        private bool SelectRoutine(ScriptRoutineDescriptor routine)
        {
            SearchBox.Text = string.Empty;
            var node = FindNode(_treeNodes, candidate => candidate.Kind == ScriptNodeKind.Routine && candidate.Routine?.Id == routine.Id);
            if (node == null)
            {
                return false;
            }

            CollectionsTree.SelectedItem = node;
            ShowNode(node);
            return true;
        }

        // ---------------------------------------------------------------- window

        private void MainWindow_KeyDown(object? sender, KeyEventArgs e)
        {
            var control = e.KeyModifiers == KeyModifiers.Control;
            if (e.Key == Key.F5 && e.KeyModifiers == KeyModifiers.Shift)
            {
                StopSelected();
            }
            else if (e.Key == Key.F5 && e.KeyModifiers == KeyModifiers.None)
            {
                Do(RunSelectedAsync);
            }
            else if (control && e.Key == Key.F)
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
            }
            else if (control && e.Key == Key.R)
            {
                RefreshScripts();
            }
            else if (control && e.Key == Key.OemComma)
            {
                Do(ShowSettingsAsync);
            }
            else
            {
                return;
            }

            e.Handled = true;
        }

        private async Task ShowSettingsAsync()
        {
            var collections = _runtime.CurrentSnapshot?.Collections ?? Array.Empty<ScriptCollectionDescriptor>();
            var window = new SettingsWindow(_scriptsRoot, _settingsService.GetValue(ThemeSetting) ?? "Dark", _settingsService.GetValue(ChimeSetting) != "off", OpacityPercent, _options, collections, _variables.Load(), _runtime.CompileForDebugging);
            if (!await window.ShowDialog<bool>(this))
            {
                return;
            }

            _settingsService.SetValue(ThemeSetting, window.SelectedTheme);
            _settingsService.SetValue(ChimeSetting, window.Chime ? "on" : "off");
            _settingsService.SetValue(OpacitySetting, window.WindowOpacity.ToString(System.Globalization.CultureInfo.InvariantCulture));
            ApplyTheme();
            ApplyGlass();
            SaveOptions(() => window.ApplyTo(_options));
            _variables.Save(window.Variables);
            _parameters.ForEach(parameter => parameter.Refresh());
            _settingsService.SetValue(DebugScriptsSetting, window.CompileForDebugging ? "on" : "off");
            if (_runtime.CompileForDebugging != window.CompileForDebugging)
            {
                _runtime.CompileForDebugging = window.CompileForDebugging;
                RefreshScripts();
            }

            ApplyScriptsPathSetting(window.ScriptsPath);
        }

        private void ApplyTheme()
        {
            Application.Current!.RequestedThemeVariant = _settingsService.GetValue(ThemeSetting) switch
            {
                "Light" => ThemeVariant.Light,
                "System" => ThemeVariant.Default,
                _ => ThemeVariant.Dark,
            };
        }

        private void UpdateStatus()
        {
            StatusText.Text = $"{Count(_routinesById.Count, "routine")} in {_scriptsRoot}";
        }

        private void AddMessage(string message, Logger.LogLevel level = Logger.LogLevel.Event)
        {
            var following = _messages.Count == 0 || MessagesList.ContainerFromIndex(_messages.Count - 1) != null;
            foreach (var line in message.TrimEnd('\r', '\n').Split('\n'))
            {
                _messages.Add(new LogLine($"{DateTime.Now:HH:mm:ss}  {line.TrimEnd('\r')}", level));
            }

            while (_messages.Count > MaxMessages)
            {
                _messages.RemoveAt(0);
            }

            if (following)
            {
                MessagesList.ScrollIntoView(_messages.Count - 1);
            }
        }

        /// <summary>Runs something started by a click, and shows the problem if it fails instead of losing it.</summary>
        private async void Do(Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (Exception exception)
            {
                AddMessage(exception.ToString(), Logger.LogLevel.Error);
                await Dialogs.ShowMessageAsync(this, "That didn't work", exception.Message);
            }
        }

        private static string Count(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

        private void RestoreWindowState()
        {
            try
            {
                var path = GetWindowStatePath();
                if (!File.Exists(path) || JsonSerializer.Deserialize<WindowSessionState>(File.ReadAllText(path)) is not { } state)
                {
                    return;
                }

                if (state.Width > 300 && state.Height > 200)
                {
                    Width = state.Width;
                    Height = state.Height;
                }

                // Ignore a position on a monitor that is no longer there.
                if (state.X is { } x && state.Y is { } y && Screens.All.Any(screen => screen.WorkingArea.Contains(new PixelPoint(x + 60, y + 20))))
                {
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Position = new PixelPoint(x, y);
                }

                if (Enum.TryParse<WindowState>(state.WindowState, out var parsed) && parsed != WindowState.Minimized)
                {
                    WindowState = parsed;
                }

                foreach (var key in state.Collapsed ?? new List<string>())
                {
                    _expandedNodes.Remove(key);
                }

                _expandedNodes.UnionWith(state.Expanded ?? new List<string>());
            }
            catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
            {
                // Open at the default size.
            }
        }

        private string GetWindowStatePath() => Path.Combine(_scriptsRoot, ".scriptor", "window-state.json");

        protected override void OnClosing(WindowClosingEventArgs e)
        {
            base.OnClosing(e);
            if (!_closeConfirmed && !e.Cancel && _runs.Any(run => run.IsRunning) && e.CloseReason != WindowCloseReason.OSShutdown)
            {
                e.Cancel = true;
                Do(ConfirmCloseAsync);
            }
        }

        private bool _closeConfirmed;

        private async Task ConfirmCloseAsync()
        {
            var running = _runs.Where(run => run.IsRunning).Select(run => run.Name).ToList();
            if (await Dialogs.ConfirmAsync(this, "Close while routines are running?", "Closing ends them wherever they are:", "Close", danger: true, running))
            {
                _closeConfirmed = true;
                Close();
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            SaveCurrentValues();
            SaveWindowState();
            _settingsService.SettingsChanged -= SettingsService_SettingsChanged;
            Logger.EntryWritten -= Logger_EntryWritten;
            _runsTimer.Stop();
            _commandsReloadTimer.Stop();
            _commandsWatcher?.Dispose();
            _historyWatcher?.Dispose();
            _quickCommandHotKey.Pressed -= QuickCommandHotKey_Pressed;
            _quickCommandHotKey.Dispose();
            _runtime.Dispose();
            base.OnClosed(e);
        }

        private sealed class WindowSessionState
        {
            public double Width { get; set; }
            public double Height { get; set; }
            public int? X { get; set; }
            public int? Y { get; set; }
            public string? WindowState { get; set; }
            public List<string>? Expanded { get; set; }
            public List<string>? Collapsed { get; set; }
        }
    }
}
