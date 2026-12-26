using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Scripts.Scriptor.Conductor;

namespace GUI
{
    /// <summary>The Variables tab.</summary>
    public sealed partial class SettingsWindow
    {
        private readonly List<VariableRow> _variables = new();

        public IReadOnlyList<VariableDefinition> Variables => _variables.Where(row => !row.IsEmpty).Select(row => row.ToDefinition()).ToList();

        private void InitializeVariables(IReadOnlyList<VariableDefinition> variables)
        {
            VariablesText.Text = "Write {DevHome} in any value, or in a parameter's default in a script, and it is replaced before the routine starts. "
                + "Kept on this PC, not with the scripts, so each PC can have its own."
                + (VariableStore.CanStoreSecrets ? " Secrets are encrypted for your Windows account and never appear in output, history or to AI assistants." : string.Empty);
            foreach (var variable in variables.OrderBy(variable => variable.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                AddVariable(variable);
            }

            if (_variables.Count == 0)
            {
                AddVariable(new VariableDefinition());
            }

            AddVariableButton.Click += (_, _) => AddVariable(new VariableDefinition()).Name.Focus();
        }

        private VariableRow AddVariable(VariableDefinition variable)
        {
            var row = new VariableRow(variable);
            row.Remove.Click += (_, _) =>
            {
                _variables.Remove(row);
                VariableRows.Children.Remove(row.View);
            };
            _variables.Add(row);
            VariableRows.Children.Add(row.View);
            return row;
        }

        private string? FindVariableProblem()
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in _variables.Where(row => !row.IsEmpty))
            {
                var name = row.Name.Text?.Trim() ?? string.Empty;
                if (!VariableStore.IsValidName(name))
                {
                    row.Name.Focus();
                    return name.Length == 0 ? "Give each variable a name." : $"\"{name}\" can't be a name. Use letters, digits and _, starting with a letter, such as DevHome.";
                }

                if (!used.Add(name))
                {
                    row.Name.Focus();
                    return $"There are two variables named {name}.";
                }
            }

            return null;
        }

        private sealed class VariableRow
        {
            private readonly VariableDefinition _original;

            public VariableRow(VariableDefinition variable)
            {
                _original = variable;
                Name = new TextBox { Text = variable.Name, Watermark = "DevHome" };
                Value = new TextBox { Text = variable.Value, Margin = new Thickness(8, 0, 0, 0) };
                Value.Watermark = variable.Unreadable ? "Saved by another account or PC. Enter it again." : null;
                Secret = new CheckBox { Content = "Secret", IsChecked = variable.Secret, MinHeight = 0, Margin = new Thickness(12, 0, 0, 0), IsVisible = VariableStore.CanStoreSecrets || variable.Secret, IsEnabled = VariableStore.CanStoreSecrets };
                Remove = new Button { Content = "Remove", VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
                Remove.Classes.Add("link");
                AutomationProperties.SetName(Name, "Name");
                AutomationProperties.SetName(Value, "Value");
                void Mask() => Value.PasswordChar = Secret.IsChecked == true ? '●' : default;
                Secret.IsCheckedChanged += (_, _) => Mask();
                Mask();

                View = new Grid { ColumnDefinitions = new ColumnDefinitions("180,*,90,70") };
                var column = 0;
                foreach (var control in new Control[] { Name, Value, Secret, Remove })
                {
                    Grid.SetColumn(control, column++);
                    View.Children.Add(control);
                }
            }

            public Grid View { get; }
            public TextBox Name { get; }
            public TextBox Value { get; }
            public CheckBox Secret { get; }
            public Button Remove { get; }

            public bool IsEmpty => string.IsNullOrWhiteSpace(Name.Text) && string.IsNullOrEmpty(Value.Text);

            public VariableDefinition ToDefinition()
            {
                var untouched = _original.Unreadable && string.IsNullOrEmpty(Value.Text);
                return new VariableDefinition
                {
                    Name = Name.Text!.Trim(),
                    Secret = Secret.IsChecked == true,
                    Value = untouched ? null : Value.Text ?? string.Empty,
                    Protected = untouched ? _original.Protected : null,
                };
            }
        }
    }
}
