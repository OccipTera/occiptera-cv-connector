using OccipLab.Connector.Api;

namespace OccipLab.Connector.Core.Tests.Fakes;

/// <summary>
/// The connector API as the loop sees it: every call is recorded in order, and the test decides what each call answers or throws.
/// </summary>
public sealed class FakeConnectorApi : IConnectorApi
{
    public sealed record ApiCall(string Name, object? Argument);

    public List<ApiCall> Calls { get; } = [];

    public List<OfferRequest> Offers { get; } = [];

    public List<HeartbeatRequest> Heartbeats { get; } = [];

    public List<string> Releases { get; } = [];

    public List<StoppedRequest> Stopped { get; } = [];

    /// <summary>For each release and stopped report: was the token it was sent with already cancelled? (A report sent with a cancelled token never leaves the machine.)</summary>
    public List<bool> SettlementTokenWasCancelled { get; } = [];

    /// <summary>Queued assignments for <c>assignments:next</c>; an empty queue answers 204 (null).</summary>
    public Queue<Assignment?> Assignments { get; } = new();

    public Func<HeartbeatRequest, HeartbeatResponse> HeartbeatAnswer { get; set; } = _ =>
        new HeartbeatResponse("0.1.0", 25, 30, false, null, ["tracking.run"], new Dictionary<string, string> { ["tracking"] = "1.0.0" });

    public Exception? HeartbeatError { get; set; }

    public Exception? NextAssignmentError { get; set; }

    /// <summary>Every <c>GET /bundles/{role}</c> asked for, in order.</summary>
    public List<(string Role, string Platform)> BundleRequests { get; } = [];

    /// <summary>The answer per (role, platform); null means "no bundle is published" (HTTP 404).</summary>
    public Func<string, string, BundleLinks?> BundleAnswer { get; set; } = (_, _) => null;

    public Exception? BundleError { get; set; }

    public Task<PairResponse> PairAsync(PairRequest request, CancellationToken cancellationToken)
    {
        Calls.Add(new ApiCall("pair", request));
        throw new NotSupportedException("the loop does not pair");
    }

    public Task<HeartbeatResponse> HeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken)
    {
        Calls.Add(new ApiCall("heartbeat", request));
        Heartbeats.Add(request);
        if (HeartbeatError is not null)
        {
            throw HeartbeatError;
        }

        return Task.FromResult(HeartbeatAnswer(request));
    }

    public Task<Assignment?> NextAssignmentAsync(OfferRequest offer, CancellationToken cancellationToken)
    {
        Calls.Add(new ApiCall("next", offer));
        Offers.Add(offer);
        if (NextAssignmentError is not null)
        {
            throw NextAssignmentError;
        }

        return Task.FromResult(Assignments.Count > 0 ? Assignments.Dequeue() : null);
    }

    /// <summary>When set, the unpair call fails with it (after being recorded).</summary>
    public Exception? UnpairError { get; set; }

    public Task UnpairAsync(CancellationToken cancellationToken)
    {
        Calls.Add(new ApiCall("unpair", null));
        return UnpairError is null ? Task.CompletedTask : throw UnpairError;
    }

    public Task ReleaseAsync(string attemptId, ReleaseRequest request, CancellationToken cancellationToken)
    {
        Calls.Add(new ApiCall("release", request));
        Releases.Add(attemptId);
        SettlementTokenWasCancelled.Add(cancellationToken.IsCancellationRequested);
        return Task.CompletedTask;
    }

    public Task StoppedAsync(string attemptId, StoppedRequest request, CancellationToken cancellationToken)
    {
        Calls.Add(new ApiCall("stopped", request));
        Stopped.Add(request);
        SettlementTokenWasCancelled.Add(cancellationToken.IsCancellationRequested);
        if (StoppedError is not null)
        {
            throw StoppedError;
        }

        return Task.CompletedTask;
    }

    /// <summary>When set, the stopped report fails with it (after being recorded).</summary>
    public Exception? StoppedError { get; set; }

    public Task<BundleLinks?> GetBundleAsync(string role, string platform, CancellationToken cancellationToken)
    {
        Calls.Add(new ApiCall("bundle", (role, platform)));
        BundleRequests.Add((role, platform));
        if (BundleError is not null)
        {
            throw BundleError;
        }

        return Task.FromResult(BundleAnswer(role, platform));
    }
}
