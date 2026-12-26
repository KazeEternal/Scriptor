using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Scripts.Scriptor.Conductor;

namespace GUI
{
    /// <summary>Nothing changes until Save is pressed.</summary>
    public sealed partial class SettingsWindow : Window
    {
        private readonly List<(string Key, CheckBox Box)> _collections = new();

        /// <summary>For the XAML previewer.</summary>
        public SettingsWindow()
            : this(string.Empty, "Dark", true, 85, new RoutineOptions(), Array.Empty<ScriptCollectionDescriptor>(), Array.Empty<VariableDefinition>(), true)
        {
        }

        public SettingsWindow(
            string scriptsPath,
            string theme,
            bool chime,
            int opacity,
            RoutineOptions options,
            IReadOnlyList<ScriptCollectionDescriptor> collections,
            IReadOnlyList<VariableDefinition> variables,
            bool compileForDebugging)
        {
            InitializeComponent();
            ScriptsPath = scriptsPath;
            ScriptsPathTextBox.Text = scriptsPath;
            ThemeBox.SelectedItem = ThemeBox.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string?)item.Tag == theme) ?? ThemeBox.Items[0];
            ChimeBox.IsChecked = chime;
            OpacitySlider.Value = opacity;
            DebugBox.IsChecked = compileForDebugging;
            InitializeVariables(variables);
            EditingBox.IsChecked = options.AllowMcpScriptEditing;
            foreach (var collection in collections.OrderBy(collection => collection.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var box = new CheckBox
                {
                    Content = $"{collection.Name} ({collection.Routines.Count})",
                    IsChecked = !options.IsHiddenFromMcp(collection),
                };
                _collections.Add((RoutineOptions.GetCollectionKey(collection), box));
                CollectionBoxes.Children.Add(box);
            }

            ScriptsPathTextBox.TextChanged += (_, _) => ShowConnection();
            ShowConnection();
            BrowseScriptsPathButton.Click += async (_, _) =>
                ScriptsPathTextBox.Text = await MainWindow.PickPathAsync(this, "Scripts folder", ScriptsPathTextBox.Text, isDirectory: true) ?? ScriptsPathTextBox.Text;
            CopyConfigButton.Click += async (_, _) => await CopyAsync(CopyConfigButton, ConfigBox.Text);
            CopyCommandButton.Click += async (_, _) => await CopyAsync(CopyCommandButton, $"claude mcp add scriptor -- \"{FindServer() ?? "Scripts.exe"}\" --mcp --scripts-root \"{ScriptsPathTextBox.Text}\"");
            CancelButton.Click += (_, _) => Close(false);
            SaveButton.Click += (_, _) => Save();
        }

        public string ScriptsPath { get; private set; }

        public string SelectedTheme => (ThemeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Dark";

        public int WindowOpacity => (int)Math.Round(OpacitySlider.Value);

        public bool CompileForDebugging => DebugBox.IsChecked == true;

        public bool Chime => ChimeBox.IsChecked == true;

        public void ApplyTo(RoutineOptions options)
        {
            options.AllowMcpScriptEditing = EditingBox.IsChecked == true;
            foreach (var (key, box) in _collections)
            {
                options.SetHiddenFromMcp(key, box.IsChecked != true);
            }
        }

        private void ShowConnection()
        {
            var server = FindServer();
            ConnectText.Text = server == null
                ? "Build the Scripts project first (dotnet build Scripts -c Release), then replace the command below with the path to Scripts.exe."
                : "Add this to the assistant's MCP configuration, for example claude_desktop_config.json, then restart it.";
            var config = new
            {
                mcpServers = new
                {
                    scriptor = new { command = server ?? "Scripts.exe", args = new[] { "--mcp", "--scripts-root", ScriptsPathTextBox.Text ?? string.Empty } },
                },
            };
            ConfigBox.Text = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }

        /// <summary>Looks for the built command-line program beside this one, or in the source tree it was built from.</summary>
        private static string? FindServer()
        {
            var name = OperatingSystem.IsWindows() ? "Scripts.exe" : "Scripts";
            for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
            {
                var found = new[]
                {
                    Path.Combine(folder.FullName, name),
                    Path.Combine(folder.FullName, "Scripts", "bin", "Release", "net10.0", name),
                    Path.Combine(folder.FullName, "Scripts", "bin", "Debug", "net10.0", name),
                }.FirstOrDefault(File.Exists);
                if (found != null)
                {
                    return found;
                }
            }

            return null;
        }

        private async Task CopyAsync(Button button, string? text)
        {
            if (Clipboard == null)
            {
                return;
            }

            await Clipboard.SetTextAsync(text);
            var label = button.Content;
            button.Content = "Copied";
            await Task.Delay(1500);
            button.Content = label;
        }

        private void Save()
        {
            if (FindVariableProblem() is { } problem)
            {
                VariableError.Text = problem;
                VariableError.IsVisible = true;
                Tabs.SelectedIndex = 1;
                return;
            }

            var path = ScriptsPathTextBox.Text?.Trim() ?? string.Empty;
            try
            {
                if (path.Length == 0 || !Path.IsPathFullyQualified(path))
                {
                    throw new ArgumentException("Enter the full path of a folder.");
                }

                Directory.CreateDirectory(path);
                ScriptsPath = Path.GetFullPath(path);
                Close(true);
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                ValidationText.Text = exception.Message;
                ValidationText.IsVisible = true;
                Tabs.SelectedIndex = 0;
            }
        }
    }
}
