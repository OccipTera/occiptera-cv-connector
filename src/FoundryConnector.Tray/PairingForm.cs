using System.Diagnostics;
using System.Windows.Forms;
using FoundryConnector.Ipc;

namespace FoundryConnector.Tray;

/// <summary>
/// The first-run pairing window (04 section 2a, the mock-up's Pairing window). Thin: the words and the decisions are in
/// <see cref="PairingViewModel"/>; this form only lays out the controls and moves the mouse's work to the pipe. Every control has
/// a label, everything is keyboard reachable, and the layout uses autosize and anchors so it holds at 150% and 200% scaling.
/// </summary>
public sealed class PairingForm : Form
{
    private readonly TrayController _controller;
    private readonly string? _webUrl;
    private readonly Label _heading = new();
    private readonly Label _gpuLabel = new();
    private readonly Label _codeLabel = new();
    private readonly TextBox _codeBox = new();
    private readonly Label _codeError = new();
    private readonly Label _machineLabel = new();
    private readonly TextBox _machineBox = new();
    private readonly Label _problemText = new();
    private readonly LinkLabel _problemLink = new();
    private readonly Panel _problemPanel = new();
    private readonly Label _pairedGpu = new();
    private readonly Label _pairedNote = new();
    private readonly Panel _pairedPanel = new();
    private readonly Label _statusLabel = new();
    private readonly Button _primary = new();
    private readonly Button _secondary = new();

    private string _machineName;
    private IReadOnlyList<GpuStatus> _gpus = [];
    private bool _paired;

    public PairingForm(TrayController controller, string? webUrl = null)
    {
        _controller = controller;
        _webUrl = webUrl;
        _machineName = Environment.MachineName;
        Text = TrayStatusViewModel.AppTitle;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = false;
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(520, 440);

        _heading.AutoSize = true;
        _heading.Font = new Font(Font.FontFamily, 14f, FontStyle.Bold);

        _gpuLabel.AutoSize = true;
        _gpuLabel.ForeColor = Color.FromArgb(47, 59, 176);
        _gpuLabel.Margin = new Padding(0, 8, 0, 0);

        _codeLabel.Text = "Pairing code";
        _codeLabel.AutoSize = true;
        _codeLabel.Font = new Font(Font, FontStyle.Bold);
        _codeLabel.Margin = new Padding(0, 14, 0, 4);

        _codeBox.Font = new Font("Consolas", 14f);
        _codeBox.MaxLength = 12;
        _codeBox.PlaceholderText = "K7QM-2XRT";
        _codeBox.AccessibleName = "Pairing code";
        _codeBox.TextChanged += (_, _) => RenderEnter();

        _codeError.AutoSize = true;
        _codeError.ForeColor = Color.FromArgb(153, 27, 27);
        _codeError.Margin = new Padding(0, 4, 0, 0);

        _machineLabel.Text = "Machine name";
        _machineLabel.AutoSize = true;
        _machineLabel.Font = new Font(Font, FontStyle.Bold);
        _machineLabel.Margin = new Padding(0, 14, 0, 4);

        _machineBox.Text = _machineName;
        _machineBox.MaxLength = 60;
        _machineBox.AccessibleName = "Machine name";
        _machineBox.TextChanged += (_, _) => RenderEnter();

        _problemPanel.Padding = new Padding(14, 10, 14, 10);
        _problemPanel.BackColor = Color.FromArgb(254, 243, 199);
        _problemPanel.AutoSize = true;
        _problemPanel.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _problemPanel.Margin = new Padding(0, 14, 0, 0);
        _problemText.AutoSize = false;
        _problemText.Dock = DockStyle.Fill;
        _problemText.ForeColor = Color.FromArgb(120, 53, 15);
        _problemLink.AutoSize = true;
        _problemLink.LinkBehavior = LinkBehavior.HoverUnderline;
        _problemLink.Margin = new Padding(0, 6, 0, 0);
        _problemLink.LinkClicked += (_, _) =>
        {
            if (_problemLink.Tag is string url && url.Length > 0)
            {
                SafeLaunch.OpenAddress(url);
            }
        };
        _problemPanel.Controls.Add(_problemText);
        _problemPanel.Controls.Add(_problemLink);

        _pairedGpu.AutoSize = true;
        _pairedNote.AutoSize = true;
        _pairedNote.ForeColor = Color.FromArgb(75, 85, 99);
        _pairedNote.Margin = new Padding(0, 8, 0, 0);
        _pairedPanel.AutoSize = true;
        _pairedPanel.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _pairedPanel.Margin = new Padding(0, 14, 0, 0);
        _pairedPanel.Controls.Add(_pairedGpu);
        _pairedPanel.Controls.Add(_pairedNote);

        _statusLabel.AutoSize = true;
        _statusLabel.ForeColor = Color.FromArgb(75, 85, 99);
        _statusLabel.Margin = new Padding(0, 14, 0, 0);

        _primary.Text = "Pair";
        _primary.Font = new Font(Font, FontStyle.Bold);
        _primary.Size = new Size(120, 40);
        _primary.Click += async (_, _) => await OnPrimaryAsync();

        _secondary.Text = "Cancel";
        _secondary.Size = new Size(120, 40);
        _secondary.Click += (_, _) => Close();

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            AutoScroll = true,
            Padding = new Padding(24, 20, 24, 8),
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.Controls.Add(_heading, 0, 0);
        body.Controls.Add(_gpuLabel, 0, 1);
        body.Controls.Add(_codeLabel, 0, 2);
        body.Controls.Add(_codeBox, 0, 3);
        body.Controls.Add(_codeError, 0, 4);
        body.Controls.Add(_machineLabel, 0, 5);
        body.Controls.Add(_machineBox, 0, 6);
        body.Controls.Add(_problemPanel, 0, 7);
        body.Controls.Add(_pairedPanel, 0, 8);
        body.Controls.Add(_statusLabel, 0, 9);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(20, 12, 20, 14),
        };
        buttons.Controls.Add(_primary);
        buttons.Controls.Add(_secondary);

        Controls.Add(body);
        Controls.Add(buttons);
        AcceptButton = _primary;
        CancelButton = _secondary;

        Shown += async (_, _) =>
        {
            try
            {
                _gpus = (await _controller.GetStatusAsync(CancellationToken.None)).Gpus;
            }
            catch
            {
                // No service: the window still opens; the pairing will say the service is not running.
            }

            RenderEnter();
        };
    }

    private void RenderEnter()
    {
        var machine = _machineBox.Text.Trim();
        _machineName = machine.Length == 0 ? Environment.MachineName : machine;
        var view = PairingViewModel.Enter(_machineName, _codeBox.Text, _gpus);
        _heading.Text = view.Heading;
        _gpuLabel.Text = view.GpuLine ?? string.Empty;
        _gpuLabel.Visible = view.GpuLine is not null;
        _codeError.Text = string.Empty;
        _problemPanel.Visible = false;
        _pairedPanel.Visible = false;
        _statusLabel.Text = string.Empty;
        _primary.Text = view.PrimaryButtonText;
        _primary.Enabled = view.PrimaryEnabled;
        _secondary.Text = view.SecondaryButtonText;
    }

    private async Task OnPrimaryAsync()
    {
        if (_paired)
        {
            OpenFoundry();
            return;
        }

        var code = PairingCode.Normalize(_codeBox.Text);
        if (code is null)
        {
            _codeError.Text = "The pairing code is 8 characters, the dash optional.";
            return;
        }

        _problemPanel.Visible = false;
        _pairedPanel.Visible = false;
        _heading.Text = "Pairing…";
        _statusLabel.Text = $"Connecting {_machineName} to your account";
        _primary.Enabled = false;
        _secondary.Enabled = false;
        try
        {
            var outcome = await _controller.PairAsync(code, _machineName, CancellationToken.None);
            if (outcome.Ok)
            {
                _paired = true;
                var view = PairingViewModel.Paired(outcome.AccountName ?? _machineName, _gpus);
                _heading.Text = view.Heading;
                _pairedGpu.Text = view.GpuLine ?? "No GPU found.";
                _pairedNote.Text =
                    "You can close this window: the connector keeps running, and its icon is by the clock.";
                _pairedPanel.Visible = true;
                _primary.Text = "Open Foundry";
                _secondary.Text = "Close";
            }
            else
            {
                ShowProblem(outcome.Message ?? PairingViewModel.Problems.WrongOrExpiredCode, null, code);
            }
        }
        catch (ServiceNotRunningException)
        {
            ShowProblem(PairingViewModel.Problems.ServiceNotRunning, null, code);
        }
        catch (PipeCallFailedException ex)
        {
            ShowProblem(ex.Message, null, code);
        }
        finally
        {
            _primary.Enabled = true;
            _secondary.Enabled = true;
        }
    }

    private void ShowProblem(string message, string? link, string code)
    {
        _heading.Text = "Pairing did not work";
        _problemText.Text = message;
        _problemPanel.Visible = true;
        _pairedPanel.Visible = false;
        if (link is not null)
        {
            _problemLink.Text = link;
            _problemLink.Visible = true;
            _problemLink.Tag = null; // a fix in words, not a link the tray invented
        }
        else
        {
            _problemLink.Visible = false;
        }

        _codeBox.Text = code;
        _primary.Text = "Try again";
        _secondary.Text = "Cancel";
        _codeBox.Focus();
    }

    private void OpenFoundry()
    {
        if ((_controller.WebUrl ?? _webUrl) is { Length: > 0 } openAddress)
        {
            SafeLaunch.OpenAddress(openAddress);
        }
    }
}
