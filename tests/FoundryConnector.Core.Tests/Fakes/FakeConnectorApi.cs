using FoundryConnector.Api;

namespace FoundryConnector.Core.Tests.Fakes;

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
        return Task.CompletedTask;
    }
}
