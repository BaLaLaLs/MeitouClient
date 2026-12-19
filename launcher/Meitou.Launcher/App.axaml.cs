using System.Reflection;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Meitou.Content;

namespace Meitou.Launcher;

/// <summary>
/// The launcher application: loads its config, finds the Kenshi install (the saved folder, else a search), registers the game's fonts and UI
/// atlas textures, and opens the main window.
/// </summary>
public sealed class App : Application
{
    /// <summary>
    /// The launcher display name supplied by the build, if it uses custom branding.
    /// </summary>
    internal static string? CustomDisplayName { get; } = typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == "MeitouLauncherDisplayName")?.Value;

    /// <summary>
    /// Loads the application styles and applies the build's display name.
    /// </summary>
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        if (CustomDisplayName is { } name) Name = name;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var config = LauncherConfig.Load();
        var install = config.KenshiPath is { } saved && GameInstall.IsValid(saved) ? GameInstall.Open(saved) : GameInstall.Locate();
        KenshiFonts.Register(install);
        MeitouSkin.Apply(install);
        ToolTipPlacement.Register();
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow(config, install);
            if (desktop.Args?.Contains("--network-settings") == true) window.Opened += (_, _) => window.ShowNetworkSettings();
            desktop.MainWindow = window;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
