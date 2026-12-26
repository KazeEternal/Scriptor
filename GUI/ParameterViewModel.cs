using System;
using System.Linq;
using GUI.ViewModel;
using Scripts.Scriptor;
using Scripts.Scriptor.Conductor;

namespace GUI
{
    public sealed class ParameterViewModel : Observable
    {
        private readonly VariableStore _variables;
        private string _value;

        public ParameterViewModel(ScriptParameterDescriptor parameter, string value, VariableStore variables)
        {
            Parameter = parameter;
            _value = value;
            _variables = variables;
        }

        public ScriptParameterDescriptor Parameter { get; }

        public string Name => Parameter.GetDisplayName();

        /// <summary>As typed, with any {Name} still in it. That is also what gets saved.</summary>
        public string Value
        {
            get => _value;
            set
            {
                _value = value;
                Changed();
                Refresh();
            }
        }

        public string? Error
        {
            get
            {
                var values = _variables.GetValues();
                return Parameter.FindProblem(_value, values)
                    ?? (ParameterValues.TryConvert(Parameter.ParameterType, values.Expand(_value), out _) ? null
                        : _value.Length == 0 ? $"Needs a value: {ParameterValues.DescribeType(Parameter.ParameterType)}."
                        : $"This needs {ParameterValues.DescribeType(Parameter.ParameterType)}.");
            }
        }

        public bool HasError => Error != null;

        /// <summary>What the routine will get, when that differs from what is typed.</summary>
        public string? Preview
        {
            get
            {
                var names = ScriptVariables.FindReferences(_value);
                if (names.Count == 0 || HasError)
                {
                    return null;
                }

                var values = _variables.GetValues();
                if (names.FirstOrDefault(name => !values.ContainsKey(name)) is { } unknown)
                {
                    return $"There is no variable named {unknown}, so {{{unknown}}} stays as it is.";
                }

                return Parameter.IsSecret() || names.Any(_variables.IsSecret) ? "Uses a secret variable." : "Runs with " + values.Expand(_value);
            }
        }

        public bool HasPreview => Preview != null;

        /// <summary>After typing, or after the variables changed.</summary>
        public void Refresh()
        {
            Changed(nameof(Error));
            Changed(nameof(HasError));
            Changed(nameof(Preview));
            Changed(nameof(HasPreview));
        }
    }
}
