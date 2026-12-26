using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace GUI
{
    /// <summary>
    /// Opens scripts in Visual Studio and attaches its debugger to Scriptor. The work is done by a second copy of this
    /// program: while Visual Studio attaches, it pauses Scriptor, which then couldn't answer it.
    /// </summary>
    internal static class VisualStudio
    {
        public const string Switch = "--visual-studio";
        public const string Show = "show";
        public const string Open = "open";
        public const string Attach = "attach";

        /// <summary>Visual Studio 2026, the first that supports .NET 10. Older ones are never used, even when they are already open.</summary>
        private const int MinimumVersion = 18;

        private const int CallRejected = unchecked((int)0x80010001);
        private const int RetryLater = unchecked((int)0x8001010A);
        private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(2);

        /// <summary>What F5 in Visual Studio starts, or null when this isn't running from its own .exe.</summary>
        public static string? ScriptorExecutable =>
            Environment.ProcessPath is { } path && !Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? path : null;

        /// <summary>Returns null when it worked, or why it didn't.</summary>
        public static async Task<string?> RunAsync(string action, string solution, params string[] arguments)
        {
            if (!OperatingSystem.IsWindows())
            {
                if (action == Attach)
                {
                    return "Attaching needs Visual Studio on Windows.";
                }

                Process.Start(new ProcessStartInfo(action == Open ? arguments[0] : solution) { UseShellExecute = true });
                return null;
            }

            var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            if (ScriptorExecutable == null)
            {
                start.ArgumentList.Add(typeof(VisualStudio).Assembly.Location);
            }

            foreach (var argument in new[] { Switch, action, solution }.Concat(arguments))
            {
                start.ArgumentList.Add(argument);
            }

            using var helper = Process.Start(start)!;
            var problem = (await helper.StandardError.ReadToEndAsync()).Trim();
            await helper.WaitForExitAsync();
            return helper.ExitCode == 0 ? null : problem.Length > 0 ? problem : $"The helper ended with code {helper.ExitCode}.";
        }

        /// <summary>The second copy's whole job. Arguments: the switch, the action, the solution, then the action's own.</summary>
        public static int RunHelper(string[] args)
        {
            string? problem = "Visual Studio didn't answer.";
            var thread = new Thread(() =>
            {
                try
                {
                    problem = OperatingSystem.IsWindows() ? Perform(args[1], args[2], args[3..]) : "This needs Windows.";
                }
                catch (Exception exception)
                {
                    problem = exception.Message;
                }
            });
            if (OperatingSystem.IsWindows())
            {
                thread.SetApartmentState(ApartmentState.STA); // what Visual Studio's automation expects
            }

            thread.Start();
            thread.Join();
            if (problem == null)
            {
                return 0;
            }

            Console.Error.WriteLine(problem);
            return 1;
        }

        [SupportedOSPlatform("windows")]
        private static string? Perform(string action, string solution, string[] arguments)
        {
            CoRegisterMessageFilter(new WaitWhileBusy(), out _);
            var clock = Stopwatch.StartNew();
            var studio = Find(solution);
            if (studio == null)
            {
                // Not by name: Windows starts whichever version registered devenv.exe, which can be a very old one.
                if (FindInstalled() is not { } program)
                {
                    return "Scriptor needs Visual Studio 2026 or later, because the scripts use .NET 10. It didn't find one on this PC.";
                }

                Process.Start(new ProcessStartInfo(program, $"\"{solution}\"") { UseShellExecute = true });
                if (action == Show)
                {
                    return null;
                }

                while ((studio = Find(solution)) == null)
                {
                    if (clock.Elapsed > StartTimeout)
                    {
                        return "Visual Studio didn't open the solution within two minutes. If it runs as administrator, Scriptor has to as well.";
                    }

                    Thread.Sleep(500);
                }
            }

            dynamic dte = studio;
            switch (action)
            {
                case Open:
                    var window = Retry(() => (object)dte.ItemOperations.OpenFile(arguments[0]));
                    try
                    {
                        Retry(() =>
                        {
                            ((dynamic)window).Document.Selection.GotoLine(int.Parse(arguments[1]), false);
                            return true;
                        });
                    }
                    catch (Exception)
                    {
                        // The file is open, which is what matters. Only the jump to the line is missing.
                    }

                    break;

                case Attach:
                    var id = int.Parse(arguments[0]);
                    var found = Retry(() =>
                    {
                        foreach (dynamic process in dte.Debugger.LocalProcesses)
                        {
                            if ((int)process.ProcessID == id)
                            {
                                process.Attach();
                                return true;
                            }
                        }

                        return false;
                    });
                    if (!found)
                    {
                        return "Visual Studio doesn't see Scriptor. If only one of them runs as administrator, start both the same way.";
                    }

                    return null; // Scriptor stays in front, because that is where the routine is started.
            }

            Retry(() =>
            {
                dte.MainWindow.Activate();
                return true;
            });
            return null;
        }

        /// <summary>Asks the locator that comes with the Visual Studio Installer for the newest version that will do.</summary>
        private static string? FindInstalled()
        {
            var locator = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer", "vswhere.exe");
            if (!File.Exists(locator))
            {
                return null;
            }

            // A preview only when there is no released version.
            foreach (var preview in new[] { false, true })
            {
                var start = new ProcessStartInfo(locator, $"-latest -version [{MinimumVersion}.0,) -property productPath -utf8 -nologo{(preview ? " -prerelease" : string.Empty)}")
                {
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var process = Process.Start(start)!;
                var path = process.StandardOutput.ReadToEnd().Trim();
                process.WaitForExit();
                if (File.Exists(path))
                {
                    return path;
                }
            }

            return null;
        }

        /// <summary>18 for "!VisualStudio.DTE.18.0:1234", and 0 for anything that isn't Visual Studio.</summary>
        private static int GetMajorVersion(string runningObject)
        {
            const string Prefix = "!VisualStudio.DTE.";
            return runningObject.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(runningObject[Prefix.Length..].Split('.')[0], out var version) ? version : 0;
        }

        /// <summary>The Visual Studio that has this solution open, or null.</summary>
        [SupportedOSPlatform("windows")]
        private static object? Find(string solution)
        {
            Marshal.ThrowExceptionForHR(GetRunningObjectTable(0, out var table));
            Marshal.ThrowExceptionForHR(CreateBindCtx(0, out var context));
            table.EnumRunning(out var running);
            var next = new IMoniker[1];
            while (running.Next(1, next, IntPtr.Zero) == 0)
            {
                try
                {
                    next[0].GetDisplayName(context, null, out var name);
                    if (GetMajorVersion(name) < MinimumVersion || table.GetObject(next[0], out var found) != 0)
                    {
                        continue;
                    }

                    dynamic dte = found;
                    if (string.Equals((string)dte.Solution.FullName, solution, StringComparison.OrdinalIgnoreCase))
                    {
                        return found;
                    }
                }
                catch (Exception exception) when (IsBusy(exception)
                    || exception is COMException or UnauthorizedAccessException or InvalidCastException or MissingMemberException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
                {
                    // Still starting, or busy. The next look will tell.
                }
            }

            return null;
        }

        /// <summary>Visual Studio turns calls away while it is busy, such as when it is still loading.</summary>
        private static T Retry<T>(Func<T> action)
        {
            for (var clock = Stopwatch.StartNew(); ;)
            {
                try
                {
                    return action();
                }
                catch (Exception exception) when (IsBusy(exception) && clock.Elapsed < TimeSpan.FromMinutes(1))
                {
                    Thread.Sleep(300);
                }
            }
        }

        /// <summary>When a member is looked up by name, .NET reports the code only in the message of another exception.</summary>
        private static bool IsBusy(Exception exception) =>
            exception.HResult is CallRejected or RetryLater
            || exception.Message.Contains("0x80010001", StringComparison.OrdinalIgnoreCase)
            || exception.Message.Contains("0x8001010A", StringComparison.OrdinalIgnoreCase);

        /// <summary>Has Windows repeat a call that Visual Studio turned away, before it becomes an error here.</summary>
        private sealed class WaitWhileBusy : IOleMessageFilter
        {
            private const int Cancel = -1;
            private const int GiveUpAfter = 30_000;

            public int HandleInComingCall(int callType, IntPtr caller, int tickCount, IntPtr interfaceInfo) => 0; // handled

            public int RetryRejectedCall(IntPtr callee, int tickCount, int rejectType) => tickCount < GiveUpAfter ? 250 : Cancel; // milliseconds to wait

            public int MessagePending(IntPtr callee, int tickCount, int pendingType) => 2; // keep waiting for the answer
        }

        [ComImport, Guid("00000016-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IOleMessageFilter
        {
            [PreserveSig]
            int HandleInComingCall(int callType, IntPtr caller, int tickCount, IntPtr interfaceInfo);

            [PreserveSig]
            int RetryRejectedCall(IntPtr callee, int tickCount, int rejectType);

            [PreserveSig]
            int MessagePending(IntPtr callee, int tickCount, int pendingType);
        }

        [DllImport("ole32.dll")]
        private static extern int CoRegisterMessageFilter(IOleMessageFilter? filter, out IOleMessageFilter? previous);

        [DllImport("ole32.dll")]
        private static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable table);

        [DllImport("ole32.dll")]
        private static extern int CreateBindCtx(int reserved, out IBindCtx context);
    }
}
