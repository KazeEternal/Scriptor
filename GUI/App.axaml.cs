using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using System;

namespace GUI
{
    public sealed partial class App : Application
    {
        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                Program.ConfigureStartup(desktop.Args ?? Array.Empty<string>());
                desktop.MainWindow = new MainWindow(Program.StartMinimized);
            }

            base.OnFrameworkInitializationCompleted();
        }
    }
}
