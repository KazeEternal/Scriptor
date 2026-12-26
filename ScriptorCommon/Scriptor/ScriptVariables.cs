using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Scripts.Scriptor
{
    /// <summary>
    /// Named values such as <c>DevHome</c>. Plain data: a program that reuses a script can fill it from anywhere, or not
    /// at all.
    /// </summary>
    public sealed class ScriptVariables : IReadOnlyDictionary<string, string>
    {
        // {{Name}} and ${Name} belong to other languages (templates, shells), so they are left alone.
        private static readonly Regex Reference = new(@"(?<![\{\$])\{(?<name>[A-Za-z_][A-Za-z0-9_]*)\}(?!\})", RegexOptions.Compiled);

        private readonly Dictionary<string, string> _values;

        public ScriptVariables()
            : this(new Dictionary<string, string>())
        {
        }

        public ScriptVariables(IEnumerable<KeyValuePair<string, string>> values)
        {
            _values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in values)
            {
                _values[pair.Key] = pair.Value;
            }
        }

        public static ScriptVariables Empty { get; } = new();

        public string this[string name] => _values.TryGetValue(name, out var value)
            ? value
            : throw new KeyNotFoundException($"There is no variable named {name}. Add it in Scriptor under Settings, Variables.");

        public int Count => _values.Count;

        public IEnumerable<string> Keys => _values.Keys;

        public IEnumerable<string> Values => _values.Values;

        public string Get(string name, string fallback) => _values.TryGetValue(name, out var value) ? value : fallback;

        public bool ContainsKey(string key) => _values.ContainsKey(key);

        public bool TryGetValue(string key, out string value)
        {
            var found = _values.TryGetValue(key, out var text);
            value = text ?? string.Empty;
            return found;
        }

        public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => _values.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        /// <summary>The names written as {Name} in the text, whether or not they exist.</summary>
        public static IReadOnlyList<string> FindReferences(string? text)
        {
            return string.IsNullOrEmpty(text)
                ? Array.Empty<string>()
                : Reference.Matches(text).Select(match => match.Groups["name"].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Replaces each {Name} that exists. The others stay as they are.</summary>
        public string Expand(string? text)
        {
            return string.IsNullOrEmpty(text)
                ? text ?? string.Empty
                : Reference.Replace(text, match => _values.TryGetValue(match.Groups["name"].Value, out var value) ? value : match.Value);
        }
    }
}
