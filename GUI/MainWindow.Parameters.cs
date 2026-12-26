using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Scripts.Scriptor;
using Scripts.Scriptor.Conductor;

namespace GUI
{
    /// <summary>The form with a routine's values.</summary>
    public sealed partial class MainWindow
    {
        private readonly List<ParameterViewModel> _parameters = new();
        private ScriptRoutineDescriptor? _currentRoutine;
        private PlaylistItemDefinition? _currentPlaylistItem;
        private bool _valuesChanged;

        private void InitializeParameters()
        {
            ResetValuesButton.Click += (_, _) => ResetValues();
        }

        private void ShowParameters(ScriptRoutineDescriptor? routine, PlaylistItemDefinition? playlistItem, IReadOnlyDictionary<string, string>? values = null)
        {
            _currentRoutine = routine;
            _currentPlaylistItem = routine == null ? null : playlistItem;
            _valuesChanged = values != null;
            _parameters.Clear();
            ParameterPanel.Children.Clear();
            ResetValuesButton.IsVisible = routine?.Parameters.Count > 0;
            if (routine == null)
            {
                return;
            }

            SavedDefaults.Load(_scriptsRoot).TryGetValue(routine.Id, out var remembered);
            var shown = SavedDefaults.Resolve(routine, playlistItem?.ParameterValues, remembered);
            foreach (var parameter in routine.Parameters)
            {
                var name = parameter.GetDisplayName();
                var model = new ParameterViewModel(parameter, values != null && values.TryGetValue(name, out var value) ? value : shown[name], _variables);
                model.PropertyChanged += (_, e) => _valuesChanged |= e.PropertyName == nameof(ParameterViewModel.Value);
                _parameters.Add(model);
                ParameterPanel.Children.Add(CreateParameterRow(model));
            }
        }

        private void ResetValues()
        {
            if (_currentRoutine is { } routine)
            {
                ShowParameters(routine, _currentPlaylistItem, routine.Parameters.ToDictionary(p => p.GetDisplayName(), p => p.GetDefaultText()));
            }
        }

        /// <summary>Remembers changed values. Does nothing if they were only looked at.</summary>
        private void SaveCurrentValues()
        {
            if (!_valuesChanged || _currentRoutine is not { } routine)
            {
                return;
            }

            _valuesChanged = false;
            if (_currentPlaylistItem != null)
            {
                _currentPlaylistItem.ParameterValues = _parameters.ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
                SavePlaylists(_playlists.FirstOrDefault(playlist => playlist.Routines().Contains(_currentPlaylistItem)));
                return;
            }

            // Only what differs, so that a new default in the script is picked up.
            var changed = _parameters.Where(p => p.Value != p.Parameter.GetDefaultText()).ToDictionary(p => p.Name, p => p.Value);
            var defaults = SavedDefaults.Load(_scriptsRoot);
            defaults.Remove(routine.Id);
            if (changed.Count > 0)
            {
                defaults[routine.Id] = changed;
            }

            SavedDefaults.Save(_scriptsRoot, defaults);
        }

        private Control CreateParameterRow(ParameterViewModel model)
        {
            var parameter = model.Parameter;
            var label = new StackPanel { Spacing = 2, Margin = new Thickness(0, 6, 24, 0) };
            label.Children.Add(new TextBlock { Text = model.Name, FontWeight = FontWeight.Medium, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrWhiteSpace(parameter.Description))
            {
                var description = new TextBlock { Text = parameter.Description, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
                description.Classes.Add("muted");
                label.Children.Add(description);
            }

            var editor = CreateParameterEditor(model);
            Avalonia.Automation.AutomationProperties.SetName(editor, model.Name);
            if (!string.IsNullOrWhiteSpace(parameter.Usage) && !parameter.Usage.TrimStart().StartsWith("ui:", StringComparison.OrdinalIgnoreCase))
            {
                ToolTip.SetTip(editor, parameter.Usage);
            }

            var error = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, DataContext = model };
            error.Classes.Add("error");
            error.Bind(TextBlock.TextProperty, new Binding(nameof(ParameterViewModel.Error)));
            error.Bind(IsVisibleProperty, new Binding(nameof(ParameterViewModel.HasError)));
            var preview = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, DataContext = model };
            preview.Classes.Add("muted");
            preview.Bind(TextBlock.TextProperty, new Binding(nameof(ParameterViewModel.Preview)));
            preview.Bind(IsVisibleProperty, new Binding(nameof(ParameterViewModel.HasPreview)));
            var field = new StackPanel { Spacing = 3 };
            field.Children.Add(editor);
            field.Children.Add(error);
            field.Children.Add(preview);
            Grid.SetColumn(field, 1);

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,3*"), Margin = new Thickness(0, 0, 0, 14) };
            row.Children.Add(label);
            row.Children.Add(field);
            return row;
        }

        private Control CreateParameterEditor(ParameterViewModel model)
        {
            var parameter = model.Parameter;
            var type = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
            var optional = type != parameter.ParameterType;

            if (type == typeof(DirectoryInfo) || parameter.HasUiHint("folder") || parameter.HasUiHint("directory"))
            {
                return CreatePathEditor(model, isDirectory: true);
            }

            if (type == typeof(FileInfo) || parameter.HasUiHint("file"))
            {
                return CreatePathEditor(model, isDirectory: false);
            }

            if (parameter.IsSecret())
            {
                var password = CreateTextBox(model);
                password.PasswordChar = '●';
                password.Classes.Add("revealPasswordButton");
                return password;
            }

            if (type != typeof(string) && ScriptVariables.FindReferences(model.Value).Count > 0)
            {
                return CreateTextBox(model); // a switch or a number box can't show {Name}
            }

            if (type == typeof(bool) && !optional)
            {
                if (!bool.TryParse(model.Value, out var on))
                {
                    model.Value = bool.FalseString;
                }

                var toggle = new ToggleSwitch { IsChecked = on, OnContent = "On", OffContent = "Off", MinHeight = 32 };
                toggle.IsCheckedChanged += (_, _) => model.Value = toggle.IsChecked == true ? bool.TrueString : bool.FalseString;
                return toggle;
            }

            if (type.IsEnum || type == typeof(bool))
            {
                var choices = type.IsEnum ? Enum.GetNames(type).ToList() : new List<string> { bool.TrueString, bool.FalseString };
                if (optional)
                {
                    choices.Insert(0, string.Empty);
                }

                var selected = choices.FirstOrDefault(choice => string.Equals(choice, model.Value, StringComparison.OrdinalIgnoreCase)) ?? choices.FirstOrDefault();
                if (selected != null && selected != model.Value)
                {
                    model.Value = selected; // what the box shows has to be what runs
                }

                var combo = new ComboBox { ItemsSource = choices, SelectedItem = selected };
                combo.SelectionChanged += (_, _) => model.Value = combo.SelectedItem?.ToString() ?? string.Empty;
                return combo;
            }

            if (ParameterValues.IsNumeric(type))
            {
                if (ParameterValues.TryGetSlider(parameter.Usage, out var min, out var max, out var step))
                {
                    return CreateSlider(model, min, max, step, ParameterValues.IsInteger(type));
                }

                return CreateNumberEditor(model, ParameterValues.IsInteger(type));
            }

            var text = CreateTextBox(model);
            if (parameter.HasUiHint("multiline"))
            {
                text.AcceptsReturn = true;
                text.TextWrapping = TextWrapping.Wrap;
                text.MinHeight = 84;
                text.MaxHeight = 260;
                text.Classes.Add("multiline");
            }

            return text;
        }

        private static TextBox CreateTextBox(ParameterViewModel model)
        {
            var box = new TextBox { Text = model.Value };
            box.TextChanged += (_, _) =>
            {
                if ((box.Text ?? string.Empty) != model.Value)
                {
                    model.Value = box.Text ?? string.Empty;
                }
            };
            return box;
        }

        private static Control CreateNumberEditor(ParameterViewModel model, bool isInteger)
        {
            var box = new NumericUpDown
            {
                Increment = isInteger ? 1m : 0.1m,
                FormatString = isInteger ? "0" : "0.############",
                NumberFormat = CultureInfo.InvariantCulture.NumberFormat,
                Value = decimal.TryParse(model.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null,
            };
            box.ValueChanged += (_, _) => model.Value = box.Value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            return box;
        }

        private static Control CreateSlider(ParameterViewModel model, double min, double max, double step, bool isInteger)
        {
            var slider = new Slider
            {
                Minimum = min,
                Maximum = max,
                TickFrequency = step,
                IsSnapToTickEnabled = true,
                Value = double.TryParse(model.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? Math.Clamp(value, min, max) : min,
            };
            string Format() => isInteger
                ? Math.Round(slider.Value).ToString(CultureInfo.InvariantCulture)
                : Math.Round(slider.Value, 6).ToString("0.######", CultureInfo.InvariantCulture);
            var shown = new TextBlock { Text = Format(), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            if (model.Value != Format())
            {
                model.Value = Format();
            }

            slider.PropertyChanged += (_, e) =>
            {
                if (e.Property == RangeBase.ValueProperty)
                {
                    shown.Text = Format();
                    model.Value = shown.Text;
                }
            };

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,56") };
            Grid.SetColumn(shown, 1);
            grid.Children.Add(slider);
            grid.Children.Add(shown);
            return grid;
        }

        private Control CreatePathEditor(ParameterViewModel model, bool isDirectory)
        {
            var box = CreateTextBox(model);
            var browse = new Button { Content = "Browse", Margin = new Thickness(8, 0, 0, 0) };
            browse.Click += async (_, _) =>
            {
                var path = await PickPathAsync(this, model.Name, _variables.GetValues().Expand(model.Value), isDirectory);
                if (path != null)
                {
                    box.Text = path;
                }
            };

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            Grid.SetColumn(browse, 1);
            grid.Children.Add(box);
            grid.Children.Add(browse);
            return grid;
        }

        /// <summary>Opens in the folder of the current value, when there is one.</summary>
        internal static async System.Threading.Tasks.Task<string?> PickPathAsync(Window window, string title, string? current, bool isDirectory)
        {
            var storage = window.StorageProvider;
            var folder = isDirectory || string.IsNullOrWhiteSpace(current) ? current : Path.GetDirectoryName(current);
            var start = string.IsNullOrWhiteSpace(folder) || !Path.IsPathRooted(folder) ? null : await storage.TryGetFolderFromPathAsync(folder);
            if (isDirectory)
            {
                var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, SuggestedStartLocation = start });
                return folders.FirstOrDefault()?.TryGetLocalPath();
            }

            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, SuggestedStartLocation = start });
            return files.FirstOrDefault()?.TryGetLocalPath();
        }
    }
}
