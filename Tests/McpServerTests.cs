using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Scripts;
using Scripts.Scriptor.Attributor;
using Scripts.Scriptor.Conductor;
using Xunit;

namespace Scriptor.Tests
{
    public sealed class McpServerTests : IAsyncDisposable
    {
        private const string Meta = "io.modelcontextprotocol/";

        private readonly ScriptFolder _scripts = new();
        private readonly AnonymousPipeServerStream _toServer = new(PipeDirection.Out);
        private readonly AnonymousPipeServerStream _fromServer = new(PipeDirection.In);
        private readonly StreamWriter _writer;
        private readonly BlockingCollection<JsonObject> _notifications = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> _waiting = new();
        private Task? _server;
        private int _id;

        public McpServerTests()
        {
            _writer = new StreamWriter(_toServer) { AutoFlush = true };
            _ = Task.Run(async () =>
            {
                using var reader = new StreamReader(_fromServer);
                while (await reader.ReadLineAsync() is { } line)
                {
                    var message = JsonNode.Parse(line)!.AsObject();
                    if (message["id"] is { } id)
                    {
                        _waiting[(int)id].TrySetResult(message);
                    }
                    else
                    {
                        _notifications.Add(message);
                    }
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            _writer.Dispose();
            if (_server != null)
            {
                await _server.WaitAsync(TimeSpan.FromSeconds(15));
            }

            _scripts.Dispose();
        }

        private void Start(double waitSeconds = 20)
        {
            var input = new StreamReader(new AnonymousPipeClientStream(PipeDirection.In, _toServer.ClientSafePipeHandle));
            var output = new StreamWriter(new AnonymousPipeClientStream(PipeDirection.Out, _fromServer.ClientSafePipeHandle));
            _server = Task.Run(() => new McpServer(_scripts.Runtime, null, input, output, TimeSpan.FromSeconds(waitSeconds)).RunAsync(CancellationToken.None));
        }

        private int Send(string method, JsonObject? parameters = null)
        {
            var id = Interlocked.Increment(ref _id);
            _waiting[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _writer.WriteLine(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }.ToJsonString());
            return id;
        }

        private Task<JsonObject> Request(string method, JsonObject? parameters = null) =>
            _waiting[Send(method, parameters)].Task.WaitAsync(TimeSpan.FromSeconds(20));

        private async Task<JsonObject> Call(string tool, JsonObject? arguments = null) =>
            (await Request("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments ?? new JsonObject() }))["result"]!.AsObject();

        private async Task<Dictionary<string, JsonObject>> Tools() =>
            (await Request("tools/list"))["result"]!["tools"]!.AsArray().ToDictionary(t => (string)t!["name"]!, t => t!.AsObject());

        private static string TextOf(JsonObject result) => (string)result["content"]![0]!["text"]!;

        private static bool IsError(JsonObject result) => (bool)result["isError"]!;

        private static JsonObject Modern(string version = "2026-07-28") => new()
        {
            ["_meta"] = new JsonObject { [Meta + "protocolVersion"] = version, [Meta + "clientInfo"] = new JsonObject { ["name"] = "Tester" } },
        };

        [Fact]
        public async Task Older_clients_get_the_handshake()
        {
            Start();
            var response = await Request("initialize", new JsonObject { ["protocolVersion"] = "2025-06-18", ["clientInfo"] = new JsonObject { ["name"] = "Old" } });

            Assert.Equal("2025-06-18", (string)response["result"]!["protocolVersion"]!);
            Assert.Null((await Request("tools/list"))["result"]!["resultType"]);
        }

        [Fact]
        public async Task Newer_clients_are_served_without_a_handshake()
        {
            Start();
            var discovered = (await Request("server/discover", Modern()))["result"]!;
            var listed = (await Request("tools/list", Modern()))["result"]!;

            Assert.Equal("2026-07-28", (string)discovered["supportedVersions"]![0]!);
            Assert.Equal("scriptor", (string)discovered["_meta"]![Meta + "serverInfo"]!["name"]!);
            Assert.Equal("complete", (string)listed["resultType"]!);
            Assert.Equal("private", (string)listed["cacheScope"]!);
            Assert.NotNull(listed["ttlMs"]);
        }

        [Fact]
        public async Task An_unknown_protocol_version_is_refused_with_the_ones_supported()
        {
            Start();
            var error = (await Request("tools/list", Modern("1900-01-01")))["error"]!;

            Assert.Equal(-32022, (int)error["code"]!);
            Assert.Contains("2025-11-25", error["data"]!["supported"]!.AsArray().Select(v => (string)v!));
        }

        [Fact]
        public async Task Subscribers_hear_about_tool_changes()
        {
            Start();
            var parameters = Modern();
            parameters["notifications"] = new JsonObject { ["toolsListChanged"] = true, ["promptsListChanged"] = true };
            var id = Send("subscriptions/listen", parameters);

            Assert.True(_notifications.TryTake(out var acknowledged, 5000));
            Assert.Equal("notifications/subscriptions/acknowledged", (string)acknowledged["method"]!);
            Assert.Null(acknowledged["params"]!["notifications"]!["promptsListChanged"]);

            await Request("ping");
            _scripts.Runtime.ReloadScripts();
            Assert.True(_notifications.TryTake(out var changed, 5000));
            Assert.Equal("notifications/tools/list_changed", (string)changed["method"]!);
            Assert.Equal(id, (int)changed["params"]!["_meta"]![Meta + "subscriptionId"]!);
        }

        [Fact]
        public async Task Tool_definitions_carry_safety_ranges_and_defaults_but_not_passwords()
        {
            Start();
            var tools = await Tools();
            var echo = tools["echo"]["inputSchema"]!["properties"]!;

            Assert.True((bool)tools["works"]["annotations"]!["readOnlyHint"]!);
            Assert.True((bool)tools["erase"]["annotations"]!["destructiveHint"]!);
            Assert.Null(tools["echo"]["annotations"]);
            Assert.Equal(5, (int)echo["count"]!["default"]!);
            Assert.Equal(10, (double)echo["level"]!["maximum"]!);
            Assert.Null(echo["key"]!["default"]);
            Assert.DoesNotContain("from-script", string.Concat(tools.Values.Select(t => t.ToJsonString())));
        }

        [Fact]
        public async Task Hidden_routines_cannot_be_seen_or_run()
        {
            PlaylistStore.Save(PlaylistStore.GetPath(_scripts.Root), new() { new() { Name = "P", Items = { new() { DisplayName = "Echo", RoutineId = _scripts["Echo"].Id } } } });
            var options = new RoutineOptions();
            options.SetHiddenFromMcp(_scripts["Echo"].Id, true);
            options.Save(_scripts.Root);
            Start();

            var tools = await Tools();
            Assert.DoesNotContain("private", tools.Keys);
            Assert.DoesNotContain("echo", tools.Keys);
            Assert.NotNull((await Request("tools/call", new JsonObject { ["name"] = "echo" }))["error"]);
            Assert.True(IsError(await Call("scriptor_start_routine", new() { ["tool"] = "echo" })));
            Assert.True(IsError(await Call("scriptor_run_playlist", new() { ["name"] = "P" })));
        }

        [Fact]
        public async Task Failures_are_errors_and_carry_structured_results()
        {
            Start();
            var result = await Call("async_failure");

            Assert.True(IsError(result));
            Assert.Equal("failed", (string)result["structuredContent"]!["status"]!);
            Assert.Contains("after the await", TextOf(result));
        }

        [Fact]
        public async Task Arguments_are_checked_before_anything_runs()
        {
            Start();
            var misspelled = await Call("echo", new() { ["cuont"] = 1 });
            var wrongType = await Call("echo", new() { ["count"] = "many" });
            var good = await Call("echo", new() { ["count"] = 2, ["Level"] = 4, ["speed"] = "slow" });

            Assert.Contains("cuont", TextOf(misspelled));
            Assert.True(IsError(misspelled) && IsError(wrongType));
            Assert.Contains("count=2 level=4 speed=Slow ratio=none", TextOf(good));
            Assert.Single(_scripts.Runtime.History.Read());
        }

        [Fact]
        public async Task A_slow_call_returns_a_run_that_can_be_followed_and_stopped()
        {
            Start(waitSeconds: 1);
            var started = await Call("waits");
            var id = (string)started["structuredContent"]!["runId"]!;

            Assert.False(IsError(started));
            Assert.Equal("running", (string)started["structuredContent"]!["status"]!);
            Assert.Contains("Waiting", TextOf(await Call("scriptor_get_run", new() { ["runId"] = id })));
            Assert.Contains(id, TextOf(await Call("scriptor_list_runs")));

            await Call("scriptor_cancel_run", new() { ["runId"] = id });
            var finished = await Call("scriptor_get_run", new() { ["runId"] = id, ["waitSeconds"] = 1 });
            Assert.Equal("canceled", (string)finished["structuredContent"]!["status"]!);
        }

        [Fact]
        public async Task Cancelling_the_request_stops_the_routine()
        {
            Start();
            var id = Send("tools/call", new JsonObject { ["name"] = "waits" });
            await Task.Delay(400);
            _writer.WriteLine(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/cancelled", ["params"] = new JsonObject { ["requestId"] = id } }.ToJsonString());
            for (var i = 0; i < 50 && _scripts.Runtime.History.Read().Count == 0; i++)
            {
                await Task.Delay(100);
            }

            Assert.Equal(RunStatus.Canceled, Assert.Single(_scripts.Runtime.History.Read()).Status);
            await Request("ping");
            Assert.False(_waiting[id].Task.IsCompleted);
        }

        [Fact]
        public async Task Variables_can_be_listed_and_used()
        {
            _scripts.Variables.Save(new[] { new VariableDefinition { Name = "DevHome", Value = "/dev-home" } });
            Start();

            Assert.Equal("DevHome = /dev-home", TextOf(await Call("scriptor_list_variables")));
            Assert.Equal("{DevHome}/Scriptor", (string)(await Tools())["paths"]["inputSchema"]!["properties"]!["repo"]!["default"]!);
            Assert.Contains("repo=/dev-home/x", TextOf(await Call("paths", new() { ["repo"] = "{DevHome}/x" })));
        }

        [Fact]
        public async Task Secrets_only_go_into_password_fields()
        {
            File.WriteAllText(_scripts.Variables.FilePath, """[{"Name":"Token","Secret":true,"Protected":"bm90IG1pbmU="}]""");
            Start();

            var refused = await Call("paths", new() { ["repo"] = "/tmp", ["note"] = "https://example.com/{Token}" });
            Assert.True(IsError(refused));
            Assert.Contains("Token is a secret", TextOf(refused));
            Assert.False(IsError(await Call("echo", new() { ["key"] = "{Token}" })));
        }

        [Fact]
        public async Task Destructive_routines_need_their_own_tool()
        {
            Start();
            Assert.True(IsError(await Call("scriptor_start_routine", new() { ["tool"] = "erase" })));
            Assert.False(IsError(await Call("erase")));
        }

        [Fact]
        public async Task Playlists_run_and_report_each_item()
        {
            PlaylistStore.Save(PlaylistStore.GetPath(_scripts.Root), new()
            {
                new()
                {
                    Name = "Nightly", StopOnFailure = true,
                    Items = { Item("Works"), Item("Reports Failure"), Item("Echo") },
                },
            });
            Start();
            var result = await Call("scriptor_run_playlist", new() { ["name"] = "nightly" });

            Assert.True(IsError(result));
            Assert.Contains("it worked", TextOf(result));
            Assert.Contains("Echo: was skipped", TextOf(result));
            Assert.Equal("1 of 3 items failed.", (string)result["structuredContent"]!["error"]!);

            PlaylistItemDefinition Item(string name) => new() { DisplayName = name, RoutineId = _scripts[name].Id };
        }

        [Fact]
        public async Task Script_editing_is_off_until_allowed()
        {
            Start();
            Assert.DoesNotContain("scriptor_write_script", (await Tools()).Keys);
            Assert.True(IsError(await Call("scriptor_read_script", new() { ["path"] = "Routines.cs" })));

            new RoutineOptions { AllowMcpScriptEditing = true }.Save(_scripts.Root);
            for (var i = 0; i < 50 && !(await Tools()).ContainsKey("scriptor_write_script"); i++)
            {
                await Task.Delay(100);
            }

            Assert.Contains("class Routines", TextOf(await Call("scriptor_read_script", new() { ["path"] = "Routines.cs" })));
        }

        [Fact]
        public async Task Scripts_are_saved_only_when_they_compile()
        {
            new RoutineOptions { AllowMcpScriptEditing = true }.Save(_scripts.Root);
            Start();
            var good = """
                using Scripts.Scriptor; using Scripts.Scriptor.Attributor;
                public class Added : IScriptCollection { [ScriptRoutine("Added By Ai", "")] public void Run(IScriptContext c) { } }
                """;
            var path = Path.Combine(_scripts.Root, "Added.cs");

            Assert.True(IsError(await Call("scriptor_write_script", new() { ["path"] = "Added.cs", ["content"] = "public class Added { oops }" })));
            Assert.False(File.Exists(path));

            Assert.False(IsError(await Call("scriptor_write_script", new() { ["path"] = "Added.cs", ["content"] = good })));
            Assert.Contains("added_by_ai", (await Tools()).Keys);

            Assert.True(IsError(await Call("scriptor_write_script", new() { ["path"] = "Added.cs", ["content"] = good })));
            Assert.False(IsError(await Call("scriptor_write_script", new() { ["path"] = "Added.cs", ["content"] = good, ["overwrite"] = true })));
            Assert.Single(Directory.GetFiles(Path.Combine(_scripts.Root, ".scriptor", "backups")));
        }

        [Theory]
        [InlineData("../outside.cs")]
        [InlineData("/etc/passwd")]
        [InlineData("notes.txt")]
        [InlineData(".scriptor/x.cs")]
        [InlineData("a/../../outside.cs")]
        public async Task Scripts_outside_the_folder_are_refused(string path)
        {
            new RoutineOptions { AllowMcpScriptEditing = true }.Save(_scripts.Root);
            Start();
            Assert.True(IsError(await Call("scriptor_read_script", new() { ["path"] = path })));
            Assert.True(IsError(await Call("scriptor_write_script", new() { ["path"] = path, ["content"] = "class X { }" })));
        }

        [Fact]
        public async Task Resources_give_run_output_and_history()
        {
            Start();
            var id = (string)(await Call("works"))["structuredContent"]!["runId"]!;
            var output = await Request("resources/read", new JsonObject { ["uri"] = $"scriptor://runs/{id}/output" });
            var missing = await Request("resources/read", new JsonObject { ["uri"] = "scriptor://runs/nope/output" });

            Assert.Contains("it worked", (string)output["result"]!["contents"]![0]!["text"]!);
            Assert.Equal(-32602, (int)missing["error"]!["code"]!);
        }
    }
}
