using System.Windows;
using System.Windows.Interop;
using OccipLab.Connector.Tray.Theming;
using Microsoft.Win32;

namespace OccipLab.Connector.Setup;

/// <summary>The setup's window: the page frame, wired to the flow. Every click is handed to <see cref="SetupFlow"/>; every change the flow reports is drawn again.</summary>
internal sealed partial class SetupWindow : Window
{
    private readonly SetupFlow _flow;
    private readonly SetupPageView _page = new();
    private readonly bool _passive;

    public SetupWindow(SetupFlow flow, bool passive)
    {
        InitializeComponent();
        _flow = flow;
        _passive = passive;
        Host.Children.Add(_page);

        _page.PrimaryClicked += () => _flow.PrimaryClicked(_page.FolderText);
        _page.SecondaryClicked += _flow.SecondaryClicked;
        _page.LinkClicked += _flow.LinkClicked;
        _page.LeftClicked += _flow.LeftClicked;
        _page.FixClicked += () => _ = _flow.StartServiceAsync(CancellationToken.None);
        _page.BrowseClicked += Browse;

        _flow.Changed += Redraw;
        _flow.CloseRequested += Close;
        Closing += OnClosing;
        SourceInitialized += (_, _) => DarkTitleBar.Set(this, !SetupTheme.SystemIsLight());
        SystemEvents.UserPreferenceChanged += OnSystemThemeChanged;
        Closed += (_, _) => SystemEvents.UserPreferenceChanged -= OnSystemThemeChanged;
        Redraw();
    }

    private void Redraw() => _page.Show(_flow.View, _passive);

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // The close button is a cancel while setup is applying, and setup ends only when the flow says so.
        if (!_flow.IsClosed)
        {
            e.Cancel = true;
            _flow.WindowClosing();
        }
    }

    private void Browse()
    {
        var dialog = new OpenFolderDialog { Title = _flow.View.FolderLabel, InitialDirectory = _flow.View.Folder };
        if (dialog.ShowDialog(this) == true)
        {
            _page.FolderText = dialog.FolderName;
        }
    }

    private void OnSystemThemeChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
        {
            Dispatcher.BeginInvoke(() =>
            {
                SetupTheme.Apply(Application.Current);
                DarkTitleBar.Set(this, !SetupTheme.SystemIsLight());
            });
        }
    }
}
