using OccipLab.Connector.Api;
using OccipLab.Connector.Cli.Host;
using OccipLab.Connector.Config;
using OccipLab.Connector.Core.Tests.Fakes;
using OccipLab.Connector.Doctor;
using OccipLab.Connector.Http;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Security;
using OccipLab.Connector.Workloop;

namespace OccipLab.Connector.Core.Tests.Cli;

/// <summary>
/// The service's control adapter (Q35): pair stores the credential through the secret store and never returns it, pause and
/// resume are stored in the config, unpair deletes the credential, and the status is the loop's snapshot plus the machine.
/// </summary>
public sealed class ControlAdapterTests : IDisposable
{
    private const string Baked = "https://api.example.com";

    private const string Credential = "cvfc_PL1.AG1.credential-value";

    /// <summary>The API for the pair tests: FakeConnectorApi does not answer pair (the loop never pairs), so the adapter gets its own.</summary>
    private sealed class PairingApi : IConnectorApi
    {
        public PairResponse? PairAnswer { get; set; }

        public Exception? PairError { get; set; }

        public Action? OnPair { get; set; }

        public List<PairRequest> Pairs { get; } = [];

        public Task<PairResponse> PairAsync(PairRequest request, CancellationToken cancellationToken)
        {
            Pairs.Add(request);
            OnPair?.Invoke();
            if (PairError is not null)
            {
                throw PairError;
            }

            return Task.FromResult(PairAnswer ?? throw new ConnectorApiException(400, "pair.rejected", "the code was not accepted"));
        }

        /// <summary>What an unpair call throws, when set; every call is recorded in <see cref="Events"/>.</summary>
        public Exception? UnpairError { get; set; }

        public Func<CancellationToken, Task>? OnUnpair { get; set; }

        public List<string> Events { get; } = [];

        public async Task UnpairAsync(CancellationToken cancellationToken)
        {
            Events.Add("unpair");
            if (OnUnpair is not null)
            {
                await OnUnpair(cancellationToken).ConfigureAwait(false);
            }

            if (UnpairError is not null)
            {
                throw UnpairError;
            }
        }

        public Task<HeartbeatResponse> HeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Assignment?> NextAssignmentAsync(OfferRequest offer, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task ReleaseAsync(string attemptId, ReleaseRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task StoppedAsync(string attemptId, StoppedRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<BundleLinks?> GetBundleAsync(string role, string platform, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private readonly FakeClock _clock = new();
    private readonly ApiAddress _address = new(new Uri("https://api.current.test"));
    private readonly PairingApi _api = new();
    private readonly FakeGpuProbe _probe = new();
    private readonly FakeRuntime _runtime = new();
    private readonly FakePower _power = new();
    private readonly FakeConfigStore _configStore = new();
    private readonly FakeSecretStore _secrets = new();
    private readonly FakeLog _log = new();
    private readonly WorkLoop _loop;
    private readonly ControlAdapter _control;

    public ControlAdapterTests()
    {
        _secrets.Credential = new Secret(Credential);
        _probe.Gpus.Add(FakeGpuProbe.Gpu(0, "GPU-1", 24576, 20000));
        _configStore.Config = ConnectorConfig.Default with
        {
            ApiBaseUrl = "https://api.example.com",
            MachineName = "Desk PC",
        };
        _loop = new WorkLoop(_api, _probe, _runtime, new AssignmentValidator(), _power, _configStore, _secrets, "0.1.0", _log, _clock);
        _control = new ControlAdapter(
            _loop, _api, _configStore, _secrets, _probe, "0.1.0",
            new DoctorRunner(_probe, _api, _secrets, _configStore, "0.1.0",
                _ => Task.FromResult(100L * 1024 * 1024 * 1024), (_, _) => Task.FromResult(true), null),
            "/tmp/logs", _address, development: false, _log, bakedApiUrl: Baked);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void A_wrong_used_or_expired_code_is_one_message_whatever_the_server_says()
    {
        var message = PairFailure.Describe(new ConnectorApiException(400, "connector.pairing_code_invalid", "details the person must not see"));

        Assert.Equal(PairFailure.WrongOrExpiredCode, message);
        Assert.DoesNotContain("details", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(429, PairFailure.TooManyTries)]
    [InlineData(426, PairFailure.UpdateRequired)]
    [InlineData(500, PairFailure.Refused)]
    public void Other_refusals_say_what_to_do(int status, string expected) =>
        Assert.Equal(expected, PairFailure.Describe(new ConnectorApiException(status, "x", "y")));

    [Fact]
    public void A_connection_that_never_reached_the_server_is_not_called_a_refusal() =>
        // The first hosted install said "the server refused" while the server's log showed no request at all.
        Assert.Equal(PairFailure.ServerUnreachable, PairFailure.Describe(new ConnectorApiException(0, "http.unreachable", "the API could not be reached")));

    [Fact]
    public async Task A_pairing_that_could_not_reach_the_server_logs_why()
    {
        _secrets.Credential = null;
        _api.PairError = new ConnectorApiException(0, "http.unreachable", "the API could not be reached", new HttpRequestException("No such host is known."));

        var outcome = await _control.PairAsync("ABCDEF12", "Desk PC", "https://api.example.com", CancellationToken.None);

        Assert.False(outcome.Ok);
        Assert.Equal(PairFailure.ServerUnreachable, outcome.Message);
        Assert.Contains(_log.Warnings, w => w.Contains("HttpRequestException") && w.Contains("No such host"));
        Assert.DoesNotContain(_log.All, w => w.Contains(Credential));
    }

    [Fact]
    public async Task Pairing_with_an_address_uses_it_and_afterwards_the_one_the_server_names()
    {
        _secrets.Credential = null;
        _api.PairAnswer = new PairResponse("AG1", "PL1", new Secret(Credential), "https://api.example.com");

        var outcome = await _control.PairAsync("ABCDEF12", "Desk PC", "https://api.example.com/", CancellationToken.None);

        Assert.True(outcome.Ok);
        Assert.Equal("https://api.example.com/", _address.Current.AbsoluteUri);
        Assert.Equal("https://api.example.com", _configStore.Config.ApiBaseUrl);
    }

    [Theory]
    [InlineData("http://api.example.com")]
    [InlineData("https://127.0.0.1:8000")]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("not an address")]
    public async Task An_address_the_service_would_not_start_with_is_refused_before_anything_is_sent(string given)
    {
        var before = _address.Current;

        var outcome = await _control.PairAsync("ABCDEF12", "Desk PC", given, CancellationToken.None);

        Assert.False(outcome.Ok);
        Assert.Empty(_api.Pairs);
        Assert.Equal(before, _address.Current);
    }

    [Theory]
    [InlineData("https://other.test")]
    [InlineData("https://api.example.com:8443")]
    [InlineData("https://api.example.org")]
    public async Task A_pipe_address_that_is_not_the_built_in_one_is_refused_and_nothing_is_sent(string given)
    {
        var before = _address.Current;

        var outcome = await _control.PairAsync("ABCDEF12", "Desk PC", given, CancellationToken.None);

        Assert.False(outcome.Ok);
        Assert.Equal(OccipLab.Connector.Cli.ApiUrlPolicy.PairTargetMessage, outcome.Message);
        Assert.Empty(_api.Pairs);
        Assert.Equal(before, _address.Current);
    }

    [Fact]
    public async Task In_dev_a_pipe_address_other_than_the_built_in_one_is_used()
    {
        var control = new ControlAdapter(
            _loop, _api, _configStore, _secrets, _probe, "0.1.0",
            new DoctorRunner(_probe, _api, _secrets, _configStore, "0.1.0",
                _ => Task.FromResult(100L * 1024 * 1024 * 1024), (_, _) => Task.FromResult(true), null),
            "/tmp/logs", _address, development: true, _log, bakedApiUrl: Baked);
        _secrets.Credential = null;
        _api.PairAnswer = new PairResponse("AG1", "PL1", new Secret(Credential), "https://other.test");

        var outcome = await control.PairAsync("ABCDEF12", "Desk PC", "https://other.test", CancellationToken.None);

        Assert.True(outcome.Ok);
        Assert.Single(_api.Pairs);
        Assert.Equal("https://other.test", _configStore.Config.ApiBaseUrl);
    }

    [Theory]
    [InlineData("https://other.test", false, false)]
    [InlineData("HTTPS://API.EXAMPLE.COM/", false, true)]
    [InlineData("https://other.test", true, true)]
    public async Task Direct_pairing_saves_nothing_when_the_server_names_another_address(string named, bool dev, bool saved)
    {
        using var streams = new FakeStreams();
        var secrets = new FakeSecretStore();
        var config = new FakeConfigStore();
        _api.PairAnswer = new PairResponse("AG1", "PL1", new Secret(Credential), named);

        var code = await OccipLab.Connector.Cli.Commands.PairCommand.PairDirectlyAsync(
            streams.Context([]), _api, secrets, config, "ABCDEF12", "Desk PC", dev, CancellationToken.None, Baked);

        Assert.Equal(saved, code == OccipLab.Connector.Cli.ExitCodes.Ok);
        Assert.Equal(saved, secrets.Credential is not null);
        Assert.Equal(saved ? 1 : 0, config.SaveCount);
        Assert.DoesNotContain(Credential, streams.OutText + streams.ErrText);
        if (!saved)
        {
            Assert.Contains(PairFailure.ServerAddressRefused, streams.ErrText);
        }
    }

    [Fact]
    public async Task Outside_dev_a_foreign_current_address_is_never_sent_the_code()
    {
        // address.Current is a foreign address (stored or from run --api); a pipe pairing with no address must still go to the built-in one.
        _address.Current = new Uri("https://foreign.test");
        var previous = _address.Current;
        var seen = new List<string>();
        _api.OnPair = () => seen.Add(_address.Current.Host);
        _secrets.Credential = null;
        _api.PairAnswer = new PairResponse("AG1", "PL1", new Secret(Credential), Baked);

        var outcome = await _control.PairAsync("ABCDEF12", "Desk PC", null, CancellationToken.None);

        Assert.True(outcome.Ok);
        Assert.Equal(["api.example.com"], seen);
    }

    [Fact]
    public async Task Outside_dev_a_failed_pairing_puts_a_foreign_current_address_back()
    {
        _address.Current = new Uri("https://foreign.test");
        _api.PairAnswer = null;

        var outcome = await _control.PairAsync("ABCDEF12", "Desk PC", null, CancellationToken.None);

        Assert.False(outcome.Ok);
        Assert.Equal(new Uri("https://foreign.test"), _address.Current);
    }

    [Fact]
    public async Task In_dev_the_current_address_is_still_used_when_none_is_given()
    {
        var control = new ControlAdapter(
            _loop, _api, _configStore, _secrets, _probe, "0.1.0",
            new DoctorRunner(_probe, _api, _secrets, _configStore, "0.1.0",
                _ => Task.FromResult(100L * 1024 * 1024 * 1024), (_, _) => Task.FromResult(true), null),
            "/tmp/logs", _address, development: true, _log, bakedApiUrl: Baked);
        _address.Current = new Uri("https://stored.test");
        var seen = new List<string>();
        _api.OnPair = () => seen.Add(_address.Current.Host);
        _secrets.Credential = null;
        _api.PairAnswer = new PairResponse("AG1", "PL1", new Secret(Credential), "https://stored.test");

        var outcome = await control.PairAsync("ABCDEF12", "Desk PC", null, CancellationToken.None);

        Assert.True(outcome.Ok);
        Assert.Equal(["stored.test"], seen);
    }

    [Fact]
    public async Task A_failed_pairing_puts_the_previous_address_back()
    {
        var before = _address.Current;
        _api.PairAnswer = null; // the server rejects the code

        var outcome = await _control.PairAsync("ABCDEF12", "Desk PC", "https://api.example.com", CancellationToken.None);

        Assert.False(outcome.Ok);
        Assert.Equal(before, _address.Current);
    }

    [Fact]
    public async Task A_rejected_code_comes_back_as_a_failed_outcome_with_words_and_stores_nothing()
    {
        _secrets.Credential = null;
        _api.PairAnswer = null; // the fake API then answers 400, as the server does for a bad code

        var outcome = await _control.PairAsync("ABCDEF12", "Desk PC", null, CancellationToken.None);

        Assert.False(outcome.Ok);
        Assert.Equal(PairFailure.Refused, outcome.Message);
        Assert.Null(_secrets.Credential);
    }

    [Fact]
    public async Task Pairing_keeps_the_web_address_the_server_sent_and_ignores_one_that_is_not_https()
    {
        _api.PairAnswer = new PairResponse("AG1", "PL1", new Secret(Credential), "https://api.example.com", "https://app.example.com");
        await _control.PairAsync("ABCDEF12", "Desk PC", null, CancellationToken.None);
        Assert.Equal("https://app.example.com/", _configStore.Config.WebUrl);

        _api.PairAnswer = new PairResponse("AG1", "PL1", new Secret(Credential), "https://api.example.com", "http://evil.example.com");
        await _control.PairAsync("ABCDEF12", "Desk PC", null, CancellationToken.None);
        Assert.Equal("https://app.example.com/", _configStore.Config.WebUrl); // the earlier good value stays
    }

    [Fact]
    public async Task Pair_stores_the_credential_and_never_returns_it()
    {
        _secrets.Credential = null;
        _api.PairAnswer = new PairResponse("AG1", "PL1", new Secret(Credential), "https://api.example.com");

        var outcome = await _control.PairAsync("ABCDEF12", "Desk PC", null, CancellationToken.None);

        Assert.True(outcome.Ok);
        Assert.Equal(Credential, _secrets.Credential?.Reveal() ?? string.Empty);
        Assert.Equal("https://api.example.com", _configStore.Config.ApiBaseUrl);
        Assert.Equal("Desk PC", _configStore.Config.MachineName);
        // The answer the pipe sends out must not hold the credential.
        Assert.DoesNotContain(Credential, outcome.Message ?? string.Empty);
        Assert.DoesNotContain(Credential, outcome.AccountName ?? string.Empty);
    }

    [Fact]
    public async Task Pause_and_resume_are_stored_in_the_config()
    {
        await _control.PauseAsync(null, CancellationToken.None);
        Assert.True(_configStore.Config.Paused);

        await _control.ResumeAsync(CancellationToken.None);
        Assert.False(_configStore.Config.Paused);
    }

    [Fact]
    public async Task Unpair_deletes_the_credential_and_clears_the_machine()
    {
        await _control.UnpairAsync(CancellationToken.None);

        Assert.Null(_secrets.Credential);
        Assert.Equal(1, _secrets.DeleteCount);
        Assert.Equal(string.Empty, _configStore.Config.ApiBaseUrl);
        Assert.Equal(string.Empty, _configStore.Config.MachineName);
    }

    [Fact]
    public async Task UnpairAsync_CallsServerThenClearsLocal()
    {
        var credentialWhenServerCalled = true;
        _api.OnUnpair = _ =>
        {
            // The server is told while the credential and the saved address still exist.
            credentialWhenServerCalled = _secrets.Credential is not null && _configStore.Config.MachineName == "Desk PC";
            return Task.CompletedTask;
        };

        var outcome = await _control.UnpairAsync(CancellationToken.None);

        Assert.Equal(["unpair"], _api.Events);
        Assert.True(credentialWhenServerCalled);
        Assert.True(outcome.ServerNotified);
        Assert.Equal(ControlAdapter.Unpaired, outcome.Message);
        Assert.Null(_secrets.Credential);
        Assert.Equal(string.Empty, _configStore.Config.ApiBaseUrl);
        Assert.Equal(string.Empty, _configStore.Config.MachineName);
    }

    [Theory]
    [MemberData(nameof(UnreachableErrors))]
    public async Task UnpairAsync_ServerUnreachable_StillClearsLocal(Exception error)
    {
        _api.UnpairError = error;

        var outcome = await _control.UnpairAsync(CancellationToken.None);

        Assert.False(outcome.ServerNotified);
        Assert.Contains("Remove", outcome.Message, StringComparison.Ordinal);
        Assert.Contains("web app", outcome.Message, StringComparison.Ordinal);
        Assert.Null(_secrets.Credential);
        Assert.Equal(string.Empty, _configStore.Config.MachineName);
        Assert.Contains(_log.Warnings, w => w.Contains("could not be told"));
        Assert.DoesNotContain(_log.All, l => l.Contains(Credential));
        Assert.DoesNotContain(outcome.Message, Credential, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnpairAsync_ServerError_NeverPutsTheCredentialInTheLog()
    {
        _api.UnpairError = new HttpRequestException("the call to https://x failed for " + Credential);

        await _control.UnpairAsync(CancellationToken.None);

        Assert.Contains(_log.Warnings, w => w.Contains("could not be told") && w.Contains("<hidden>"));
        Assert.DoesNotContain(_log.All, l => l.Contains("credential-value"));
    }

    public static TheoryData<Exception> UnreachableErrors() => new()
    {
        new HttpRequestException("no route"),
        new ConnectorApiException(0, "http.unreachable", "the API could not be reached"),
        new ConnectorApiException(500, "http.500", "server error"),
        new TaskCanceledException("timed out"),
    };

    [Fact]
    public async Task UnpairAsync_ServerNotAnswering_IsGivenUpOnAfterTheTimeout()
    {
        var control = new ControlAdapter(
            _loop, _api, _configStore, _secrets, _probe, "0.1.0",
            new DoctorRunner(_probe, _api, _secrets, _configStore, "0.1.0",
                _ => Task.FromResult(100L * 1024 * 1024 * 1024), (_, _) => Task.FromResult(true), null),
            "/tmp/logs", _address, development: false, _log) { UnpairServerTimeout = TimeSpan.FromMilliseconds(50) };
        _api.OnUnpair = token => Task.Delay(Timeout.Infinite, token);

        var outcome = await control.UnpairAsync(CancellationToken.None);

        Assert.False(outcome.ServerNotified);
        Assert.Null(_secrets.Credential);
    }

    [Fact]
    public async Task UnpairAsync_AlreadyRevoked_StillClears()
    {
        _api.UnpairError = new ConnectorApiException(401, "connector.revoked", "the credential was revoked");

        var outcome = await _control.UnpairAsync(CancellationToken.None);

        Assert.True(outcome.ServerNotified);
        Assert.Null(_secrets.Credential);
        Assert.Equal(string.Empty, _configStore.Config.ApiBaseUrl);
        Assert.Empty(_log.Warnings);
    }

    [Fact]
    public async Task UnpairAsync_WithNoCredential_DoesNotCallTheServer()
    {
        _secrets.Credential = null;

        var outcome = await _control.UnpairAsync(CancellationToken.None);

        Assert.Empty(_api.Events);
        Assert.True(outcome.ServerNotified);
    }

    [Fact]
    public async Task GetStatus_AfterUnpair_IsNotPaired()
    {
        // The loop was running: its snapshot says Idle, and nothing tells it the credential is gone but the unpairing.
        var api = new FakeConnectorApi();
        var loop = new WorkLoop(api, _probe, _runtime, new AssignmentValidator(), _power, _configStore, _secrets, "0.1.0", _log, _clock);
        var control = new ControlAdapter(
            loop, api, _configStore, _secrets, _probe, "0.1.0",
            new DoctorRunner(_probe, api, _secrets, _configStore, "0.1.0",
                _ => Task.FromResult(100L * 1024 * 1024 * 1024), (_, _) => Task.FromResult(true), null),
            "/tmp/logs", _address, development: false, _log);
        var run = loop.RunAsync(CancellationToken.None);
        while (loop.Snapshot.State != LoopState.Idle)
        {
            await Task.Delay(5);
        }

        await control.UnpairAsync(CancellationToken.None);
        var status = await control.GetStatusAsync(CancellationToken.None);

        Assert.Equal(ConnectorState.NotPaired, status.State);
        Assert.False(status.Paired);
        Assert.Null(status.AccountName);
        Assert.Null(status.Attention);

        for (var i = 0; i < 400 && !run.IsCompleted; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(5);
        }

        await run;
    }

    [Fact]
    public async Task GetStatus_WithoutACredential_IsNotPaired_WhateverTheLoopSaid()
    {
        _secrets.Credential = null;

        var status = await _control.GetStatusAsync(CancellationToken.None);

        Assert.Equal(ConnectorState.NotPaired, status.State);
        Assert.Null(status.Attention);
    }

    [Fact]
    public async Task Status_is_the_loop_snapshot_plus_the_machine_and_holds_no_credential()
    {
        var status = await _control.GetStatusAsync(CancellationToken.None);

        Assert.True(status.Paired);
        Assert.Equal("Desk PC", status.MachineName);
        Assert.Equal(ConnectorState.Idle, status.State);
        Assert.Single(status.Gpus);
        Assert.Equal("NVIDIA Test 0", status.Gpus[0].Name);
        Assert.DoesNotContain(Credential, status.ToString());
    }

    [Fact]
    public async Task Status_says_not_paired_when_the_credential_is_gone()
    {
        _secrets.Credential = null;

        var status = await _control.GetStatusAsync(CancellationToken.None);

        Assert.False(status.Paired);
        Assert.Equal(ConnectorState.NotPaired, status.State);
    }

    [Fact]
    public async Task Stop_current_run_asks_the_loop_and_says_whether_something_was_running()
    {
        Assert.False(await _control.StopCurrentRunAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Shutdown_answers_first_and_then_asks_the_host_to_stop()
    {
        var stopped = new TaskCompletionSource();
        var control = NewShutdownControl(() => stopped.TrySetResult());

        await control.ShutdownAsync(CancellationToken.None);

        // The answer is back before anything stops.
        Assert.False(stopped.Task.IsCompleted);
        Assert.Same(stopped.Task, await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(5))));
        Assert.Contains(_log.All, l => l.Contains("asked to exit"));
    }

    [Fact]
    public async Task Shutdown_stops_the_host_even_when_there_is_nothing_running()
    {
        var count = 0;
        var control = NewShutdownControl(() => Interlocked.Increment(ref count));

        await control.ShutdownAsync(CancellationToken.None);
        await WaitForAsync(() => Volatile.Read(ref count) == 1);

        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Once_an_exit_has_begun_the_status_says_the_connector_is_shutting_down()
    {
        var control = NewShutdownControl(() => { });

        await control.ShutdownAsync(CancellationToken.None);

        var refused = await Assert.ThrowsAsync<ControlRefusedException>(() => control.GetStatusAsync(CancellationToken.None));
        Assert.Equal(ControlMessages.ShuttingDown, refused.Message);
    }

    [Fact]
    public async Task The_runs_limit_ends_the_wait_and_the_host_is_stopped_anyway()
    {
        // A run that never settles on its own: the short limit lets the host stop regardless.
        var stopped = new TaskCompletionSource();
        var control = new ControlAdapter(
            _loop, _api, _configStore, _secrets, _probe, "0.1.0",
            new DoctorRunner(_probe, _api, _secrets, _configStore, "0.1.0",
                _ => Task.FromResult(100L * 1024 * 1024 * 1024), (_, _) => Task.FromResult(true), null),
            "/tmp/logs", _address, development: false, _log)
        {
            StopHost = () => stopped.TrySetResult(),
            ShutdownAnswerDelay = TimeSpan.FromMilliseconds(10),
            ShutdownRunsLimit = TimeSpan.FromMilliseconds(50),
        };

        await control.ShutdownAsync(CancellationToken.None);

        Assert.Same(stopped.Task, await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(5))));
    }

    private ControlAdapter NewShutdownControl(Action stopHost) => new(
        _loop, _api, _configStore, _secrets, _probe, "0.1.0",
        new DoctorRunner(_probe, _api, _secrets, _configStore, "0.1.0",
            _ => Task.FromResult(100L * 1024 * 1024 * 1024), (_, _) => Task.FromResult(true), null),
        "/tmp/logs", _address, development: false, _log)
    {
        StopHost = stopHost,
        ShutdownAnswerDelay = TimeSpan.FromMilliseconds(150),
    };

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!condition() && Environment.TickCount64 < deadline)
        {
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Pair_without_an_address_and_with_the_placeholder_is_refused_before_any_call()
    {
        // The window sends no address; a build made without one holds the placeholder. Nothing may be sent to it.
        _address.Current = new Uri(OccipLab.Connector.Cli.Defaults.PlaceholderApiBaseUrl);
        _secrets.Credential = null;
        _api.PairAnswer = new PairResponse("AG1", "PL1", new Secret(Credential), "https://api.example.com");

        var control = new ControlAdapter(
            _loop, _api, _configStore, _secrets, _probe, "0.1.0",
            new DoctorRunner(_probe, _api, _secrets, _configStore, "0.1.0",
                _ => Task.FromResult(100L * 1024 * 1024 * 1024), (_, _) => Task.FromResult(true), null),
            "/tmp/logs", _address, development: false, _log, bakedApiUrl: OccipLab.Connector.Cli.Defaults.PlaceholderApiBaseUrl);

        var outcome = await control.PairAsync("ABCDEF12", "Desk PC", null, CancellationToken.None);

        Assert.False(outcome.Ok);
        Assert.Equal(OccipLab.Connector.Cli.ApiUrlPolicy.NoAddressMessage, outcome.Message);
        Assert.Contains("no API address", outcome.Message);
        Assert.Empty(_api.Pairs);
        Assert.Null(_secrets.Credential);
    }

    [Fact]
    public async Task Pair_without_an_address_and_with_a_real_default_pairs()
    {
        _address.Current = new Uri("https://api.example.com");
        _secrets.Credential = null;
        _api.PairAnswer = new PairResponse("AG1", "PL1", new Secret(Credential), "https://api.example.com");

        var outcome = await _control.PairAsync("ABCDEF12", "Desk PC", null, CancellationToken.None);

        Assert.True(outcome.Ok);
        Assert.Single(_api.Pairs);
    }

    [Theory]
    [InlineData("http://api.hosted.test")]
    [InlineData("https://localhost:8000")]
    [InlineData("https://127.0.0.1:8000")]
    [InlineData("https://other.test")]
    public async Task Pair_with_a_server_named_address_that_is_http_or_loopback_is_not_accepted(string named)
    {
        _secrets.Credential = null;
        _api.PairAnswer = new PairResponse("AG1", "PL1", new Secret(Credential), named);

        var outcome = await _control.PairAsync("ABCDEF12", "Desk PC", null, CancellationToken.None);

        Assert.False(outcome.Ok);
        Assert.Equal(PairFailure.ServerAddressRefused, outcome.Message);
        Assert.Equal(new Uri("https://api.current.test"), _address.Current); // the address is not moved
        Assert.Null(_secrets.Credential);
        Assert.NotEqual(named, _configStore.Config.ApiBaseUrl);
    }
}
