using System.Windows;
using Microsoft.Win32;

namespace OccipLab.Connector.Tray.Theming;

/// <summary>What the user chose: follow Windows, or always light, or always dark.</summary>
public enum ThemePreference
{
    System,
    Light,
    Dark,
}

/// <summary>The theme a window is drawn in.</summary>
public enum AppTheme
{
    Light,
    Dark,
}

/// <summary>Where the user's choice is kept. Loading never throws: anything unreadable means <see cref="ThemePreference.System"/>.</summary>
public interface IThemeStore
{
    ThemePreference Load();

    void Save(ThemePreference preference);
}

/// <summary>
/// The choice in <c>%LOCALAPPDATA%\OccipLabConnector\window.json</c>, one word: <c>{"theme":"system"}</c> (design 25 section 3). Per user, because the
/// service's own config is per machine and the tray reads none of it. A missing, broken, oversized or unknown file is System; a write that
/// fails is not an error of the tray (the choice then lasts until the tray ends).
/// </summary>
public sealed class FileThemeStore : IThemeStore
{
    public const string FileName = "window.json";

    private const int MaxBytes = 4096;

    private readonly string _path;

    public FileThemeStore(string? path = null)
    {
        _path = path ?? DefaultPath();
    }

    public static string DefaultPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OccipLabConnector", FileName);

    public ThemePreference Load()
    {
        try
        {
            var info = new FileInfo(_path);
            if (!info.Exists || info.Length > MaxBytes)
            {
                return ThemePreference.System;
            }

            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(_path));
            if (document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && document.RootElement.TryGetProperty("theme", out var theme)
                && theme.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                return Parse(theme.GetString());
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // A broken file is the default, not a failure.
        }

        return ThemePreference.System;
    }

    public void Save(ThemePreference preference)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            File.WriteAllText(temporary, "{\"theme\":\"" + Word(preference) + "\"}");
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The choice still applies for this run.
        }
    }

    public static string Word(ThemePreference preference) => preference switch
    {
        ThemePreference.Light => "light",
        ThemePreference.Dark => "dark",
        _ => "system",
    };

    public static ThemePreference Parse(string? word) => word switch
    {
        "light" => ThemePreference.Light,
        "dark" => ThemePreference.Dark,
        _ => ThemePreference.System,
    };
}

/// <summary>Windows' own app theme, and a notice when it changes.</summary>
public interface ISystemThemeSource : IDisposable
{
    /// <summary>True when Windows is set to light apps.</summary>
    bool AppsUseLightTheme();

    event EventHandler? Changed;
}

/// <summary>
/// Reads <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize\AppsUseLightTheme</c> and follows <see cref="SystemEvents.UserPreferenceChanged"/>.
/// A missing value (older Windows) is light. The event arrives on the thread that created the source (it needs a message pump, which the tray has).
/// </summary>
public sealed class RegistrySystemThemeSource : ISystemThemeSource
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string ValueName = "AppsUseLightTheme";

    public RegistrySystemThemeSource()
    {
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public event EventHandler? Changed;

    public bool AppsUseLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(Key);
            return key?.GetValue(ValueName) is not int value || value != 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public void Dispose() => SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}

/// <summary>
/// The light and dark theme of every window (ADR 0015): the user's choice (System follows Windows live), the resource dictionary in the
/// application, and the dark title bar of each window. The pieces that touch Windows (the registry, the file, the application's
/// resources) are injected, so the decisions are tested without a desktop.
/// </summary>
public sealed class ThemeService : IDisposable
{
    private readonly IThemeStore _store;
    private readonly ISystemThemeSource _system;
    private readonly Action<AppTheme> _apply;
    private readonly SynchronizationContext? _context = SynchronizationContext.Current;
    private readonly int _threadId = Environment.CurrentManagedThreadId;
    private ThemePreference _preference;

    public ThemeService(IThemeStore store, ISystemThemeSource system, Action<AppTheme> apply)
    {
        _store = store;
        _system = system;
        _apply = apply;
        _preference = store.Load();
        Effective = Resolve(_preference, system.AppsUseLightTheme());
        _apply(Effective);
        _system.Changed += OnSystemChanged;
    }

    /// <summary>The real service: the registry, <c>window.json</c>, and the application's resource dictionaries.</summary>
    public static ThemeService CreateDefault() =>
        new(new FileThemeStore(), new RegistrySystemThemeSource(), ThemeResources.Apply);

    /// <summary>Raised on the UI thread when the theme in use changes (the user's choice, or Windows when the choice is System).</summary>
    public event EventHandler<AppTheme>? EffectiveChanged;

    public ThemePreference Preference => _preference;

    /// <summary>The theme in use now.</summary>
    public AppTheme Effective { get; private set; }

    public static AppTheme Resolve(ThemePreference preference, bool systemIsLight) => preference switch
    {
        ThemePreference.Light => AppTheme.Light,
        ThemePreference.Dark => AppTheme.Dark,
        _ => systemIsLight ? AppTheme.Light : AppTheme.Dark,
    };

    /// <summary>Takes the user's choice, keeps it for the next start, and restyles every open window.</summary>
    public void SetPreference(ThemePreference preference)
    {
        if (preference != _preference)
        {
            _preference = preference;
            _store.Save(preference);
        }

        Reevaluate();
    }

    /// <summary>Gives a window the theme's dark or light title bar now and whenever the theme changes, until the window closes.</summary>
    public void Attach(Window window)
    {
        void Paint(object? sender, AppTheme theme) => DarkTitleBar.Set(window, theme == AppTheme.Dark);

        EffectiveChanged += Paint;
        window.SourceInitialized += (_, _) => DarkTitleBar.Set(window, Effective == AppTheme.Dark);
        window.Closed += (_, _) => EffectiveChanged -= Paint;
        if (new System.Windows.Interop.WindowInteropHelper(window).Handle != IntPtr.Zero)
        {
            DarkTitleBar.Set(window, Effective == AppTheme.Dark);
        }
    }

    public void Dispose()
    {
        _system.Changed -= OnSystemChanged;
        _system.Dispose();
    }

    private void OnSystemChanged(object? sender, EventArgs e)
    {
        // The system's notice can arrive on another thread; the theme is applied to windows, so it is applied on the thread that made the service.
        if (_context is not null && Environment.CurrentManagedThreadId != _threadId)
        {
            _context.Post(_ => OnSystemChanged(sender, e), null);
            return;
        }

        if (_preference == ThemePreference.System)
        {
            Reevaluate();
        }
    }

    private void Reevaluate()
    {
        var next = Resolve(_preference, _system.AppsUseLightTheme());
        if (next == Effective)
        {
            return;
        }

        Effective = next;
        _apply(next);
        EffectiveChanged?.Invoke(this, next);
    }
}

/// <summary>Swaps the theme's brushes in the application's resources: Controls.xaml refers to them dynamically, so open windows follow at once.</summary>
public static class ThemeResources
{
    private const string Base = "pack://application:,,,/OccipLab.Connector.Tray;component/Themes/";

    public static Uri ThemeUri(AppTheme theme) => new(Base + (theme == AppTheme.Dark ? "Dark.xaml" : "Light.xaml"), UriKind.Absolute);

    public static Uri ControlsUri { get; } = new(Base + "Controls.xaml", UriKind.Absolute);

    /// <summary>Puts the theme dictionary first and the control styles second in the application's merged dictionaries.</summary>
    public static void Apply(AppTheme theme)
    {
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        var merged = app.Resources.MergedDictionaries;
        var themeDictionary = new ResourceDictionary { Source = ThemeUri(theme) };
        if (merged.Count == 0)
        {
            merged.Add(themeDictionary);
            merged.Add(new ResourceDictionary { Source = ControlsUri });
        }
        else
        {
            merged[0] = themeDictionary;
        }
    }
}
