using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SecureTunnel.Client.Agent.Contracts;
using SecureTunnel.Client.Agent.Service;
using SecureTunnel.Client.Core.Client.Ipc;
using SecureTunnel.Client.Core.Configuration;
using SecureTunnel.Client.Core.WireGuard;

namespace SecureTunnel.Client.Agent.Ipc;

/// <summary>
/// Handles a single Named Pipe session end-to-end: read one framed
/// request, validate it, dispatch it, write one framed response. Never
/// throws an unhandled exception back into the caller's connection-accept
/// loop - every failure mode (malformed JSON, oversized message, unknown
/// operation, I/O error, timeout) is converted into a structured
/// <see cref="PipeResponseEnvelope"/> where possible, or a clean
/// connection close otherwise. Never forwards a request to anything other
/// than the four allow-listed <see cref="IPrivilegedOperationDispatcher"/>
/// operations - there is no generic command path here.
/// </summary>
public sealed class PipeSessionHandler
{
    private readonly IPrivilegedOperationDispatcher _dispatcher;

    private readonly ILogger<PipeSessionHandler>? _logger;
    private readonly TimeSpan _ioTimeout;

    public PipeSessionHandler(IPrivilegedOperationDispatcher dispatcher, ILogger<PipeSessionHandler>? logger = null)
        : this(dispatcher, logger, TimeSpan.FromMilliseconds(PipeProtocol.ServerReadWriteTimeoutMs))
    {
    }

    internal PipeSessionHandler(IPrivilegedOperationDispatcher dispatcher, ILogger<PipeSessionHandler>? logger, TimeSpan ioTimeout)
    {
        _dispatcher = dispatcher;
        _logger = logger;
        _ioTimeout = ioTimeout;
    }

    public async Task HandleAsync(Stream pipeStream, CancellationToken cancellationToken)
    {
        PipeResponseEnvelope response;

        try
        {
            string requestJson;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                // A client that connects and stays silent must not hold a server slot.
                readCts.CancelAfter(_ioTimeout);
                requestJson = await PipeFraming.ReadFrameAsync(pipeStream, readCts.Token);
            }

            using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            operationCts.CancelAfter(TimeSpan.FromMilliseconds(PipeProtocol.ServerOperationTimeoutMs));

            // Impersonation is only possible once data has been read from the pipe.
            var caller = pipeStream is NamedPipeServerStream pipe ? IdentifyCaller(pipe) : null;
            response = await HandleRequestJsonAsync(requestJson, caller, operationCts.Token);
        }
        catch (PipeMessageTooLargeException)
        {
            response = ErrorResponse(WireGuardOutcome.InvalidRequest, "InvalidRequest", "The request exceeds the maximum allowed message size.");
        }
        catch (JsonException)
        {
            response = ErrorResponse(WireGuardOutcome.InvalidRequest, "InvalidRequest", "The request could not be parsed.");
        }
        catch (OperationCanceledException)
        {
            response = ErrorResponse(WireGuardOutcome.PipeConnectionFailed, "Timeout", "The request timed out.");
        }
        catch (IOException)
        {
            // Client disconnected mid-request; nothing to write back to.
            return;
        }
        catch (Exception ex)
        {
            // One bad request must never take the service down. The detail stays in the service log.
            _logger?.LogError(ex, "A Named Pipe request failed unexpectedly.");
            response = ErrorResponse(WireGuardOutcome.Unknown, "InternalError", "The service could not complete the request.");
        }

        try
        {
            var responseJson = JsonSerializer.Serialize(response, PipeJsonOptions.Default);
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            writeCts.CancelAfter(_ioTimeout);
            await PipeFraming.WriteFrameAsync(pipeStream, responseJson, writeCts.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException or ObjectDisposedException)
        {
            // Client disconnected or stopped reading before the response could be delivered.
        }
    }

    private static CallerIdentity IdentifyCaller(NamedPipeServerStream pipe)
    {
        CallerIdentity? caller = null;
        pipe.RunAsClient(() =>
        {
            using var identity = WindowsIdentity.GetCurrent();
            caller = new CallerIdentity(identity.User!.Value, new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator));
        });

        return caller ?? throw new InvalidOperationException("The pipe client could not be identified.");
    }

    private async Task<PipeResponseEnvelope> HandleRequestJsonAsync(string requestJson, CallerIdentity? caller, CancellationToken cancellationToken)
    {
        var envelope = JsonSerializer.Deserialize<PipeRequestEnvelope>(requestJson, PipeJsonOptions.Default);
        if (envelope?.Operation is null)
        {
            return ErrorResponse(WireGuardOutcome.InvalidRequest, "InvalidRequest", "The request could not be parsed.");
        }

        if (!PipeProtocol.AllowedOperations.Contains(envelope.Operation))
        {
            return ErrorResponse(WireGuardOutcome.InvalidRequest, "InvalidRequest", "The requested operation is not supported.");
        }

        // ValidateConfiguration is the one operation that legitimately has
        // no ClientId yet - it is how a new configuration's id is
        // assigned in the first place (see the WPF import flow).
        if (envelope.Operation != "ValidateConfiguration" && !ClientIdRules.IsValid(envelope.ClientId))
        {
            return ErrorResponse(WireGuardOutcome.InvalidRequest, "InvalidRequest", "A valid client id is required.");
        }

        PrivilegedRequest request = envelope.Operation switch
        {
            "Connect" => new ConnectRequest(envelope.ClientId),
            "Disconnect" => new DisconnectRequest(envelope.ClientId),
            "Status" => new StatusRequest(envelope.ClientId),
            "ValidateConfiguration" => new ValidateConfigurationRequest(envelope.ClientId, envelope.RawConfigText ?? string.Empty),
            _ => throw new UnreachableException($"Operation '{envelope.Operation}' passed the allow-list check but has no mapping.")
        };

        var response = await _dispatcher.DispatchAsync(request with { Caller = caller }, cancellationToken);

        return new PipeResponseEnvelope(
            response.Success,
            response.Outcome.ToString(),
            response.ErrorCode,
            response.UserSafeMessage,
            response.ObservedState?.ToString(),
            response.Configuration?.ClientId,
            response.Configuration?.GatewayEndpoint,
            response.Configuration?.InterfaceAddress,
            response.Configuration?.AllowedIPs);
    }

    private static PipeResponseEnvelope ErrorResponse(WireGuardOutcome outcome, string errorCode, string message) =>
        new(Success: false, Outcome: outcome.ToString(), ErrorCode: errorCode, UserSafeMessage: message, ObservedState: null);
}
