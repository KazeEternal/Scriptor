using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Scripts.Scriptor;
using Scripts.Scriptor.Conductor;
using Xunit;

namespace Scriptor.Tests
{
    /// <summary>Deleting, creating and debugging script files.</summary>
    public sealed class ScriptFileTests : IDisposable
    {
        private const string Extra = """
            using Scripts.Scriptor;
            using Scripts.Scriptor.Attributor;

            namespace More
            {
                [ScriptCollectionGroup("Tools")]
                public class First : IScriptCollection
                {
                    [ScriptRoutine("One", "")]
                    public void One(IScriptContext context) => Helper();

                    // About two.
                    [ScriptRoutine("Two", "")]
                    public void Two(IScriptContext context) { }

                    public static void Helper() { }
                }

                public class Second : IScriptCollection
                {
                    [ScriptRoutine("Three", "")]
                    public void Three(IScriptContext context) { }
                }
            }
            """;

        private readonly ScriptFolder _scripts = new(Extra);
        private readonly ScriptRemover _remover;

        public ScriptFileTests()
        {
            _remover = new ScriptRemover(_scripts.Runtime);
        }

        private string ExtraPath => Path.Combine(_scripts.Root, "Extra.cs");

        public void Dispose() => _scripts.Dispose();

        private ScriptCollectionDescriptor Collection(string name) => _scripts.Runtime.CurrentSnapshot!.Collections.Single(c => c.Name == name);

        [Fact]
        public void Deleting_a_routine_leaves_the_rest_of_the_file_as_it_was()
        {
            var plan = _remover.PlanRoutine(Collection("First"), _scripts["Two"]);
            Assert.Null(plan.Problem);
            Assert.Equal(Extra, File.ReadAllText(ExtraPath)); // planning changes nothing

            _remover.Apply(plan);
            _scripts.Runtime.ReloadScripts();
            var left = File.ReadAllText(ExtraPath);
            Assert.DoesNotContain("About two", left);
            Assert.StartsWith(Extra[..Extra.IndexOf("        // About two.", StringComparison.Ordinal)].TrimEnd(), left);
            Assert.Equal(new[] { "One" }, Collection("First").Routines.Select(r => r.Name));

            Assert.Null(_remover.Restore(Assert.Single(_remover.ListDeleted())));
            Assert.Equal(Extra, File.ReadAllText(ExtraPath));
            Assert.Empty(_remover.ListDeleted());
        }

        [Fact]
        public void Deleting_a_collection_keeps_others_in_the_same_file()
        {
            _remover.Apply(_remover.PlanCollection(Collection("Second")));
            _scripts.Runtime.ReloadScripts();

            Assert.True(File.Exists(ExtraPath));
            Assert.DoesNotContain(_scripts.Runtime.CurrentSnapshot!.Collections, c => c.Name == "Second");
            Assert.Equal("One", _scripts["One"].Name);
        }

        [Fact]
        public void Deleting_the_only_collection_removes_the_file_and_it_can_come_back()
        {
            var path = Path.Combine(_scripts.Root, "Routines.cs");
            _remover.Apply(_remover.PlanCollection(Collection("Test Routines")));
            Assert.False(File.Exists(path));

            Assert.Null(_remover.Restore(Assert.Single(_remover.ListDeleted())));
            Assert.Equal(ScriptFolder.Source, File.ReadAllText(path));
        }

        [Fact]
        public void Code_that_other_scripts_use_is_not_deleted()
        {
            File.WriteAllText(Path.Combine(_scripts.Root, "User.cs"), "class User { void Go() => More.First.Helper(); }");
            _scripts.Runtime.ReloadScripts();

            var plan = _remover.PlanCollection(Collection("First"));
            Assert.Contains("User.cs, line 1", plan.Problem);
            Assert.Throws<InvalidOperationException>(() => _remover.Apply(plan));
            Assert.Equal(Extra, File.ReadAllText(ExtraPath));
        }

        [Fact]
        public void Restoring_never_undoes_later_edits()
        {
            _remover.Apply(_remover.PlanRoutine(Collection("First"), _scripts["Two"]));
            File.AppendAllText(ExtraPath, "// a later edit");

            Assert.Contains("has changed since", _remover.Restore(Assert.Single(_remover.ListDeleted())));
            Assert.EndsWith("// a later edit", File.ReadAllText(ExtraPath));
        }

        [Fact]
        public void Groups_come_from_the_script_unless_changed_in_the_app()
        {
            var options = new RoutineOptions();
            Assert.Equal("Tools", options.GetGroup(Collection("First")));
            Assert.Null(options.GetGroup(Collection("Second")));

            options.SetGroup(Collection("First"), null);
            options.SetGroup(Collection("Second"), "Mine");
            options.Save(_scripts.Root);
            var loaded = RoutineOptions.Load(_scripts.Root);
            Assert.Null(loaded.GetGroup(Collection("First")));
            Assert.Equal("Mine", loaded.GetGroup(Collection("Second")));

            loaded.SetGroup(Collection("First"), "Tools");
            Assert.DoesNotContain("More.First", loaded.Groups.Keys);
        }

        [Fact]
        public void A_new_script_compiles_and_its_name_is_only_used_once()
        {
            var path = ScriptProjectGenerator.CreateScript(_scripts.Root, "Pond \"Backup\" tools 2");
            _scripts.Runtime.ReloadScripts();

            Assert.Equal("PondBackupTools2Scripts.cs", Path.GetFileName(path));
            Assert.Empty(_scripts.Runtime.LastDiagnostics);
            Assert.Equal("New Routine", Assert.Single(Collection("Pond \"Backup\" tools 2").Routines).Name);
            Assert.Throws<IOException>(() => ScriptProjectGenerator.CreateScript(_scripts.Root, "Pond Backup Tools 2"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Errors_name_the_line_in_the_script_file(bool debugging)
        {
            _scripts.Runtime.CompileForDebugging = debugging;
            _scripts.Runtime.ReloadScripts();
            var result = await _scripts.Runtime.ExecuteRoutineAsync(_scripts["Async Failure"], Array.Empty<object?>());

            var path = Path.Combine(_scripts.Root, "Routines.cs");
            var line = File.ReadAllLines(path).ToList().FindIndex(text => text.Contains("late failure")) + 1;
            var frame = new StackTrace(result.Exception!, true).GetFrame(0)!;
            Assert.Equal(path, frame.GetFileName());
            Assert.Equal(line, frame.GetFileLineNumber());

            var optimized = !_scripts["Works"].Method.Module.Assembly.GetCustomAttribute<DebuggableAttribute>()!.IsJITOptimizerDisabled;
            Assert.Equal(!debugging, optimized);
            Assert.Empty(Directory.GetFiles(_scripts.Runtime.ScriptsAssemblyPath));
        }

        [Fact]
        public void A_routine_can_be_found_in_its_file()
        {
            var (path, line) = _remover.Locate(Collection("First"), _scripts["Two"])!.Value;

            Assert.Equal(ExtraPath, path);
            Assert.Contains("void Two(", File.ReadAllLines(path)[line - 1]);
        }

        [Fact]
        public async Task History_keeps_times_tasks_and_progress()
        {
            var result = await _scripts.Runtime.ExecuteRoutineAsync(_scripts["Two Tasks"], Array.Empty<object?>());
            var lines = _scripts.Runtime.History.ReadDetails(result.ExecutionScopeId)!;

            Assert.Equal(11, lines.Count(line => line.Task == "Copy:1" && line.Percent != null));
            Assert.Equal(100, lines.Last(line => line.Task == "Copy:1").Percent);
            Assert.Equal("slow disk", Assert.Single(lines, line => line.Task == "Copy:2" && line.Percent == null).Text);
            Assert.All(lines, line => Assert.InRange(line.Time, DateTimeOffset.Now.AddMinutes(-1), DateTimeOffset.Now));
            Assert.Contains("[warn] Copy: slow disk", _scripts.Runtime.History.ReadOutput(result.ExecutionScopeId));
        }

        [Fact]
        public void Opening_in_visual_studio_keeps_changes_to_the_project_and_other_profiles()
        {
            var solution = ScriptProjectGenerator.EnsureVisualStudioProject(_scripts.Root, Array.Empty<ScriptPackageDependency>(), "/x/ScriptorCommon.dll", "/x/GUI.exe");
            var project = Path.Combine(_scripts.Root, "ScriptorScripts.csproj");
            var profile = Path.Combine(_scripts.Root, "Properties", "launchSettings.json");
            File.AppendAllText(project, "<!-- mine -->");
            File.WriteAllText(profile, """{"profiles":{"Mine":{"commandName":"Project"},"Scriptor":{"executablePath":"old"}}}""");
            ScriptProjectGenerator.EnsureVisualStudioProject(_scripts.Root, Array.Empty<ScriptPackageDependency>(), "/x/ScriptorCommon.dll", "/x/GUI.exe");

            Assert.Contains("# Visual Studio Version 18", File.ReadAllText(solution));

            // One from before is updated, unless someone changed it.
            var earlier = File.ReadAllText(solution).Replace("Version 18", "Version 17").Replace("18.0.0.0", "17.0.31912.275");
            foreach (var (text, version) in new[] { (earlier, 18), (earlier + "# mine", 17) })
            {
                File.WriteAllText(solution, text);
                ScriptProjectGenerator.EnsureVisualStudioProject(_scripts.Root, Array.Empty<ScriptPackageDependency>(), "/x/ScriptorCommon.dll", "/x/GUI.exe");
                Assert.Contains($"# Visual Studio Version {version}", File.ReadAllText(solution));
            }

            Assert.EndsWith("<!-- mine -->", File.ReadAllText(project));
            Assert.Contains("\"Mine\"", File.ReadAllText(profile));
            Assert.Contains("/x/GUI.exe", File.ReadAllText(profile));
        }
    }
}
