using OccipLab.Connector.Api;
using OccipLab.Connector.Config;
using OccipLab.Connector.Doctor;
using OccipLab.Connector.Http;
using OccipLab.Connector.Ipc;
using OccipLab.Connector.Platform;
using OccipLab.Connector.Security;
using OccipLab.Connector.Workloop;

namespace OccipLab.Connector.Cli.Host;

/// <summary>
/// The service's end of the control pipe (Q35): what the tray and the command line ask of the running service, answered from the
/// work loop, the config and the machine. Nothing that goes out can hold a credential: the pair answer names the machine, never
/// the credential, and the status is the loop's snapshot plus the machine's GPUs.
/// </summary>
public sealed class ControlAdapter(
    WorkLoop loop,
    IConnectorApi api,
    IConfigStore configStore,
    ISecretStore secrets,
    IGpuProbe probe,
    string version,
    DoctorRunner checks,
    string logsFolder,
    ApiAddress address,
    bool development,
    ILog? log = null,
    IClock? clock = null,
    IRuntimeDownloads? downloads = null,
    string? bakedApiUrl = null) : IConnectorControl
{
    /// <summary>What a window can show: more is cut, so an answer always fits the pipe's line (<see cref="PipeJson.MaxLineBytes"/>).</summary>
    public const int MaxRuns = 8;

    public const int MaxGpus = 16;

    public const int MaxRuntimes = 8;

    public const int MaxNameLength = 80;

    private const int MaxWordLength = 64;

    private const int EnvelopeBytes = 1024;

    /// <summary>The longest names and words, tried in turn until the encoded status fits the pipe line.</summary>
    private static readonly (int Names, int Words)[] Budgets = [(MaxNameLength, MaxWordLength), (40, 32), (20, 16), (8, 8), (2, 2)];

    public const string RuntimesNotAvailable = "Runtime downloads are not available in this version.";

    public const string RunNotHeld = "That job is no longer running here.";

    public const string GpuNotHere = "That GPU is not on this computer.";

    private DateTimeOffset Now => clock?.UtcNow ?? DateTimeOffset.UtcNow;

    private volatile bool _shuttingDown;

    public async Task<StatusDto> GetStatusAsync(CancellationToken cancellationToken)
    {
        if (_shuttingDown)
        {
            throw new ControlRefusedException(ControlMessages.ShuttingDown);
        }

        var config = await configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var gpus = await probe.ProbeAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = loop.Snapshot;
        var runs = (snapshot.Runs ?? []).Take(MaxRuns).ToList();
        var now = Now;
        downloads?.RefreshIfStale();
        var runtimes = (downloads?.GetStatuses() ?? [])
            .Take(MaxRuntimes)
            .ToList();
        var credential = await secrets.LoadCredentialAsync(cancellationToken).ConfigureAwait(false);
        var paired = credential is not null && !credential.Value.IsEmpty;

        // The loop's snapshot says NotPaired until its first tick; a paired machine that has not ticked yet is simply idle.
        // Without a credential the machine is not paired, whatever the loop last said (it may not have noticed an unpairing yet).
        var state = !paired ? LoopState.NotPaired : snapshot.State == LoopState.NotPaired ? LoopState.Idle : snapshot.State;

        StatusDto Build(int names, int words) => new StatusDto(
            State: state switch
            {
                LoopState.NotPaired => ConnectorState.NotPaired,
                LoopState.Idle => ConnectorState.Idle,
                LoopState.Preparing => ConnectorState.Preparing,
                LoopState.Busy => ConnectorState.Busy,
                LoopState.Paused => ConnectorState.Paused,
                _ => ConnectorState.NeedsAttention,
            },
            MachineName: Cut(config.MachineName, names) ?? string.Empty,
            AccountName: paired ? Cut(config.MachineName, names) : null,
            Paired: paired,
            Paused: config.IsPausedAt(now),
            PausedUntil: config.IsPausedAt(now) ? config.PausedUntil : null,
            Gpus: gpus.Take(MaxGpus)
                .Select(g => new GpuStatus(
                    Cut(g.Name, names) ?? string.Empty,
                    g.VramMb,
                    g.FreeVramMb,
                    string.IsNullOrWhiteSpace(g.Driver) ? null : Cut(g.Driver, words),
                    g.Uuid,
                    !config.IsGpuDisabled(g.Uuid),
                    Cut(runs.FirstOrDefault(r => r.GpuUuids.Any(u => string.Equals(u, g.Uuid, StringComparison.OrdinalIgnoreCase)))?.Kind, words)))
                .ToList(),
            CurrentRun: runs.FirstOrDefault() is { } first
                ? new CurrentRunStatus(Cut(first.JobName, names) ?? Cut(first.Kind, words) ?? string.Empty, Cut(first.Kind, words) ?? string.Empty, Percent(first.Percent) ?? 0)
                : null,
            Preparing: downloads?.GetActivePreparing(),
            Attention: paired ? Cut(snapshot.LastError, names * 2) : null,
            ConnectorVersion: version,
            WebUrl: config.WebUrl,
            Runs: runs.Select(r => new RunStatus(
                    r.AttemptId,
                    Cut(r.Kind, words) ?? string.Empty,
                    Cut(r.JobName, names),
                    Percent(r.Percent),
                    Cut(r.Stage, words),
                    r.CurrentFrame,
                    r.TotalFrames,
                    r.Stopping ? RunPhase.Stopping : r.Started ? RunPhase.Running : RunPhase.Preparing,
                    r.StartedAt))
                .ToList(),
            Runtimes: runtimes
                .Select(r => r with { Role = Cut(r.Role, words) ?? string.Empty, Version = Cut(r.Version, words) ?? string.Empty, Problem = Cut(r.Problem, words * 2), WaitingJobKind = Cut(r.WaitingJobKind, words) })
                .ToList());

        // The answer must fit the pipe's line in encoded bytes, not characters (a name of non-ASCII letters is several bytes each, and more once escaped): when the worst case would not, every free text is cut shorter until it does.
        foreach (var (names, words) in Budgets)
        {
            var status = Build(names, words);
            if (System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(status, PipeJson.Options).Length <= PipeJson.MaxLineBytes - EnvelopeBytes)
            {
                return status;
            }
        }

        return Build(0, 0);
    }

    private static string? Cut(string? text, int length) =>
        text is null ? null : text.Length <= length ? text : text[..length];

    private static double? Percent(double? value) =>
        value is { } v && double.IsFinite(v) ? Math.Clamp(v, 0, 100) : null;

    public async Task PauseAsync(DateTimeOffset? until, CancellationToken cancellationToken)
    {
        var config = await configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (until is { } end && end <= Now)
        {
            throw new ControlRefusedException("That time has already passed.");
        }

        // The pause's end is kept: the loop resumes by itself when it passes.
        await configStore.SaveAsync(config with { Paused = true, PausedUntil = until }, cancellationToken).ConfigureAwait(false);
    }

    public async Task ResumeAsync(CancellationToken cancellationToken)
    {
        var config = await configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        await configStore.SaveAsync(config with { Paused = false, PausedUntil = null }, cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> StopCurrentRunAsync(CancellationToken cancellationToken)
    {
        var running = loop.Snapshot.CurrentRun is not null;
        loop.StopCurrentRun();
        return Task.FromResult(running);
    }

    public Task<bool> StopRunAsync(string attemptId, bool force, CancellationToken cancellationToken)
    {
        // The loop knows its runs: an attempt it does not hold is refused in words, and nothing is stopped.
        if (!loop.StopRun(attemptId, force))
        {
            throw new ControlRefusedException(RunNotHeld);
        }

        return Task.FromResult(true);
    }

    public async Task SetGpuEnabledAsync(string uuid, bool enabled, CancellationToken cancellationToken)
    {
        var gpus = await probe.ProbeAsync(cancellationToken).ConfigureAwait(false);
        var gpu = gpus.FirstOrDefault(g => string.Equals(g.Uuid, uuid, StringComparison.OrdinalIgnoreCase))
            ?? throw new ControlRefusedException(GpuNotHere);

        var config = await configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var others = config.DisabledGpuUuids.Where(u => !string.Equals(u, gpu.Uuid, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!enabled)
        {
            others.Add(gpu.Uuid);
        }

        await configStore.SaveAsync(config with { DisabledGpuUuids = others }, cancellationToken).ConfigureAwait(false);
    }

    public Task RuntimeDownloadAsync(string role, CancellationToken cancellationToken) => downloads is null ? NotAvailable() : downloads.DownloadAsync(role, cancellationToken);

    public Task RuntimePauseAsync(string role, CancellationToken cancellationToken) => downloads is null ? NotAvailable() : downloads.PauseAsync(role, cancellationToken);

    public Task RuntimeResumeAsync(string role, CancellationToken cancellationToken) => downloads is null ? NotAvailable() : downloads.ResumeAsync(role, cancellationToken);

    public Task RuntimeStopAsync(string role, CancellationToken cancellationToken) => downloads is null ? NotAvailable() : downloads.StopAsync(role, cancellationToken);

    /// <summary>The answer of a service started without a download manager: a refusal in words.</summary>
    private static Task NotAvailable() => Task.FromException(new ControlRefusedException(RuntimesNotAvailable));

    public async Task<PairOutcome> PairAsync(string code, string machineName, string? apiBaseUrl, CancellationToken cancellationToken)
    {
        var config = await configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var previous = address.Current;

        // Outside --dev the code only ever goes to the address built into this copy, never to the stored or a given one.
        // In dev the given address, or the current one, is used.
        var baked = bakedApiUrl ?? Defaults.ApiBaseUrl;
        var target = development ? (apiBaseUrl ?? previous.ToString()) : baked;
        if (ApiUrlPolicy.MustNotBeUsed(target, development))
        {
            log?.Warning("the pairing was refused: this build has no API address");
            return new PairOutcome(false, ApiUrlPolicy.NoAddressMessage, null);
        }

        if (apiBaseUrl is not null || !development)
        {
            // The address given is checked by the rules a start applies (https, not this computer, unless in development mode) and, outside
            // development, must be the built-in one; it is then used for this pairing.
            try
            {
                if (apiBaseUrl is not null)
                {
                    ApiUrlPolicy.EnforcePairTarget(apiBaseUrl, development, baked);
                }

                address.Current = new Uri(development ? apiBaseUrl! : ApiUrlPolicy.EnforcePairTarget(baked, development, baked));
            }
            catch (UsageException ex)
            {
                address.Current = previous;
                return new PairOutcome(false, ex.Message, null);
            }
        }

        PairResponse response;
        try
        {
            response = await api.PairAsync(
                new PairRequest(code, new MachineInfo(machineName, "windows", "", "x64", version)), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ConnectorApiException ex)
        {
            address.Current = previous;
            log?.Warning($"the pairing failed ({ex.StatusCode} {ex.Code}): {Cause(ex)}");
            // The server's own answer, put in words for the person at the window; one message for a wrong, used or expired code (02 section 3).
            return new PairOutcome(false, PairFailure.Describe(ex), null);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            address.Current = previous;
            log?.Warning($"the pairing failed: {Cause(ex)}");
            return new PairOutcome(false, PairFailure.ServerUnreachable, null);
        }

        // From now on the connector talks to the address the server named, under the rules a start applies to it (https, not this computer).
        // An address that cannot be read is refused as well: it would be saved and stop the next start.
        try
        {
            if (!Uri.TryCreate(response.ApiBaseUrl, UriKind.Absolute, out var named))
            {
                throw new UsageException("the server named an address that is not valid");
            }

            ApiUrlPolicy.EnforcePairTarget(response.ApiBaseUrl, development, baked);
            if (ApiUrlPolicy.MustNotBeUsed(response.ApiBaseUrl, development))
            {
                throw new UsageException("the server named an address that cannot be reached");
            }

            address.Current = named;
        }
        catch (UsageException ex)
        {
            address.Current = previous;
            log?.Warning($"the pairing was refused: the address the server named is not acceptable ({ex.Message})");
            return new PairOutcome(false, PairFailure.ServerAddressRefused, null);
        }

        // The credential goes to the secret store and nowhere else; the answer names the machine, never the credential.
        await secrets.SaveCredentialAsync(response.Credential, cancellationToken).ConfigureAwait(false);
        await configStore.SaveAsync(
            config with { ApiBaseUrl = response.ApiBaseUrl, MachineName = machineName, WebUrl = WebAddress.OrNull(response.WebUrl) ?? config.WebUrl }, cancellationToken)
            .ConfigureAwait(false);

        return new PairOutcome(true, $"Paired as {machineName}", machineName);
    }

    /// <summary>The chain of exception types and messages, for the log: why a connection failed (a name that does not resolve, a certificate, a refused port).</summary>
    private static string Cause(Exception exception)
    {
        var parts = new List<string>();
        for (var e = exception; e is not null && parts.Count < 5; e = e.InnerException)
        {
            parts.Add($"{e.GetType().Name}: {e.Message}");
        }

        return LogSanitizer.Redact(string.Join(" <- ", parts));
    }

    /// <summary>How long the server is given to answer the unpairing before the machine is unlinked here anyway.</summary>
    public TimeSpan UnpairServerTimeout { get; init; } = TimeSpan.FromSeconds(8);

    public const string Unpaired = "The machine is unpaired; its credential is gone.";

    public const string UnpairedServerNotTold =
        "This computer is unlinked here, but the server could not be reached. Remove it in the web app (Linked Resources, Remove) so it no longer shows there.";

    public async Task<UnpairOutcome> UnpairAsync(CancellationToken cancellationToken)
    {
        // The server is told first, while the credential still exists: only the credential can say which machine to forget. A server that
        // cannot be reached never blocks the unlinking here; the person is told to remove the entry in the web app instead.
        var notified = true;
        var credential = await secrets.LoadCredentialAsync(cancellationToken).ConfigureAwait(false);
        if (credential is not null && !credential.Value.IsEmpty)
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(UnpairServerTimeout);
                await api.UnpairAsync(limit.Token).ConfigureAwait(false);
            }
            catch (ConnectorApiException ex) when (ex.Revoked)
            {
                // The server had already forgotten this machine: nothing is left to tell it.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
            {
                notified = false;
                log?.Warning($"the server could not be told about the unpairing: {Cause(ex)}");
            }
        }

        await secrets.DeleteCredentialAsync(cancellationToken).ConfigureAwait(false);
        var config = await configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        await configStore.SaveAsync(config with { ApiBaseUrl = string.Empty, MachineName = string.Empty }, cancellationToken)
            .ConfigureAwait(false);

        // The loop read the credential when it started: it is told to end its runs and stop, and the status reads NotPaired from now on.
        loop.ResetAfterUnpair();
        return new UnpairOutcome(notified, notified ? Unpaired : UnpairedServerNotTold);
    }

    public async Task<IReadOnlyList<CheckResult>> RunChecksAsync(CancellationToken cancellationToken)
    {
        var results = await checks.RunAllAsync(cancellationToken).ConfigureAwait(false);
        return results.Select(c => new CheckResult(c.Name, c.Passed, c.Fix)).ToList();
    }

    public Task<string> GetLogsFolderAsync(CancellationToken cancellationToken) => Task.FromResult(logsFolder);

    /// <summary>What ends the host: the console run's token or the Windows service's lifetime. Set by the host; null in a test without one.</summary>
    public Action? StopHost { get; set; }

    /// <summary>How long the answer has to reach the pipe before the stop begins.</summary>
    public TimeSpan ShutdownAnswerDelay { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>The longest the runs are given to end as stopped by the user before the host stops anyway (the loop's own grace applies after).</summary>
    public TimeSpan ShutdownRunsLimit { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// The tray's Exit: answers at once, then ends every run as stopped by the user (the server offers a re-run), waits for them to settle, and
    /// asks the host to stop. The stop is clean, so the service manager does not count it as a failure and does not restart the service.
    /// </summary>
    public Task ShutdownAsync(CancellationToken cancellationToken)
    {
        log?.Info("the connector was asked to exit");
        _shuttingDown = true;
        // No new work from here on, before any run is ended, so nothing claimed late can slip in.
        loop.BeginExit();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ShutdownAnswerDelay).ConfigureAwait(false);
                var limit = Now + ShutdownRunsLimit;
                while ((loop.Snapshot.Runs ?? []).Count > 0 && Now < limit)
                {
                    // Idempotent: a run that arrived between two looks is stopped by the next one.
                    if ((loop.Snapshot.Runs ?? []).Any(r => !r.Stopping))
                    {
                        loop.StopCurrentRun();
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                log?.Warning($"the runs could not be ended before exit: {ex.GetType().Name}");
            }
            finally
            {
                StopHost?.Invoke();
            }
        }, CancellationToken.None);
        return Task.CompletedTask;
    }
}

/// <summary>What a failed pairing says to the person, in words with the fix (04 section 2a). Nothing of the server's answer but its code is used.</summary>
public static class PairFailure
{
    public const string ServerAddressRefused =
        "The server named an address this connector will not use. Nothing was saved and the code is used up: make a new code in the web app and try again. If it keeps happening, tell whoever runs the server.";

    public const string WrongOrExpiredCode =
        "That code did not work. It may have expired or been used already: make a new one in the web app.";

    public const string TooManyTries = "Too many tries. Wait a minute, then try again.";

    public const string UpdateRequired = "This connector is too old for the server. Update the connector, then try again.";

    public const string ServerUnreachable =
        "The OccipLab server cannot be reached. Check the connection, and the proxy setting, then try again.";

    public const string Refused = "The server refused the pairing. Try again, and see the connector's log if it keeps happening.";

    public static string Describe(ConnectorApiException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception.Code == "connector.pairing_code_invalid")
        {
            return WrongOrExpiredCode;
        }

        // The client reports a connection that never reached the server as status 0 with this code: that is not a refusal.
        if (exception.Code == "http.unreachable")
        {
            return ServerUnreachable;
        }

        return exception.StatusCode switch
        {
            429 => TooManyTries,
            426 => UpdateRequired,
            _ => Refused,
        };
    }
}
