using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using GUI.ViewModel;
using Scripts.Scriptor;
using Scripts.Scriptor.Attributor;
using Scripts.Scriptor.Conductor;

namespace GUI
{
    /// <summary>Web page and program shortcuts, and the quick command window.</summary>
    public sealed partial class MainWindow
    {
        private readonly DispatcherTimer _commandsReloadTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
        private FileSystemWatcher? _commandsWatcher;

        private string GetCommandsPath() => Path.Combine(_scriptsRoot, ".scriptor", "commands.json");

        private void ConfigureCommandsWatcher()
        {
            _commandsWatcher?.Dispose();

            var commandsDirectory = Path.GetDirectoryName(GetCommandsPath())!;
            Directory.CreateDirectory(commandsDirectory);
            _commandsWatcher = new FileSystemWatcher(commandsDirectory, Path.GetFileName(GetCommandsPath()))
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            _commandsWatcher.Changed += CommandsWatcher_Changed;
            _commandsWatcher.Created += CommandsWatcher_Changed;
            _commandsWatcher.Deleted += CommandsWatcher_Changed;
            _commandsWatcher.Renamed += CommandsWatcher_Renamed;
        }

        private void CommandsReloadTimer_Tick(object? sender, EventArgs e)
        {
            _commandsReloadTimer.Stop();
            _commands.Clear();
            _commands.AddRange(LoadCommands());
            RebuildTree();
            _ = CacheCommandIconsAsync();
        }

        private List<CommandDefinition> LoadCommands()
        {
            try
            {
                var path = GetCommandsPath();
                if (!File.Exists(path))
                {
                    var defaults = CreateDefaultCommands();
                    SaveCommands(defaults);
                    return defaults;
                }

                return JsonSerializer.Deserialize<List<CommandDefinition>>(File.ReadAllText(path)) ?? new List<CommandDefinition>();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                AddMessage($"Couldn't read {GetCommandsPath()}: {exception.Message}", Logger.LogLevel.Error);

                // Keep the ones already loaded, so that saving can't replace a file with a typo in it by an empty one.
                return _commands.ToList();
            }
        }

        private async Task ShowCommandEditorAsync(CommandDefinition? selected = null)
        {
            var editor = new CommandEditorWindow(_commands, selected);
            if (await editor.ShowDialog<bool>(this))
            {
                _commands.Clear();
                _commands.AddRange(editor.Commands);
                SaveCommands(_commands);
                RebuildTree();
            }
        }

        private async Task RunCommandAsync(CommandDefinition command)
        {
            var error = await ExecuteCommandAsync(command);
            if (error != null)
            {
                await Dialogs.ShowMessageAsync(this, $"{command.Name} didn't open", error);
            }
        }

        private void MainWindow_Opened(object? sender, EventArgs e)
        {
            if (!_quickCommandHotKey.TryRegister(out var error))
            {
                AddMessage($"Windows+Alt+S for quick commands is unavailable: {error}", Logger.LogLevel.Warning);
            }
        }

        private void QuickCommandHotKey_Pressed(object? sender, EventArgs e) => Dispatcher.UIThread.Post(ShowQuickCommandWindow);

        private void ShowQuickCommandWindow()
        {
            if (_quickCommandWindow != null)
            {
                _quickCommandWindow.Activate();
                return;
            }

            _quickCommandWindow = new QuickCommandWindow(
                VisibleCollections().SelectMany(collection => collection.Routines).OrderByDescending(_options.IsFavorite).ThenBy(routine => routine.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
                _commands.OrderBy(command => command.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
                RunQuickRoutineAsync,
                ExecuteCommandAsync,
                ExecuteQuickCommand);
            _quickCommandWindow.Closed += (_, _) => _quickCommandWindow = null;

            if (GlobalHotKey.TryGetCursorPosition(out var cursorX, out var cursorY)
                && Screens.ScreenFromPoint(new PixelPoint(cursorX, cursorY)) is { } screen)
            {
                var width = (int)Math.Round(_quickCommandWindow.Width * screen.Scaling);
                var height = (int)Math.Round(_quickCommandWindow.Height * screen.Scaling);
                _quickCommandWindow.Position = new PixelPoint(
                    screen.Bounds.X + Math.Max(0, (screen.Bounds.Width - width) / 2),
                    screen.Bounds.Y + Math.Max(0, (screen.Bounds.Height - height) / 2));
            }

            _quickCommandWindow.Show();
            _quickCommandWindow.Activate();
        }

        /// <summary>Starts the routine and returns null, or returns why it couldn't start. Its output is in the main window.</summary>
        private async Task<string?> RunQuickRoutineAsync(ScriptRoutineDescriptor routine, IReadOnlyDictionary<string, string> parameterValues)
        {
            if (!routine.TryBindArguments(parameter => parameterValues.TryGetValue(parameter.GetDisplayName(), out var value) ? value : null, out var arguments, out var errors, _variables.GetValues()))
            {
                return string.Join(" ", errors);
            }

            if (_options.GetSafety(routine) == RoutineSafety.Destructive)
            {
                ExecuteQuickCommand(QuickCommandAction.Show);
                if (!await ConfirmDestructiveAsync(new[] { routine }, DescribeArguments(routine, arguments)))
                {
                    return "Canceled.";
                }
            }

            Do(() => RunRoutineAsync(routine, arguments));
            return null;
        }

        private void ExecuteQuickCommand(QuickCommandAction command)
        {
            switch (command)
            {
                case QuickCommandAction.Reload:
                    RefreshScripts();
                    break;

                case QuickCommandAction.Show:
                    if (WindowState == WindowState.Minimized)
                    {
                        WindowState = WindowState.Normal;
                    }

                    Show();
                    Activate();
                    break;

                case QuickCommandAction.Minimize:
                    WindowState = WindowState.Minimized;
                    break;
            }
        }

        private void CommandsWatcher_Changed(object sender, FileSystemEventArgs e)
        {
            Dispatcher.UIThread.Post(RestartCommandsReloadTimer);
        }

        private void CommandsWatcher_Renamed(object sender, RenamedEventArgs e)
        {
            Dispatcher.UIThread.Post(RestartCommandsReloadTimer);
        }

        private void RestartCommandsReloadTimer()
        {
            _commandsReloadTimer.Stop();
            _commandsReloadTimer.Start();
        }

        private async Task CacheCommandIconsAsync()
        {
            foreach (var command in _commands.Where(command => command.Type == CommandType.Url && string.IsNullOrWhiteSpace(command.IconPath)).ToList())
            {
                var iconPath = await CommandIconCache.CacheWebsiteIconAsync(_scriptsRoot, command);
                if (iconPath == null)
                {
                    continue;
                }

                var node = FindNode(_treeNodes, candidate => ReferenceEquals(candidate.Command, command));
                node?.SetPicture(LoadCommandIcon(new Uri(iconPath).AbsoluteUri));
            }
        }

        private string? ResolveCommandIconPath(CommandDefinition command)
        {
            if (!string.IsNullOrWhiteSpace(command.IconPath))
            {
                if (Uri.TryCreate(command.IconPath, UriKind.Absolute, out var uri))
                {
                    return uri.AbsoluteUri;
                }

                var path = Path.GetFullPath(Path.Combine(_scriptsRoot, command.IconPath));
                return File.Exists(path) ? new Uri(path).AbsoluteUri : null;
            }

            var cachePath = Path.Combine(_scriptsRoot, ".scriptor", "command-icons", $"{command.Id}.ico");
            return File.Exists(cachePath) ? new Uri(cachePath).AbsoluteUri : null;
        }

        private static Bitmap? LoadCommandIcon(string iconPath)
        {
            try
            {
                if (Uri.TryCreate(iconPath, UriKind.Absolute, out var uri))
                {
                    if (uri.Scheme.Equals("avares", StringComparison.OrdinalIgnoreCase))
                    {
                        using var stream = AssetLoader.Open(uri);
                        return new Bitmap(stream);
                    }

                    if (uri.IsFile)
                    {
                        return new Bitmap(uri.LocalPath);
                    }
                }

                return new Bitmap(iconPath);
            }
            catch (Exception exception) when (exception is IOException or ArgumentException)
            {
                return null;
            }
        }

        private Task<string?> ExecuteCommandAsync(CommandDefinition command)
        {
            try
            {
                switch (command.Type)
                {
                    case CommandType.Url:
                        if (!Uri.TryCreate(command.Target, UriKind.Absolute, out var uri)
                            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                        {
                            return Task.FromResult<string?>($"Command '{command.Name}' has an invalid HTTP(S) URL.");
                        }

                        if (Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }) == null)
                        {
                            return Task.FromResult<string?>($"Command '{command.Name}' could not open the URL.");
                        }

                        AddMessage($"Opened {command.Name}.");
                        return Task.FromResult<string?>(null);

                    case CommandType.Program:
                        if (string.IsNullOrWhiteSpace(command.Target))
                        {
                            return Task.FromResult<string?>($"Command '{command.Name}' has no program target.");
                        }

                        if (Process.Start(new ProcessStartInfo(command.Target)
                        {
                            Arguments = command.Arguments ?? string.Empty,
                            WorkingDirectory = command.WorkingDirectory ?? string.Empty,
                            UseShellExecute = true,
                        }) == null)
                        {
                            return Task.FromResult<string?>($"Command '{command.Name}' could not start the program.");
                        }

                        AddMessage($"Started {command.Name}.");
                        return Task.FromResult<string?>(null);

                    default:
                        return Task.FromResult<string?>($"Command '{command.Name}' has an unsupported type.");
                }
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception
                or InvalidOperationException
                or NotSupportedException)
            {
                var error = $"Command '{command.Name}' failed: {exception.Message}";
                AddMessage(error);
                return Task.FromResult<string?>(error);
            }
        }

        private static List<CommandDefinition> CreateDefaultCommands()
        {
            return
            [
                new()
                {
                    Name = "Open Pond.net",
                    Description = "Open the Pond.net website in your default browser.",
                    Type = CommandType.Url,
                    Target = "https://pond.net",
                },
                new()
                {
                    Name = "Open MakeMKV",
                    Description = "Start MakeMKV from its standard Windows installation path.",
                    Type = CommandType.Program,
                    Target = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                        "MakeMKV",
                        "makemkv.exe"),
                },
            ];
        }

        private void SaveCommands(List<CommandDefinition> commands)
        {
            var path = GetCommandsPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var json = JsonSerializer.Serialize(commands, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(path, json);
        }
    }
}
