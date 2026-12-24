using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OccipLab.Connector.Presentation.Setup;

namespace OccipLab.Connector.Setup.Tests;

/// <summary>
/// Draws every setup page in both themes at 100% and 150% from the view model, as the window does. With the environment variable
/// <c>SETUP_SHOTS_DIR</c> set the pictures are written there (<c>setup-welcome.png</c>, <c>setup-welcome-dark.png</c>, ...) to compare with the mocks.
/// </summary>
public sealed class SetupPageViewTests
{
    private const string Folder = @"C:\Program Files\OccipLab Connector";
    private const string Log = @"C:\ProgramData\OccipLabConnector\logs\setup.log";

    private static SetupViewModel Start(string? installed, string thisVersion, bool newer = false)
    {
        var view = new SetupViewModel();
        view.Start(new SetupStart(installed, thisVersion, newer, false, false, Folder));
        return view;
    }

    private static SetupViewModel Progress(string? installed, bool cancelling = false)
    {
        var view = Start(installed, "0.4.0");
        view.Install();
        view.Progress(new SetupProgress(58, cancelling ? SetupStep.Installing : SetupStep.ConfiguringService));
        if (cancelling)
        {
            view.Cancel();
        }

        return view;
    }

    private static SetupViewModel Finished(FinishChecks checks)
    {
        var view = Start(null, "0.4.0");
        view.Install();
        view.Done(new SetupResult(0, false, null));
        view.Checks(checks);
        return view;
    }

    /// <summary>Every page of the mocks, named as their files are (<c>setup-&lt;name&gt;.png</c>), with the mocks' own example data.</summary>
    public static IEnumerable<object[]> Pages()
    {
        yield return ["welcome", (Func<SetupViewModel>)(() => Start(null, "0.4.0"))];
        yield return ["welcome-update", (Func<SetupViewModel>)(() => Start("0.4.0", "0.5.0"))];
        yield return ["options", (Func<SetupViewModel>)(() =>
        {
            var view = Start(null, "0.4.0");
            view.ShowOptions();
            return view;
        })];
        yield return ["progress", (Func<SetupViewModel>)(() => Progress(null))];
        yield return ["progress-cancelling", (Func<SetupViewModel>)(() => Progress(null, cancelling: true))];
        yield return ["failed", (Func<SetupViewModel>)(() =>
        {
            var view = Start(null, "0.4.0");
            view.Install();
            view.Done(new SetupResult(1603, false, Log));
            return view;
        })];
        yield return ["cancelled", (Func<SetupViewModel>)(() =>
        {
            var view = Start(null, "0.4.0");
            view.Install();
            view.Done(new SetupResult(1602, true, null));
            return view;
        })];
        yield return ["maintenance", (Func<SetupViewModel>)(() => Start("0.4.0", "0.4.0"))];
        yield return ["removed", (Func<SetupViewModel>)(() =>
        {
            var view = Start("0.4.0", "0.4.0");
            view.Uninstall();
            view.Done(new SetupResult(0, false, null));
            return view;
        })];
        yield return ["newer-installed", (Func<SetupViewModel>)(() => Start("0.5.0", "0.4.0", newer: true))];
        yield return ["files-in-use", (Func<SetupViewModel>)(() =>
        {
            var view = Progress("0.3.0");
            view.FilesInUse();
            return view;
        })];
        yield return ["finish", (Func<SetupViewModel>)(() => Finished(new FinishChecks(true, true, "GeForce RTX 3090", "581.15")))];
        yield return ["finish-service-down", (Func<SetupViewModel>)(() => Finished(new FinishChecks(false, true, "GeForce RTX 3090", "581.15")))];
        yield return ["finish-no-gpu", (Func<SetupViewModel>)(() => Finished(new FinishChecks(true, false, null, null)))];
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public void Every_page_draws_in_both_themes_at_100_and_150_percent_at_the_mocks_width(string name, Func<SetupViewModel> make)
    {
        foreach (var light in new[] { true, false })
        {
            foreach (var dpi in new[] { 96.0, 144.0 })
            {
                var png = Render(make(), light, dpi, out var size);

                Assert.Equal(820, size.Width);
                Assert.InRange(size.Height, 335, 400);
                Assert.True(png.Length > 2000, $"{name} drew nothing.");
                WriteIfAsked(name, light, dpi, png);
            }
        }
    }

    [Fact]
    public void The_theme_files_are_the_trays_linked_into_this_assembly()
    {
        WpfHost.Run(() =>
        {
            Assert.EndsWith("/OccipLab.Connector.Setup;component/Themes/Light.xaml", SetupTheme.ThemeUri(light: true).OriginalString);
            Assert.EndsWith("/OccipLab.Connector.Setup;component/Themes/Dark.xaml", SetupTheme.ThemeUri(light: false).OriginalString);
            SetupTheme.Apply(WpfHost.App, light: true);
            Assert.Equal(2, WpfHost.App.Resources.MergedDictionaries.Count);
            Assert.True(WpfHost.App.Resources.Contains("Accent"));
            Assert.True(WpfHost.App.Resources.Contains("PrimaryButton"));
        });
    }

    [Fact]
    public void The_view_shows_what_the_view_model_holds_and_raises_one_event_per_button()
    {
        WpfHost.Run(() =>
        {
            SetupTheme.Apply(WpfHost.App, light: true);
            var page = new SetupPageView();
            var clicks = new List<string>();
            page.LeftClicked += () => clicks.Add("left");
            page.LinkClicked += () => clicks.Add("link");
            page.PrimaryClicked += () => clicks.Add("primary");
            page.SecondaryClicked += () => clicks.Add("secondary");
            page.FixClicked += () => clicks.Add("fix");

            page.Show(Start(null, "0.4.0"));
            Click(page, "LeftButton");
            Click(page, "LinkButton");
            Click(page, "PrimaryButton");
            Assert.Equal(["left", "link", "primary"], clicks);
            Assert.Equal("Install OccipLab Connector", Text(page, "TitleText"));
            Assert.Equal(Visibility.Collapsed, Find<Button>(page, "SecondaryButton").Visibility);
            Assert.Equal(Visibility.Collapsed, Find<TextBlock>(page, "NoteText").Visibility);

            page.Show(Start("0.4.0", "0.4.0"));
            Click(page, "SecondaryButton");
            Assert.Equal("secondary", clicks[^1]);
            Assert.Equal("Repair puts back any missing files. Uninstall removes the connector from this computer.", Text(page, "NoteText"));

            page.Show(Finished(new FinishChecks(false, true, null, null)));
            var fix = LogicalButtons(page).Single(button => Equals(button.Content, "Start it"));
            fix.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("fix", clicks[^1]);
            Assert.Equal(Visibility.Visible, Find<TextBlock>(page, "FooterText").Visibility);
            Assert.Equal("Version 0.4.0", Text(page, "FooterText"));
            Assert.Equal(Visibility.Collapsed, Find<Button>(page, "LeftButton").Visibility);
        });
    }

    [Fact]
    public void The_cancelling_page_shows_a_disabled_cancel_and_the_passive_window_offers_only_cancel()
    {
        WpfHost.Run(() =>
        {
            SetupTheme.Apply(WpfHost.App, light: true);
            var page = new SetupPageView();

            page.Show(Progress(null, cancelling: true));
            Assert.False(Find<Button>(page, "LeftButton").IsEnabled);
            Assert.Equal("58%", Text(page, "PercentText"));

            var welcome = Start(null, "0.4.0");
            page.Show(welcome, passive: true);
            Assert.Equal(Visibility.Collapsed, Find<Button>(page, "PrimaryButton").Visibility);
            Assert.Equal(Visibility.Collapsed, Find<Button>(page, "LinkButton").Visibility);
            Assert.Equal("Cancel", Find<Button>(page, "LeftButton").Content);
        });
    }

    private static byte[] Render(SetupViewModel view, bool light, double dpi, out Size size)
    {
        byte[]? png = null;
        Size measured = default;
        WpfHost.Run(() =>
        {
            SetupTheme.Apply(WpfHost.App, light);
            var page = new SetupPageView();
            page.Show(view);
            page.Measure(new Size(820, double.PositiveInfinity));
            page.Arrange(new Rect(page.DesiredSize));
            page.UpdateLayout();
            measured = page.DesiredSize;

            var scale = dpi / 96.0;
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(measured.Width * scale), (int)Math.Ceiling(measured.Height * scale), dpi, dpi, PixelFormats.Pbgra32);
            bitmap.Render(page);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            png = stream.ToArray();
        });
        size = measured;
        return png!;
    }

    private static void WriteIfAsked(string name, bool light, double dpi, byte[] png)
    {
        var folder = Environment.GetEnvironmentVariable("SETUP_SHOTS_DIR");
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        Directory.CreateDirectory(folder);
        var suffix = (light ? string.Empty : "-dark") + (dpi > 96 ? "-150" : string.Empty);
        File.WriteAllBytes(Path.Combine(folder, $"setup-{name}{suffix}.png"), png);
    }

    private static T Find<T>(FrameworkElement root, string name)
        where T : FrameworkElement => (T)root.FindName(name);

    private static string Text(FrameworkElement root, string name) => Find<TextBlock>(root, name).Text;

    private static void Click(FrameworkElement root, string name) =>
        Find<Button>(root, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static IEnumerable<Button> LogicalButtons(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is Button button)
            {
                yield return button;
            }

            foreach (var inner in LogicalButtons(child))
            {
                yield return inner;
            }
        }
    }
}
