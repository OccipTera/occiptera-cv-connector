using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Tray.Controls;
using OccipLab.Connector.Tray.Theming;

namespace OccipLab.Connector.Tray.Windows;

/// <summary>
/// The pairing dialog (04 section 2a, <c>pair-dialog-*.png</c>). Thin: the words and the decisions are in <see cref="PairingViewModel"/>; this window
/// lays out the controls and takes the work to the pipe. Every control has a name, everything is reachable with the keyboard, and the layout is made of
/// sizes in device-independent pixels with wrapping text, so it holds at 150% and 200%.
/// </summary>
public partial class PairingWindow : Window
{
    private readonly TrayController _controller;
    private readonly string? _webUrl;
    private readonly Action? _runChecks;
    private string _machineName = Environment.MachineName;
    private IReadOnlyList<GpuStatus> _gpus = [];
    private bool _paired;
    private bool _busy;

    public PairingWindow(TrayController controller, ThemeService theme, string? webUrl = null, Action? runChecks = null)
    {
        _controller = controller;
        _webUrl = webUrl;
        _runChecks = runChecks;
        InitializeComponent();
        theme.Attach(this);

        MachineBox.Text = _machineName;
        CodeBox.TextChanged += (_, _) => OnEdited();
        MachineBox.TextChanged += (_, _) => OnEdited();
        PrimaryButton.Click += async (_, _) =>
        {
            try
            {
                await OnPrimaryAsync();
            }
            catch (Exception ex)
            {
                // Whatever else goes wrong here is logged and shown in the window; it must not reach the dispatcher and end the tray.
                ReportUnexpected(ex);
            }
        };
        SecondaryButton.Click += (_, _) => Close();
        ChecksLink.Visibility = runChecks is null ? Visibility.Collapsed : Visibility.Visible;
        ChecksLink.Click += (_, _) => _runChecks?.Invoke();

        RenderEnter();
        Loaded += async (_, _) =>
        {
            try
            {
                _gpus = (await _controller.GetStatusAsync(CancellationToken.None)).Gpus;
            }
            catch (Exception ex) when (ex is ServiceNotRunningException or PipeCallFailedException)
            {
                // No service: the window still opens; the pairing will say the service is not running.
            }
            catch (Exception ex)
            {
                TrayLog.Default.Write("The pairing window could not read the GPUs", ex);
            }

            RenderEnter();
            CodeBox.Focus();
        };
    }

    /// <summary>Whether the pairing finished successfully.</summary>
    public bool IsPaired => _paired;

    private void OnEdited()
    {
        if (!_busy && !_paired)
        {
            RenderEnter();
        }
    }

    private void RenderEnter()
    {
        var machine = MachineBox.Text.Trim();
        _machineName = machine.Length == 0 ? Environment.MachineName : machine;
        var view = PairingViewModel.Enter(_machineName, CodeBox.Text, _gpus);

        HeadingText.Text = view.Heading;
        ShowForm();
        GpuText.Text = view.GpuLine ?? string.Empty;
        GpuChip.Visibility = view.GpuLine is null ? Visibility.Collapsed : Visibility.Visible;
        ProblemBand.Visibility = Visibility.Collapsed;
        ShowCodeError(null);
        SetControlsEnabled(true);
        SetButtons(view.PrimaryButtonText, view.SecondaryButtonText, view.PrimaryEnabled, spinner: false, glyph: null);
    }

    private async Task OnPrimaryAsync()
    {
        if (_paired)
        {
            if ((_controller.WebUrl ?? _webUrl) is { Length: > 0 } address)
            {
                SafeLaunch.OpenAddress(address);
            }

            return;
        }

        var code = PairingCode.Normalize(CodeBox.Text);
        if (code is null)
        {
            ShowCodeError("The pairing code is 8 characters, the dash optional.");
            return;
        }

        _busy = true;
        var pairing = PairingViewModel.Pairing(_machineName);
        HeadingText.Text = "Pair this computer";
        ProblemBand.Visibility = Visibility.Collapsed;
        ShowCodeError(null);
        SetControlsEnabled(false);
        SetButtons("Pairing…", pairing.SecondaryButtonText, false, spinner: true, glyph: null);
        SecondaryButton.IsEnabled = false;
        try
        {
            var outcome = await _controller.PairAsync(code, _machineName, CancellationToken.None);
            if (outcome.Ok)
            {
                ShowPaired(outcome.AccountName ?? _machineName);
            }
            else
            {
                ShowProblem(outcome.Message ?? PairingViewModel.Problems.WrongOrExpiredCode, code);
            }
        }
        catch (ServiceNotRunningException)
        {
            ShowProblem(PairingViewModel.Problems.ServiceNotRunning, code);
        }
        catch (PipeCallFailedException ex)
        {
            ShowProblem(ex.Message, code);
        }
        catch (Exception ex)
        {
            TrayLog.Default.Write("Pairing failed unexpectedly", ex);
            ShowProblem(UnexpectedProblem, code);
        }
        finally
        {
            _busy = false;
            SecondaryButton.IsEnabled = true;
        }
    }

    private static string UnexpectedProblem => $"Something went wrong. Details are in {TrayLog.Default.FilePath}.";

    private void ReportUnexpected(Exception ex)
    {
        TrayLog.Default.Write("The pairing window failed", ex);
        ProblemText.Text = UnexpectedProblem;
        ProblemBand.Visibility = Visibility.Visible;
        SetControlsEnabled(true);
        PrimaryButton.IsEnabled = true;
        SecondaryButton.IsEnabled = true;
    }

    private void ShowPaired(string pairedAs)
    {
        _paired = true;
        var view = PairingViewModel.Paired(pairedAs, _gpus);
        FormPanel.Visibility = Visibility.Collapsed;
        PairedPanel.Visibility = Visibility.Visible;
        HeadingText.Visibility = Visibility.Collapsed;
        PairedHeading.Text = view.Heading;
        ChecksLink.Visibility = Visibility.Hidden;
        SetButtons(view.PrimaryButtonText, view.SecondaryButtonText, true, spinner: false, glyph: "ext");
        PrimaryButton.Focus();
    }

    private void ShowProblem(string message, string code)
    {
        var view = PairingViewModel.Problem(_machineName, code, message);
        HeadingText.Text = "Pair this computer";
        SetControlsEnabled(true);
        if (IsCodeProblem(message))
        {
            ShowCodeError(message);
        }
        else
        {
            ProblemText.Text = message;
            ProblemBand.Visibility = Visibility.Visible;
        }

        CodeBox.Text = $"{code[..4]}-{code[4..]}";
        SetButtons(view.PrimaryButtonText, view.SecondaryButtonText, view.PrimaryEnabled, spinner: false, glyph: null);
        CodeBox.Focus();
        CodeBox.SelectAll();
    }

    // The service names a wrong or expired code in one sentence; the problems of the machine (no GPU, an old driver, no server, no service) are not about the code.
    private static bool IsCodeProblem(string message) =>
        message != PairingViewModel.Problems.NoGpu && message != PairingViewModel.Problems.DriverTooOld
        && message != PairingViewModel.Problems.ServerUnreachable && message != UnexpectedProblem && message != PairingViewModel.Problems.ServiceNotRunning;

    private void ShowForm()
    {
        FormPanel.Visibility = Visibility.Visible;
        PairedPanel.Visibility = Visibility.Collapsed;
        HeadingText.Visibility = Visibility.Visible;
    }

    private void ShowCodeError(string? message)
    {
        CodeError.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        CodeErrorText.Text = message ?? string.Empty;
        Visuals.SetHasError(CodeBox, message is not null);
        System.Windows.Automation.AutomationProperties.SetHelpText(CodeBox, message ?? string.Empty);
    }

    private void SetControlsEnabled(bool enabled)
    {
        CodeBox.IsEnabled = enabled;
        MachineBox.IsEnabled = enabled;
    }

    private void SetButtons(string primary, string secondary, bool primaryEnabled, bool spinner, string? glyph)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        if (spinner)
        {
            var wheel = new Glyph("loader", 14) { RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform() };
            wheel.Margin = new Thickness(0, 0, 6, 0);
            if (System.Windows.SystemParameters.ClientAreaAnimation)
            {
                wheel.RenderTransform.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever });
            }

            content.Children.Add(wheel);
        }
        else if (glyph is not null)
        {
            content.Children.Add(new Glyph(glyph, 14) { Margin = new Thickness(0, 0, 6, 0) });
        }

        content.Children.Add(new TextBlock { Text = primary, VerticalAlignment = VerticalAlignment.Center });
        PrimaryButton.Content = content;
        System.Windows.Automation.AutomationProperties.SetName(PrimaryButton, primary);
        PrimaryButton.IsEnabled = primaryEnabled;
        SecondaryButton.Content = secondary;
    }
}
