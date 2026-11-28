using System.Windows.Forms;
using FoundryConnector.Ipc;

namespace FoundryConnector.Tray;

/// <summary>
/// The checks window (04 section 2a, the mock-up's Checks window): each check with its result, and its fix in words when it
/// failed. Thin: the words are in <see cref="ChecksViewModel"/>.
/// </summary>
public sealed class ChecksForm : Form
{
    public ChecksForm(string machineName, string connectorVersion, IReadOnlyList<CheckResult> checks)
    {
        var view = new ChecksViewModel(machineName, connectorVersion, checks);
        Text = $"{TrayStatusViewModel.AppTitle}: checks";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = false;
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(540, 480);

        var heading = new Label
        {
            AutoSize = true,
            Text = view.Heading,
            Font = new Font(Font.FontFamily, 13f, FontStyle.Bold),
        };
        var machine = new Label
        {
            AutoSize = true,
            Text = view.MachineLine,
            ForeColor = Color.FromArgb(75, 85, 99),
            Margin = new Padding(0, 4, 0, 12),
        };

        var rows = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(0, 0, 8, 0),
        };
        foreach (var row in view.Rows)
        {
            var panel = new Panel
            {
                Width = 480,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(0, 8, 0, 8),
                BackColor = row.Passed ? SystemColors.Control : Color.FromArgb(255, 251, 235),
            };
            var name = new Label
            {
                AutoSize = true,
                Text = (row.Passed ? "Passed: " : "Needs action: ") + row.Name,
                Font = new Font(Font, FontStyle.Bold),
                ForeColor = row.Passed ? SystemColors.ControlText : Color.FromArgb(180, 83, 9),
            };
            panel.Controls.Add(name);
            if (row.Fix is not null && row.Fix.Length > 0)
            {
                var fix = new Label
                {
                    AutoSize = true,
                    Text = row.Fix,
                    ForeColor = Color.FromArgb(75, 85, 99),
                    Margin = new Padding(0, 4, 0, 0),
                };
                panel.Controls.Add(fix);
            }

            rows.Controls.Add(panel);
        }

        var close = new Button
        {
            Text = "Close",
            Size = new Size(120, 40),
        };
        close.Click += (_, _) => Close();

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(20, 12, 20, 14),
        };
        buttons.Controls.Add(close);

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            Padding = new Padding(24, 20, 24, 8),
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        body.Controls.Add(heading, 0, 0);
        body.Controls.Add(machine, 0, 1);
        body.Controls.Add(rows, 0, 2);

        Controls.Add(body);
        Controls.Add(buttons);
        AcceptButton = close;
        CancelButton = close;
    }
}
