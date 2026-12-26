using System;
using System.IO;
using System.Threading;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Scripts.Scriptor
{
    public static class Logger
    {
        public sealed record LogEntry(
            DateTimeOffset Timestamp,
            LogLevel Level,
            string Message,
            string? ScopeKey,
            bool IsProgress,
            string? ProgressKey,
            double? ProgressValue);

        public enum LogLevel
        {
            Event,
            Warning,
            Error,
        }

        private static readonly AsyncLocal<string?> _scopeKey = new();
        private static readonly object _fileGate = new();
        private static StreamWriter? _fileWriter;
        private static string? _sessionLogPath;
        private static bool _sessionInitialized;
        private static string? _sessionRoot;
        private static string[] _hidden = Array.Empty<string>();
        private const int KeepSessionLogs = 100;

        public delegate void LogEventHandler(string format, params object[] args);
        public delegate void LogEntryHandler(LogEntry entry);
        public static event LogEventHandler Error;
        public static event LogEventHandler Warning;
        public static event LogEventHandler Event;
        public static event LogEntryHandler EntryWritten;

        static Logger()
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                var ex = e.ExceptionObject as Exception;
                WriteCrashLine("UnhandledException", ex?.ToString() ?? e.ExceptionObject?.ToString() ?? "<unknown>");
            };

            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                WriteCrashLine("UnobservedTaskException", e.Exception.ToString());
            };
        }

        /// <summary>Replaces these texts with (hidden) in everything logged from now on.</summary>
        public static void HideValues(IEnumerable<string> values)
        {
            lock (_fileGate)
            {
                // Very short values would blank out ordinary words. Longest first, in case one contains another.
                _hidden = _hidden.Concat(values).Where(value => value.Length >= 4).Distinct().OrderByDescending(value => value.Length).ToArray();
            }
        }

        public static string Hide(string text)
        {
            foreach (var value in _hidden)
            {
                text = text.Replace(value, "(hidden)", StringComparison.Ordinal);
            }

            return text;
        }

        public static string? SessionLogPath
        {
            get
            {
                lock (_fileGate)
                {
                    return _sessionLogPath;
                }
            }
        }

        /// <summary>Writes the session log under this scripts folder. Changing the folder starts a new log there.</summary>
        public static void ConfigureFileLogging(string rootDirectory)
        {
            lock (_fileGate)
            {
                if (_sessionInitialized && !string.Equals(_sessionRoot, rootDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    _fileWriter?.Dispose();
                    _fileWriter = null;
                    _sessionInitialized = false;
                }

                InitializeSessionIfNeeded(rootDirectory);
            }
        }

        private static void DeleteOldSessionLogs(string folder)
        {
            // The name starts with the date, so ordering by name is ordering by age.
            foreach (var path in Directory.EnumerateFiles(folder, "session-*.log").OrderByDescending(path => path, StringComparer.Ordinal).Skip(KeepSessionLogs))
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Another Scriptor process has it open. It goes next time.
                }
            }
        }

        private static void InitializeSessionIfNeeded(string? rootDirectory)
        {
            lock (_fileGate)
            {
                if (_sessionInitialized)
                {
                    return;
                }

                var baseDir = string.IsNullOrWhiteSpace(rootDirectory)
                    ? Path.Combine(AppContext.BaseDirectory, ".scriptor", "logs")
                    : Path.Combine(rootDirectory, ".scriptor", "logs");

                try
                {
                    Directory.CreateDirectory(baseDir);
                    var fileName = $"session-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Environment.ProcessId}.log";
                    _sessionLogPath = Path.Combine(baseDir, fileName);
                    var stream = new FileStream(_sessionLogPath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
                    _fileWriter = new StreamWriter(stream) { AutoFlush = true };
                    _fileWriter.WriteLine($"[{DateTimeOffset.Now:O}] [INFO] Logger session started.");
                    DeleteOldSessionLogs(baseDir);
                }
                catch
                {
                    _fileWriter = null;
                }

                _sessionInitialized = true;
                _sessionRoot = rootDirectory;
            }
        }

        private static void WriteFileLine(LogEntry entry)
        {
            lock (_fileGate)
            {
                InitializeSessionIfNeeded(null);
                if (_fileWriter == null)
                {
                    return;
                }

                var progressPart = entry.IsProgress
                    ? $" progressKey={entry.ProgressKey} progress={entry.ProgressValue:0.##}%"
                    : string.Empty;

                _fileWriter.WriteLine($"[{entry.Timestamp:O}] [{entry.Level}] scope={entry.ScopeKey ?? "-"}{progressPart} :: {entry.Message}");
                _fileWriter.Flush();
            }
        }

        private static void WriteCrashLine(string source, string message)
        {
            lock (_fileGate)
            {
                InitializeSessionIfNeeded(null);
                if (_fileWriter == null)
                {
                    return;
                }

                _fileWriter.WriteLine($"[{DateTimeOffset.Now:O}] [CRASH] [{source}] {message}");
                _fileWriter.Flush();
            }
        }

        private static void EmitLegacy(LogLevel level, string format, object[] args)
        {
            switch (level)
            {
                case LogLevel.Event:
                    if (Event != null) Event(format, args);
                    break;
                case LogLevel.Warning:
                    if (Warning != null) Warning(format, args);
                    break;
                case LogLevel.Error:
                    if (Error != null) Error(format, args);
                    break;
                default:
                    if (Event != null) Event(String.Format("[{0}]", level.ToString(), format), args);
                    break;
            }
        }

        public static IDisposable BeginScope(string scopeKey)
        {
            var previous = _scopeKey.Value;
            _scopeKey.Value = scopeKey;
            return new ScopeToken(() => _scopeKey.Value = previous);
        }

        public static void Write(LogLevel level, string format, params object[] args)
        {
            var message = Hide(args != null && args.Length > 0 ? string.Format(format, args) : format);
            EmitLegacy(level, message, Array.Empty<object>());

            var entry = new LogEntry(
                DateTimeOffset.Now,
                level,
                message,
                _scopeKey.Value,
                false,
                null,
                null);
            EntryWritten?.Invoke(entry);
            WriteFileLine(entry);
        }

        public static void WriteProgress(string progressKey, double progressValue, string message = "")
        {
            var normalized = Math.Max(0, Math.Min(100, progressValue));
            var output = Hide(string.IsNullOrWhiteSpace(message) ? $"Progress {normalized:0.##}%" : message);

            var entry = new LogEntry(
                DateTimeOffset.Now,
                LogLevel.Event,
                output,
                _scopeKey.Value,
                true,
                progressKey,
                normalized);
            EntryWritten?.Invoke(entry);
            WriteFileLine(entry);
        }

        public static void WriteToProgress(string progressKey, LogLevel level, string format, params object[] args)
        {
            var message = Hide(args != null && args.Length > 0 ? string.Format(format, args) : format);
            EmitLegacy(level, message, Array.Empty<object>());

            var entry = new LogEntry(
                DateTimeOffset.Now,
                level,
                message,
                _scopeKey.Value,
                false,
                progressKey,
                null);
            EntryWritten?.Invoke(entry);
            WriteFileLine(entry);
        }

        public static void WriteLine(LogLevel level, string format, params object[] args)
        {
            Write(level, format +"\n", args);
        }

        private sealed class ScopeToken : IDisposable
        {
            private readonly Action _dispose;
            private bool _isDisposed;

            public ScopeToken(Action dispose)
            {
                _dispose = dispose;
            }

            public void Dispose()
            {
                if (_isDisposed)
                {
                    return;
                }

                _dispose();
                _isDisposed = true;
            }
        }
    }
}
