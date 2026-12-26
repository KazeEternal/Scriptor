using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Scripts.Scriptor;
using Scripts.Scriptor.Conductor;
using Scripts.Scriptor.Historator;

namespace GUI.ViewModel
{
    public abstract class Observable : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        protected void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed record LogLine(string Text, Logger.LogLevel Level, DateTimeOffset? Time = null, string? Task = null, bool IsStep = false)
    {
        public bool IsWarning => Level == Logger.LogLevel.Warning;
        public bool IsError => Level == Logger.LogLevel.Error;
        public string TimeText => Time?.ToLocalTime().ToString("HH:mm:ss") ?? string.Empty;
        public bool HasTime => Time != null;
        public bool HasTask => Task != null;

        /// <summary>Reads a line back from saved output, where the level is written as a prefix.</summary>
        public static LogLine Parse(string text) =>
            text.StartsWith("[error] ", StringComparison.Ordinal) ? new LogLine(text[8..], Logger.LogLevel.Error)
            : text.StartsWith("[warn] ", StringComparison.Ordinal) ? new LogLine(text[7..], Logger.LogLevel.Warning)
            : new LogLine(text, Logger.LogLevel.Event);

        public override string ToString() =>
            (HasTime ? TimeText + "  " : string.Empty) + (IsError ? "[error] " : IsWarning ? "[warn] " : string.Empty) + (HasTask ? Task + ": " : string.Empty) + Text;
    }

    /// <summary>A task inside a run, with its own progress and time.</summary>
    public sealed class ProgressChannelView : Observable
    {
        private double _value;
        private string _message = string.Empty;
        private bool _isSelected;
        private TimeSpan _duration;

        public required string Name { get; init; }
        public required DateTimeOffset StartedAt { get; init; }

        public double Value
        {
            get => _value;
            set
            {
                _value = value;
                Changed();
                Changed(nameof(Percent));
                Changed(nameof(IsDone));
            }
        }

        public string Message
        {
            get => _message;
            set
            {
                _message = value;
                Changed();
            }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                _isSelected = value;
                Changed();
            }
        }

        public TimeSpan Duration
        {
            get => _duration;
            set
            {
                _duration = value < TimeSpan.Zero ? TimeSpan.Zero : value;
                Changed();
                Changed(nameof(DurationText));
            }
        }

        public string DurationText => RunView.FormatDuration(Duration);

        public bool IsDone => _value >= 100;

        public string Percent => $"{_value:0}%";
    }

    /// <summary>One run in the list: going on now in this window, or read from the history.</summary>
    public sealed class RunView : Observable
    {
        private const int MaxLines = 20_000;
        private readonly Dictionary<string, ProgressChannelView> _channels = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<LogLine> _all = new();
        private readonly ProgressSteps _steps = new();
        private ProgressChannelView? _selectedTask;
        private RunStatus _status = RunStatus.Running;
        private TimeSpan _duration;
        private string? _error;
        private bool _stopRequested;

        public required string Id { get; init; }
        public required string Name { get; init; }
        public string? RoutineId { get; init; }
        public string Source { get; init; } = "App";
        public string? Playlist { get; init; }
        public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.Now;
        public IReadOnlyDictionary<string, string> Parameters { get; init; } = new Dictionary<string, string>();
        public CancellationTokenSource? Stop { get; init; }

        /// <summary>From the history file; its output is read when it is first looked at.</summary>
        public bool NeedsOutput { get; set; }

        /// <summary>What is shown: everything, or only the selected task's lines and progress.</summary>
        public ObservableCollection<LogLine> Lines { get; } = new();
        public ObservableCollection<ProgressChannelView> Channels { get; } = new();

        public RunStatus Status
        {
            get => _status;
            set
            {
                _status = value;
                Changed();
                Changed(nameof(IsRunning));
                Changed(nameof(IsGood));
                Changed(nameof(IsBad));
                Changed(nameof(IsStopped));
                Changed(nameof(HasError));
                Changed(nameof(CanStop));
                Changed(nameof(CanRunAgain));
                Changed(nameof(Summary));
            }
        }

        public TimeSpan Duration
        {
            get => _duration;
            set
            {
                _duration = value;
                Changed();
                Changed(nameof(DurationText));
                Changed(nameof(Summary));
                foreach (var channel in Channels.Where(channel => IsRunning && !channel.IsDone))
                {
                    channel.Duration = DateTimeOffset.Now - channel.StartedAt;
                }
            }
        }

        public string? Error
        {
            get => _error;
            set
            {
                _error = value;
                Changed();
                Changed(nameof(HasError));
            }
        }

        public bool StopRequested
        {
            get => _stopRequested;
            set
            {
                _stopRequested = value;
                Changed();
                Changed(nameof(CanStop));
                Changed(nameof(Summary));
            }
        }

        public bool IsRunning => Status == RunStatus.Running;
        public bool IsGood => Status == RunStatus.Succeeded;
        public bool IsBad => Status == RunStatus.Failed;
        public bool IsStopped => Status is RunStatus.Canceled or RunStatus.Skipped;
        public bool HasError => IsBad && !string.IsNullOrWhiteSpace(Error);
        public bool CanStop => IsRunning && !StopRequested && Stop != null;
        public bool CanRunAgain => !IsRunning && RoutineId != null;
        public bool HasParameters => Parameters.Count > 0;

        public string DurationText => FormatDuration(Duration);

        public string StartedText
        {
            get
            {
                var local = StartedAt.ToLocalTime();
                var time = local.ToString("t");
                return local.Date == DateTime.Today ? time : local.Date == DateTime.Today.AddDays(-1) ? $"Yesterday, {time}" : $"{local:d MMM}, {time}";
            }
        }

        public string ListDetail
        {
            get
            {
                var from = Source == "App" ? string.Empty : $" from {Source}";
                return Playlist == null ? StartedText + from : $"{StartedText}{from}, in {Playlist}";
            }
        }

        public string Summary
        {
            get
            {
                var state = Status switch
                {
                    RunStatus.Running when StopRequested => "Stopping",
                    RunStatus.Running => "Running",
                    RunStatus.Succeeded => "Succeeded",
                    RunStatus.Canceled => "Stopped",
                    RunStatus.Skipped => "Skipped",
                    _ => "Failed",
                };
                return IsRunning ? $"{state}, {DurationText} so far" : $"{state} after {DurationText}";
            }
        }

        public string ParameterText => string.Join("\n", Parameters.Select(pair => $"{pair.Key}: {pair.Value}"));

        public static RunView FromRecord(RunRecord record) => new()
        {
            Id = record.Id,
            Name = record.RoutineName,
            RoutineId = record.RoutineId,
            Source = record.Source,
            Playlist = record.Playlist,
            StartedAt = record.StartedAt,
            Parameters = record.Parameters,
            NeedsOutput = true,
            Duration = TimeSpan.FromSeconds(record.DurationSeconds),
            Error = record.Error,
            Status = record.Status,
        };

        public void AddLine(LogLine line)
        {
            // One row per line keeps rows the same height, which the list needs to scroll well.
            foreach (var text in line.Text.Replace("\r", string.Empty).TrimEnd('\n').Split('\n'))
            {
                var row = line with { Text = text };
                _all.Add(row);
                if (IsShown(row))
                {
                    Lines.Add(row);
                }
            }

            if (_all.Count > MaxLines)
            {
                _all.RemoveRange(0, _all.Count - MaxLines);
            }

            while (Lines.Count > MaxLines)
            {
                Lines.RemoveAt(0);
            }
        }

        /// <summary>Adds a line or a progress report, from a live run or from the history.</summary>
        public void Add(RunLine line)
        {
            if (line.Percent is { } percent)
            {
                var channel = Report(line.Task ?? "progress", percent, line.Text, line.Time);
                if (_steps.IsStep(line.Task ?? "progress", percent))
                {
                    AddLine(new LogLine($"{percent:0}%  {line.Text}", line.Level, line.Time, channel.Name, IsStep: true));
                }

                return;
            }

            AddLine(new LogLine(line.Text, line.Level, line.Time, line.Task == null ? null : FindChannel(line.Task, line.Time).Name));
        }

        public ProgressChannelView Report(string key, double value, string message, DateTimeOffset time)
        {
            var channel = FindChannel(key, time);
            if (!channel.IsDone)
            {
                channel.Duration = time - channel.StartedAt;
            }

            channel.Value = value;
            channel.Message = string.IsNullOrWhiteSpace(message) ? channel.Name : message;
            return channel;
        }

        /// <summary>Shows only one task's lines. Selecting it again shows everything.</summary>
        public void SelectTask(ProgressChannelView channel)
        {
            _selectedTask = ReferenceEquals(_selectedTask, channel) ? null : channel;
            foreach (var other in Channels)
            {
                other.IsSelected = ReferenceEquals(other, _selectedTask);
            }

            Lines.Clear();
            foreach (var line in _all.Where(IsShown))
            {
                Lines.Add(line);
            }
        }

        public string GetText()
        {
            var header = $"{Name}\n{Summary}, started {StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
            var parameters = HasParameters ? "\n" + ParameterText : string.Empty;
            return $"{header}{parameters}\n\n{string.Join("\n", _all.Where(line => !line.IsStep))}\n";
        }

        /// <summary>Progress steps would bury the messages, so they show only with their own task.</summary>
        private bool IsShown(LogLine line) => _selectedTask == null ? !line.IsStep : line.Task == _selectedTask.Name;

        private ProgressChannelView FindChannel(string key, DateTimeOffset time)
        {
            if (!_channels.TryGetValue(key, out var channel))
            {
                var name = RunOutput.GetTaskName(key);
                var taken = Channels.Count(other => other.Name == name || other.Name.StartsWith(name + " (", StringComparison.Ordinal));
                channel = new ProgressChannelView { Name = taken == 0 ? name : $"{name} ({taken + 1})", StartedAt = time, Message = name };
                _channels[key] = channel;
                Channels.Add(channel);
            }

            return channel;
        }

        internal static string FormatDuration(TimeSpan duration) =>
            duration.TotalHours >= 1 ? $"{(int)duration.TotalHours}h {duration.Minutes}m"
            : duration.TotalMinutes >= 1 ? $"{duration.Minutes}m {duration.Seconds}s"
            : $"{duration.TotalSeconds:0.0}s";
    }
}
