using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Scripts.Scriptor;
using Scripts.Scriptor.Conductor;
using Scripts.Scriptor.Historator;

namespace Scripts
{
    internal sealed record McpRunOutcome(RunStatus Status, string Text, string? Error, TimeSpan Duration);

    /// <summary>A routine or playlist started through the MCP server. It outlives the request that started it.</summary>
    internal sealed class McpRun
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly RunOutput _output;
        private readonly ConcurrentDictionary<string, byte> _scopes = new();

        public McpRun(string name, string kind)
        {
            Name = name;
            Kind = kind;
            _output = new RunOutput(Id);
            _scopes[Id] = 0;
        }

        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string Name { get; }
        public string Kind { get; }
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;
        public Task<McpRunOutcome> Completion { get; private set; } = null!;
        public bool StopRequested => _cancellation.IsCancellationRequested;
        public string? Progress => _output.Progress;

        public void Start(Func<McpRun, CancellationToken, Task<McpRunOutcome>> body)
        {
            Completion = Task.Run(async () =>
            {
                try
                {
                    return await body(this, _cancellation.Token).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    return new McpRunOutcome(RunStatus.Failed, exception.ToString(), exception.Message, DateTimeOffset.Now - StartedAt);
                }
                finally
                {
                    _output.Dispose();
                }
            });
        }

        /// <summary>An id for one routine inside a playlist, so its output is kept separately.</summary>
        public string NewScope()
        {
            var scope = Guid.NewGuid().ToString("N");
            _scopes[scope] = 0;
            return scope;
        }

        public bool Owns(string? scope) => scope != null && _scopes.ContainsKey(scope);

        public void Stop() => _cancellation.Cancel();

        public string GetOutput(int maxChars) => _output.GetText(maxChars);
    }

    internal sealed class McpRuns
    {
        private const int KeepFinished = 50;
        private readonly ConcurrentDictionary<string, McpRun> _runs = new(StringComparer.OrdinalIgnoreCase);

        public McpRun Start(string name, string kind, Func<McpRun, CancellationToken, Task<McpRunOutcome>> body)
        {
            var run = new McpRun(name, kind);
            run.Start(body);
            _runs[run.Id] = run;
            foreach (var old in _runs.Values.Where(r => r.Completion.IsCompleted).OrderByDescending(r => r.StartedAt).Skip(KeepFinished))
            {
                _runs.TryRemove(old.Id, out _);
            }

            return run;
        }

        public McpRun? Find(string id) => _runs.TryGetValue(id, out var run) ? run : null;

        public IReadOnlyList<McpRun> Active => _runs.Values.Where(run => !run.Completion.IsCompleted).OrderBy(run => run.StartedAt).ToList();

        public Task WhenAllFinished() => Task.WhenAll(_runs.Values.Select(run => run.Completion));
    }
}
