using OccipLab.Connector.Ipc;
using OccipLab.Connector.Tray;

namespace OccipLab.Connector.Tray.Tests;

/// <summary>
/// The first-run window's words (04 section 2a): the code accepts the dash with or without, uppercases and ignores spaces; the
/// probed GPU is shown before pairing; every problem has a fix in words.
/// </summary>
public sealed class PairingViewModelTests
{
    private static readonly IReadOnlyList<GpuStatus> Gpus = [new GpuStatus("GeForce RTX 3090", 24576, 21504)];

    [Theory]
    [InlineData("ab-cd-ef-12", "ABCDEF12")]
    [InlineData("abcdef12", "ABCDEF12")]
    [InlineData("ABCDEF12", "ABCDEF12")]
    [InlineData("AB-CD-EF-12", "ABCDEF12")]
    [InlineData("ab cd ef 12", "ABCDEF12")]
    [InlineData(" ab-cd-ef-12 ", "ABCDEF12")]
    public void The_code_is_normalised_to_eight_uppercase_characters(string typed, string expected)
    {
        Assert.Equal(expected, PairingCode.Normalize(typed));
    }

    [Theory]
    [InlineData("ABC")]
    [InlineData("ABCDEFGHI")]
    [InlineData("AB$DEF12")]
    [InlineData("")]
    [InlineData("AB CD EF")]
    public void A_code_that_is_not_eight_letters_or_numbers_is_not_a_code(string typed)
    {
        Assert.Null(PairingCode.Normalize(typed));
    }

    [Fact]
    public void The_enter_view_shows_the_probed_gpu_before_anything_is_sent()
    {
        var view = PairingViewModel.Enter("Desk PC", "K7QM-2XRT", Gpus);

        Assert.Equal("Pair this computer", view.Heading);
        Assert.Equal(PairingViewModel.Phase.Enter, view.Stage);
        Assert.Contains("GeForce RTX 3090", view.GpuLine);
        Assert.Contains("24 GB", view.GpuLine);
        Assert.Equal("K7QM2XRT", view.NormalisedCode);
        Assert.Equal("Pair", view.PrimaryButtonText);
        Assert.True(view.PrimaryEnabled);
    }

    [Fact]
    public void The_enter_view_without_a_gpu_says_none_was_found()
    {
        var view = PairingViewModel.Enter("Desk PC", "K7QM-2XRT", []);

        Assert.Null(view.GpuLine);
    }

    [Fact]
    public void The_pair_button_is_off_while_the_code_is_not_eight_characters()
    {
        var view = PairingViewModel.Enter("Desk PC", "K7QM", Gpus);

        Assert.Null(view.NormalisedCode);
        Assert.False(view.PrimaryEnabled);
    }

    [Fact]
    public void The_pairing_view_says_connecting_and_disables_the_buttons()
    {
        var view = PairingViewModel.Pairing("Desk PC");

        Assert.Equal("Pairing…", view.Heading);
        Assert.Equal(PairingViewModel.Phase.Pairing, view.Stage);
        Assert.False(view.PrimaryEnabled);
    }

    [Fact]
    public void The_paired_view_says_paired_as_the_name()
    {
        var view = PairingViewModel.Paired("Desk PC", Gpus);

        Assert.Equal("Paired as Desk PC", view.Heading);
        Assert.Equal(PairingViewModel.Phase.Paired, view.Stage);
        Assert.Equal("Desk PC", view.PairedAs);
        Assert.Contains("GeForce RTX 3090", view.GpuLine);
        Assert.Equal("Open OccipLab", view.PrimaryButtonText);
        Assert.Equal("Close", view.SecondaryButtonText);
    }

    [Fact]
    public void A_wrong_or_expired_code_is_one_message_with_its_fix()
    {
        var view = PairingViewModel.Problem("Desk PC", "K7QM-2XRQ", PairingViewModel.Problems.WrongOrExpiredCode);

        Assert.Equal(PairingViewModel.Phase.Problem, view.Stage);
        Assert.Equal("Pairing did not work", view.Heading);
        Assert.Contains("expired", view.ProblemMessage);
        Assert.Contains("make a new one", view.ProblemMessage);
        Assert.Equal("Try again", view.PrimaryButtonText);
    }

    [Fact]
    public void The_driver_problem_carries_its_download_link()
    {
        var view = PairingViewModel.Problem("Desk PC", "K7QM-2XRT", PairingViewModel.Problems.DriverTooOld, PairingViewModel.Problems.DriverLink);

        Assert.Contains("driver", view.ProblemMessage);
        Assert.Equal("Get the latest NVIDIA driver", view.ProblemLinkText);
    }

    [Fact]
    public void The_server_problem_points_at_the_proxy_setting()
    {
        var view = PairingViewModel.Problem("Desk PC", "K7QM-2XRT", PairingViewModel.Problems.ServerUnreachable);

        Assert.Contains("proxy", view.ProblemMessage);
    }

    [Fact]
    public void The_service_not_running_problem_says_start_it()
    {
        var view = PairingViewModel.Problem("Desk PC", "K7QM-2XRT", PairingViewModel.Problems.ServiceNotRunning);

        Assert.Contains("service is not running", view.ProblemMessage);
    }
}
