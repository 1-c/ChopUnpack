// ChopUnpack for macOS - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.Reflection;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace ChopUnpack.Mac
{
    internal static class AppInfo
    {
        public const string Copyright = "Copyright (c) 2026 1-c";
        public static string Title { get { return "ChopUnpack v" + Version; } }

        public const string Url = "github.com/1-c/ChopUnpack";

        public static string Version
        {
            get
            {
                Assembly asm = typeof(AppInfo).Assembly;
                AssemblyInformationalVersionAttribute attr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
                string v = attr == null ? "" : attr.InformationalVersion;
                int plus = v.IndexOf('+');
                if (plus >= 0) v = v.Substring(0, plus);
                if (string.IsNullOrEmpty(v) || v.StartsWith("0.0.0", StringComparison.Ordinal)) v = "1.0.1";
                return v;
            }
        }
    }

    internal sealed class App : Application
    {
        public override void Initialize()
        {
            Styles.Add(new FluentTheme());
            RequestedThemeVariant = ThemeVariant.Default;
        }

        public override void OnFrameworkInitializationCompleted()
        {
            IClassicDesktopStyleApplicationLifetime desktop = ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            if (desktop != null) desktop.MainWindow = new MainWindow(desktop.Args ?? new string[0]);
            base.OnFrameworkInitializationCompleted();
        }
    }

    internal static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--selftest") return SelfTest.Run();
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }

        public static AppBuilder BuildAvaloniaApp()
        {
            return AppBuilder.Configure<App>().UsePlatformDetect();
        }
    }
}
