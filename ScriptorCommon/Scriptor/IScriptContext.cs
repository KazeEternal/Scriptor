using System;
using System.Diagnostics;
using System.Threading;

namespace Scripts.Scriptor
{
    public class IScriptContext
    {
        private readonly CancellationToken _cancellationToken;
        private int _progressChannelCounter;
        private int _cancellationObserved;

        public IScriptContext()
        {
        }

        internal IScriptContext(CancellationToken cancellationToken)
        {
            _cancellationToken = cancellationToken;
        }

        public bool IsSuccess { get; set; } = true;
        public string Name { get; set; } = string.Empty;

        /// <summary>
        /// The variables from Settings. Prefer <c>{DevHome}</c> in a parameter's default: the routine then gets the finished
        /// value as an ordinary argument, and works the same when another program calls it.
        /// </summary>
        public ScriptVariables Variables { get; set; } = ScriptVariables.Empty;

        /// <summary>
        /// Signalled when someone presses Stop, or an AI client cancels the run. Pass it to async calls, or call
        /// <see cref="ThrowIfCancellationRequested"/> inside loops. A routine that never uses it runs to the end.
        /// </summary>
        public CancellationToken CancellationToken
        {
            get
            {
                Volatile.Write(ref _cancellationObserved, 1);
                return _cancellationToken;
            }
        }

        /// <summary>True once the routine has used the token, which means Stop can work.</summary>
        internal bool CancellationObserved => Volatile.Read(ref _cancellationObserved) == 1;

        public void ThrowIfCancellationRequested()
        {
            CancellationToken.ThrowIfCancellationRequested();
        }

        public void ReportProgress(string progressKey, double progressValue, string message = "")
        {
            Logger.WriteProgress(progressKey, progressValue, message);
        }

        public ScriptProgressChannel CreateProgressChannel(string displayName)
        {
            var safeName = string.IsNullOrWhiteSpace(displayName) ? "task" : displayName.Trim();
            var channelId = Interlocked.Increment(ref _progressChannelCounter);
            var key = $"{safeName}:{channelId}";

            return new ScriptProgressChannel(
                key,
                safeName,
                (value, message) => ReportProgress(key, value, string.IsNullOrWhiteSpace(message) ? safeName : message));
        }

        /// <summary>
        /// Runs a program, writes its output to the run log and returns its exit code. If the run is stopped, the
        /// program and anything it started are ended too.
        /// </summary>
        public int RunProcess(string fileName, string arguments = "", string? workingDirectory = null)
        {
            var token = CancellationToken;
            token.ThrowIfCancellationRequested();

            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(fileName, arguments ?? string.Empty)
                {
                    WorkingDirectory = workingDirectory ?? string.Empty,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };

            // The event handlers run on other threads; ExecutionContext carries the log scope across to them.
            process.OutputDataReceived += (_, e) => WriteProcessLine(e.Data, Logger.LogLevel.Event);
            process.ErrorDataReceived += (_, e) => WriteProcessLine(e.Data, Logger.LogLevel.Warning);
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using (token.Register(() => TryKill(process)))
            {
                process.WaitForExit();
            }

            token.ThrowIfCancellationRequested();
            return process.ExitCode;
        }

        private static void WriteProcessLine(string? line, Logger.LogLevel level)
        {
            if (line != null)
            {
                Logger.Write(level, line);
            }
        }

        private static void TryKill(Process process)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is InvalidOperationException
                or System.ComponentModel.Win32Exception
                or NotSupportedException
                or AggregateException)
            {
                // It had already ended.
            }
        }
    }
}
