using System.Diagnostics;
using System.Text.Json;
using SecureTunnel.Client.Agent.Contracts;
using SecureTunnel.Client.Agent.Service;
using SecureTunnel.Client.Core.Client.Ipc;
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

    // Sessions are served concurrently so a slow or silent local client cannot block everyone else, but the
    // privileged operations themselves (adapter/route/config changes) stay strictly one at a time.
    private readonly SemaphoreSlim _operationGate = new(1, 1);

    public PipeSessionHandler(IPrivilegedOperationDispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public async Task HandleAsync(Stream pipeStream, CancellationToken cancellationToken)
    {
        PipeResponseEnvelope response;
        var requestReceived = false;

        try
        {
            // Phase 1: reading the request is bounded tightly. An unauthenticated local client that connects and
            // then stalls only holds a session slot for a few seconds.
            string requestJson;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                readCts.CancelAfter(TimeSpan.FromMilliseconds(PipeProtocol.ServerReadWriteTimeoutMs));
                requestJson = await PipeFraming.ReadFrameAsync(pipeStream, readCts.Token);
            }

            requestReceived = true;

            // Phase 2: the (possibly slow) privileged operation, serialised and bounded separately.
            using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            operationCts.CancelAfter(TimeSpan.FromMilliseconds(PipeProtocol.ServerOperationTimeoutMs));
            await _operationGate.WaitAsync(operationCts.Token);
            try
            {
                response = await HandleRequestJsonAsync(requestJson, operationCts.Token);
            }
            finally
            {
                _operationGate.Release();
            }
        }
        catch (PipeMessageTooLargeException)
        {
            response = ErrorResponse(WireGuardOutcome.InvalidRequest, "InvalidRequest", "The request exceeds the maximum allowed message size.");
        }
        catch (JsonException)
        {
            response = ErrorResponse(WireGuardOutcome.InvalidRequest, "InvalidRequest", "The request could not be parsed.");
        }
        catch (OperationCanceledException) when (!requestReceived && !cancellationToken.IsCancellationRequested)
        {
            // The client connected but never sent a complete request. Nobody is listening for a reply (and on
            // an unbuffered pipe a write would just block), so drop the session immediately.
            return;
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
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Never leak exception text across the pipe, and never let one bad request escape the session.
            response = ErrorResponse(WireGuardOutcome.Unknown, "InternalError", "The request could not be completed.");
        }

        try
        {
            // Bounded write: with an unbuffered pipe, a client that sends a request and never reads the reply
            // would otherwise pin this session (and its slot) forever.
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            writeCts.CancelAfter(TimeSpan.FromMilliseconds(PipeProtocol.ServerReadWriteTimeoutMs));
            var responseJson = JsonSerializer.Serialize(response, PipeJsonOptions.Default);
            await PipeFraming.WriteFrameAsync(pipeStream, responseJson, writeCts.Token);
        }
        catch (IOException)
        {
            // Client disconnected before the response could be delivered.
        }
        catch (OperationCanceledException)
        {
            // Client never drained the response within the write timeout; drop the session.
        }
    }

    private async Task<PipeResponseEnvelope> HandleRequestJsonAsync(string requestJson, CancellationToken cancellationToken)
    {
        var envelope = JsonSerializer.Deserialize<PipeRequestEnvelope>(requestJson, PipeJsonOptions.Default);
        if (envelope is null)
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
        if (envelope.Operation != "ValidateConfiguration" && string.IsNullOrWhiteSpace(envelope.ClientId))
        {
            return ErrorResponse(WireGuardOutcome.InvalidRequest, "InvalidRequest", "A client id is required.");
        }

        PrivilegedRequest request = envelope.Operation switch
        {
            "Connect" => new ConnectRequest(envelope.ClientId),
            "Disconnect" => new DisconnectRequest(envelope.ClientId),
            "Status" => new StatusRequest(envelope.ClientId),
            "ValidateConfiguration" => new ValidateConfigurationRequest(envelope.ClientId, envelope.RawConfigText ?? string.Empty),
            _ => throw new UnreachableException($"Operation '{envelope.Operation}' passed the allow-list check but has no mapping.")
        };

        var response = await _dispatcher.DispatchAsync(request, cancellationToken);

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
