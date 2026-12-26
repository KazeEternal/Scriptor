using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Scripts.Scriptor.Conductor
{
    /// <summary>
    /// Turns parameter values into text and back. The GUI, the CLI, playlists and the MCP server all use it, so a value
    /// means the same thing wherever it was typed.
    /// </summary>
    public static class ParameterValues
    {
        private static readonly Regex SliderHint = new(
            "ui:slider\\(\\s*(?<min>-?\\d+(?:\\.\\d+)?)\\s*,\\s*(?<max>-?\\d+(?:\\.\\d+)?)\\s*(?:,\\s*(?<step>\\d+(?:\\.\\d+)?)\\s*)?\\)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string GetDisplayName(this ScriptParameterDescriptor parameter)
        {
            return string.IsNullOrWhiteSpace(parameter.DisplayName) ? parameter.Name : parameter.DisplayName!;
        }

        public static bool HasUiHint(this ScriptParameterDescriptor parameter, string hint)
        {
            return parameter.Usage?.Contains("ui:" + hint, StringComparison.OrdinalIgnoreCase) == true;
        }

        public static bool IsSecret(this ScriptParameterDescriptor parameter)
        {
            return parameter.HasUiHint("password");
        }

        /// <summary>The default as text, written the same way on every machine whatever its regional settings.</summary>
        public static string GetDefaultText(this ScriptParameterDescriptor parameter)
        {
            return Format(parameter.DefaultValue);
        }

        public static string Format(object? value)
        {
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        public static bool IsNumeric(Type type)
        {
            return IsInteger(type) || type == typeof(float) || type == typeof(double) || type == typeof(decimal);
        }

        public static bool IsInteger(Type type)
        {
            return type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte)
                || type == typeof(uint) || type == typeof(ulong) || type == typeof(ushort) || type == typeof(sbyte);
        }

        public static bool TryGetSlider(string? usage, out double min, out double max, out double step)
        {
            (min, max, step) = (0, 100, 1);
            var match = SliderHint.Match(usage ?? string.Empty);
            if (!match.Success)
            {
                return false;
            }

            min = double.Parse(match.Groups["min"].Value, CultureInfo.InvariantCulture);
            max = double.Parse(match.Groups["max"].Value, CultureInfo.InvariantCulture);
            if (match.Groups["step"].Success)
            {
                step = double.Parse(match.Groups["step"].Value, CultureInfo.InvariantCulture);
            }

            if (max <= min)
            {
                max = min + 1;
            }

            if (step <= 0)
            {
                step = 1;
            }

            return true;
        }

        public static bool TryConvert(Type type, string? text, out object? value)
        {
            value = null;
            var underlying = Nullable.GetUnderlyingType(type);
            var target = underlying ?? type;
            var raw = text ?? string.Empty;

            if (target == typeof(string))
            {
                value = raw;
                return true;
            }

            var trimmed = raw.Trim().Trim('"');
            if (target == typeof(FileInfo) || target == typeof(DirectoryInfo))
            {
                try
                {
                    value = trimmed.Length == 0
                        ? null
                        : target == typeof(FileInfo) ? new FileInfo(trimmed) : new DirectoryInfo(trimmed);
                    return true;
                }
                catch (Exception exception) when (exception is ArgumentException or PathTooLongException or NotSupportedException)
                {
                    return false;
                }
            }

            if (trimmed.Length == 0)
            {
                return underlying != null;
            }

            if (target == typeof(bool))
            {
                var parsed = bool.TryParse(trimmed, out var flag);
                value = parsed ? flag : null;
                return parsed;
            }

            if (target.IsEnum)
            {
                if (!Enum.TryParse(target, trimmed, ignoreCase: true, out var parsed))
                {
                    return false;
                }

                if (!target.IsDefined(typeof(FlagsAttribute), false) && !Enum.IsDefined(target, parsed!))
                {
                    return false;
                }

                value = parsed;
                return true;
            }

            if (IsNumeric(target))
            {
                return TryConvertNumber(target, trimmed, out value);
            }

            if (target == typeof(DateTime) && DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                value = date;
                return true;
            }

            if (target == typeof(TimeSpan) && TimeSpan.TryParse(trimmed, CultureInfo.InvariantCulture, out var span))
            {
                value = span;
                return true;
            }

            if (target == typeof(Guid) && Guid.TryParse(trimmed, out var guid))
            {
                value = guid;
                return true;
            }

            return false;
        }

        private static bool TryConvertNumber(Type target, string text, out object? value)
        {
            value = null;
            try
            {
                if (target == typeof(double) || target == typeof(float))
                {
                    if (!double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var number))
                    {
                        return false;
                    }

                    value = target == typeof(float) ? (float)number : number;
                    return true;
                }

                if (!decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var exact))
                {
                    return false;
                }

                // "2.7" is a mistake for a whole-number parameter, not a request for 3.
                if (IsInteger(target) && exact != decimal.Truncate(exact))
                {
                    return false;
                }

                value = Convert.ChangeType(exact, target, CultureInfo.InvariantCulture);
                return true;
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        public static string DescribeType(Type type)
        {
            var target = Nullable.GetUnderlyingType(type) ?? type;
            return target == typeof(bool) ? "true or false"
                : IsInteger(target) ? "a whole number"
                : IsNumeric(target) ? "a number"
                : target.IsEnum ? "one of " + string.Join(", ", Enum.GetNames(target).Take(12))
                : target == typeof(FileInfo) ? "a file path"
                : target == typeof(DirectoryInfo) ? "a folder path"
                : target.Name;
        }
    }
}
