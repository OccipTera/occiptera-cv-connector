using System.Xml.Linq;
using OccipLab.Connector.Tray.Theming;

namespace OccipLab.Connector.Tray.Tests;

/// <summary>
/// The light and dark theme (design 25 section 3): what the user's choice and Windows' setting make of it, the one-word file that keeps the choice,
/// and the two dictionaries carrying the same brushes. Everything that touches Windows is faked.
/// </summary>
public sealed class ThemeServiceTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "fc-theme-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private sealed class MemoryStore(ThemePreference start) : IThemeStore
    {
        public ThemePreference Value { get; private set; } = start;

        public int Saves { get; private set; }

        public ThemePreference Load() => Value;

        public void Save(ThemePreference preference)
        {
            Value = preference;
            Saves++;
        }
    }

    private sealed class FakeSystem(bool light) : ISystemThemeSource
    {
        public bool Light { get; set; } = light;

        public event EventHandler? Changed;

        public bool AppsUseLightTheme() => Light;

        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);

        public void Dispose()
        {
        }
    }

    private sealed class QueueContext : SynchronizationContext
    {
        public Queue<(SendOrPostCallback Callback, object? State)> Work { get; } = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (Work)
            {
                Work.Enqueue((d, state));
            }
        }
    }

    [Fact]
    public void A_system_notice_from_another_thread_is_applied_on_the_creating_thread()
    {
        var context = new QueueContext();
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var system = new FakeSystem(light: true);
            var applied = new List<(AppTheme Theme, int Thread)>();
            using var service = new ThemeService(new MemoryStore(ThemePreference.System), system, t => applied.Add((t, Environment.CurrentManagedThreadId)));
            applied.Clear();

            system.Light = false;
            var worker = new Thread(system.Raise);
            worker.Start();
            worker.Join();

            Assert.Empty(applied);
            Assert.Single(context.Work);
            var (callback, state) = context.Work.Dequeue();
            callback(state);
            var change = Assert.Single(applied);
            Assert.Equal(AppTheme.Dark, change.Theme);
            Assert.Equal(Environment.CurrentManagedThreadId, change.Thread);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
    }

    [Theory]
    [InlineData(ThemePreference.System, true, AppTheme.Light)]
    [InlineData(ThemePreference.System, false, AppTheme.Dark)]
    [InlineData(ThemePreference.Light, false, AppTheme.Light)]
    [InlineData(ThemePreference.Dark, true, AppTheme.Dark)]
    public void The_choice_and_windows_decide_the_theme(ThemePreference choice, bool systemIsLight, AppTheme expected)
    {
        Assert.Equal(expected, ThemeService.Resolve(choice, systemIsLight));
    }

    [Fact]
    public void System_follows_windows_live_and_applies_each_change()
    {
        var system = new FakeSystem(light: true);
        var applied = new List<AppTheme>();
        var raised = new List<AppTheme>();
        using var service = new ThemeService(new MemoryStore(ThemePreference.System), system, applied.Add);
        service.EffectiveChanged += (_, theme) => raised.Add(theme);

        system.Light = false;
        system.Raise();
        system.Raise(); // a second notice with no change is not a change
        system.Light = true;
        system.Raise();

        Assert.Equal([AppTheme.Light, AppTheme.Dark, AppTheme.Light], applied);
        Assert.Equal([AppTheme.Dark, AppTheme.Light], raised);
    }

    [Fact]
    public void A_chosen_theme_ignores_windows()
    {
        var system = new FakeSystem(light: true);
        var applied = new List<AppTheme>();
        using var service = new ThemeService(new MemoryStore(ThemePreference.Dark), system, applied.Add);

        system.Light = false;
        system.Raise();
        system.Light = true;
        system.Raise();

        Assert.Equal(AppTheme.Dark, service.Effective);
        Assert.Equal([AppTheme.Dark], applied);
    }

    [Fact]
    public void Choosing_a_theme_restyles_at_once_and_is_kept_for_the_next_start()
    {
        var store = new MemoryStore(ThemePreference.System);
        var applied = new List<AppTheme>();
        using var service = new ThemeService(store, new FakeSystem(light: true), applied.Add);

        service.SetPreference(ThemePreference.Dark);
        service.SetPreference(ThemePreference.Dark); // nothing to do the second time
        service.SetPreference(ThemePreference.System);

        Assert.Equal(ThemePreference.System, service.Preference);
        Assert.Equal(AppTheme.Light, service.Effective);
        Assert.Equal([AppTheme.Light, AppTheme.Dark, AppTheme.Light], applied);
        Assert.Equal(2, store.Saves);
    }

    [Fact]
    public void The_file_holds_one_word_and_nothing_else()
    {
        var path = Path.Combine(_folder, "OccipLabConnector", FileThemeStore.FileName);
        var store = new FileThemeStore(path);

        store.Save(ThemePreference.Dark);

        Assert.Equal("{\"theme\":\"dark\"}", File.ReadAllText(path));
        Assert.Equal(ThemePreference.Dark, new FileThemeStore(path).Load());
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Theory]
    [InlineData("{\"theme\":\"light\"}", ThemePreference.Light)]
    [InlineData("{\"theme\":\"dark\"}", ThemePreference.Dark)]
    [InlineData("{\"theme\":\"system\"}", ThemePreference.System)]
    [InlineData("{\"theme\":\"purple\"}", ThemePreference.System)]
    [InlineData("{\"theme\":3}", ThemePreference.System)]
    [InlineData("{\"other\":\"dark\"}", ThemePreference.System)]
    [InlineData("[\"dark\"]", ThemePreference.System)]
    [InlineData("{\"theme\":\"dark\"", ThemePreference.System)]
    [InlineData("not json at all", ThemePreference.System)]
    [InlineData("", ThemePreference.System)]
    public void A_broken_or_unknown_file_means_system(string content, ThemePreference expected)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "window.json");
        File.WriteAllText(path, content);

        Assert.Equal(expected, new FileThemeStore(path).Load());
    }

    [Fact]
    public void A_missing_or_oversized_file_means_system()
    {
        Directory.CreateDirectory(_folder);
        var big = Path.Combine(_folder, "big.json");
        File.WriteAllText(big, "{\"theme\":\"dark\"," + new string(' ', 10_000) + "}");

        Assert.Equal(ThemePreference.System, new FileThemeStore(Path.Combine(_folder, "missing.json")).Load());
        Assert.Equal(ThemePreference.System, new FileThemeStore(big).Load());
    }

    [Fact]
    public void A_file_that_cannot_be_written_does_not_stop_the_tray()
    {
        Directory.CreateDirectory(_folder);
        var blocker = Path.Combine(_folder, "blocker");
        File.WriteAllText(blocker, "a file where the folder should be");

        var store = new FileThemeStore(Path.Combine(blocker, "window.json"));

        store.Save(ThemePreference.Dark); // must not throw
        Assert.Equal(ThemePreference.System, store.Load());
    }

    private static HashSet<string> Keys(string file)
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Themes", file));
        return document.Root!.Elements().Select(e => (string?)e.Attribute(x + "Key")).Where(k => k is not null).Select(k => k!).ToHashSet();
    }

    [Fact]
    public void Light_and_dark_define_the_same_brushes()
    {
        var light = Keys("Light.xaml");
        var dark = Keys("Dark.xaml");

        Assert.Equal(light.OrderBy(k => k), dark.OrderBy(k => k));
        foreach (var token in new[]
                 {
                     "Surface", "SurfaceRaised", "Text", "TextMuted", "Border", "Accent", "AccentText", "Success", "Warning", "Danger", "Stage", "Scrim",
                 })
        {
            Assert.Contains(token, light);
        }
    }

    [Fact]
    public void Every_brush_the_control_styles_use_exists_in_both_themes()
    {
        var used = System.Text.RegularExpressions.Regex
            .Matches(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Themes", "Controls.xaml")), @"DynamicResource (\w+)")
            .Select(m => m.Groups[1].Value)
            .ToHashSet();

        Assert.Empty(used.Except(Keys("Light.xaml")));
        Assert.Empty(used.Except(Keys("Dark.xaml")));
    }
}
