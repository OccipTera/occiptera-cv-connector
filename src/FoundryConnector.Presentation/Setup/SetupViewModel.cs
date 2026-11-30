namespace FoundryConnector.Presentation.Setup;

/// <summary>Which page of setup.exe the window shows.</summary>
public enum SetupPage
{
    Welcome,
    WelcomeUpdate,
    Options,
    Progress,
    Cancelling,
    Finished,
    Failed,
    Cancelled,
    Maintenance,
    Removed,
    NewerInstalled,
}

/// <summary>One row on the finished page: the check in words, whether it passed and the offered fix.</summary>
public sealed record CheckRow(string Text, bool Ok, string? Fix);

/// <summary>
/// The setup window's whole view of the bootstrapper: exactly what each page shows, mapped from
/// the bootstrapper's state. Pure, so every page is unit-tested without a desktop.
/// </summary>
public sealed class SetupViewModel
{
    private const string WelcomeTitle = "Install Foundry Connector";
    private const string WelcomeBody = "Foundry Connector lets this computer run your Foundry jobs on its NVIDIA GPU.";
    private const string WelcomePrimary = "Install";
    private const string WelcomeSecondary = "Options";

    private const string WelcomeUpdatePrimary = "Update";

    private const string OptionsTitle = "Install options";
    private const string OptionsBody = "Choose the folder Foundry Connector is installed into.";
    private const string OptionsPrimary = "OK";
    private const string OptionsSecondary = "Back";

    private const string ProgressInstallTitle = "Installing Foundry Connector";
    private const string ProgressUpdateTitle = "Updating Foundry Connector";
    private const string ProgressRepairTitle = "Repairing Foundry Connector";
    private const string ProgressUninstallTitle = "Removing Foundry Connector";
    private const string ProgressSecondary = "Cancel";
    private const string StepPreparing = "Preparing...";
    private const string StepInstalling = "Installing files...";
    private const string StepConfiguringService = "Installing the service...";
    private const string StepRemoving = "Removing Foundry Connector...";
    private const string StepFinishing = "Finishing...";

    private const string CancellingTitle = "Cancelling setup";
    private const string CancellingStep = "Cancelling...";

    private const string FinishedTitle = "Foundry Connector is installed";
    private const string FinishedBody = "One step left: pair this computer with your Foundry account, using the code shown in the web app under Settings › My machines.";
    private const string FinishedPrimary = "Pair this computer";

    private const string FailedTitle = "Setup could not finish";
    private const string FailedPrimary = "Retry";
    private const string FailedSecondaryOpenLog = "Open the log";

    private const string CancelledTitle = "Setup was cancelled";
    private const string CancelledBody = "Setup was cancelled. Nothing was changed.";
    private const string CancelledPrimary = "Close";

    private const string RemovedTitle = "Foundry Connector was removed";
    private const string RemovedBody = "Its logs are kept in C:\\ProgramData\\FoundryConnector\\logs.";
    private const string RemovedPrimary = "Close";

    private const string NewerInstalledTitle = "Foundry Connector is up to date";
    private const string NewerInstalledBody = "A newer version of the Foundry Connector is already installed.";
    private const string NewerInstalledPrimary = "Close";

    private const string MaintenanceTitle = "Foundry Connector is installed";
    private const string MaintenancePrimary = "Repair";
    private const string MaintenanceSecondary = "Uninstall";

    private const string CheckServiceOk = "Background service installed and running";
    private const string CheckServiceDown = "The background service is not running";
    private const string CheckServiceFix = "Start it";
    private const string CheckStartWithWindowsOk = "Starts with Windows; the tray icon shows what it is doing";
    private const string CheckStartWithWindowsDown = "Does not start with Windows";
    private const string CheckNoGpu = "No NVIDIA GPU found";

    private enum Operation
    {
        Install,
        Update,
        Repair,
        Uninstall,
    }

    private Operation? _operation;
    private string _thisVersion = string.Empty;
    private string? _installedVersion;

    public SetupPage Page { get; private set; }

    public string Title { get; private set; } = string.Empty;

    public string Body { get; private set; } = string.Empty;

    public string? PrimaryLabel { get; private set; }

    public string? SecondaryLabel { get; private set; }

    public bool CanCancel { get; private set; }

    public int Percent { get; private set; }

    public string StepText { get; private set; } = string.Empty;

    public string Folder { get; private set; } = string.Empty;

    public IReadOnlyList<CheckRow> CheckRows { get; private set; } = [];

    public string Footer { get; private set; } = string.Empty;

    public string? LogPath { get; private set; }

    public SetupViewModel()
    {
        Page = SetupPage.Welcome;
    }

    /// <summary>Resets the window to the page the bootstrapper's start state asks for.</summary>
    public void Start(SetupStart s)
    {
        _thisVersion = s.ThisVersion;
        _installedVersion = s.InstalledVersion;
        _operation = null;
        Reset();
        Folder = s.DefaultFolder;

        if (s.IsNewerInstalled)
        {
            ShowNewerInstalled();
        }
        else if (s.IsUninstallRequest)
        {
            ShowProgress(Operation.Uninstall, StepRemoving);
        }
        else if (s.IsRepairRequest)
        {
            ShowProgress(Operation.Repair, StepPreparing);
        }
        else if (s.InstalledVersion is null)
        {
            ShowWelcome();
        }
        else if (s.InstalledVersion == s.ThisVersion)
        {
            ShowMaintenance();
        }
        else
        {
            ShowWelcomeUpdate();
        }
    }

    /// <summary>The "Options" link on the welcome page.</summary>
    public void ShowOptions()
    {
        if (Page != SetupPage.Welcome)
        {
            return;
        }

        Reset();
        Page = SetupPage.Options;
        Title = OptionsTitle;
        Body = OptionsBody;
        PrimaryLabel = OptionsPrimary;
        SecondaryLabel = OptionsSecondary;
        CanCancel = true;
    }

    /// <summary>The OK on the options page: a non-blank folder (trimmed) is kept, a blank one is ignored; either way back to the welcome page.</summary>
    public void SetFolder(string folder)
    {
        if (Page != SetupPage.Options)
        {
            return;
        }

        var trimmed = folder.Trim();
        if (trimmed.Length > 0)
        {
            Folder = trimmed;
        }

        ShowWelcome();
    }

    /// <summary>The Back button on the options page: back to the welcome page, the folder unchanged.</summary>
    public void Back()
    {
        if (Page != SetupPage.Options)
        {
            return;
        }

        ShowWelcome();
    }

    /// <summary>Starts the install (or the update when a version is already installed).</summary>
    public void Install()
    {
        if (Page is not (SetupPage.Welcome or SetupPage.WelcomeUpdate or SetupPage.Options or SetupPage.Failed))
        {
            return;
        }

        ShowProgress(_installedVersion is null ? Operation.Install : Operation.Update, StepPreparing);
    }

    /// <summary>Repairs the installed version.</summary>
    public void Repair()
    {
        if (Page != SetupPage.Maintenance)
        {
            return;
        }

        ShowProgress(Operation.Repair, StepPreparing);
    }

    /// <summary>Removes the installed version.</summary>
    public void Uninstall()
    {
        if (Page != SetupPage.Maintenance)
        {
            return;
        }

        ShowProgress(Operation.Uninstall, StepRemoving);
    }

    /// <summary>One progress event from the bootstrapper.</summary>
    public void Progress(SetupProgress p)
    {
        Percent = Math.Clamp(p.Percent, 0, 100);
        if (Page == SetupPage.Cancelling)
        {
            return;
        }

        if (Page != SetupPage.Progress)
        {
            var title = _operation switch
            {
                Operation.Update => ProgressUpdateTitle,
                Operation.Repair => ProgressRepairTitle,
                Operation.Uninstall => ProgressUninstallTitle,
                _ => ProgressInstallTitle,
            };
            Reset();
            Page = SetupPage.Progress;
            Title = title;
            PrimaryLabel = null;
            SecondaryLabel = ProgressSecondary;
            CanCancel = true;
        }

        StepText = p.Step switch
        {
            SetupStep.Preparing => StepPreparing,
            SetupStep.Installing => StepInstalling,
            SetupStep.ConfiguringService => StepConfiguringService,
            SetupStep.Removing => StepRemoving,
            SetupStep.Finishing => StepFinishing,
            _ => throw new ArgumentOutOfRangeException(nameof(p), p.Step, "Unknown setup step."),
        };
    }

    /// <summary>The Cancel button: only on the progress page; anywhere else the window just closes.</summary>
    public void Cancel()
    {
        if (Page != SetupPage.Progress)
        {
            return;
        }

        var percent = Percent;
        Reset();
        Page = SetupPage.Cancelling;
        Title = CancellingTitle;
        PrimaryLabel = null;
        SecondaryLabel = null;
        CanCancel = false;
        Percent = percent;
        StepText = CancellingStep;
    }

    /// <summary>The bootstrapper's result: which final page to show.</summary>
    public void Done(SetupResult r)
    {
        if (r.Cancelled || r.ErrorCode == 1602)
        {
            ShowCancelled();
        }
        else if (r.ErrorCode == 1638)
        {
            ShowNewerInstalled();
        }
        else if (r.ErrorCode != 0)
        {
            ShowFailed(r);
        }
        else if (_operation == Operation.Uninstall)
        {
            ShowRemoved();
        }
        else
        {
            ShowFinished();
        }
    }

    /// <summary>The checks the tray reports after setup: the finished page's three rows.</summary>
    public void Checks(FinishChecks c)
    {
        if (Page != SetupPage.Finished)
        {
            return;
        }

        var rows = new List<CheckRow>
        {
            c.ServiceAnswers
                ? new CheckRow(CheckServiceOk, true, null)
                : new CheckRow(CheckServiceDown, false, CheckServiceFix),
            c.StartsWithWindows
                ? new CheckRow(CheckStartWithWindowsOk, true, null)
                : new CheckRow(CheckStartWithWindowsDown, false, null),
        };

        if (!string.IsNullOrWhiteSpace(c.GpuName))
        {
            rows.Add(string.IsNullOrWhiteSpace(c.DriverVersion)
                ? new CheckRow($"{c.GpuName} found", true, null)
                : new CheckRow($"{c.GpuName} found, driver {c.DriverVersion}", true, null));
        }
        else
        {
            rows.Add(new CheckRow(CheckNoGpu, false, null));
        }

        CheckRows = rows;
    }

    private void Reset()
    {
        Title = string.Empty;
        Body = string.Empty;
        PrimaryLabel = null;
        SecondaryLabel = null;
        CanCancel = false;
        Percent = 0;
        StepText = string.Empty;
        CheckRows = [];
        LogPath = null;
    }

    private void ShowWelcome()
    {
        Reset();
        Page = SetupPage.Welcome;
        Title = WelcomeTitle;
        Body = WelcomeBody;
        PrimaryLabel = WelcomePrimary;
        SecondaryLabel = WelcomeSecondary;
        CanCancel = true;
        Footer = $"Version {_thisVersion}";
    }

    private void ShowWelcomeUpdate()
    {
        Reset();
        Page = SetupPage.WelcomeUpdate;
        Title = $"Update Foundry Connector to {_thisVersion}";
        Body = $"Version {_installedVersion} is installed. Setup replaces it and keeps your pairing.";
        PrimaryLabel = "Update";
        SecondaryLabel = null;
        CanCancel = true;
        Footer = $"Version {_thisVersion}";
    }

    private void ShowMaintenance()
    {
        Reset();
        Page = SetupPage.Maintenance;
        Title = MaintenanceTitle;
        Body = $"Version {_thisVersion} is installed. Repair it or remove it from this computer.";
        PrimaryLabel = MaintenancePrimary;
        SecondaryLabel = MaintenanceSecondary;
        CanCancel = true;
        Footer = $"Version {_thisVersion}";
    }

    private void ShowProgress(Operation operation, string stepText)
    {
        _operation = operation;
        Reset();
        Page = SetupPage.Progress;
        Title = operation switch
        {
            Operation.Update => ProgressUpdateTitle,
            Operation.Repair => ProgressRepairTitle,
            Operation.Uninstall => ProgressUninstallTitle,
            _ => ProgressInstallTitle,
        };
        PrimaryLabel = null;
        SecondaryLabel = ProgressSecondary;
        CanCancel = true;
        StepText = stepText;
        Footer = $"Version {_thisVersion}";
    }

    private void ShowFailed(SetupResult r)
    {
        Reset();
        Page = SetupPage.Failed;
        Title = FailedTitle;
        Body = $"Setup could not finish (error {r.ErrorCode.ToString(System.Globalization.CultureInfo.InvariantCulture)}). Open the log for details.";
        PrimaryLabel = FailedPrimary;
        SecondaryLabel = string.IsNullOrWhiteSpace(r.LogPath) ? null : FailedSecondaryOpenLog;
        CanCancel = false;
        LogPath = r.LogPath;
        Footer = $"Version {_thisVersion}";
    }

    private void ShowCancelled()
    {
        Reset();
        Page = SetupPage.Cancelled;
        Title = CancelledTitle;
        Body = CancelledBody;
        PrimaryLabel = CancelledPrimary;
        CanCancel = false;
        Footer = $"Version {_thisVersion}";
    }

    private void ShowRemoved()
    {
        Reset();
        Page = SetupPage.Removed;
        Title = RemovedTitle;
        Body = RemovedBody;
        PrimaryLabel = RemovedPrimary;
        CanCancel = false;
        Footer = $"Version {_thisVersion}";
    }

    private void ShowFinished()
    {
        Reset();
        Page = SetupPage.Finished;
        Title = FinishedTitle;
        Body = FinishedBody;
        PrimaryLabel = FinishedPrimary;
        CanCancel = false;
        Percent = 100;
        Footer = $"Version {_thisVersion}";
    }

    private void ShowNewerInstalled()
    {
        Reset();
        Page = SetupPage.NewerInstalled;
        Title = NewerInstalledTitle;
        Body = NewerInstalledBody;
        PrimaryLabel = NewerInstalledPrimary;
        CanCancel = false;
        Footer = $"Version {_thisVersion}";
    }
}
