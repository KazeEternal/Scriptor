using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Scripts.Scriptor;
using Scripts.Scriptor.Attributor;
using Scripts.Scriptor.Conductor;
using Scripts.Scriptor.Historator;
using Xunit;

namespace Scriptor.Tests
{
    public sealed class RuntimeTests : IDisposable
    {
        private readonly ScriptFolder _scripts = new();

        public void Dispose() => _scripts.Dispose();

        [Theory]
        [InlineData("Async Failure")]
        [InlineData("Async Value")]
        public async Task Async_routines_are_awaited(string name)
        {
            var result = await _scripts.Runtime.ExecuteRoutineAsync(_scripts[name], Array.Empty<object?>());

            Assert.Equal(RunStatus.Failed, result.Status);
            Assert.Equal("late failure", result.ErrorMessage);
        }

        [Fact]
        public async Task Output_written_after_an_await_belongs_to_the_run()
        {
            var result = await _scripts.Runtime.ExecuteRoutineAsync(_scripts["Async Failure"], Array.Empty<object?>());

            Assert.Contains("after the await", _scripts.Runtime.History.ReadOutput(result.ExecutionScopeId));
        }

        [Fact]
        public async Task A_routine_that_reports_failure_has_failed()
        {
            var result = await _scripts.Runtime.ExecuteRoutineAsync(_scripts["Reports Failure"], Array.Empty<object?>());

            Assert.False(result.IsSuccess);
            Assert.Equal(RunStatus.Failed, result.Status);
        }

        [Theory]
        [InlineData("Waits")]
        [InlineData("Token Parameter")]
        public async Task Stop_ends_a_routine_that_checks_for_it(string name)
        {
            using var stop = new CancellationTokenSource(200);
            var result = await _scripts.Runtime.ExecuteRoutineAsync(_scripts[name], _scripts.Defaults(name), cancellationToken: stop.Token);

            Assert.Equal(RunStatus.Canceled, result.Status);
            Assert.True(result.Duration < TimeSpan.FromSeconds(3));
        }

        [Fact]
        public async Task A_routine_that_ignores_stop_finishes_and_says_so()
        {
            using var stop = new CancellationTokenSource(100);
            var result = await _scripts.Runtime.ExecuteRoutineAsync(_scripts["Ignores Stop"], Array.Empty<object?>(), cancellationToken: stop.Token);

            Assert.Equal(RunStatus.Succeeded, result.Status);
            Assert.Contains("doesn't check for it", _scripts.Runtime.History.ReadOutput(result.ExecutionScopeId));
        }

        [Fact]
        public async Task RunProcess_logs_output_and_returns_the_exit_code()
        {
            var good = await _scripts.Runtime.ExecuteRoutineAsync(_scripts["Runs Program"], new object?[] { "--version" });
            var bad = await _scripts.Runtime.ExecuteRoutineAsync(_scripts["Runs Program"], new object?[] { "no-such-command-{0}" });

            Assert.Equal(RunStatus.Succeeded, good.Status);
            Assert.Matches("\\d+\\.\\d+", _scripts.Runtime.History.ReadOutput(good.ExecutionScopeId));
            Assert.Equal(RunStatus.Failed, bad.Status);
        }

        [Fact]
        public void Defaults_come_from_the_attribute_or_the_signature()
        {
            var defaults = _scripts["Echo"].Parameters.ToDictionary(p => p.Name, p => p.GetDefaultText());

            Assert.Equal("5", defaults["count"]);
            Assert.Equal("3", defaults["level"]);
            Assert.Equal("Fast", defaults["speed"]);
            Assert.Equal("", defaults["ratio"]);
        }

        [Fact]
        public void Safety_is_read_from_the_attribute_and_from_old_style_warnings()
        {
            Assert.Equal(RoutineSafety.ReadOnly, _scripts["Works"].Safety);
            Assert.Equal(RoutineSafety.Destructive, _scripts["Erase"].Safety);
            Assert.Equal(RoutineSafety.Unspecified, _scripts["Echo"].Safety);
        }

        [Fact]
        public async Task History_hides_passwords()
        {
            var result = await _scripts.Runtime.ExecuteRoutineAsync(_scripts["Echo"], _scripts.Defaults("Echo"));
            var record = _scripts.Runtime.History.Find(result.ExecutionScopeId)!;

            Assert.Equal(RunHistory.Redacted, record.Parameters["Api Key"]);
            Assert.Equal("5", record.Parameters["count"]);
            Assert.DoesNotContain("from-script", File.ReadAllText(_scripts.Runtime.History.FilePath));
        }

        [Fact]
        public void History_ids_cannot_reach_other_files()
        {
            File.WriteAllText(Path.Combine(_scripts.Root, ".scriptor", "secret.log"), "secret");

            Assert.Null(_scripts.Runtime.History.ReadOutput("../secret"));
        }

        [Fact]
        public void History_accepts_several_writers_and_stays_bounded()
        {
            var folder = _scripts.Root;
            Parallel.For(0, 4, writer =>
            {
                var history = new RunHistory(folder);
                for (var i = 0; i < 170; i++)
                {
                    history.Add(new RunRecord { Id = Guid.NewGuid().ToString("N"), RoutineName = $"{writer}-{i}", StartedAt = DateTimeOffset.Now }, "output");
                }
            });

            var lines = File.ReadAllLines(_scripts.Runtime.History.FilePath);
            Assert.InRange(lines.Length, 400, 620);
            Assert.All(lines, line => Assert.StartsWith("{", line));
        }

        [Fact]
        public void Session_logs_go_to_the_scripts_folder()
        {
            Assert.StartsWith(Path.Combine(_scripts.Root, ".scriptor", "logs"), Logger.SessionLogPath);
        }

        [Fact]
        public void A_broken_file_is_left_out_and_reported()
        {
            using var scripts = new ScriptFolder("namespace Broken { public class X { oops } }");

            Assert.True(scripts.LoadResult.Succeeded);
            Assert.NotEmpty(scripts.Runtime.CurrentSnapshot!.Collections);
            Assert.Contains(scripts.Runtime.LastDiagnostics, d => d.Id == "SCRIPT_EXCLUDED");
        }

        [Fact]
        public void Scripts_can_leave_out_the_usual_usings()
        {
            using var scripts = new ScriptFolder("""
                using Scripts.Scriptor;
                using Scripts.Scriptor.Attributor;
                public class Bare : IScriptCollection
                {
                    [ScriptRoutine("Bare", "")]
                    public Task Run(IScriptContext context, string? note = null) => Task.FromResult(new List<string>().Count(x => x.Length > 0));
                }
                """);

            Assert.Empty(scripts.Runtime.LastDiagnostics);
            Assert.Equal("Bare", scripts["Bare"].Name);
        }

        [Fact]
        public void Build_output_folders_are_not_compiled()
        {
            Directory.CreateDirectory(Path.Combine(_scripts.Root, "obj"));
            File.WriteAllText(Path.Combine(_scripts.Root, "obj", "Generated.cs"), "nonsense");

            Assert.Single(_scripts.Runtime.EnumerateScriptFiles());
        }

        [Fact]
        public void A_playlist_items_values_win_over_remembered_ones()
        {
            var playlist = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["count"] = "1" };
            var remembered = new Dictionary<string, string> { ["count"] = "99", ["Level"] = "9" };

            var inPlaylist = SavedDefaults.Resolve(_scripts["Echo"], playlist, remembered);
            var onItsOwn = SavedDefaults.Resolve(_scripts["Echo"], null, remembered);

            Assert.Equal("1", inPlaylist["count"]);
            Assert.Equal("3", inPlaylist["Level"]);
            Assert.Equal("99", onItsOwn["count"]);
        }

        [Fact]
        public void Options_survive_a_round_trip()
        {
            var options = RoutineOptions.Load(_scripts.Root);
            options.SetFavorite(_scripts["Works"], true);
            options.SetSafety(_scripts["Echo"], RoutineSafety.Destructive);
            options.Save(_scripts.Root);

            var loaded = RoutineOptions.Load(_scripts.Root);
            Assert.True(loaded.IsFavorite(_scripts["Works"]));
            Assert.Equal(RoutineSafety.Destructive, loaded.GetSafety(_scripts["Echo"]));
            Assert.False(loaded.AllowMcpScriptEditing);
        }

        [Fact]
        public void An_unreadable_playlist_file_is_kept_as_a_copy()
        {
            var path = PlaylistStore.GetPath(_scripts.Root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "[ { not json");

            Assert.Empty(PlaylistStore.Load(path));
            Assert.Equal("[ { not json", File.ReadAllText(path + ".bad"));
        }

        [Fact]
        public void Playlists_from_before_this_version_still_load()
        {
            var path = PlaylistStore.GetPath(_scripts.Root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, """[{"Name":"Old","Items":[{"Id":"a","DisplayName":"Group","Type":1,"Children":[{"Id":"b","DisplayName":"Works","Type":0,"RoutineId":"x","ParameterValues":{"Count":"1"}}]}]}]""");

            var playlist = Assert.Single(PlaylistStore.Load(path));
            Assert.False(playlist.StopOnFailure);
            Assert.Equal("1", Assert.Single(playlist.Routines()).ParameterValues["count"]);
        }

        [Theory]
        [InlineData(false, RunStatus.Succeeded)]
        [InlineData(true, RunStatus.Skipped)]
        public async Task Stop_on_failure_skips_the_rest(bool stopOnFailure, RunStatus last)
        {
            var playlist = new PlaylistDefinition
            {
                Name = "P",
                StopOnFailure = stopOnFailure,
                Items = { Item("Works"), Item("Reports Failure"), Item("Works") },
            };

            var result = await PlaylistRunner.RunAsync(
                playlist,
                _scripts.Runtime.CurrentSnapshot.RoutinesById(),
                (_, routine, arguments, token) => _scripts.Runtime.ExecuteRoutineAsync(routine, arguments, null, token, "P"));

            Assert.Equal(RunStatus.Failed, result.Status);
            Assert.Equal(new[] { RunStatus.Succeeded, RunStatus.Failed, last }, result.Items.Select(item => item.Status));
        }

        private PlaylistItemDefinition Item(string name) => new() { DisplayName = name, RoutineId = _scripts[name].Id };

        [Theory]
        [InlineData(typeof(int), "1,000", 1000)]
        [InlineData(typeof(byte), "7", (byte)7)]
        [InlineData(typeof(bool), "TRUE", true)]
        [InlineData(typeof(Speed), "fast", Speed.Fast)]
        [InlineData(typeof(int?), "", null)]
        public void Text_converts(Type type, string text, object? expected)
        {
            Assert.True(ParameterValues.TryConvert(type, text, out var value));
            Assert.Equal(expected, value);
        }

        [Theory]
        [InlineData(typeof(int), "2.7")]
        [InlineData(typeof(int), "")]
        [InlineData(typeof(byte), "300")]
        [InlineData(typeof(Speed), "42")]
        [InlineData(typeof(bool), "maybe")]
        public void Bad_text_is_refused(Type type, string text)
        {
            Assert.False(ParameterValues.TryConvert(type, text, out _));
        }

        [Fact]
        public void Decimals_mean_the_same_under_any_regional_settings()
        {
            var before = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("de-DE");
                Assert.True(ParameterValues.TryConvert(typeof(double), ParameterValues.Format(0.7), out var value));
                Assert.Equal(0.7, value);
            }
            finally
            {
                CultureInfo.CurrentCulture = before;
            }
        }

        public enum Speed
        {
            Slow,
            Fast,
        }
    }
}
