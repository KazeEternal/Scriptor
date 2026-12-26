using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using Scripts.Scriptor.Conductor;

namespace Scripts.Scriptor.Historator
{
    public sealed class RunRecord
    {
        public string Id { get; set; } = string.Empty;
        public string RoutineId { get; set; } = string.Empty;
        public string RoutineName { get; set; } = string.Empty;

        /// <summary>What started the run: "App", "CLI", or the name of the MCP client.</summary>
        public string Source { get; set; } = string.Empty;

        public string? Playlist { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public double DurationSeconds { get; set; }
        public RunStatus Status { get; set; }
        public string? Error { get; set; }

        /// <summary>The values used. Password parameters are stored as <see cref="RunHistory.Redacted"/>.</summary>
        public Dictionary<string, string> Parameters { get; set; } = new();
    }

    /// <summary>One line of output, with when it was written and which task wrote it.</summary>
    public sealed record RunLine(DateTimeOffset Time, Logger.LogLevel Level, string Text, string? Task = null, double? Percent = null);

    /// <summary>
    /// Finished runs, newest last, in <c>.scriptor/history/runs.jsonl</c>, with each run's output beside it. Several
    /// Scriptor processes can add to it at once.
    /// </summary>
    public sealed class RunHistory
    {
        public const string Redacted = "(hidden)";
        private const int Keep = 500;
        private const int PruneAt = 600;

        private readonly object _gate = new();

        public RunHistory(string scriptsRoot)
        {
            Folder = Path.Combine(scriptsRoot, ".scriptor", "history");
            FilePath = Path.Combine(Folder, "runs.jsonl");
        }

        public string Folder { get; }

        public string FilePath { get; }

        public void Add(RunRecord record, string output, IReadOnlyList<RunLine>? details = null)
        {
            lock (_gate)
            {
                try
                {
                    Directory.CreateDirectory(Folder);
                    File.WriteAllText(GetOutputPath(record.Id), output);
                    if (details != null)
                    {
                        File.WriteAllLines(GetDetailsPath(record.Id), details.Select(line => JsonSerializer.Serialize(line, DetailsOptions)));
                    }

                    using (LockAcrossProcesses())
                    {
                        WithRetry(() =>
                        {
                            using var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                            stream.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(record) + "\n"));
                        });
                        Prune();
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Losing a history entry must never fail the run it describes.
                    Logger.WriteLine(Logger.LogLevel.Warning, "Couldn't save run history: {0}", exception.Message);
                }
            }
        }

        /// <summary>Newest first.</summary>
        public IReadOnlyList<RunRecord> Read(int limit = Keep)
        {
            var records = new List<RunRecord>();
            foreach (var line in ReadLines())
            {
                try
                {
                    if (JsonSerializer.Deserialize<RunRecord>(line) is { } record)
                    {
                        records.Add(record);
                    }
                }
                catch (JsonException)
                {
                    // A line cut short by a crash. The rest are still good.
                }
            }

            records.Reverse();
            return records.OrderByDescending(record => record.StartedAt).Take(limit).ToList();
        }

        public RunRecord? Find(string id) => Read().FirstOrDefault(record => string.Equals(record.Id, id, StringComparison.OrdinalIgnoreCase));

        public string? ReadOutput(string id)
        {
            return IsId(id) && File.Exists(GetOutputPath(id)) ? File.ReadAllText(GetOutputPath(id)) : null;
        }

        /// <summary>The output with times and tasks. Null for runs from before those were kept.</summary>
        public IReadOnlyList<RunLine>? ReadDetails(string id)
        {
            if (!IsId(id) || !File.Exists(GetDetailsPath(id)))
            {
                return null;
            }

            try
            {
                return File.ReadLines(GetDetailsPath(id)).Select(line => JsonSerializer.Deserialize<RunLine>(line, DetailsOptions)!).ToList();
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>Ids are generated as hex. Anything else could be an attempt to read some other file.</summary>
        private static bool IsId(string id) => id.Length > 0 && id.All(char.IsAsciiHexDigit);

        public void Clear()
        {
            lock (_gate)
            {
                Directory.CreateDirectory(Folder);
                using (LockAcrossProcesses())
                {
                    foreach (var file in Directory.EnumerateFiles(Folder).Where(file => file != LockPath))
                    {
                        File.Delete(file);
                    }
                }
            }
        }

        private string LockPath => Path.Combine(Folder, "lock");

        /// <summary>Held while adding, so one process can't trim the file while another writes to it.</summary>
        private FileStream LockAcrossProcesses()
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException) when (attempt < 200)
                {
                    Thread.Sleep(10);
                }
            }
        }

        private static readonly JsonSerializerOptions DetailsOptions = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

        private string GetDetailsPath(string id) => Path.Combine(Folder, id + ".lines");

        private string GetOutputPath(string id) => Path.Combine(Folder, id + ".log");

        private string[] ReadLines()
        {
            if (!File.Exists(FilePath))
            {
                return Array.Empty<string>();
            }

            string text = string.Empty;
            WithRetry(() =>
            {
                using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                text = reader.ReadToEnd();
            });
            return text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        private void Prune()
        {
            if (ReadLines().Length < PruneAt)
            {
                return;
            }

            var kept = Read(Keep).Reverse().ToList();
            WithRetry(() =>
            {
                var temporary = FilePath + ".tmp";
                File.WriteAllLines(temporary, kept.Select(record => JsonSerializer.Serialize(record)));
                File.Move(temporary, FilePath, overwrite: true);
            });

            var ids = kept.Select(record => record.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(Folder).Where(file => Path.GetExtension(file) is ".log" or ".lines"))
            {
                if (!ids.Contains(Path.GetFileNameWithoutExtension(file)))
                {
                    File.Delete(file);
                }
            }
        }

        private static void WithRetry(Action action)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    action();
                    return;
                }
                catch (IOException) when (attempt < 10)
                {
                    Thread.Sleep(20 + attempt * 10);
                }
            }
        }
    }

    /// <summary>Picks the progress reports worth keeping: one every 10% tells the story, and all of them would bury it.</summary>
    public sealed class ProgressSteps
    {
        private readonly Dictionary<string, double> _last = new();

        public bool IsStep(string key, double percent)
        {
            if (_last.TryGetValue(key, out var last) && Math.Abs(percent - last) < 10 && !(percent >= 100 && last < 100))
            {
                return false;
            }

            _last[key] = percent;
            return true;
        }
    }

    /// <summary>Collects what one run writes to the log.</summary>
    public sealed class RunOutput : IDisposable
    {
        private const int MaxChars = 200_000;
        private const int MaxDetails = 10_000;

        private readonly string _scopeId;
        private readonly object _gate = new();
        private readonly LinkedList<string> _lines = new();
        private readonly Queue<RunLine> _details = new();
        private readonly ProgressSteps _steps = new();
        private int _length;
        private bool _truncated;

        public RunOutput(string scopeId)
        {
            _scopeId = scopeId;
            Logger.EntryWritten += OnEntry;
        }

        /// <summary>The latest progress message, such as "Copying files (40%)".</summary>
        public string? Progress { get; private set; }

        public string GetText(int maxChars = MaxChars)
        {
            lock (_gate)
            {
                var text = string.Join("\n", _lines);
                var cut = _truncated;
                if (text.Length > maxChars)
                {
                    text = text[^maxChars..];
                    cut = true;
                }

                return cut ? "... (earlier output left out) ...\n" + text : text;
            }
        }

        public IReadOnlyList<RunLine> GetDetails()
        {
            lock (_gate)
            {
                return _details.ToList();
            }
        }

        /// <summary>Progress keys end in a number that keeps two tasks of the same name apart: "Worker:2".</summary>
        public static string GetTaskName(string progressKey)
        {
            var colon = progressKey.LastIndexOf(':');
            return colon > 0 && progressKey[(colon + 1)..].All(char.IsAsciiDigit) ? progressKey[..colon] : progressKey;
        }

        public void Dispose() => Logger.EntryWritten -= OnEntry;

        private void AddDetail(RunLine line)
        {
            _details.Enqueue(line);
            if (_details.Count > MaxDetails)
            {
                _details.Dequeue();
            }
        }

        private void OnEntry(Logger.LogEntry entry)
        {
            if (!string.Equals(entry.ScopeKey, _scopeId, StringComparison.Ordinal))
            {
                return;
            }

            lock (_gate)
            {
                if (entry.IsProgress)
                {
                    var percent = entry.ProgressValue ?? 0;
                    Progress = FormattableString.Invariant($"{entry.Message} ({percent:0}%)");

                    var key = entry.ProgressKey ?? "progress";
                    if (_steps.IsStep(key, percent))
                    {
                        AddDetail(new RunLine(entry.Timestamp, entry.Level, entry.Message, key, percent));
                    }

                    return;
                }

                var prefix = entry.Level switch
                {
                    Logger.LogLevel.Warning => "[warn] ",
                    Logger.LogLevel.Error => "[error] ",
                    _ => string.Empty,
                };
                AddDetail(new RunLine(entry.Timestamp, entry.Level, entry.Message.TrimEnd('\r', '\n'), entry.ProgressKey));
                var task = entry.ProgressKey == null ? string.Empty : GetTaskName(entry.ProgressKey) + ": ";
                var line = prefix + task + entry.Message.TrimEnd('\r', '\n');
                _lines.AddLast(line);
                _length += line.Length + 1;
                while (_length > MaxChars && _lines.Count > 1)
                {
                    _length -= _lines.First!.Value.Length + 1;
                    _lines.RemoveFirst();
                    _truncated = true;
                }
            }
        }
    }
}
