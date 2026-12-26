using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace GUI.Controls
{
    /// <summary>Three blocks from the Scriptor icon, stepping upwards while something is running.</summary>
    public sealed class RunningBlocks : Control
    {
        public static readonly StyledProperty<IBrush?> BrushProperty = AvaloniaProperty.Register<RunningBlocks, IBrush?>(nameof(Brush));

        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(260) };
        private int _step;

        public RunningBlocks()
        {
            Width = 15;
            Height = 15;
            _timer.Tick += (_, _) =>
            {
                _step = (_step + 1) % 4;
                InvalidateVisual();
            };
        }

        public IBrush? Brush
        {
            get => GetValue(BrushProperty);
            set => SetValue(BrushProperty, value);
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            UpdateTimer();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            _timer.Stop();
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == IsVisibleProperty)
            {
                UpdateTimer();
            }
        }

        private void UpdateTimer() => _timer.IsEnabled = IsVisible && VisualRoot != null;

        public override void Render(DrawingContext context)
        {
            for (var i = 0; i < 3; i++)
            {
                var lift = _step == i ? 5 : 0;
                context.FillRectangle(Brush ?? Brushes.DodgerBlue, new Rect(i * 5.5, 8 - lift, 4, 4), 1);
            }
        }
    }
}
