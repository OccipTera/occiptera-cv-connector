using System.Windows;
using Microsoft.Win32;

namespace OccipLab.Connector.Setup;

/// <summary>The setup's colours: the tray's light or dark theme, whichever Windows is set to (there is no per-user choice before the first install).</summary>
internal static class SetupTheme
{
    private const string Base = "pack://application:,,,/OccipLab.Connector.Setup;component/Themes/";
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Personalize";

    /// <summary>Windows' <c>AppsUseLightTheme</c> value: 0 is dark; missing (older Windows) or anything else is light.</summary>
    public static bool IsLight(object? appsUseLightTheme) => appsUseLightTheme is not int value || value != 0;

    public static bool SystemIsLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return IsLight(key?.GetValue("AppsUseLightTheme"));
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public static Uri ThemeUri(bool light) => new(Base + (light ? "Light.xaml" : "Dark.xaml"), UriKind.Absolute);

    public static Uri ControlsUri { get; } = new(Base + "Controls.xaml", UriKind.Absolute);

    /// <summary>Puts the theme's brushes first and the control styles second in the application's resources; calling it again swaps the theme.</summary>
    public static void Apply(Application application, bool? light = null)
    {
        var merged = application.Resources.MergedDictionaries;
        var theme = new ResourceDictionary { Source = ThemeUri(light ?? SystemIsLight()) };
        if (merged.Count == 0)
        {
            merged.Add(theme);
            merged.Add(new ResourceDictionary { Source = ControlsUri });
        }
        else
        {
            merged[0] = theme;
        }
    }
}
