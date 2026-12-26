using System;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace Scripts.Scriptor.Conductor
{
    /// <summary>Small JSON files that the GUI, CLI and MCP server may read while another of them writes.</summary>
    internal static class JsonFile
    {
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

        /// <summary>Returns null when the file is missing or can't be read as <typeparamref name="T"/>.</summary>
        public static T? Read<T>(string path)
            where T : class
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        return null;
                    }

                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    return JsonSerializer.Deserialize<T>(stream, Options);
                }
                catch (JsonException exception)
                {
                    // Keep a copy: the next save would otherwise replace whatever was in there.
                    TryCopy(path, path + ".bad");
                    Logger.WriteLine(Logger.LogLevel.Warning, "Couldn't read {0}, so a copy was kept as {0}.bad: {1}", path, exception.Message);
                    return null;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(40);
                }
            }

            return null;
        }

        /// <summary>Writes to a temporary file first, so a crash or a reader never sees half a file.</summary>
        public static void Write<T>(string path, T value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, Options));

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temporary, path, overwrite: true);
                    return;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    if (attempt == 5)
                    {
                        File.Delete(temporary);
                        throw;
                    }

                    Thread.Sleep(40);
                }
            }
        }

        private static void TryCopy(string from, string to)
        {
            try
            {
                File.Copy(from, to, overwrite: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The warning that follows still names the original.
            }
        }
    }
}
