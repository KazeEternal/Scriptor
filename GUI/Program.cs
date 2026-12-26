using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using System;
using System.Linq;

namespace GUI
{
    internal static class Program
    {
        public static int Main(string[] args)
        {
            if (args.Length > 2 && args[0] == VisualStudio.Switch)
            {
                return VisualStudio.RunHelper(args);
            }

            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }

        public static bool StartMinimized { get; private set; }

        public static void ConfigureStartup(string[] args)
        {
            StartMinimized = args.Any(argument =>
                argument.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        }

        private static AppBuilder BuildAvaloniaApp()
        {
            return AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .WithInterFont()
                .LogToTrace();
        }
    }
}
