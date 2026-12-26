using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Scripts.Scriptor.Attributor;

namespace Scripts.Scriptor.Conductor
{
    /// <summary>
    /// Choices about routines that are made in the GUI rather than in the script: favorites, safety, and what AI
    /// clients can see. Stored in <c>.scriptor/routine-options.json</c>.
    /// </summary>
    public sealed class RoutineOptions
    {
        public List<string> Favorites { get; set; } = new();
        public List<string> HiddenFromMcp { get; set; } = new();
        public Dictionary<string, RoutineSafety> Safety { get; set; } = new();

        /// <summary>Collection keys and routine ids that the sidebar leaves out. They still run in playlists.</summary>
        public List<string> HiddenFromSidebar { get; set; } = new();

        /// <summary>Group by collection key. An empty name means none, whatever the script says.</summary>
        public Dictionary<string, string> Groups { get; set; } = new();

        /// <summary>Lets AI clients read and edit the script files. Off until someone turns it on.</summary>
        public bool AllowMcpScriptEditing { get; set; }

        public static string GetPath(string scriptsRoot) => Path.Combine(scriptsRoot, ".scriptor", "routine-options.json");

        public static RoutineOptions Load(string scriptsRoot)
        {
            var options = JsonFile.Read<RoutineOptions>(GetPath(scriptsRoot)) ?? new RoutineOptions();
            options.Favorites ??= new();
            options.HiddenFromMcp ??= new();
            options.Safety ??= new();
            options.HiddenFromSidebar ??= new();
            options.Groups ??= new();
            return options;
        }

        public void Save(string scriptsRoot) => JsonFile.Write(GetPath(scriptsRoot), this);

        public bool IsFavorite(ScriptRoutineDescriptor routine) => Contains(Favorites, routine.Id);

        public void SetFavorite(ScriptRoutineDescriptor routine, bool value) => Set(Favorites, routine.Id, value);

        /// <summary>The key a whole collection is hidden under. Its type name, so renaming the title doesn't reveal it.</summary>
        public static string GetCollectionKey(ScriptCollectionDescriptor collection) => collection.CollectionType.FullName ?? collection.Name;

        public bool IsHiddenFromMcp(ScriptCollectionDescriptor collection) => Contains(HiddenFromMcp, GetCollectionKey(collection));

        public bool IsHiddenFromMcp(ScriptCollectionDescriptor collection, ScriptRoutineDescriptor routine)
        {
            return routine.HiddenFromMcp || IsHiddenFromMcp(collection) || Contains(HiddenFromMcp, routine.Id);
        }

        public void SetHiddenFromMcp(string key, bool value) => Set(HiddenFromMcp, key, value);

        public bool IsHiddenFromSidebar(string key) => Contains(HiddenFromSidebar, key);

        public void SetHiddenFromSidebar(string key, bool value) => Set(HiddenFromSidebar, key, value);

        public string? GetGroup(ScriptCollectionDescriptor collection)
        {
            var group = Groups.TryGetValue(GetCollectionKey(collection), out var chosen) ? chosen : collection.Group;
            return string.IsNullOrWhiteSpace(group) ? null : group;
        }

        public void SetGroup(ScriptCollectionDescriptor collection, string? group)
        {
            if (string.Equals(group ?? string.Empty, collection.Group ?? string.Empty, StringComparison.Ordinal))
            {
                Groups.Remove(GetCollectionKey(collection));
            }
            else
            {
                Groups[GetCollectionKey(collection)] = group ?? string.Empty;
            }
        }

        /// <summary>The GUI's choice if there is one, otherwise what the script says.</summary>
        public RoutineSafety GetSafety(ScriptRoutineDescriptor routine)
        {
            return Safety.TryGetValue(routine.Id, out var chosen) && chosen != RoutineSafety.Unspecified ? chosen : routine.Safety;
        }

        public void SetSafety(ScriptRoutineDescriptor routine, RoutineSafety safety)
        {
            if (safety == RoutineSafety.Unspecified)
            {
                Safety.Remove(routine.Id);
            }
            else
            {
                Safety[routine.Id] = safety;
            }
        }

        private static bool Contains(List<string> list, string key) => list.Contains(key, StringComparer.OrdinalIgnoreCase);

        private static void Set(List<string> list, string key, bool value)
        {
            list.RemoveAll(existing => string.Equals(existing, key, StringComparison.OrdinalIgnoreCase));
            if (value)
            {
                list.Add(key);
            }
        }
    }

    /// <summary>Parameter values remembered from the GUI, in <c>.scriptor/defaults.json</c>.</summary>
    public static class SavedDefaults
    {
        public static string GetPath(string scriptsRoot) => Path.Combine(scriptsRoot, ".scriptor", "defaults.json");

        public static Dictionary<string, Dictionary<string, string>> Load(string scriptsRoot)
        {
            return JsonFile.Read<Dictionary<string, Dictionary<string, string>>>(GetPath(scriptsRoot)) ?? new();
        }

        public static void Save(string scriptsRoot, Dictionary<string, Dictionary<string, string>> defaults)
        {
            JsonFile.Write(GetPath(scriptsRoot), defaults);
        }

        /// <summary>
        /// The values to show for a routine. A playlist item's own values come first; the remembered ones only fill in
        /// for a routine opened from its collection.
        /// </summary>
        public static Dictionary<string, string> Resolve(
            ScriptRoutineDescriptor routine,
            IReadOnlyDictionary<string, string>? playlistValues,
            IReadOnlyDictionary<string, string>? remembered)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var parameter in routine.Parameters)
            {
                var name = parameter.GetDisplayName();
                var source = playlistValues ?? remembered;
                values[name] = source != null && source.TryGetValue(name, out var value) ? value : parameter.GetDefaultText();
            }

            return values;
        }
    }
}
