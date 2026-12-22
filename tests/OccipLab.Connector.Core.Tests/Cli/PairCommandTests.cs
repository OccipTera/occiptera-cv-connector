using System.Text.Json;
using OccipLab.Connector.Cli;
using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Core.Tests.Cli;

/// <summary>
/// The pairing code and the default API address (Q35): the code is 8 characters, the dash optional, case-insensitive, and
/// the placeholder default address is refused until the user gives --api.
/// </summary>
// The tests of one collection never run at the same time: they share the command line's static pipe transport.
[Collection("PipeClient")]
public sealed class PairCommandTests : IDisposable
{
    private readonly FakeStreams _streams = new();

    public void Dispose()
    {
        if (_previousTransport is not null)
        {
            PipeClient.Transport = _previousTransport;
        }

        _streams.Dispose();
        GC.SuppressFinalize(this);
    }

    private Task<int> Dispatch(params string[] args) =>
        Program.DispatchAsync(args, CancellationToken.None, _streams.Out, _streams.Err);

    private Func<string, object?, CancellationToken, Task<PipeResult>>? _previousTransport;

    private void ServiceAnswers(PairOutcome outcome)
    {
        _previousTransport ??= PipeClient.Transport;
        var data = JsonSerializer.SerializeToElement(outcome, PipeJson.Options);
        PipeClient.Transport = (_, _, _) => Task.FromResult(new PipeResult(true, true, null, data));
    }

    [Fact]
    public async Task A_pairing_the_service_refuses_is_reported_and_is_not_a_success()
    {
        // The pipe call itself works (Ok), but the outcome in its data says the code was not accepted. The first real install printed "Paired"
        // for a wrong code because only the pipe's Ok was read.
        ServiceAnswers(new PairOutcome(false, "That code is not valid, or it has been used or has expired.", null));

        var code = await Dispatch("pair", "ABCD2345", "--api", "https://api.example.com");

        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("not valid", _streams.ErrText);
        Assert.DoesNotContain("Paired", _streams.OutText);
    }

    [Fact]
    public async Task A_pairing_the_service_accepts_names_the_machine()
    {
        ServiceAnswers(new PairOutcome(true, "Paired as Desk PC", "Desk PC"));

        var code = await Dispatch("pair", "ABCD2345", "--api", "https://api.example.com", "--name", "Desk PC");

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("Paired as Desk PC.", _streams.OutText);
    }

    [Theory]
    [InlineData("ab-cd-ef-12", "ABCDEF12")]
    [InlineData("abcdef12", "ABCDEF12")]
    [InlineData("ABCDEF12", "ABCDEF12")]
    [InlineData("AB-CD-EF-12", "ABCDEF12")]
    public void The_code_is_normalised_to_eight_uppercase_characters(string typed, string expected)
    {
        Assert.Equal(expected, PairCode.Normalize(typed));
    }

    [Theory]
    [InlineData("ABC")]
    [InlineData("ABCDEFGHI")]
    [InlineData("AB$DEF12")]
    [InlineData("")]
    public void A_code_that_is_not_eight_letters_or_numbers_is_refused(string typed)
    {
        Assert.Throws<UsageException>(() => PairCode.Normalize(typed));
    }

    [Fact]
    public async Task Pairing_with_the_placeholder_default_address_is_refused()
    {
        // No --api: the default is still the placeholder, so the pairing is refused before anything is sent.
        var code = await Dispatch("pair", "ABCDEF12");
        Assert.Equal(ExitCodes.BadUsage, code);
        Assert.Contains("no API address", _streams.ErrText);
        Assert.Contains("--api", _streams.ErrText);
    }

    [Fact]
    public async Task Pairing_with_an_http_address_outside_dev_is_refused()
    {
        var code = await Dispatch("pair", "ABCDEF12", "--api", "http://api.example.com");
        Assert.Equal(ExitCodes.BadUsage, code);
        Assert.Contains("https", _streams.ErrText);
    }

    [Fact]
    public async Task Pairing_with_a_loopback_address_outside_dev_is_refused()
    {
        var code = await Dispatch("pair", "ABCDEF12", "--api", "https://localhost:8000");
        Assert.Equal(ExitCodes.BadUsage, code);
        Assert.Contains("this computer", _streams.ErrText);
    }

    [Fact]
    public void The_dev_rules_allow_http_and_loopback_only_with_dev()
    {
        Assert.Throws<UsageException>(() => ApiUrlPolicy.Enforce("http://localhost:8000", dev: false));
        Assert.Throws<UsageException>(() => ApiUrlPolicy.Enforce("https://127.0.0.1:8000", dev: false));
        Assert.Equal("http://localhost:8000", ApiUrlPolicy.Enforce("http://localhost:8000", dev: true));
        Assert.Equal("https://127.0.0.1:8000", ApiUrlPolicy.Enforce("https://127.0.0.1:8000", dev: true));
        Assert.Throws<UsageException>(() => ApiUrlPolicy.Enforce("ftp://api.example.com", dev: true));
    }

    [Fact]
    public void The_placeholder_default_is_named_in_one_place()
    {
        // The test build is made without -ApiUrl, so it holds the placeholder; one place decides what a placeholder is.
        Assert.True(Defaults.ApiBaseUrlIsPlaceholder);
        Assert.Contains("https://", Defaults.ApiBaseUrl);
        Assert.True(ApiUrlPolicy.IsPlaceholder("https://api.cvfoundry.example"));
        Assert.False(ApiUrlPolicy.IsPlaceholder("https://api.example.com"));
        Assert.False(ApiUrlPolicy.IsPlaceholder("https://cvf-dev-api.bravecliff-377503ae.canadaeast.azurecontainerapps.io"));
        Assert.False(ApiUrlPolicy.MustNotBeUsed("https://api.cvfoundry.example", dev: true));
    }
}
