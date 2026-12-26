using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using GUI.ViewModel;
using Scripts.Scriptor.Conductor;

namespace GUI
{
    /// <summary>Creating and changing playlists from the sidebar.</summary>
    public sealed partial class MainWindow
    {
        private const string PlaylistItemDragFormat = "application/x-scriptor-playlist-item";
        private ScriptNode? _draggedPlaylistItemNode;
        private Point _dragStartPoint;

        private void CreatePlaylist()
        {
            var playlist = new PlaylistDefinition { Name = GetUniquePlaylistName("New playlist"), StopOnFailure = true };
            _playlists.Add(playlist);
            SavePlaylists(playlist);
            RefreshTree(playlist.Name);
            Do(() => ShowPlaylistEditorAsync(playlist));
        }

        private async Task ShowPlaylistEditorAsync(PlaylistDefinition? selectedPlaylist)
        {
            SaveCurrentValues();
            var editor = new PlaylistEditorWindow(
                _playlists,
                _routinesById.Values.OrderBy(routine => routine.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
                playlist => SavePlaylists(playlist),
                CreatePlaylistItem,
                selectedPlaylist);
            await editor.ShowDialog(this);
            RefreshTree(editor.SelectedPlaylistName, editor.SelectedPlaylistItemId);
        }

        private void SavePlaylists(PlaylistDefinition? editedPlaylist = null)
        {
            if (editedPlaylist != null)
            {
                editedPlaylist.LastEditedAt = DateTimeOffset.UtcNow;
            }

            PlaylistStore.Save(PlaylistStore.GetPath(_scriptsRoot), _playlists);
        }

        /// <summary>Starts with the values last used for the routine, which are then kept separately for the playlist.</summary>
        private PlaylistItemDefinition CreatePlaylistItem(ScriptRoutineDescriptor routine)
        {
            SavedDefaults.Load(_scriptsRoot).TryGetValue(routine.Id, out var remembered);
            return new PlaylistItemDefinition
            {
                DisplayName = routine.Name,
                RoutineId = routine.Id,
                ParameterValues = SavedDefaults.Resolve(routine, null, remembered),
            };
        }

        private void PlaylistTreeItem_PointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (sender is not Control control || control.DataContext is not ScriptNode node)
            {
                return;
            }

            var point = e.GetCurrentPoint(control);
            if (point.Properties.IsRightButtonPressed)
            {
                CollectionsTree.SelectedItem = node;
                CreateTreeContextMenu(node)?.Open(control);
                e.Handled = true;
            }
            else if (point.Properties.IsLeftButtonPressed && node.Kind == ScriptNodeKind.PlaylistRoutine)
            {
                _draggedPlaylistItemNode = node;
                _dragStartPoint = e.GetPosition(CollectionsTree);
            }
        }

        private async void PlaylistTreeItem_PointerMoved(object? sender, PointerEventArgs e)
        {
            if (_draggedPlaylistItemNode == null
                || sender is not Control control
                || control.DataContext is not ScriptNode node
                || !ReferenceEquals(node, _draggedPlaylistItemNode)
                || !e.GetCurrentPoint(control).Properties.IsLeftButtonPressed)
            {
                return;
            }

            var position = e.GetPosition(CollectionsTree);
            if (Math.Abs(position.X - _dragStartPoint.X) < 4 && Math.Abs(position.Y - _dragStartPoint.Y) < 4)
            {
                return;
            }

            _draggedPlaylistItemNode = null;
            var data = new DataObject();
            data.Set(PlaylistItemDragFormat, node.PlaylistItem!.Id);
            await DragDrop.DoDragDrop(e, data, DragDropEffects.Move);
        }

        private void PlaylistTreeItem_PointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            _draggedPlaylistItemNode = null;
        }

        private void PlaylistTreeItem_DragOver(object? sender, DragEventArgs e)
        {
            if (sender is not Control { DataContext: ScriptNode target }
                || target.Kind != ScriptNodeKind.PlaylistRoutine
                || !e.Data.Contains(PlaylistItemDragFormat))
            {
                e.DragEffects = DragDropEffects.None;
                return;
            }

            var sourceItemId = e.Data.Get(PlaylistItemDragFormat) as string;
            var sourceNode = FindNode(_treeNodes, node => node.PlaylistItem?.Id == sourceItemId);
            if (sourceNode?.Kind != ScriptNodeKind.PlaylistRoutine
                || sourceNode.Playlist == null
                || !ReferenceEquals(sourceNode.Playlist, target.Playlist)
                || !AreInSamePlaylistContainer(sourceNode.Playlist, sourceNode.PlaylistItem!, target.PlaylistItem!))
            {
                e.DragEffects = DragDropEffects.None;
                return;
            }

            e.DragEffects = DragDropEffects.Move;
            e.Handled = true;
        }

        private void PlaylistTreeItem_Drop(object? sender, DragEventArgs e)
        {
            if (sender is not Control control
                || control.DataContext is not ScriptNode target
                || target.Kind != ScriptNodeKind.PlaylistRoutine
                || target.Playlist == null
                || target.PlaylistItem == null
                || !e.Data.Contains(PlaylistItemDragFormat)
                || e.Data.Get(PlaylistItemDragFormat) is not string sourceItemId)
            {
                return;
            }

            var sourceNode = FindNode(_treeNodes, node => node.PlaylistItem?.Id == sourceItemId);
            if (sourceNode?.Kind != ScriptNodeKind.PlaylistRoutine
                || sourceNode.PlaylistItem == null
                || !ReferenceEquals(sourceNode.Playlist, target.Playlist)
                || ReferenceEquals(sourceNode.PlaylistItem, target.PlaylistItem)
                || !TryMovePlaylistItem(target.Playlist, sourceNode.PlaylistItem, target.PlaylistItem, e.GetPosition(control).Y > control.Bounds.Height / 2))
            {
                return;
            }

            SavePlaylists(target.Playlist);
            RefreshTree(target.Playlist.Name, sourceNode.PlaylistItem.Id);
            e.Handled = true;
        }

        private async Task RenamePlaylistAsync(PlaylistDefinition playlist)
        {
            var name = await Dialogs.AskTextAsync(this, "Rename Playlist", playlist.Name);
            if (name == null || string.Equals(name, playlist.Name, StringComparison.Ordinal))
            {
                return;
            }

            if (_playlists.Any(existing => !ReferenceEquals(existing, playlist)
                && string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                await Dialogs.ShowMessageAsync(this, "That name is taken", "Playlist names have to be different from each other.");
                return;
            }

            playlist.Name = name;
            SavePlaylists(playlist);
            RefreshTree(playlist.Name);
        }

        private async Task RemovePlaylistAsync(PlaylistDefinition playlist)
        {
            if (!await Dialogs.ConfirmAsync(this, $"Delete the playlist {playlist.Name}?", "The routines in it are not affected.", "Delete", danger: true))
            {
                return;
            }

            _playlists.Remove(playlist);
            SavePlaylists();
            RefreshTree();
        }

        private async Task AddRoutineToNewPlaylistAsync(ScriptRoutineDescriptor routine)
        {
            var baseName = $"{routine.Name} Playlist";
            var name = await Dialogs.AskTextAsync(this, "New Playlist", GetUniquePlaylistName(baseName));
            if (name == null)
            {
                return;
            }

            if (_playlists.Any(playlist => string.Equals(playlist.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                await Dialogs.ShowMessageAsync(this, "That name is taken", "Playlist names have to be different from each other.");
                return;
            }

            var item = CreatePlaylistItem(routine);
            var playlist = new PlaylistDefinition { Name = name, Items = [item], StopOnFailure = true };
            _playlists.Add(playlist);
            SavePlaylists(playlist);
            RefreshTree(playlist.Name, item.Id);
        }

        private void AddRoutineToPlaylist(ScriptRoutineDescriptor routine, PlaylistDefinition playlist)
        {
            var item = CreatePlaylistItem(routine);
            playlist.Items.Add(item);
            SavePlaylists(playlist);
            RefreshTree(playlist.Name, item.Id);
        }

        private void RemovePlaylistItem(PlaylistDefinition playlist, PlaylistItemDefinition item)
        {
            var container = FindPlaylistItemContainer(playlist, item);
            if (container == null)
            {
                return;
            }

            container.Remove(item);
            SavePlaylists(playlist);
            RefreshTree(playlist.Name);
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

        private static bool TryMovePlaylistItem(PlaylistDefinition playlist, PlaylistItemDefinition source, PlaylistItemDefinition target, bool insertAfter)
        {
            var sourceContainer = FindPlaylistItemContainer(playlist, source);
            var targetContainer = FindPlaylistItemContainer(playlist, target);
            if (sourceContainer == null || targetContainer == null || !ReferenceEquals(sourceContainer, targetContainer))
            {
                return false;
            }

            var sourceIndex = sourceContainer.IndexOf(source);
            var targetIndex = sourceContainer.IndexOf(target);
            sourceContainer.RemoveAt(sourceIndex);
            if (sourceIndex < targetIndex)
            {
                targetIndex--;
            }

            sourceContainer.Insert(targetIndex + (insertAfter ? 1 : 0), source);
            return true;
        }

        private static bool AreInSamePlaylistContainer(PlaylistDefinition playlist, PlaylistItemDefinition first, PlaylistItemDefinition second)
        {
            var firstContainer = FindPlaylistItemContainer(playlist, first);
            var secondContainer = FindPlaylistItemContainer(playlist, second);
            return firstContainer != null && ReferenceEquals(firstContainer, secondContainer);
        }

        private static List<PlaylistItemDefinition>? FindPlaylistItemContainer(PlaylistDefinition playlist, PlaylistItemDefinition item)
        {
            if (playlist.Items.Contains(item))
            {
                return playlist.Items;
            }

            foreach (var group in playlist.Items.Where(candidate => candidate.Type == PlaylistItemType.ParallelGroup))
            {
                var container = FindPlaylistItemContainer(group, item);
                if (container != null)
                {
                    return container;
                }
            }

            return null;
        }

        private static List<PlaylistItemDefinition>? FindPlaylistItemContainer(PlaylistItemDefinition group, PlaylistItemDefinition item)
        {
            if (group.Children.Contains(item))
            {
                return group.Children;
            }

            foreach (var child in group.Children.Where(candidate => candidate.Type == PlaylistItemType.ParallelGroup))
            {
                var container = FindPlaylistItemContainer(child, item);
                if (container != null)
                {
                    return container;
                }
            }

            return null;
        }
    }
}
