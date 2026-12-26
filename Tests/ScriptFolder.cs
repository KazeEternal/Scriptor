using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Scripts.Scriptor;
using Scripts.Scriptor.Conductor;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Scriptor.Tests
{
    /// <summary>A temporary scripts folder with real scripts, compiled the way Scriptor compiles them.</summary>
    internal sealed class ScriptFolder : IDisposable
    {
        public const string Source = """
            using System;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Scripts.Scriptor;
            using Scripts.Scriptor.Attributor;

            namespace TestScripts
            {
                public enum Speed { Slow, Fast }

                [ScriptCollectionName("Test Routines")]
                public class Routines : IScriptCollection
                {
                    [ScriptRoutine("Works", "Logs a line.", Safety = RoutineSafety.ReadOnly)]
                    public void Works(IScriptContext context) => Logger.WriteLine(Logger.LogLevel.Event, "it worked");

                    [ScriptRoutine("Reports Failure", "")]
                    public void ReportsFailure(IScriptContext context) => context.IsSuccess = false;

                    [ScriptRoutine("Async Failure", "")]
                    public async Task AsyncFailure(IScriptContext context)
                    {
                        await Task.Delay(50);
                        Logger.WriteLine(Logger.LogLevel.Event, "after the await");
                        throw new InvalidOperationException("late failure");
                    }

                    [ScriptRoutine("Async Value", "")]
                    public async ValueTask<int> AsyncValue(IScriptContext context)
                    {
                        await Task.Delay(50);
                        throw new InvalidOperationException("late failure");
                    }

                    [ScriptRoutine("Waits", "")]
                    public void Waits(IScriptContext context)
                    {
                        for (var i = 0; i < 200; i++)
                        {
                            context.ReportProgress("wait", i / 2.0, "Waiting");
                            context.CancellationToken.WaitHandle.WaitOne(50);
                            context.ThrowIfCancellationRequested();
                        }
                    }

                    [ScriptRoutine("Ignores Stop", "")]
                    public void IgnoresStop(IScriptContext context) => Thread.Sleep(600);

                    [ScriptRoutine("Token Parameter", "")]
                    public async Task TokenParameter(string note, CancellationToken token) => await Task.Delay(10000, token);

                    [ScriptRoutine("Echo", "")]
                    public void Echo(
                        IScriptContext context,
                        int count = 5,
                        [Parameter("Api Key", "The key.", "ui:password", "from-script")] string key = "",
                        [Parameter("Level", "", "ui:slider(0,10,1)", 3)] int level = 0,
                        Speed speed = Speed.Fast,
                        double? ratio = null)
                        => Logger.WriteLine(Logger.LogLevel.Event, "{0}", $"count={count} level={level} speed={speed} ratio={ratio?.ToString() ?? "none"}");

                    [ScriptRoutine("Erase", "DANGEROUS: erases things.")]
                    public void Erase(IScriptContext context) { }

                    [ScriptRoutine("Runs Program", "")]
                    public void RunsProgram(IScriptContext context, string arguments)
                        => context.IsSuccess = context.RunProcess("dotnet", arguments) == 0;

                    // Shows where a value went.
                    [ScriptRoutine("Paths", "")]
                    public void Paths(
                        IScriptContext context,
                        [Parameter("Repo", "", "", @"{DevHome}/Scriptor")] DirectoryInfo repo,
                        string note = "{NotAVariable}")
                        => Logger.WriteLine(Logger.LogLevel.Event, "{0}", $"repo={repo} note={note} home={context.Variables.Get("DevHome", "none")}");

                    [ScriptRoutine("Two Tasks", "")]
                    public void TwoTasks(IScriptContext context)
                    {
                        var first = context.CreateProgressChannel("Copy");
                        var second = context.CreateProgressChannel("Copy");
                        for (var i = 0; i <= 100; i++) first.Report(i, "Copying");
                        second.Report(50, "Copying");
                        second.LogWarning("slow disk");
                    }

                    [ScriptRoutine("Private", ""), McpHidden]
                    public void Private(IScriptContext context) { }
                }
            }
            """;

        public ScriptFolder(string? extraFile = null)
        {
            Root = Directory.CreateTempSubdirectory("scriptor-test-").FullName;
            File.WriteAllText(Path.Combine(Root, "Routines.cs"), Source);
            if (extraFile != null)
            {
                File.WriteAllText(Path.Combine(Root, "Extra.cs"), extraFile);
            }

            Logger.ConfigureFileLogging(Root);
            Variables = new VariableStore(Path.Combine(Root, ".scriptor", "variables.json"));
            Runtime = new ScriptRuntimeService(Root, Variables);
            LoadResult = Runtime.ReloadScripts();
        }

        public string Root { get; }

        public ScriptRuntimeService Runtime { get; }

        public VariableStore Variables { get; }

        public ScriptCompilationResult LoadResult { get; }

        public ScriptRoutineDescriptor this[string name] =>
            Runtime.CurrentSnapshot!.Collections.SelectMany(c => c.Routines).Single(r => r.Name == name);

        public IReadOnlyList<object?> Defaults(string name)
        {
            Assert.True(this[name].TryBindArguments(_ => null, out var arguments, out var errors), string.Join("; ", errors));
            return arguments;
        }

        public void Dispose()
        {
            Runtime.Dispose();
            Logger.ConfigureFileLogging(Path.GetTempPath());
            Directory.Delete(Root, recursive: true);
        }
    }
}
