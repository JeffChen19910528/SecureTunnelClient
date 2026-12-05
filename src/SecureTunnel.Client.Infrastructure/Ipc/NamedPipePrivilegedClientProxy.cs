using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using SecureTunnel.Client.Core.Client;
using SecureTunnel.Client.Core.Client.Ipc;
using SecureTunnel.Client.Core.Configuration;
using SecureTunnel.Client.Core.Models;
using SecureTunnel.Client.Core.WireGuard;

namespace SecureTunnel.Client.Infrastructure.Ipc;

/// <summary>
/// WPF-facing <see cref="IPrivilegedClientService"/> implementation backed
/// by the Named Pipe transport. Opens a fresh <see cref="NamedPipeClientStream"/>
/// per call (no long-lived connection held across calls) so a service
/// restart between calls is handled naturally - the next call simply
/// reconnects. Never sends or expects a private key or preshared key
/// anywhere in the request/response envelope.
/// </summary>
public sealed class NamedPipePrivilegedClientProxy : IPrivilegedClientService
{
    private readonly string _pipeName;
    private readonly Func<PipeStream, bool> _isTrustedServer;

    public NamedPipePrivilegedClientProxy()
        : this(PipeProtocol.PipeName, IsOwnedByServiceAccount)
    {
    }

    public NamedPipePrivilegedClientProxy(string pipeName, Func<PipeStream, bool> isTrustedServer)
    {
        _pipeName = pipeName;
        _isTrustedServer = isTrustedServer;
    }

    /// <summary>
    /// Imported configuration text contains the private key, so it is only sent to a pipe created by the service
    /// (SYSTEM) or an elevated administrator - not to a process that merely claimed the pipe name first.
    /// </summary>
    public static bool IsOwnedByServiceAccount(PipeStream pipe)
    {
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        return owner is not null &&
               (owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
    }

    public Task<PrivilegedClientResult> ValidateConfigurationAsync(string rawConfigText, CancellationToken cancellationToken) =>
        SendAsync(new PipeRequestEnvelope("ValidateConfiguration", ClientId: string.Empty, rawConfigText), cancellationToken);

    public Task<PrivilegedClientResult> ConnectAsync(string clientId, CancellationToken cancellationToken) =>
        SendAsync(new PipeRequestEnvelope("Connect", clientId, RawConfigText: null), cancellationToken);

    public Task<PrivilegedClientResult> DisconnectAsync(string clientId, CancellationToken cancellationToken) =>
        SendAsync(new PipeRequestEnvelope("Disconnect", clientId, RawConfigText: null), cancellationToken);

    public Task<PrivilegedClientResult> GetStatusAsync(string clientId, CancellationToken cancellationToken) =>
        SendAsync(new PipeRequestEnvelope("Status", clientId, RawConfigText: null), cancellationToken);

    private async Task<PrivilegedClientResult> SendAsync(PipeRequestEnvelope request, CancellationToken cancellationToken)
    {
        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        callCts.CancelAfter(TimeSpan.FromMilliseconds(PipeProtocol.ClientCallTimeoutMs));

        // Identification: the service may learn who is calling but cannot act as the caller.
        await using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);

        try
        {
            await client.ConnectAsync(PipeProtocol.ClientConnectTimeoutMs, callCts.Token);
        }
        catch (TimeoutException)
        {
            return Unavailable("The SecureTunnel Connect service is not responding.");
        }
        catch (System.IO.FileNotFoundException)
        {
            return Unavailable("The SecureTunnel Connect service is not running.");
        }
        catch (UnauthorizedAccessException)
        {
            return new PrivilegedClientResult(false, WireGuardOutcome.AccessDenied, "AccessDenied", "Access to the SecureTunnel Connect service was denied.", null);
        }

        try
        {
            if (!_isTrustedServer(client))
            {
                return new PrivilegedClientResult(false, WireGuardOutcome.AccessDenied, "UntrustedService", "The SecureTunnel Connect service could not be verified. Nothing was sent.", null);
            }

            var requestJson = JsonSerializer.Serialize(request, PipeJsonOptions.Default);
            if (System.Text.Encoding.UTF8.GetByteCount(requestJson) > PipeProtocol.MaxMessageSizeBytes)
            {
                return new PrivilegedClientResult(false, WireGuardOutcome.InvalidRequest, "InvalidRequest", "The configuration file is too large.", null);
            }

            await PipeFraming.WriteFrameAsync(client, requestJson, callCts.Token);

            var responseJson = await PipeFraming.ReadFrameAsync(client, callCts.Token);
            var response = JsonSerializer.Deserialize<PipeResponseEnvelope>(responseJson, PipeJsonOptions.Default);

            if (response is null)
            {
                return new PrivilegedClientResult(false, WireGuardOutcome.InvalidRequest, "InvalidResponse", "The service returned an unreadable response.", null);
            }

            ConfigurationSummary? configuration = response.ConfigClientId is not null
                ? new ConfigurationSummary(
                    response.ConfigClientId,
                    response.ConfigGatewayEndpoint ?? string.Empty,
                    response.ConfigInterfaceAddress ?? string.Empty,
                    response.ConfigAllowedIPs ?? [])
                : null;

            return new PrivilegedClientResult(
                response.Success,
                Enum.TryParse<WireGuardOutcome>(response.Outcome, out var outcome) ? outcome : WireGuardOutcome.Unknown,
                response.ErrorCode,
                response.UserSafeMessage,
                response.ObservedState is not null && Enum.TryParse<ClientState>(response.ObservedState, out var state) ? state : null,
                configuration);
        }
        catch (OperationCanceledException)
        {
            return new PrivilegedClientResult(false, WireGuardOutcome.PipeConnectionFailed, "Timeout", "The request to the SecureTunnel Connect service timed out.", null);
        }
        catch (UnauthorizedAccessException)
        {
            return new PrivilegedClientResult(false, WireGuardOutcome.AccessDenied, "UntrustedService", "The SecureTunnel Connect service could not be verified.", null);
        }
        catch (IOException)
        {
            return new PrivilegedClientResult(false, WireGuardOutcome.PipeConnectionFailed, "PipeConnectionFailed", "The connection to the SecureTunnel Connect service was lost.", null);
        }
        catch (JsonException)
        {
            return new PrivilegedClientResult(false, WireGuardOutcome.InvalidRequest, "InvalidResponse", "The service returned an unreadable response.", null);
        }
    }

    private static PrivilegedClientResult Unavailable(string message) =>
        new(false, WireGuardOutcome.ServiceUnavailable, "ServiceUnavailable", message, null);
}
