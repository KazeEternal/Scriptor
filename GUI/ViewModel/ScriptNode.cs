using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Scripts.Scriptor.Conductor;

namespace GUI.ViewModel
{
    public enum ScriptNodeKind
    {
        FavoritesRoot,
        RecentRoot,
        CollectionsRoot,
        Group,
        Collection,
        Routine,
        PlaylistsRoot,
        Playlist,
        PlaylistRoutine,
        PlaylistParallelGroup,
        CommandsRoot,
        Command,
    }

    public sealed class ScriptNode : Observable
    {
        private bool _isExpanded;

        public required string Name { get; set; }
        public string Description { get; init; } = string.Empty;
        public required ScriptNodeKind Kind { get; init; }
        public ScriptCollectionDescriptor? Collection { get; init; }
        public ScriptRoutineDescriptor? Routine { get; init; }
        public PlaylistDefinition? Playlist { get; init; }
        public PlaylistItemDefinition? PlaylistItem { get; init; }
        public CommandDefinition? Command { get; init; }
        public ObservableCollection<ScriptNode> Children { get; } = new();

        /// <summary>Drawn in the text color. Used unless there is a <see cref="Picture"/>.</summary>
        public Geometry? Icon { get; init; }

        public Bitmap? Picture { get; private set; }
        public bool HasPicture => Picture != null;
        public bool HasIcon => Icon != null && Picture == null;
        public string Count { get; init; } = string.Empty;
        public bool IsDestructive { get; init; }
        public bool IsRoot => Kind is ScriptNodeKind.FavoritesRoot or ScriptNodeKind.RecentRoot or ScriptNodeKind.CollectionsRoot
            or ScriptNodeKind.PlaylistsRoot or ScriptNodeKind.CommandsRoot;
        public FontWeight Weight => IsRoot ? FontWeight.SemiBold : FontWeight.Normal;
        public string Tip => string.IsNullOrWhiteSpace(Description) ? Name : $"{Name}\n{Description}";

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded != value)
                {
                    _isExpanded = value;
                    Changed();
                }
            }
        }

        /// <summary>Identifies the node after the tree is rebuilt, so it can stay open and selected.</summary>
        public string Key => $"{Kind}/{Parent}/{Playlist?.Name}/{PlaylistItem?.Id}/{Command?.Id}/{Routine?.Id ?? Collection?.CollectionType.FullName}";

        /// <summary>The section a routine is listed under, since a favorite appears twice.</summary>
        public string Parent { get; init; } = string.Empty;

        public void SetPicture(Bitmap? picture)
        {
            Picture = picture;
            Changed(nameof(Picture));
            Changed(nameof(HasPicture));
            Changed(nameof(HasIcon));
        }
    }
}
