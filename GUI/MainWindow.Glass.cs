using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace GUI
{
    /// <summary>The see-through window and its drawn title strip, as in Flix Curator and Music Curator.</summary>
    public sealed partial class MainWindow
    {
        private const string OpacitySetting = "opacity";
        private const int DefaultOpacity = 85;

        private int OpacityPercent => int.TryParse(_settingsService.GetValue(OpacitySetting), out var percent) ? Math.Clamp(percent, 20, 100) : DefaultOpacity;

        private void InitializeGlass()
        {
            Background = Brushes.Transparent;
            if (OperatingSystem.IsWindows())
            {
                // Keeps the resize border, the rounded corners and snapping; only the system's title bar goes.
                ExtendClientAreaToDecorationsHint = true;
                ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.NoChrome;
                ExtendClientAreaTitleBarHeightHint = -1;
            }
            else if (OperatingSystem.IsLinux())
            {
                SystemDecorations = SystemDecorations.BorderOnly;
            }
            else
            {
                CaptionButtons.IsVisible = false;
            }

            PropertyChanged += (_, e) =>
            {
                if (e.Property == ActualTransparencyLevelProperty)
                {
                    ApplyGlass();
                }
                else if (e.Property == OffScreenMarginProperty)
                {
                    // A maximized window without a title bar reaches a few pixels past the screen edge.
                    Root.Margin = OffScreenMargin;
                }
            };
            ActualThemeVariantChanged += (_, _) => ApplyGlass();
            ApplyGlass();
        }

        /// <summary>
        /// The opacity setting changes only what is behind the text, so the text stays crisp. Without transparency from
        /// the system, as over remote desktop, everything is drawn solid.
        /// </summary>
        private void ApplyGlass()
        {
            var dark = ActualThemeVariant == ThemeVariant.Dark;
            TransparencyLevelHint = dark
                ? new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.Transparent }
                : new[] { WindowTransparencyLevel.None };
            Lights.IsVisible = dark;
            if (!dark)
            {
                Resources.Remove("PageBrush");
                Backdrop.Background = this.TryFindResource("DeskBrush", ActualThemeVariant, out var desk) ? desk as IBrush : null;
                return;
            }

            var opacity = ActualTransparencyLevel == WindowTransparencyLevel.None ? 1 : OpacityPercent / 100.0;
            Resources["PageBrush"] = Diagonal(
                (Color.FromArgb(Alpha(0.16 * opacity), 255, 255, 255), 0),
                (Color.FromArgb(Alpha(0.08 * opacity), 200, 225, 255), 0.5),
                (Color.FromArgb(Alpha(0.05 * opacity), 200, 225, 255), 1));

            // Squared, because opacity is judged by eye: 80% should clearly show what is behind.
            var tint = opacity * opacity;
            Backdrop.Background = Diagonal(
                (Color.FromArgb(Alpha(tint), 0x0B, 0x1E, 0x3A), 0),
                (Color.FromArgb(Alpha(tint * (opacity < 1 ? 0.92 : 1)), 0x12, 0x2B, 0x4F), 0.55),
                (Color.FromArgb(Alpha(tint), 0x1A, 0x0F, 0x3A), 1));
        }

        private static byte Alpha(double value) => (byte)Math.Round(255 * Math.Clamp(value, 0, 1));

        private static LinearGradientBrush Diagonal(params (Color Color, double Offset)[] stops)
        {
            var brush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            };
            foreach (var (color, offset) in stops)
            {
                brush.GradientStops.Add(new GradientStop(color, offset));
            }

            return brush;
        }

        /// <summary>Drag to move, double-click to maximize or restore.</summary>
        private void TitleStrip_PointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
                || (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) != null)
            {
                return;
            }

            if (e.ClickCount == 2)
            {
                Maximize_Click(sender, e);
            }
            else
            {
                BeginMoveDrag(e);
            }
        }

        private void Minimize_Click(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void Maximize_Click(object? sender, RoutedEventArgs e) =>
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

        private void Close_Click(object? sender, RoutedEventArgs e) => Close();
    }
}
