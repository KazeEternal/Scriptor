using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Scripts.Scriptor.Conductor;

namespace GUI
{
    public sealed class PlaylistEditorWindow : Window
    {
        private readonly List<PlaylistDefinition> _playlists;
        private readonly IReadOnlyList<ScriptRoutineDescriptor> _routines;
        private readonly Func<ScriptRoutineDescriptor, PlaylistItemDefinition> _createItem;
        private readonly Action<PlaylistDefinition?> _save;
        private readonly ComboBox _playlistSelector = new();
        private readonly ComboBox _routineSelector = new();
        private readonly CheckBox _stopOnFailure = new() { Content = "Stop at the first failure" };
        private readonly ListBox _itemsList = new();
        private readonly TextBlock _emptyState = new();
        private readonly List<PlaylistEditorEntry> _entries = new();
        private PlaylistDefinition? _selectedPlaylist;
        private PlaylistEditorEntry? _selectedEntry;

        public PlaylistEditorWindow(
            List<PlaylistDefinition> playlists,
            IReadOnlyList<ScriptRoutineDescriptor> routines,
            Action<PlaylistDefinition?> save,
            Func<ScriptRoutineDescriptor, PlaylistItemDefinition> createItem,
            PlaylistDefinition? selectedPlaylist = null)
        {
            _playlists = playlists;
            _routines = routines;
            _createItem = createItem;
            _save = save;
            _selectedPlaylist = selectedPlaylist;

            Title = "Edit playlists";
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Width = 780;
            Height = 620;
            MinWidth = 620;
            MinHeight = 460;

            var root = new Grid
            {
                Margin = new Thickness(16),
                RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto"),
            };

            var playlistActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            _playlistSelector.Width = 280;
            _playlistSelector.SelectionChanged += (_, _) => SelectPlaylist(_playlistSelector.SelectedItem as PlaylistDefinition);
            playlistActions.Children.Add(_playlistSelector);
            playlistActions.Children.Add(CreateButton("New", (_, _) => CreatePlaylist()));
            playlistActions.Children.Add(CreateButton("Rename", async (_, _) => await RenamePlaylistAsync()));
            playlistActions.Children.Add(CreateButton("Delete", async (_, _) => await DeletePlaylistAsync()));
            root.Children.Add(playlistActions);

            var itemActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            _routineSelector.Width = 280;
            _routineSelector.PlaceholderText = "Choose a routine";
            _routineSelector.ItemTemplate = new FuncDataTemplate<ScriptRoutineDescriptor>((routine, _) =>
                new TextBlock { Text = routine?.Name });
            _routineSelector.ItemsSource = _routines;
            itemActions.Children.Add(_routineSelector);
            itemActions.Children.Add(CreateButton("Add", (_, _) => AddRoutine()));
            itemActions.Children.Add(CreateButton("Add group", (_, _) => AddParallelGroup()));
            itemActions.Children.Add(CreateButton("Remove", (_, _) => RemoveSelectedItem()));
            itemActions.Children.Add(CreateButton("Up", (_, _) => MoveSelectedItem(-1)));
            itemActions.Children.Add(CreateButton("Down", (_, _) => MoveSelectedItem(1)));
            itemActions.Margin = new Thickness(0, 10, 0, 10);
            Grid.SetRow(itemActions, 2);
            root.Children.Add(itemActions);

            _stopOnFailure.Margin = new Thickness(0, 10, 0, 0);
            _stopOnFailure.IsCheckedChanged += (_, _) =>
            {
                if (_selectedPlaylist != null && _selectedPlaylist.StopOnFailure != _stopOnFailure.IsChecked)
                {
                    _selectedPlaylist.StopOnFailure = _stopOnFailure.IsChecked == true;
                    _save(_selectedPlaylist);
                }
            };
            Grid.SetRow(_stopOnFailure, 1);
            root.Children.Add(_stopOnFailure);

            _itemsList.SelectionChanged += (_, _) => _selectedEntry = _itemsList.SelectedItem as PlaylistEditorEntry;
            _itemsList.ItemTemplate = new FuncDataTemplate<PlaylistEditorEntry>((entry, _) =>
                new TextBlock
                {
                    Text = entry?.Label,
                    Margin = new Thickness((entry?.Depth ?? 0) * 22, 6, 6, 6),
                });

            _emptyState.Text = "Choose a routine above and add it.";
            _emptyState.Classes.Add("muted");
            _emptyState.HorizontalAlignment = HorizontalAlignment.Center;
            _emptyState.VerticalAlignment = VerticalAlignment.Center;
            var itemHost = new Grid();
            itemHost.Children.Add(_itemsList);
            itemHost.Children.Add(_emptyState);
            Grid.SetRow(itemHost, 3);
            root.Children.Add(itemHost);

            var help = new TextBlock
            {
                Text = "Routines run from top to bottom. The ones in a group run at the same time: select the group, then add routines to it. To change a routine's values, close this and select it in the sidebar.",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 0),
            };
            help.Classes.Add("muted");
            Grid.SetRow(help, 4);
            root.Children.Add(help);

            Content = root;
            RefreshPlaylists();
        }

        public string? SelectedPlaylistName => _selectedPlaylist?.Name;
        public string? SelectedPlaylistItemId => _selectedEntry?.Item?.Id;

        private static Button CreateButton(string content, EventHandler<Avalonia.Interactivity.RoutedEventArgs> onClick)
        {
            var button = new Button { Content = content };
            button.Click += onClick;
            return button;
        }

        private void RefreshPlaylists(PlaylistDefinition? selectPlaylist = null, string? selectItemId = null)
        {
            _playlistSelector.ItemsSource = null;
            _playlistSelector.ItemsSource = _playlists;
            _playlistSelector.ItemTemplate = new FuncDataTemplate<PlaylistDefinition>((playlist, _) =>
                new TextBlock { Text = playlist?.Name });

            var playlist = selectPlaylist ?? _selectedPlaylist ?? _playlists.FirstOrDefault();
            _playlistSelector.SelectedItem = playlist;
            SelectPlaylist(playlist, selectItemId);
        }

        private void SelectPlaylist(PlaylistDefinition? playlist, string? selectItemId = null)
        {
            _selectedPlaylist = playlist;
            _stopOnFailure.IsEnabled = playlist != null;
            _stopOnFailure.IsChecked = playlist?.StopOnFailure == true;
            _entries.Clear();

            if (playlist != null)
            {
                foreach (var item in playlist.Items)
                {
                    AddEntry(item, null, 0);
                }
            }

            _itemsList.ItemsSource = null;
            _itemsList.ItemsSource = _entries;
            _selectedEntry = _entries.FirstOrDefault(entry => entry.Item.Id == selectItemId) ?? _entries.FirstOrDefault();
            _itemsList.SelectedItem = _selectedEntry;
            _emptyState.IsVisible = playlist == null || _entries.Count == 0;
        }

        private void AddEntry(PlaylistItemDefinition item, PlaylistItemDefinition? parentGroup, int depth)
        {
            _entries.Add(new PlaylistEditorEntry(item, parentGroup, depth));
            if (item.Type != PlaylistItemType.ParallelGroup)
            {
                return;
            }

            foreach (var child in item.Children)
            {
                AddEntry(child, item, depth + 1);
            }
        }

        private void CreatePlaylist()
        {
            var name = GetUniquePlaylistName("New playlist");
            var playlist = new PlaylistDefinition { Name = name, StopOnFailure = true };
            _playlists.Add(playlist);
            PersistAndRefresh(playlist);
        }

        private async System.Threading.Tasks.Task RenamePlaylistAsync()
        {
            if (_selectedPlaylist == null)
            {
                return;
            }

            var name = await Dialogs.AskTextAsync(this, "Rename playlist", _selectedPlaylist.Name);
            if (name == null || string.Equals(name, _selectedPlaylist.Name, StringComparison.Ordinal))
            {
                return;
            }

            if (_playlists.Any(playlist => !ReferenceEquals(playlist, _selectedPlaylist)
                && string.Equals(playlist.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                await Dialogs.ShowMessageAsync(this, "That name is taken", "Playlist names have to be different from each other.");
                return;
            }

            _selectedPlaylist.Name = name;
            PersistAndRefresh(_selectedPlaylist);
        }

        private async System.Threading.Tasks.Task DeletePlaylistAsync()
        {
            if (_selectedPlaylist == null)
            {
                return;
            }

            var delete = await Dialogs.ConfirmAsync(this, $"Delete the playlist {_selectedPlaylist.Name}?", "The routines in it are not affected.", "Delete", danger: true);
            if (!delete)
            {
                return;
            }

            _playlists.Remove(_selectedPlaylist);
            _selectedPlaylist = null;
            PersistAndRefresh();
        }

        private void AddRoutine()
        {
            if (_selectedPlaylist == null || _routineSelector.SelectedItem is not ScriptRoutineDescriptor routine)
            {
                return;
            }

            var item = _createItem(routine);

            if (_selectedEntry?.Item.Type == PlaylistItemType.ParallelGroup)
            {
                _selectedEntry.Item.Children.Add(item);
            }
            else
            {
                _selectedPlaylist.Items.Add(item);
            }

            PersistAndRefresh(_selectedPlaylist, item.Id);
        }

        private void AddParallelGroup()
        {
            if (_selectedPlaylist == null)
            {
                return;
            }

            var group = new PlaylistItemDefinition
            {
                Type = PlaylistItemType.ParallelGroup,
                DisplayName = GetUniqueGroupName(_selectedPlaylist, "Together"),
            };
            _selectedPlaylist.Items.Add(group);
            PersistAndRefresh(_selectedPlaylist, group.Id);
        }

        private void RemoveSelectedItem()
        {
            if (_selectedPlaylist == null || _selectedEntry == null)
            {
                return;
            }

            GetContainer(_selectedPlaylist, _selectedEntry.ParentGroup).Remove(_selectedEntry.Item);
            PersistAndRefresh(_selectedPlaylist);
        }

        private void MoveSelectedItem(int offset)
        {
            if (_selectedPlaylist == null || _selectedEntry == null)
            {
                return;
            }

            var container = GetContainer(_selectedPlaylist, _selectedEntry.ParentGroup);
            var index = container.IndexOf(_selectedEntry.Item);
            var targetIndex = index + offset;
            if (targetIndex < 0 || targetIndex >= container.Count)
            {
                return;
            }

            (container[index], container[targetIndex]) = (container[targetIndex], container[index]);
            PersistAndRefresh(_selectedPlaylist, _selectedEntry.Item.Id);
        }

        private void PersistAndRefresh(PlaylistDefinition? selectPlaylist = null, string? selectItemId = null)
        {
            _save(_selectedPlaylist);
            RefreshPlaylists(selectPlaylist, selectItemId);
        }

        private static List<PlaylistItemDefinition> GetContainer(PlaylistDefinition playlist, PlaylistItemDefinition? parentGroup)
        {
            return parentGroup?.Children ?? playlist.Items;
        }

        private string GetUniquePlaylistName(string baseName)
        {
            var name = baseName;
            var suffix = 2;
            while (_playlists.Any(playlist => string.Equals(playlist.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                name = $"{baseName} {suffix++}";
            }

            return name;
        }

        private static string GetUniqueGroupName(PlaylistDefinition playlist, string baseName)
        {
            var names = playlist.Items
                .Where(item => item.Type == PlaylistItemType.ParallelGroup)
                .Select(item => item.DisplayName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var name = baseName;
            var suffix = 2;
            while (names.Contains(name))
            {
                name = $"{baseName} {suffix++}";
            }

            return name;
        }

        private sealed class PlaylistEditorEntry
        {
            public PlaylistEditorEntry(PlaylistItemDefinition item, PlaylistItemDefinition? parentGroup, int depth)
            {
                Item = item;
                ParentGroup = parentGroup;
                Depth = depth;
                Label = item.Type == PlaylistItemType.ParallelGroup
                    ? $"{item.DisplayName} (at the same time)"
                    : item.DisplayName;
            }

            public PlaylistItemDefinition Item { get; }
            public PlaylistItemDefinition? ParentGroup { get; }
            public int Depth { get; }
            public string Label { get; }
        }
    }
}
