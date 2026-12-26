using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Scripts.Scriptor;
using Scripts.Scriptor.Conductor;
using Xunit;

namespace Scriptor.Tests
{
    public sealed class VariableTests : IDisposable
    {
        private readonly ScriptFolder _scripts = new();

        public void Dispose() => _scripts.Dispose();

        [Fact]
        public void Names_in_braces_are_replaced_and_everything_else_is_left_alone()
        {
            var variables = new ScriptVariables(new Dictionary<string, string> { ["DevHome"] = "/dev" });

            Assert.Equal("/dev/Pond and /dev", variables.Expand("{DevHome}/Pond and {devhome}"));
            foreach (var text in new[] { "{{DevHome}}", "${DevHome}", "{edition-Extended}", "{ \"a\": 1 }", "{Other}", "{0}" })
            {
                Assert.Equal(text, variables.Expand(text));
            }
        }

        [Fact]
        public async Task A_routine_gets_finished_values()
        {
            _scripts.Variables.Save(new[] { new VariableDefinition { Name = "DevHome", Value = "/dev-home" } });
            Assert.True(_scripts["Paths"].TryBindArguments(_ => null, out var arguments, out var errors, _scripts.Variables.GetValues()), string.Join(" ", errors));
            var result = await _scripts.Runtime.ExecuteRoutineAsync(_scripts["Paths"], arguments);

            Assert.Equal("/dev-home/Scriptor", Assert.IsType<DirectoryInfo>(arguments[0]).ToString());
            Assert.Contains("note={NotAVariable} home=/dev-home", _scripts.Runtime.History.ReadOutput(result.ExecutionScopeId));
        }

        [Fact]
        public void An_unknown_name_in_a_path_stops_the_run()
        {
            Assert.False(_scripts["Paths"].TryBindArguments(_ => null, out _, out var errors, _scripts.Variables.GetValues()));
            Assert.Contains("no variable named DevHome", Assert.Single(errors));
        }

        [Fact]
        public void Changes_by_another_process_are_seen_and_the_command_line_wins()
        {
            Assert.Equal("none", _scripts.Variables.GetValues().Get("DevHome", "none"));
            new VariableStore(_scripts.Variables.FilePath).Save(new[] { new VariableDefinition { Name = "DevHome", Value = "saved" } });
            Assert.Equal("saved", _scripts.Variables.GetValues()["devhome"]);

            _scripts.Variables.Overrides["DevHome"] = "from the command line";
            Assert.Equal("from the command line", _scripts.Variables.GetValues()["DevHome"]);
        }

        [Fact]
        public void An_unreadable_secret_is_kept_when_others_are_saved()
        {
            File.WriteAllText(_scripts.Variables.FilePath, """[{"Name":"Token","Secret":true,"Protected":"bm90IG1pbmU="}]""");
            var token = Assert.Single(_scripts.Variables.Load());
            Assert.True(token.Unreadable);

            _scripts.Variables.Save(new[] { token, new VariableDefinition { Name = "DevHome", Value = "x" } });
            Assert.Contains("bm90IG1pbmU=", File.ReadAllText(_scripts.Variables.FilePath));
            Assert.False(_scripts.Variables.GetValues().ContainsKey("Token"));
        }

        [Fact]
        public async Task Hidden_values_stay_out_of_logs_and_history()
        {
            Logger.HideValues(new[] { "s3cret-value" });
            _scripts["Paths"].TryBindArguments(parameter => parameter.Name == "note" ? "s3cret-value" : "/tmp", out var arguments, out _);
            var result = await _scripts.Runtime.ExecuteRoutineAsync(_scripts["Paths"], arguments);

            Assert.Contains("note=(hidden)", _scripts.Runtime.History.ReadOutput(result.ExecutionScopeId));
            foreach (var file in Directory.EnumerateFiles(Path.Combine(_scripts.Root, ".scriptor"), "*", SearchOption.AllDirectories))
            {
                using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                Assert.DoesNotContain("s3cret-value", reader.ReadToEnd());
            }
        }

        /// <summary>
        /// The promise that lets a script grow into its own program: compiled as an ordinary library and called with
        /// ordinary arguments, with no Scriptor runtime, folder or settings.
        /// </summary>
        [Fact]
        public void Scripts_work_in_a_program_without_scriptor()
        {
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Where(path => !Path.GetFileName(path).StartsWith("Scripts", StringComparison.Ordinal))
                .Select(path => MetadataReference.CreateFromFile(path));
            var compilation = CSharpCompilation.Create(
                "SomeOtherProgram",
                new[] { CSharpSyntaxTree.ParseText(ScriptFolder.Source) },
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var assembly = new MemoryStream();
            var emitted = compilation.Emit(assembly);
            Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));

            assembly.Position = 0;
            var type = new AssemblyLoadContext("other", isCollectible: true).LoadFromStream(assembly).GetType("TestScripts.Routines")!;
            var lines = new List<string>();
            Logger.LogEntryHandler listen = entry => lines.Add(entry.Message);
            Logger.EntryWritten += listen;
            try
            {
                type.GetMethod("Paths")!.Invoke(Activator.CreateInstance(type), new object[] { new IScriptContext(), new DirectoryInfo("/anywhere"), "plain" });
            }
            finally
            {
                Logger.EntryWritten -= listen;
            }

            Assert.Contains("repo=/anywhere note=plain home=none", Assert.Single(lines));
        }
    }
}
