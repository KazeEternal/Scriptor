using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Scripts.Scriptor.Conductor
{
    public sealed class VariableDefinition
    {
        public string Name { get; set; } = string.Empty;

        /// <summary>The value itself. For a secret, the file has only <see cref="Protected"/>.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Value { get; set; }

        public bool Secret { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Protected { get; set; }

        /// <summary>A secret that was saved by another Windows account or on another PC.</summary>
        [JsonIgnore]
        public bool Unreadable { get; set; }
    }

    /// <summary>
    /// The variables set in Settings. Kept on this PC rather than with the scripts, because a folder such as DevHome
    /// differs from one PC to the next.
    /// </summary>
    public sealed class VariableStore
    {
        private static readonly Regex ValidName = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

        private readonly object _gate = new();
        private DateTime _readAt = DateTime.MinValue;
        private List<VariableDefinition> _cached = new();

        public VariableStore(string? path = null)
        {
            FilePath = path ?? Path.Combine(Path.GetDirectoryName(SettingsService.GetDefaultSettingsPath())!, "variables.json");
        }

        public string FilePath { get; }

        /// <summary>Values for this process only, from the command line. They win over saved ones.</summary>
        public Dictionary<string, string> Overrides { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Secrets are encrypted for the Windows account, which other systems have no equivalent of here.</summary>
        public static bool CanStoreSecrets => OperatingSystem.IsWindows();

        public static bool IsValidName(string? name) => name != null && ValidName.IsMatch(name);

        public IReadOnlyList<VariableDefinition> Load()
        {
            lock (_gate)
            {
                // Read again only when the file changed, so that the GUI, CLI and MCP server all see an edit at once.
                var changed = File.Exists(FilePath) ? File.GetLastWriteTimeUtc(FilePath) : DateTime.MinValue;
                if (changed != _readAt)
                {
                    _cached = JsonFile.Read<List<VariableDefinition>>(FilePath) ?? new List<VariableDefinition>();
                    _readAt = changed;
                    foreach (var variable in _cached.Where(variable => variable.Secret))
                    {
                        variable.Value = Unprotect(variable.Protected);
                        variable.Unreadable = variable.Value == null;
                    }

                    // From here on these never reach a log, the history or an AI client.
                    Logger.HideValues(_cached.Where(variable => variable.Secret && variable.Value != null).Select(variable => variable.Value!));
                }

                return _cached;
            }
        }

        public ScriptVariables GetValues()
        {
            var saved = Load().Where(variable => variable.Value != null).Select(variable => KeyValuePair.Create(variable.Name, variable.Value!));
            return new ScriptVariables(saved.Concat(Overrides));
        }

        public bool IsSecret(string name) => !Overrides.ContainsKey(name)
            && Load().Any(variable => variable.Secret && string.Equals(variable.Name, name, StringComparison.OrdinalIgnoreCase));

        public void Save(IEnumerable<VariableDefinition> variables)
        {
            var stored = variables.Select(variable => new VariableDefinition
            {
                Name = variable.Name,
                Secret = variable.Secret,
                Value = variable.Secret ? null : variable.Value ?? string.Empty,

                // One that can't be read here is kept as it is, so saving the rest doesn't lose it.
                Protected = !variable.Secret ? null : variable.Value == null ? variable.Protected : Protect(variable.Value),
            }).ToList();
            lock (_gate)
            {
                JsonFile.Write(FilePath, stored);
                _readAt = DateTime.MinValue;
            }
        }

        private static string Protect(string value)
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("Secret variables need Windows.");
            }

            return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
        }

        private static string? Unprotect(string? value)
        {
            if (value == null || !OperatingSystem.IsWindows())
            {
                return null;
            }

            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser));
            }
            catch (Exception exception) when (exception is CryptographicException or FormatException)
            {
                return null;
            }
        }
    }
}
