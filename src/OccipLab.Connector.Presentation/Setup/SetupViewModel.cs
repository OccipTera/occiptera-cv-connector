namespace OccipLab.Connector.Presentation.Setup;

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
    FilesInUse,
}

/// <summary>What setup is doing to the machine: the bootstrapper plans the matching action.</summary>
public enum SetupOperation
{
    Install,
    Update,
    Repair,
    Uninstall,
}

/// <summary>One row on the finished page: the check in words, whether it passed and the offered fix.</summary>
public sealed record CheckRow(string Text, bool Ok, string? Fix);

/// <summary>
/// The setup window's whole view of the bootstrapper: exactly what each page shows, mapped from
/// the bootstrapper's state. Pure, so every page is unit-tested without a desktop.
/// </summary>
public sealed class SetupViewModel
{
    // Every word below is the approved mock's (docs/design/25-connector-window/mocks/setup-pages.html and installer-finish.html).
    private const string WelcomeTitle = "Install OccipLab Connector";
    private const string WelcomeBody = "Runs your OccipLab GPU jobs on this computer, in the background.";
    private const string WelcomePrimary = "Install";
    private const string WelcomeLink = "Options";

    private const string UpdatePrimary = "Update";

    private const string OptionsTitle = "Options";
    private const string OptionsFolderLabel = "Install folder";
    private const string OptionsBrowse = "Browse";
    private const string OptionsPrimary = "OK";
    private const string OptionsFolderProblem = @"Choose a folder inside Program Files, for example C:\Program Files\OccipLab Connector.";

    private const string ProgressInstallTitle = "Installing OccipLab Connector";
    private const string ProgressUpdateTitle = "Updating OccipLab Connector";
    private const string ProgressRepairTitle = "Repairing OccipLab Connector";
    private const string ProgressUninstallTitle = "Removing OccipLab Connector";
    private const string StepPreparing = "Preparing...";
    private const string StepInstalling = "Installing files...";
    private const string StepConfiguringService = "Installing the service...";
    private const string StepRemoving = "Removing OccipLab Connector...";
    private const string StepFinishing = "Finishing...";

    private const string CancellingTitle = "Cancelling setup";
    private const string CancellingStep = "Undoing what was done so far...";

    private const string FinishedTitle = "OccipLab Connector is installed";
    private const string FinishedBody = "One step left: pair this computer with your OccipLab account, using the code shown in the web app under Settings › My machines.";
    private const string FinishedPrimary = "Pair this computer";

    private const string FailedTitle = "Setup failed";
    private const string FailedNote = "The log has the details. You can try again.";
    private const string FailedPrimary = "Retry";
    private const string FailedLink = "Open the log";

    private const string CancelledTitle = "Setup was cancelled";
    private const string CancelledBody = "Nothing was changed.";

    private const string RemovedTitle = "OccipLab Connector was removed";
    private const string RemovedBody = @"Its logs are kept in C:\ProgramData\OccipLabConnector\logs.";

    private const string NewerInstalledTitle = "A newer version of the OccipLab Connector is already installed.";

    private const string MaintenanceTitle = "OccipLab Connector";
    private const string MaintenanceNote = "Repair puts back any missing files. Uninstall removes the connector from this computer.";
    private const string MaintenancePrimary = "Repair";
    private const string MaintenanceSecondary = "Uninstall";

    private const string FilesInUseTitle = "OccipLab Connector is open";
    private const string FilesInUseBody = "OccipLab Connector is open. Setup will close it and start it again.";
    private const string FilesInUsePrimary = "Continue";

    private const string CancelLabel = "Cancel";
    private const string BackLabel = "Back";
    private const string CloseLabel = "Close";

    private const string CheckServiceOk = "Background service installed and running";
    private const string CheckServiceDown = "The background service is not running";
    private const string CheckServiceFix = "Start it";
    private const string CheckStartWithWindowsOk = "Starts with Windows; the tray icon shows what it is doing";
    private const string CheckStartWithWindowsDown = "Does not start with Windows";
    private const string CheckNoGpu = "No NVIDIA GPU found";


    private SetupOperation? _operation;
    private string _thisVersion = string.Empty;
    private string? _installedVersion;
    private string _stepBeforeFilesInUse = string.Empty;

    public SetupPage Page { get; private set; }

    public string Title { get; private set; } = string.Empty;

    /// <summary>The page's first paragraph.</summary>
    public string Body { get; private set; } = string.Empty;

    /// <summary>The smaller second paragraph some pages have (failed, maintenance); empty when there is none.</summary>
    public string Note { get; private set; } = string.Empty;

    /// <summary>The button at the bottom left: Cancel, Back or Close; null when the page shows its version there instead.</summary>
    public string? LeftLabel { get; private set; }

    /// <summary>The link before the buttons on the right: Options, or Open the log.</summary>
    public string? LinkLabel { get; private set; }

    /// <summary>The outlined button before the primary one (Uninstall on the maintenance page).</summary>
    public string? SecondaryLabel { get; private set; }

    /// <summary>The filled button on the right.</summary>
    public string? PrimaryLabel { get; private set; }

    /// <summary>True when the bottom-left Cancel button can be pressed (it is shown disabled while setup is already cancelling).</summary>
    public bool CanCancel { get; private set; }

    public int Percent { get; private set; }

    /// <summary>The percent as the page writes it ("58%").</summary>
    public string PercentText => Percent.ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";

    public string StepText { get; private set; } = string.Empty;

    public string Folder { get; private set; } = string.Empty;

    /// <summary>The options page's field label and button.</summary>
    public string FolderLabel { get; private set; } = string.Empty;

    public string BrowseLabel { get; private set; } = string.Empty;

    public IReadOnlyList<CheckRow> CheckRows { get; private set; } = [];

    public string Footer { get; private set; } = string.Empty;

    public string? LogPath { get; private set; }

    /// <summary>What setup is doing or last did to the machine; the bootstrapper plans the matching action. Null before any is chosen.</summary>
    public SetupOperation? Operation => _operation;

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
            ShowProgress(SetupOperation.Uninstall, StepRemoving);
        }
        else if (s.IsRepairRequest)
        {
            ShowProgress(SetupOperation.Repair, StepPreparing);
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
        FolderLabel = OptionsFolderLabel;
        BrowseLabel = OptionsBrowse;
        LeftLabel = BackLabel;
        PrimaryLabel = OptionsPrimary;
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

    /// <summary>The folder typed on the options page cannot be used: the page stays and says what a folder must look like.</summary>
    public void ShowFolderProblem()
    {
        if (Page != SetupPage.Options)
        {
            return;
        }

        Note = OptionsFolderProblem;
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
        if (Page is not (SetupPage.Welcome or SetupPage.WelcomeUpdate or SetupPage.Options))
        {
            return;
        }

        ShowProgress(_installedVersion is null ? SetupOperation.Install : SetupOperation.Update, StepPreparing);
    }

    /// <summary>The Retry button of the failed page: the same operation again.</summary>
    public void Retry()
    {
        if (Page != SetupPage.Failed || _operation is not { } operation)
        {
            return;
        }

        ShowProgress(operation, operation == SetupOperation.Uninstall ? StepRemoving : StepPreparing);
    }

    /// <summary>Repairs the installed version.</summary>
    public void Repair()
    {
        if (Page != SetupPage.Maintenance)
        {
            return;
        }

        ShowProgress(SetupOperation.Repair, StepPreparing);
    }

    /// <summary>Removes the installed version.</summary>
    public void Uninstall()
    {
        if (Page != SetupPage.Maintenance)
        {
            return;
        }

        ShowProgress(SetupOperation.Uninstall, StepRemoving);
    }

    /// <summary>One progress event from the bootstrapper.</summary>
    public void Progress(SetupProgress p)
    {
        var percent = Math.Clamp(p.Percent, 0, 100);
        if (Page is SetupPage.Cancelling or SetupPage.FilesInUse)
        {
            Percent = percent;
            return;
        }

        if (Page != SetupPage.Progress)
        {
            ShowProgress(_operation ?? SetupOperation.Install, StepPreparing);
        }

        Percent = percent;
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

    /// <summary>
    /// Restart Manager found OccipLab Connector running while setup applies: the page says setup closes it and starts it again. Only on the progress page;
    /// the bootstrapper answers the engine when the person presses Continue (<see cref="ContinueAfterFilesInUse"/>) or Cancel (<see cref="Cancel"/>).
    /// </summary>
    public void FilesInUse()
    {
        if (Page != SetupPage.Progress)
        {
            return;
        }

        var percent = Percent;
        _stepBeforeFilesInUse = StepText;
        Reset();
        Page = SetupPage.FilesInUse;
        Title = FilesInUseTitle;
        Body = FilesInUseBody;
        LeftLabel = CancelLabel;
        CanCancel = true;
        PrimaryLabel = FilesInUsePrimary;
        Percent = percent;
    }

    /// <summary>The Continue button of the files-in-use page: back to the progress page where it was.</summary>
    public void ContinueAfterFilesInUse()
    {
        if (Page != SetupPage.FilesInUse)
        {
            return;
        }

        var percent = Percent;
        ShowProgress(_operation ?? SetupOperation.Install, string.IsNullOrEmpty(_stepBeforeFilesInUse) ? StepPreparing : _stepBeforeFilesInUse);
        Percent = percent;
    }

    /// <summary>The Cancel button: on the progress page and the files-in-use page; anywhere else the window just closes.</summary>
    public void Cancel()
    {
        if (Page is not (SetupPage.Progress or SetupPage.FilesInUse))
        {
            return;
        }

        var percent = Percent;
        Reset();
        Page = SetupPage.Cancelling;
        Title = CancellingTitle;
        LeftLabel = CancelLabel;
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
        else if (_operation == SetupOperation.Uninstall)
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
        Note = string.Empty;
        LeftLabel = null;
        LinkLabel = null;
        SecondaryLabel = null;
        PrimaryLabel = null;
        CanCancel = false;
        Percent = 0;
        StepText = string.Empty;
        FolderLabel = string.Empty;
        BrowseLabel = string.Empty;
        CheckRows = [];
        LogPath = null;
        Footer = $"Version {_thisVersion}";
    }

    private void ShowWelcome()
    {
        Reset();
        Page = SetupPage.Welcome;
        Title = WelcomeTitle;
        Body = WelcomeBody;
        LeftLabel = CancelLabel;
        CanCancel = true;
        LinkLabel = WelcomeLink;
        PrimaryLabel = WelcomePrimary;
    }

    private void ShowWelcomeUpdate()
    {
        Reset();
        Page = SetupPage.WelcomeUpdate;
        Title = $"Update OccipLab Connector to {_thisVersion}";
        Body = $"Version {_installedVersion} is installed. Your settings and your pairing are kept.";
        LeftLabel = CancelLabel;
        CanCancel = true;
        PrimaryLabel = UpdatePrimary;
    }

    private void ShowMaintenance()
    {
        Reset();
        Page = SetupPage.Maintenance;
        Title = MaintenanceTitle;
        Body = $"Version {_thisVersion} is installed.";
        Note = MaintenanceNote;
        LeftLabel = CloseLabel;
        SecondaryLabel = MaintenanceSecondary;
        PrimaryLabel = MaintenancePrimary;
    }

    private void ShowProgress(SetupOperation operation, string stepText)
    {
        _operation = operation;
        Reset();
        Page = SetupPage.Progress;
        Title = operation switch
        {
            SetupOperation.Update => ProgressUpdateTitle,
            SetupOperation.Repair => ProgressRepairTitle,
            SetupOperation.Uninstall => ProgressUninstallTitle,
            _ => ProgressInstallTitle,
        };
        LeftLabel = CancelLabel;
        CanCancel = true;
        StepText = stepText;
    }

    private void ShowFailed(SetupResult r)
    {
        Reset();
        Page = SetupPage.Failed;
        Title = FailedTitle;
        Body = $"Setup could not finish (error {r.ErrorCode.ToString(System.Globalization.CultureInfo.InvariantCulture)}).";
        Note = FailedNote;
        LeftLabel = CloseLabel;
        LinkLabel = string.IsNullOrWhiteSpace(r.LogPath) ? null : FailedLink;
        PrimaryLabel = FailedPrimary;
        LogPath = r.LogPath;
    }

    private void ShowCancelled()
    {
        Reset();
        Page = SetupPage.Cancelled;
        Title = CancelledTitle;
        Body = CancelledBody;
        PrimaryLabel = CloseLabel;
    }

    private void ShowRemoved()
    {
        Reset();
        Page = SetupPage.Removed;
        Title = RemovedTitle;
        Body = RemovedBody;
        PrimaryLabel = CloseLabel;
    }

    private void ShowFinished()
    {
        Reset();
        Page = SetupPage.Finished;
        Title = FinishedTitle;
        Body = FinishedBody;
        PrimaryLabel = FinishedPrimary;
        Percent = 100;
    }

    private void ShowNewerInstalled()
    {
        Reset();
        Page = SetupPage.NewerInstalled;
        Title = NewerInstalledTitle;
        Body = string.IsNullOrWhiteSpace(_installedVersion)
            ? $"This setup is {_thisVersion}, so nothing was changed."
            : $"Installed: {_installedVersion}. This setup is {_thisVersion}, so nothing was changed.";
        PrimaryLabel = CloseLabel;
    }
}
