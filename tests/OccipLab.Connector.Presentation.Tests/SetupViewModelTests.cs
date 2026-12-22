using OccipLab.Connector.Presentation.Setup;

namespace OccipLab.Connector.Presentation.Tests;

/// <summary>The setup window's view of the bootstrapper: one test per page, in the words of the approved mocks (setup-pages.html, installer-finish.html).</summary>
public sealed class SetupViewModelTests
{
    private const string DefaultFolder = @"C:\Program Files\OccipLab Connector";

    private static SetupViewModel Fresh(string? installed = null)
    {
        var view = new SetupViewModel();
        view.Start(new SetupStart(installed, "0.5.0", false, false, false, DefaultFolder));
        return view;
    }

    [Fact]
    public void Before_start_the_page_is_welcome_and_everything_is_empty()
    {
        var view = new SetupViewModel();

        Assert.Equal(SetupPage.Welcome, view.Page);
        Assert.Equal(string.Empty, view.Title);
        Assert.Equal(string.Empty, view.Body);
        Assert.Equal(string.Empty, view.Note);
        Assert.Null(view.LeftLabel);
        Assert.Null(view.LinkLabel);
        Assert.Null(view.SecondaryLabel);
        Assert.Null(view.PrimaryLabel);
        Assert.False(view.CanCancel);
        Assert.Equal(0, view.Percent);
        Assert.Equal(string.Empty, view.StepText);
        Assert.Equal(string.Empty, view.Folder);
        Assert.Empty(view.CheckRows);
        Assert.Equal(string.Empty, view.Footer);
        Assert.Null(view.LogPath);
        Assert.Null(view.Operation);
    }

    [Fact]
    public void A_fresh_install_shows_the_welcome_page_with_cancel_options_and_install()
    {
        var view = Fresh();

        Assert.Equal(SetupPage.Welcome, view.Page);
        Assert.Equal("Install OccipLab Connector", view.Title);
        Assert.Equal("Runs your OccipLab GPU jobs on this computer, in the background.", view.Body);
        Assert.Equal("Cancel", view.LeftLabel);
        Assert.Equal("Options", view.LinkLabel);
        Assert.Null(view.SecondaryLabel);
        Assert.Equal("Install", view.PrimaryLabel);
        Assert.True(view.CanCancel);
        Assert.Equal(DefaultFolder, view.Folder);
        Assert.Equal("Version 0.5.0", view.Footer);
    }

    [Fact]
    public void An_older_version_shows_the_update_welcome_without_an_options_link()
    {
        var view = Fresh("0.4.0");

        Assert.Equal(SetupPage.WelcomeUpdate, view.Page);
        Assert.Equal("Update OccipLab Connector to 0.5.0", view.Title);
        Assert.Equal("Version 0.4.0 is installed. Your settings and your pairing are kept.", view.Body);
        Assert.Equal("Cancel", view.LeftLabel);
        Assert.Null(view.LinkLabel);
        Assert.Equal("Update", view.PrimaryLabel);
        Assert.True(view.CanCancel);
    }

    [Fact]
    public void Options_shows_the_folder_page_and_a_non_blank_folder_is_kept_on_the_way_back()
    {
        var view = Fresh();
        view.ShowOptions();

        Assert.Equal(SetupPage.Options, view.Page);
        Assert.Equal("Options", view.Title);
        Assert.Equal("Install folder", view.FolderLabel);
        Assert.Equal("Browse", view.BrowseLabel);
        Assert.Equal("Back", view.LeftLabel);
        Assert.Equal("OK", view.PrimaryLabel);
        Assert.Null(view.LinkLabel);
        Assert.False(view.CanCancel);

        view.SetFolder(@"D:\Apps\OccipLab");
        Assert.Equal(SetupPage.Welcome, view.Page);
        Assert.Equal(@"D:\Apps\OccipLab", view.Folder);
        Assert.Equal(string.Empty, view.FolderLabel);
    }

    [Fact]
    public void Options_ignores_a_blank_folder_and_back_keeps_the_default()
    {
        var view = Fresh();
        view.ShowOptions();
        view.SetFolder("  ");

        Assert.Equal(SetupPage.Welcome, view.Page);
        Assert.Equal(DefaultFolder, view.Folder);

        view.ShowOptions();
        view.Back();

        Assert.Equal(SetupPage.Welcome, view.Page);
        Assert.Equal(DefaultFolder, view.Folder);
    }

    [Fact]
    public void A_folder_that_cannot_be_used_keeps_the_options_page_and_says_what_a_folder_looks_like()
    {
        var view = Fresh();
        view.ShowOptions();
        view.ShowFolderProblem();

        Assert.Equal(SetupPage.Options, view.Page);
        Assert.Equal(@"Choose a folder inside Program Files, for example C:\Program Files\OccipLab Connector.", view.Note);

        view.SetFolder(@"D:\Apps\OccipLab");
        Assert.Equal(SetupPage.Welcome, view.Page);
        Assert.Equal(string.Empty, view.Note);

        view.ShowFolderProblem();
        Assert.Equal(string.Empty, view.Note);
    }

    [Fact]
    public void Options_is_not_offered_on_an_update()
    {
        var view = Fresh("0.4.0");
        view.ShowOptions();

        Assert.Equal(SetupPage.WelcomeUpdate, view.Page);
    }

    [Fact]
    public void Install_starts_the_progress_page_and_progress_events_update_percent_and_step()
    {
        var view = Fresh();
        view.Install();

        Assert.Equal(SetupPage.Progress, view.Page);
        Assert.Equal(SetupOperation.Install, view.Operation);
        Assert.Equal("Installing OccipLab Connector", view.Title);
        Assert.Equal(string.Empty, view.Body);
        Assert.Null(view.PrimaryLabel);
        Assert.Equal("Cancel", view.LeftLabel);
        Assert.True(view.CanCancel);
        Assert.Equal(0, view.Percent);
        Assert.Equal("Preparing...", view.StepText);

        view.Progress(new SetupProgress(58, SetupStep.ConfiguringService));
        Assert.Equal(SetupPage.Progress, view.Page);
        Assert.Equal(58, view.Percent);
        Assert.Equal("58%", view.PercentText);
        Assert.Equal("Installing the service...", view.StepText);

        view.Progress(new SetupProgress(150, SetupStep.Finishing));
        Assert.Equal(100, view.Percent);
        Assert.Equal("Finishing...", view.StepText);

        view.Progress(new SetupProgress(-5, SetupStep.Preparing));
        Assert.Equal(0, view.Percent);
        Assert.Equal("Preparing...", view.StepText);
    }

    [Fact]
    public void An_update_install_says_updating_not_installing()
    {
        var view = Fresh("0.4.0");
        view.Install();

        Assert.Equal(SetupPage.Progress, view.Page);
        Assert.Equal(SetupOperation.Update, view.Operation);
        Assert.Equal("Updating OccipLab Connector", view.Title);
    }

    [Fact]
    public void Cancel_moves_to_the_cancelling_page_with_a_disabled_cancel_and_later_progress_changes_only_the_percent()
    {
        var view = Fresh();
        view.Install();
        view.Progress(new SetupProgress(58, SetupStep.Installing));
        view.Cancel();

        Assert.Equal(SetupPage.Cancelling, view.Page);
        Assert.Equal("Cancelling setup", view.Title);
        Assert.Equal(string.Empty, view.Body);
        Assert.Null(view.PrimaryLabel);
        Assert.Equal("Cancel", view.LeftLabel);
        Assert.False(view.CanCancel);
        Assert.Equal(58, view.Percent);
        Assert.Equal("Undoing what was done so far...", view.StepText);

        view.Progress(new SetupProgress(70, SetupStep.Finishing));
        Assert.Equal(SetupPage.Cancelling, view.Page);
        Assert.Equal(70, view.Percent);
        Assert.Equal("Undoing what was done so far...", view.StepText);
    }

    [Fact]
    public void Cancel_on_the_welcome_page_changes_nothing()
    {
        var view = Fresh();
        view.Cancel();

        Assert.Equal(SetupPage.Welcome, view.Page);
        Assert.Equal("Install OccipLab Connector", view.Title);
        Assert.Equal("Install", view.PrimaryLabel);
        Assert.Equal("Options", view.LinkLabel);
        Assert.True(view.CanCancel);
    }

    [Fact]
    public void A_successful_install_shows_the_finished_page_and_the_three_checks_pass()
    {
        var view = Fresh();
        view.Install();
        view.Done(new SetupResult(0, false, null));

        Assert.Equal(SetupPage.Finished, view.Page);
        Assert.Equal("OccipLab Connector is installed", view.Title);
        Assert.Equal(
            "One step left: pair this computer with your OccipLab account, using the code shown in the web app under Settings › My machines.",
            view.Body);
        Assert.Equal("Pair this computer", view.PrimaryLabel);
        Assert.Null(view.LeftLabel);
        Assert.Null(view.SecondaryLabel);
        Assert.False(view.CanCancel);
        Assert.Equal(100, view.Percent);
        Assert.Equal(string.Empty, view.StepText);
        Assert.Empty(view.CheckRows);
        Assert.Equal("Version 0.5.0", view.Footer);

        view.Checks(new FinishChecks(true, true, "GeForce RTX 3090", "581.15"));
        Assert.Equal(
            [
                new CheckRow("Background service installed and running", true, null),
                new CheckRow("Starts with Windows; the tray icon shows what it is doing", true, null),
                new CheckRow("GeForce RTX 3090 found, driver 581.15", true, null),
            ],
            view.CheckRows);
        Assert.Equal(SetupPage.Finished, view.Page);
        Assert.Equal("Pair this computer", view.PrimaryLabel);
    }

    [Fact]
    public void A_down_service_shows_the_failed_row_with_the_start_it_fix_and_the_page_stays()
    {
        var view = Fresh();
        view.Install();
        view.Done(new SetupResult(0, false, null));
        view.Checks(new FinishChecks(false, true, "GeForce RTX 3090", "581.15"));

        Assert.Equal(
            [
                new CheckRow("The background service is not running", false, "Start it"),
                new CheckRow("Starts with Windows; the tray icon shows what it is doing", true, null),
                new CheckRow("GeForce RTX 3090 found, driver 581.15", true, null),
            ],
            view.CheckRows);
        Assert.Equal(SetupPage.Finished, view.Page);
        Assert.Equal("Pair this computer", view.PrimaryLabel);
    }

    [Fact]
    public void No_gpu_shows_the_no_nvidia_gpu_row_and_a_blank_driver_omits_the_driver_line()
    {
        var view = Fresh();
        view.Install();
        view.Done(new SetupResult(0, false, null));
        view.Checks(new FinishChecks(true, true, null, null));
        Assert.Equal("No NVIDIA GPU found", view.CheckRows[2].Text);
        Assert.False(view.CheckRows[2].Ok);
        Assert.Null(view.CheckRows[2].Fix);

        view.Checks(new FinishChecks(true, false, "GeForce RTX 3090", "  "));
        Assert.Equal("GeForce RTX 3090 found", view.CheckRows[2].Text);
        Assert.False(view.CheckRows[1].Ok);
        Assert.Equal("Does not start with Windows", view.CheckRows[1].Text);
    }

    [Fact]
    public void An_error_shows_the_failed_page_with_close_open_the_log_and_retry()
    {
        var view = Fresh();
        view.Install();
        view.Done(new SetupResult(1603, false, @"C:\ProgramData\OccipLabConnector\logs\setup.log"));

        Assert.Equal(SetupPage.Failed, view.Page);
        Assert.Equal("Setup failed", view.Title);
        Assert.Equal("Setup could not finish (error 1603).", view.Body);
        Assert.Equal("The log has the details. You can try again.", view.Note);
        Assert.Equal("Close", view.LeftLabel);
        Assert.Equal("Open the log", view.LinkLabel);
        Assert.Equal("Retry", view.PrimaryLabel);
        Assert.False(view.CanCancel);
        Assert.Equal(@"C:\ProgramData\OccipLabConnector\logs\setup.log", view.LogPath);

        view.Retry();
        Assert.Equal(SetupPage.Progress, view.Page);
        Assert.Equal("Installing OccipLab Connector", view.Title);
    }

    [Fact]
    public void An_error_without_a_log_path_offers_no_log_link()
    {
        var view = Fresh();
        view.Install();
        view.Done(new SetupResult(1603, false, null));

        Assert.Equal(SetupPage.Failed, view.Page);
        Assert.Equal("Setup could not finish (error 1603).", view.Body);
        Assert.Null(view.LinkLabel);
        Assert.Null(view.LogPath);
    }

    [Fact]
    public void Retry_repeats_the_operation_that_failed()
    {
        var view = Fresh("0.5.0");
        view.Uninstall();
        view.Done(new SetupResult(1603, false, null));
        view.Retry();

        Assert.Equal(SetupPage.Progress, view.Page);
        Assert.Equal(SetupOperation.Uninstall, view.Operation);
        Assert.Equal("Removing OccipLab Connector", view.Title);

        view.Retry();
        Assert.Equal(SetupPage.Progress, view.Page);
    }

    [Fact]
    public void A_cancelled_result_and_error_1602_both_show_the_cancelled_page()
    {
        var view = Fresh();
        view.Install();
        view.Done(new SetupResult(0, true, null));

        Assert.Equal(SetupPage.Cancelled, view.Page);
        Assert.Equal("Setup was cancelled", view.Title);
        Assert.Equal("Nothing was changed.", view.Body);
        Assert.Null(view.LeftLabel);
        Assert.Equal("Version 0.5.0", view.Footer);
        Assert.Equal("Close", view.PrimaryLabel);
        Assert.False(view.CanCancel);

        var second = Fresh();
        second.Install();
        second.Done(new SetupResult(1602, false, null));
        Assert.Equal(SetupPage.Cancelled, second.Page);
    }

    [Fact]
    public void The_same_version_shows_the_maintenance_page_with_close_uninstall_and_repair()
    {
        var view = Fresh("0.5.0");

        Assert.Equal(SetupPage.Maintenance, view.Page);
        Assert.Equal("OccipLab Connector", view.Title);
        Assert.Equal("Version 0.5.0 is installed.", view.Body);
        Assert.Equal("Repair puts back any missing files. Uninstall removes the connector from this computer.", view.Note);
        Assert.Equal("Close", view.LeftLabel);
        Assert.Equal("Uninstall", view.SecondaryLabel);
        Assert.Equal("Repair", view.PrimaryLabel);
        Assert.False(view.CanCancel);
    }

    [Fact]
    public void Repair_from_the_maintenance_page_shows_the_repair_progress()
    {
        var view = Fresh("0.5.0");
        view.Repair();

        Assert.Equal(SetupPage.Progress, view.Page);
        Assert.Equal(SetupOperation.Repair, view.Operation);
        Assert.Equal("Repairing OccipLab Connector", view.Title);
    }

    [Fact]
    public void A_successful_uninstall_shows_the_removed_page()
    {
        var view = Fresh("0.5.0");
        view.Uninstall();
        Assert.Equal(SetupPage.Progress, view.Page);
        Assert.Equal("Removing OccipLab Connector", view.Title);
        Assert.Equal("Removing OccipLab Connector...", view.StepText);

        view.Done(new SetupResult(0, false, null));

        Assert.Equal(SetupPage.Removed, view.Page);
        Assert.Equal("OccipLab Connector was removed", view.Title);
        Assert.Equal(@"Its logs are kept in C:\ProgramData\OccipLabConnector\logs.", view.Body);
        Assert.Null(view.LeftLabel);
        Assert.Equal("Version 0.5.0", view.Footer);
        Assert.Equal("Close", view.PrimaryLabel);
        Assert.False(view.CanCancel);
    }

    [Fact]
    public void A_newer_installed_version_shows_the_newer_installed_page_with_both_versions()
    {
        var view = new SetupViewModel();
        view.Start(new SetupStart("0.5.0", "0.4.0", true, false, false, DefaultFolder));

        Assert.Equal(SetupPage.NewerInstalled, view.Page);
        Assert.Equal("A newer version of the OccipLab Connector is already installed.", view.Title);
        Assert.Equal("Installed: 0.5.0. This setup is 0.4.0, so nothing was changed.", view.Body);
        Assert.Null(view.LeftLabel);
        Assert.Equal("Version 0.4.0", view.Footer);
        Assert.Equal("Close", view.PrimaryLabel);
        Assert.False(view.CanCancel);
    }

    [Fact]
    public void Error_1638_shows_the_newer_installed_page_even_when_the_installed_version_is_unknown()
    {
        var view = Fresh();
        view.Install();
        view.Done(new SetupResult(1638, false, null));

        Assert.Equal(SetupPage.NewerInstalled, view.Page);
        Assert.Equal("A newer version of the OccipLab Connector is already installed.", view.Title);
        Assert.Equal("This setup is 0.5.0, so nothing was changed.", view.Body);
    }

    [Fact]
    public void An_uninstall_request_starts_straight_on_removing()
    {
        var view = new SetupViewModel();
        view.Start(new SetupStart("0.5.0", "0.5.0", false, true, false, DefaultFolder));

        Assert.Equal(SetupPage.Progress, view.Page);
        Assert.Equal("Removing OccipLab Connector", view.Title);
        Assert.Equal("Removing OccipLab Connector...", view.StepText);
        Assert.Equal("Cancel", view.LeftLabel);
        Assert.True(view.CanCancel);
    }

    [Fact]
    public void A_repair_request_starts_straight_on_repairing()
    {
        var view = new SetupViewModel();
        view.Start(new SetupStart("0.5.0", "0.5.0", false, false, true, DefaultFolder));

        Assert.Equal(SetupPage.Progress, view.Page);
        Assert.Equal("Repairing OccipLab Connector", view.Title);
        Assert.Equal("Preparing...", view.StepText);
    }

    [Fact]
    public void Files_in_use_shows_the_open_page_with_only_its_own_two_sentences()
    {
        var view = Fresh("0.4.0");
        view.Install();
        view.Progress(new SetupProgress(40, SetupStep.Installing));
        view.FilesInUse();

        Assert.Equal(SetupPage.FilesInUse, view.Page);
        Assert.Equal("OccipLab Connector is open", view.Title);
        Assert.Equal("OccipLab Connector is open. Setup will close it and start it again.", view.Body);
        Assert.Equal(string.Empty, view.Note);
        Assert.Equal("Cancel", view.LeftLabel);
        Assert.True(view.CanCancel);
        Assert.Equal("Continue", view.PrimaryLabel);
        Assert.Null(view.LinkLabel);
        Assert.Null(view.SecondaryLabel);
    }

    [Fact]
    public void Continuing_after_files_in_use_returns_to_the_progress_page_where_it_was()
    {
        var view = Fresh("0.4.0");
        view.Install();
        view.Progress(new SetupProgress(40, SetupStep.Installing));
        view.FilesInUse();
        view.Progress(new SetupProgress(45, SetupStep.Installing));
        Assert.Equal(SetupPage.FilesInUse, view.Page);

        view.ContinueAfterFilesInUse();

        Assert.Equal(SetupPage.Progress, view.Page);
        Assert.Equal("Updating OccipLab Connector", view.Title);
        Assert.Equal(45, view.Percent);
        Assert.Equal("Installing files...", view.StepText);
        Assert.True(view.CanCancel);
    }

    [Fact]
    public void Cancelling_on_the_files_in_use_page_moves_to_the_cancelling_page()
    {
        var view = Fresh("0.4.0");
        view.Install();
        view.Progress(new SetupProgress(40, SetupStep.Installing));
        view.FilesInUse();
        view.Cancel();

        Assert.Equal(SetupPage.Cancelling, view.Page);
        Assert.Equal(40, view.Percent);
        Assert.False(view.CanCancel);
    }

    [Fact]
    public void Files_in_use_is_ignored_away_from_the_progress_page()
    {
        var view = Fresh();
        view.FilesInUse();
        Assert.Equal(SetupPage.Welcome, view.Page);

        view.ContinueAfterFilesInUse();
        Assert.Equal(SetupPage.Welcome, view.Page);
    }
}
