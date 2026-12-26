using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Scripts.Scriptor.Conductor;

namespace GUI
{
    /// <summary>What was hidden from the sidebar or deleted, each with a button that brings it back.</summary>
    internal sealed class HiddenWindow : Window
    {
        private readonly TextBlock _problem = new() { Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap, IsVisible = false };

        public HiddenWindow(
            IReadOnlyList<(string Key, string Name)> hidden,
            IReadOnlyList<DeletedScript> deleted,
            Action<string> show,
            Func<DeletedScript, string?> restore)
        {
            Title = "Hidden and deleted";
            Width = 560;
            Height = 480;
            MinWidth = 420;
            MinHeight = 300;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    Close();
                }
            };

            var list = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 14, 0) };
            AddSection(list, "Hidden from the sidebar", "Nothing is hidden. Right-click a routine or collection to hide it.", hidden.Select(item => CreateRow(item.Name, null, "Show", () =>
            {
                show(item.Key);
                return null;
            })));
            AddSection(list, "Deleted", "Nothing has been deleted.", deleted.Select(record =>
                CreateRow(record.Name, $"{record.FilePath}, {record.DeletedAt.ToLocalTime():g}", "Restore", () => restore(record))));

            _problem.Classes.Add("error");
            var close = new Button { Content = "Close", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            close.Click += (_, _) => Close();
            Grid.SetRow(_problem, 1);
            Grid.SetRow(close, 2);
            var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto,Auto"), Margin = new Thickness(20, 16) };
            root.Children.Add(new ScrollViewer { Content = list });
            root.Children.Add(_problem);
            root.Children.Add(close);
            Content = root;
        }

        private static void AddSection(StackPanel list, string title, string empty, IEnumerable<Control> rows)
        {
            var heading = new TextBlock { Text = title, Margin = new Thickness(0, list.Children.Count == 0 ? 0 : 18, 0, 4) };
            heading.Classes.Add("heading");
            list.Children.Add(heading);
            var before = list.Children.Count;
            list.Children.AddRange(rows);
            if (list.Children.Count == before)
            {
                var none = new TextBlock { Text = empty, TextWrapping = TextWrapping.Wrap };
                none.Classes.Add("muted");
                list.Children.Add(none);
            }
        }

        private Control CreateRow(string name, string? detail, string action, Func<string?> run)
        {
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis });
            if (detail != null)
            {
                var small = new TextBlock { Text = detail, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
                small.Classes.Add("muted");
                text.Children.Add(small);
            }

            var button = new Button { Content = action, Margin = new Thickness(12, 0, 0, 0) };
            Avalonia.Automation.AutomationProperties.SetName(button, $"{action} {name}");
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 2) };
            Grid.SetColumn(button, 1);
            row.Children.Add(text);
            row.Children.Add(button);
            button.Click += (_, _) =>
            {
                string? problem;
                try
                {
                    problem = run();
                }
                catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException)
                {
                    problem = exception.Message;
                }

                _problem.Text = problem;
                _problem.IsVisible = problem != null;
                if (problem == null)
                {
                    button.IsEnabled = false;
                    button.Content = action == "Show" ? "Shown" : "Restored";
                }
            };
            return row;
        }
    }
}
