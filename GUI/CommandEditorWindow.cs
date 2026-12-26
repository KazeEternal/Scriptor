using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using GUI.ViewModel;

namespace GUI
{
    /// <summary>Edits copies of the commands. Nothing changes until Save is pressed.</summary>
    internal sealed class CommandEditorWindow : Window
    {
        private readonly ObservableCollection<CommandDefinition> _commands;
        private readonly ListBox _list = new();
        private readonly StackPanel _form = new() { Spacing = 12, Margin = new Thickness(20, 0, 0, 0) };
        private readonly TextBox _name = new();
        private readonly TextBox _description = new();
        private readonly ComboBox _type = new() { ItemsSource = new[] { "Web page", "Program" }, Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
        private readonly TextBox _target = new();
        private readonly TextBox _arguments = new();
        private readonly TextBox _folder = new();
        private readonly TextBox _icon = new();
        private readonly TextBlock _targetLabel = new() { FontWeight = FontWeight.Medium };
        private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        private readonly List<Control> _programOnly = new();
        private CommandDefinition? _current;
        private bool _loading;

        public CommandEditorWindow(IEnumerable<CommandDefinition> commands, CommandDefinition? selected)
        {
            _commands = new ObservableCollection<CommandDefinition>(commands.Select(Copy));
            Title = "Edit commands";
            Width = 760;
            Height = 560;
            MinWidth = 600;
            MinHeight = 440;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;

            _list.ItemsSource = _commands;
            _list.ItemTemplate = new FuncDataTemplate<CommandDefinition>((command, _) => new TextBlock { Text = string.IsNullOrWhiteSpace(command?.Name) ? "Unnamed" : command.Name });
            _list.SelectionChanged += (_, _) => Load(_list.SelectedItem as CommandDefinition);
            _error.Classes.Add("error");

            var add = new Button { Content = "New" };
            add.Click += (_, _) =>
            {
                var command = new CommandDefinition { Name = "New command", Type = CommandType.Url, Target = "https://" };
                _commands.Add(command);
                _list.SelectedItem = command;
                _name.Focus();
                _name.SelectAll();
            };
            var delete = new Button { Content = "Delete" };
            delete.Click += (_, _) =>
            {
                if (_current != null)
                {
                    var index = _commands.IndexOf(_current);
                    _commands.Remove(_current);
                    _list.SelectedIndex = Math.Min(index, _commands.Count - 1);
                    Load(_list.SelectedItem as CommandDefinition);
                }
            };

            AddField("Name", _name);
            AddField("Description", _description);
            AddField("Opens", _type);
            AddField(_targetLabel, _target, "Address or program", BrowseButton(_target));
            _programOnly.Add(AddField("Arguments", _arguments));
            _programOnly.Add(AddField("Start in folder", _folder));
            AddField("Icon (optional picture file)", _icon);

            _type.SelectionChanged += (_, _) => UpdateType();
            foreach (var box in new[] { _name, _description, _target, _arguments, _folder, _icon })
            {
                box.TextChanged += (_, _) => Store();
            }

            var save = new Button { Content = "Save", IsDefault = true };
            save.Classes.Add("primary");
            save.Click += (_, _) => Save();
            var cancel = new Button { Content = "Cancel", IsCancel = true };
            cancel.Click += (_, _) => Close(false);

            var left = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
            left.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 10), Children = { add, delete } });
            Grid.SetRow(_list, 1);
            left.Children.Add(_list);

            var right = new ScrollViewer { Content = _form };
            Grid.SetColumn(right, 1);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, save } };
            Grid.SetColumn(buttons, 1);
            var bottom = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 14, 0, 0), Children = { _error, buttons } };
            Grid.SetRow(bottom, 1);
            Grid.SetColumnSpan(bottom, 2);

            Content = new Grid
            {
                Margin = new Thickness(20, 16),
                ColumnDefinitions = new ColumnDefinitions("220,*"),
                RowDefinitions = new RowDefinitions("*,Auto"),
                Children = { left, right, bottom },
            };

            _list.SelectedItem = _commands.FirstOrDefault(command => command.Id == selected?.Id) ?? _commands.FirstOrDefault();
            Load(_list.SelectedItem as CommandDefinition);
        }

        public IReadOnlyList<CommandDefinition> Commands => _commands;

        private static CommandDefinition Copy(CommandDefinition command) => new()
        {
            Id = command.Id,
            Name = command.Name,
            Description = command.Description,
            Type = command.Type,
            Target = command.Target,
            Arguments = command.Arguments,
            WorkingDirectory = command.WorkingDirectory,
            IconPath = command.IconPath,
        };

        private Control AddField(string label, Control editor) => AddField(new TextBlock { Text = label, FontWeight = FontWeight.Medium }, editor, label);

        private Control AddField(TextBlock label, Control editor, string name, Control? beside = null)
        {
            AutomationProperties.SetName(editor, name);
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { editor } };
            if (beside != null)
            {
                Grid.SetColumn(beside, 1);
                line.Children.Add(beside);
            }

            var field = new StackPanel { Spacing = 4, Children = { label, line } };
            _form.Children.Add(field);
            return field;
        }

        private Control BrowseButton(TextBox box)
        {
            var button = new Button { Content = "Browse", Margin = new Thickness(8, 0, 0, 0) };
            button.Click += async (_, _) => box.Text = await MainWindow.PickPathAsync(this, "Program", box.Text, isDirectory: false) ?? box.Text;
            _programOnly.Add(button);
            return button;
        }

        private void Load(CommandDefinition? command)
        {
            _loading = true;
            _current = command;
            _form.IsVisible = command != null;
            _name.Text = command?.Name;
            _description.Text = command?.Description;
            _type.SelectedIndex = command?.Type == CommandType.Program ? 1 : 0;
            _target.Text = command?.Target;
            _arguments.Text = command?.Arguments;
            _folder.Text = command?.WorkingDirectory;
            _icon.Text = command?.IconPath;
            _loading = false;
            UpdateType();
        }

        private void UpdateType()
        {
            var program = _type.SelectedIndex == 1;
            _targetLabel.Text = program ? "Program" : "Address";
            _programOnly.ForEach(control => control.IsVisible = program);
            Store();
        }

        private void Store()
        {
            if (_loading || _current == null)
            {
                return;
            }

            _current.Name = _name.Text?.Trim() ?? string.Empty;
            _current.Description = _description.Text?.Trim() ?? string.Empty;
            _current.Type = _type.SelectedIndex == 1 ? CommandType.Program : CommandType.Url;
            _current.Target = _target.Text?.Trim() ?? string.Empty;
            _current.Arguments = Optional(_arguments.Text);
            _current.WorkingDirectory = Optional(_folder.Text);
            _current.IconPath = Optional(_icon.Text);
            if (_list.ContainerFromItem(_current) is ListBoxItem { Presenter.Child: TextBlock label })
            {
                label.Text = _current.Name.Length == 0 ? "Unnamed" : _current.Name;
            }
        }

        private static string? Optional(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

        private void Save()
        {
            foreach (var command in _commands)
            {
                var problem = command.Name.Length == 0 ? "Every command needs a name."
                    : command.Target.Length == 0 ? $"{command.Name} needs something to open."
                    : command.Type == CommandType.Url && (!Uri.TryCreate(command.Target, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
                        ? $"The address of {command.Name} has to start with http:// or https://."
                    : command.WorkingDirectory != null && !Directory.Exists(command.WorkingDirectory) ? $"The folder {command.Name} starts in doesn't exist."
                    : null;
                if (problem != null)
                {
                    _list.SelectedItem = command;
                    _error.Text = problem;
                    return;
                }
            }

            Close(true);
        }
    }
}
