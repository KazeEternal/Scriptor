using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace GUI
{
    /// <summary>Small questions and messages, all laid out the same way.</summary>
    internal static class Dialogs
    {
        public static Task<string?> AskTextAsync(Window owner, string title, string value, string action = "Save")
        {
            var input = new TextBox { Text = value };
            var dialog = Create(title, input);
            var save = AddButtons(dialog, action, danger: false, () => (object?)input.Text!.Trim());
            input.TextChanged += (_, _) => save.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
            dialog.Opened += (_, _) =>
            {
                input.Focus();
                input.SelectAll();
            };
            return dialog.ShowDialog<string?>(owner);
        }

        public static Task ShowMessageAsync(Window owner, string title, string message)
        {
            var dialog = Create(title, Body(message));
            AddButtons(dialog, "OK", danger: false, () => true, cancel: false);
            return dialog.ShowDialog(owner);
        }

        public static async Task<bool> ConfirmAsync(
            Window owner,
            string title,
            string message,
            string action,
            bool danger = false,
            IEnumerable<string>? details = null)
        {
            var body = new StackPanel { Spacing = 10 };
            body.Children.Add(Body(message));
            var lines = details?.ToList() ?? new List<string>();
            if (lines.Count > 0)
            {
                body.Children.Add(new ScrollViewer
                {
                    MaxHeight = 220,
                    Content = new SelectableTextBlock { Text = string.Join("\n", lines), TextWrapping = TextWrapping.Wrap },
                });
            }

            var dialog = Create(title, body);
            AddButtons(dialog, action, danger, () => true);
            return await dialog.ShowDialog<bool?>(owner) == true;
        }

        private static TextBlock Body(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 20 };

        private static Window Create(string title, Control body)
        {
            var heading = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap };
            heading.Classes.Add("heading");
            var panel = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
            panel.Children.Add(heading);
            panel.Children.Add(body);
            var dialog = new Window
            {
                Title = "Scriptor",
                Width = 460,
                SizeToContent = SizeToContent.Height,
                CanResize = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = panel,
            };
            dialog.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    dialog.Close();
                }
            };
            return dialog;
        }

        private static Button AddButtons(Window dialog, string action, bool danger, Func<object?> result, bool cancel = true)
        {
            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 8,
                Margin = new Thickness(0, 6, 0, 0),
            };

            // Enter confirms, except where that would make something destructive too easy.
            var confirm = new Button { Content = action, IsDefault = !danger };
            confirm.Classes.Add(danger ? "danger" : "primary");
            confirm.Click += (_, _) => dialog.Close(result());
            var start = confirm;
            if (cancel)
            {
                var back = new Button { Content = "Cancel", IsCancel = true };
                back.Click += (_, _) => dialog.Close();
                buttons.Children.Add(back);
                start = danger ? back : confirm;
            }

            dialog.Opened += (_, _) =>
            {
                dialog.Activate();
                start.Focus();
            };

            buttons.Children.Add(confirm);
            ((StackPanel)dialog.Content!).Children.Add(buttons);
            return confirm;
        }
    }
}
