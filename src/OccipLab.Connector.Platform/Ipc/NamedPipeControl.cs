using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using OccipLab.Connector.Ipc;

namespace OccipLab.Connector.Platform.Ipc;

/// <summary>Who is on the other end of an accepted pipe connection, decided by the operating system.</summary>
public interface ICallerResolver
{
    CallerKind Resolve(NamedPipeServerStream pipe);
}

/// <summary>
/// Windows: the caller's own token, read while impersonating it. A network logon is <see cref="CallerKind.Other"/>; a person signed in at this machine
/// (the INTERACTIVE group) is <see cref="CallerKind.Interactive"/>, and <see cref="CallerKind.Administrator"/> when that token is an elevated administrator.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsCallerResolver : ICallerResolver
{
    public CallerKind Resolve(NamedPipeServerStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        var kind = CallerKind.Other;
        pipe.RunAsClient(() =>
        {
            using var identity = WindowsIdentity.GetCurrent();
            kind = Classify(identity);
        });
        return kind;
    }

    internal static CallerKind Classify(WindowsIdentity identity)
    {
        var groups = identity.Groups ?? [];
        var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        var interactive = new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);
        if (identity.IsAnonymous || groups.Contains(network) || !groups.Contains(interactive))
        {
            return CallerKind.Other;
        }

        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) ? CallerKind.Administrator : CallerKind.Interactive;
    }
}

/// <summary>
/// The service's end of the local control pipe (04 section 2a). The pipe's own access list is the first gate: the service account, SYSTEM and
/// Administrators have full control, people signed in at this machine can read and write, and network logons are denied outright; .NET also refuses remote
/// clients. The operation's own policy (<see cref="PipePolicy"/>) is the second. One request per connection, one JSON line each way.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NamedPipeControlServer(string pipeName, ControlDispatcher dispatcher, ICallerResolver resolver)
{
    public const string DefaultName = "OccipLabConnector";

    public static PipeSecurity BuildSecurity()
    {
        var security = new PipeSecurity();
        // The account the service runs as made the pipe and must be able to open the next instance of it for the next caller.
        using (var self = WindowsIdentity.GetCurrent())
        {
            if (self.User is { } owner)
            {
                security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.FullControl, AccessControlType.Allow));
            }
        }

        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.ReadWrite, AccessControlType.Deny));
        return security;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var first = true;
        while (!cancellationToken.IsCancellationRequested)
        {
            // The first instance must be the one that creates the name: if another program got there first, the service says so and does not
            // pretend to listen (clients also check who answers, see PipeServerIdentity).
            var options = first ? PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance : PipeOptions.Asynchronous;
            NamedPipeServerStream pipe;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(
                    pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    options, 4096, 4096, BuildSecurity());
            }
            catch (Exception ex) when (first && ex is UnauthorizedAccessException or IOException)
            {
                throw new InvalidOperationException("The connector's control pipe name is already taken by another program.", ex);
            }

            first = false;
            try
            {
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                return;
            }

            _ = Task.Run(() => ServeAsync(pipe, cancellationToken), CancellationToken.None);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                // A caller that does not finish its request in a few seconds is cut off: a stuck client must not hold the service.
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(TimeSpan.FromSeconds(15));
                var line = await LineReader.ReadLineAsync(pipe, limit.Token).ConfigureAwait(false);
                // Windows can only name the client of a pipe after the server has read from it (ImpersonateNamedPipeClient fails before that), so
                // the caller is identified after the request is read and before anything in it is acted on.
                var caller = resolver.Resolve(pipe);
                var answer = line is null
                    ? "{\"ok\":false,\"error\":\"The request is too large.\"}"
                    : await dispatcher.HandleAsync(line, caller, limit.Token).ConfigureAwait(false);
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(answer + "\n"), limit.Token).ConfigureAwait(false);
                await pipe.FlushAsync(limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException or UnauthorizedAccessException)
            {
                // The client went away, was too slow, or could not be identified: nothing to answer.
            }
        }
    }
}

/// <summary>Reads one bounded line from a stream.</summary>
internal static class LineReader
{
    /// <summary>One line, at most <see cref="PipeJson.MaxLineBytes"/> bytes; null when it is longer (the rest is not read).</summary>
    internal static async Task<string?> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new List<byte>(256);
        var one = new byte[1];
        while (await stream.ReadAsync(one, cancellationToken).ConfigureAwait(false) == 1)
        {
            if (one[0] == (byte)'\n')
            {
                break;
            }

            buffer.Add(one[0]);
            if (buffer.Count > PipeJson.MaxLineBytes)
            {
                return null;
            }
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}

/// <summary>The client end, used by the tray and the command line: one request, one answer.</summary>
public static class NamedPipeControlClient
{
    public static async Task<string> CallAsync(string pipeName, string requestLine, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(limit.Token).ConfigureAwait(false);
        if (OperatingSystem.IsWindows())
        {
            // Nothing, least of all a pairing code, is sent before the program on the other end is known to be the connector.
            PipeServerIdentity.Verify(pipe);
        }

        await pipe.WriteAsync(Encoding.UTF8.GetBytes(requestLine + "\n"), limit.Token).ConfigureAwait(false);
        await pipe.FlushAsync(limit.Token).ConfigureAwait(false);
        return await LineReader.ReadLineAsync(pipe, limit.Token).ConfigureAwait(false) ?? string.Empty;
    }
}
