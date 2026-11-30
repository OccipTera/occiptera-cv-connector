using FoundryConnector.Presentation.Setup;

namespace FoundryConnector.Presentation.Tests;

/// <summary>The setup window's view of the bootstrapper: one test per page, in the brief's exact words.</summary>
public sealed class SetupViewModelTests
{
    private static SetupViewModel Fresh(string? installed = null)
    {
        var view = new SetupViewModel();
        view.Start(new SetupStart(installed, "0.5.0", false, false, false, @"C:\Program Files\FoundryConnector"));
        return view;
    }

    [Fact]
    public void Before_start_the_page_is_welcome_and_everything_is_empty()
    {
        var view = new SetupViewModel();

        Assert.Equal(SetupPage.Welcome, view.Page);
        Assert.Equal(string.Empty, view.Title);
        Assert.Equal(string.Empty, view.Body);
        Assert.Null(view.PrimaryLabel);
        Assert.Null(view.SecondaryLabel);
        Assert.False(view.CanCancel);
        Assert.Equal(0, view.Percent);
        Assert.Equal(string.Empty, view.StepText);
        Assert.Equal(string.Empty, view.Folder);
        Assert.Empty(view.CheckRows);
        Assert.Equal(string.Empty, view.Footer);
        Assert.Null(view.LogPath);
    }

    [Fact]
    public void A_fresh_install_shows_the_welcome_page_with_install_and_options()
    {
        var view = Fresh();

        Assert.Equal(SetupPage.Welcome, view.Page);
        Assert.Equal("Install Foundry Connector", view.Title);
        Assert.Equal("Foundry Connector lets this computer run your Foundry jobs on its NVIDIA GPU.", view.Body);
        Assert.Equal("Install", view.PrimaryLabel);
        Assert.Equal("Options", view.SecondaryLabel);
        Assert.True(view.CanCancel);
        Assert.Equal(@"C:\Program Files\FoundryConnector", view.Folder);
        Assert.Equal("Version 0.5.0", view.Footer);
    }

    [Fact]
    public void An_older_version_shows_the_update_welcome_without_an_options_link()
    {
        var view = Fresh("0.4.0");

        Assert.Equal(SetupPage.WelcomeUpdate, view.Page);
        Assert.Equal("Update Foundry Connector to 0.5.0", view.Title);
        Assert.Equal("Version 0.4.0 is installed. Setup replaces it and keeps your pairing.", view.Body);
        Assert.Equal("Update", view.PrimaryLabel);
        Assert.Null(view.SecondaryLabel);
        Assert.True(view.CanCancel);
        Assert.Equal("Version 0.5.0", view.Footer);
    }

    [Fact]
    public void Options_shows_the_folder_page_and_a_non_blank_folder_is_kept_on_the_way_back()
    {
        var view = Fresh();
        view.ShowOptions();

        Assert.Equal(SetupPage.Options, view.Page);
        Assert.Equal("Install options", view.Title);
        Assert.Equal("Choose the folder Foundry Connector is installed into.", view.Body);
        Assert.Equal("OK", view.PrimaryLabel);
        Assert.Equal("Back", view.SecondaryLabel);
        Assert.True(view.CanCancel);

        view.SetFolder(@"D:\Apps\Foundry");
        Assert.Equal(SetupPage.Welcome, view.Page);
        Assert.Equal(@"D:\Apps\Foundry", view.Folder);
    }

    [Fact]
    public void Options_ignores_a_blank_folder_and_back_keeps_the_default()
    {
        var view = Fresh();
        view.ShowOptions();
        view.SetFolder("  ");

        Assert.Equal(SetupPage.Welcome, view.Page);
        Assert.Equal(@"C:\Program Files\FoundryConnector", view.Folder);

        view.ShowOptions();
        view.Back();

        Assert.Equal(SetupPage.Welcome, view.Page);
        Assert.Equal(@"C:\Program Files\FoundryConnector", view.Folder);
    }

    [Fact]
    public void Install_starts_the_progress_page_and_progress_events_update_percent_and_step()
    {
        var view = Fresh();
        view.Install();

        Assert.Equal(SetupPage.Progress, view.Page);
        Assert.Equal("Installing Foundry Connector", view.Title);
        Assert.Equal(string.Empty, view.Body);
        Assert.Null(view.PrimaryLabel);
        Assert.Equal("Cancel", view.SecondaryLabel);
        Assert.True(view.CanCancel);
        Assert.Equal(0, view.Percent);
        Assert.Equal("Preparing...", view.StepText);

        view.Progress(new SetupProgress(40, SetupStep.ConfiguringService));
        Assert.Equal(SetupPage.Progress, view.Page);
        Assert.Equal(40, view.Percent);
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
        Assert.Equal("Updating Foundry Connector", view.Title);
    }

    [Fact]
    public void Cancel_moves_to_the_cancelling_page_and_later_progress_changes_only_the_percent()
    {
        var view = Fresh();
        view.Install();
        view.Progress(new SetupProgress(30, SetupStep.Installing));
        view.Cancel();

        Assert.Equal(SetupPage.Cancelling, view.Page);
        Assert.Equal("Cancelling setup", view.Title);
        Assert.Equal(string.Empty, view.Body);
        Assert.Null(view.PrimaryLabel);
        Assert.Null(view.SecondaryLabel);
        Assert.False(view.CanCancel);
        Assert.Equal(30, view.Percent);
        Assert.Equal("Cancelling...", view.StepText);

        view.Progress(new SetupProgress(70, SetupStep.Finishing));
        Assert.Equal(SetupPage.Cancelling, view.Page);
        Assert.Equal(70, view.Percent);
        Assert.Equal("Cancelling...", view.StepText);
    }

    [Fact]
    public void Cancel_on_the_welcome_page_changes_nothing()
    {
        var view = Fresh();
        view.Cancel();

        Assert.Equal(SetupPage.Welcome, view.Page);
        Assert.Equal("Install Foundry Connector", view.Title);
        Assert.Equal("Install", view.PrimaryLabel);
        Assert.Equal("Options", view.SecondaryLabel);
        Assert.True(view.CanCancel);
    }

    [Fact]
    public void A_successful_install_shows_the_finished_page_and_the_three_checks_pass()
    {
        var view = Fresh();
        view.Install();
        view.Done(new SetupResult(0, false, null));

        Assert.Equal(SetupPage.Finished, view.Page);
        Assert.Equal("Foundry Connector is installed", view.Title);
        Assert.Equal(
            "One step left: pair this computer with your Foundry account, using the code shown in the web app under Settings › My machines.",
            view.Body);
        Assert.Equal("Pair this computer", view.PrimaryLabel);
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
    public void An_error_shows_the_failed_page_with_the_code_and_the_log_button_when_a_log_exists()
    {
        var view = Fresh();
        view.Install();
        view.Done(new SetupResult(1603, false, @"C:\ProgramData\FoundryConnector\logs\setup.log"));

        Assert.Equal(SetupPage.Failed, view.Page);
        Assert.Equal("Setup could not finish", view.Title);
        Assert.Equal("Setup could not finish (error 1603). Open the log for details.", view.Body);
        Assert.Equal("Retry", view.PrimaryLabel);
        Assert.Equal("Open the log", view.SecondaryLabel);
        Assert.False(view.CanCancel);
        Assert.Equal(@"C:\ProgramData\FoundryConnector\logs\setup.log", view.LogPath);

        view.Install();
        Assert.Equal(SetupPage.Progress, view.Page);
        Assert.Equal("Installing Foundry Connector", view.Title);
    }

    [Fact]
    public void An_error_without_a_log_path_offers_no_log_button()
    {
        var view = Fresh();
        view.Install();
        view.Done(new SetupResult(1603, false, null));

        Assert.Equal(SetupPage.Failed, view.Page);
        Assert.Equal("Setup could not finish (error 1603). Open the log for details.", view.Body);
        Assert.Null(view.SecondaryLabel);
        Assert.Null(view.LogPath);
    }

    [Fact]
    public void A_cancelled_result_and_error_1602_both_show_the_cancelled_page()
    {
        var view = Fresh();
        view.Install();
        view.Done(new SetupResult(0, true, null));

        Assert.Equal(SetupPage.Cancelled, view.Page);
        Assert.Equal("Setup was cancelled", view.Title);
        Assert.Equal("Setup was cancelled. Nothing was changed.", view.Body);
        Assert.Equal("Close", view.PrimaryLabel);
        Assert.Null(view.SecondaryLabel);
        Assert.False(view.CanCancel);

        var second = Fresh();
        second.Install();
        second.Done(new SetupResult(1602, false, null));
        Assert.Equal(SetupPage.Cancelled, second.Page);
    }

    [Fact]
    public void The_same_version_shows_the_maintenance_page_with_repair_and_uninstall()
    {
        var view = Fresh("0.5.0");

        Assert.Equal(SetupPage.Maintenance, view.Page);
        Assert.Equal("Foundry Connector is installed", view.Title);
        Assert.Equal("Version 0.5.0 is installed. Repair it or remove it from this computer.", view.Body);
        Assert.Equal("Repair", view.PrimaryLabel);
        Assert.Equal("Uninstall", view.SecondaryLabel);
        Assert.True(view.CanCancel);
        Assert.Equal("Version 0.5.0", view.Footer);
    }

    [Fact]
    public void A_successful_uninstall_shows_the_removed_page()
    {
        var view = Fresh("0.5.0");
        view.Uninstall();
        Assert.Equal(SetupPage.Progress, view.Page);
        Assert.Equal("Removing Foundry Connector", view.Title);
        Assert.Equal("Removing Foundry Connector...", view.StepText);

        view.Done(new SetupResult(0, false, null));

        Assert.Equal(SetupPage.Removed, view.Page);
        Assert.Equal("Foundry Connector was removed", view.Title);
        Assert.Equal("Its logs are kept in C:\\ProgramData\\FoundryConnector\\logs.", view.Body);
        Assert.Equal("Close", view.PrimaryLabel);
        Assert.Null(view.SecondaryLabel);
        Assert.False(view.CanCancel);
    }

    [Fact]
    public void A_newer_installed_version_and_error_1638_both_show_the_newer_installed_page()
    {
        var view = new SetupViewModel();
        view.Start(new SetupStart("9.9.9", "0.5.0", true, false, false, @"C:\Program Files\FoundryConnector"));

        Assert.Equal(SetupPage.NewerInstalled, view.Page);
        Assert.Equal("Foundry Connector is up to date", view.Title);
        Assert.Equal("A newer version of the Foundry Connector is already installed.", view.Body);
        Assert.Equal("Close", view.PrimaryLabel);
        Assert.Null(view.SecondaryLabel);
        Assert.False(view.CanCancel);

        var second = Fresh();
        second.Install();
        second.Done(new SetupResult(1638, false, null));
        Assert.Equal(SetupPage.NewerInstalled, second.Page);
        Assert.Equal("Foundry Connector is up to date", second.Title);
    }

    [Fact]
    public void An_uninstall_request_starts_straight_on_removing()
    {
        var view = new SetupViewModel();
        view.Start(new SetupStart("0.5.0", "0.5.0", false, true, false, @"C:\Program Files\FoundryConnector"));

        Assert.Equal(SetupPage.Progress, view.Page);
        Assert.Equal("Removing Foundry Connector", view.Title);
        Assert.Equal("Removing Foundry Connector...", view.StepText);
        Assert.Equal("Cancel", view.SecondaryLabel);
        Assert.True(view.CanCancel);
    }

    [Fact]
    public void A_repair_request_starts_straight_on_repairing()
    {
        var view = new SetupViewModel();
        view.Start(new SetupStart("0.5.0", "0.5.0", false, false, true, @"C:\Program Files\FoundryConnector"));

        Assert.Equal(SetupPage.Progress, view.Page);
        Assert.Equal("Repairing Foundry Connector", view.Title);
        Assert.Equal("Preparing...", view.StepText);
    }
}
