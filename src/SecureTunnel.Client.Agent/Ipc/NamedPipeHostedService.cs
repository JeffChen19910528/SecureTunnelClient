using System.IO.Pipes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SecureTunnel.Client.Core.Client.Ipc;

namespace SecureTunnel.Client.Agent.Ipc;

/// <summary>
/// Long-running background service that accepts Named Pipe client connections on the fixed, product-owned
/// pipe name (<see cref="PipeProtocol.PipeName"/>) and hands each one to a <see cref="PipeSessionHandler"/>.
///
/// Sessions run concurrently (bounded by <see cref="MaxConcurrentSessions"/>): previously a single serial
/// accept loop meant one silent or slow local client blocked every other user of the pipe for up to the full
/// operation timeout. The first instance is created with <see cref="PipeOptions.FirstPipeInstance"/>, so if
/// another process already owns the name the service fails closed instead of sharing it with an impostor.
/// </summary>
public sealed class NamedPipeHostedService : BackgroundService
{
    public const int MaxConcurrentSessions = 8;

    private readonly PipeSessionHandler _sessionHandler;
    private readonly ILogger<NamedPipeHostedService> _logger;

    public NamedPipeHostedService(PipeSessionHandler sessionHandler, ILogger<NamedPipeHostedService> logger)
    {
        _sessionHandler = sessionHandler;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var slots = new SemaphoreSlim(MaxConcurrentSessions, MaxConcurrentSessions);
        var active = new HashSet<Task>();
        var firstInstance = true;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await slots.WaitAsync(stoppingToken);

                NamedPipeServerStream? server = null;
                try
                {
                    server = CreateServer(firstInstance);
                    firstInstance = false;
                    await server.WaitForConnectionAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    server?.Dispose();
                    slots.Release();
                    break;
                }
                catch (UnauthorizedAccessException ex) when (firstInstance)
                {
                    _logger.LogCritical(ex, "The pipe name {PipeName} is already owned by another process; refusing to start.", PipeProtocol.PipeName);
                    server?.Dispose();
                    slots.Release();
                    throw;
                }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "Named Pipe accept failed; retrying.");
                    server?.Dispose();
                    slots.Release();
                    await Task.Delay(TimeSpan.FromMilliseconds(200), stoppingToken);
                    continue;
                }

                var session = RunSessionAsync(server, slots, stoppingToken);
                lock (active)
                {
                    active.RemoveWhere(t => t.IsCompleted);
                    active.Add(session);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }

        Task[] pending;
        lock (active) { pending = active.ToArray(); }
        await Task.WhenAll(pending);
    }

    private static NamedPipeServerStream CreateServer(bool first) =>
        NamedPipeServerStreamAcl.Create(
            PipeProtocol.PipeName,
            PipeDirection.InOut,
            // One extra instance so a fresh listener exists while MaxConcurrentSessions are in flight.
            maxNumberOfServerInstances: MaxConcurrentSessions + 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None),
            inBufferSize: 0,
            outBufferSize: 0,
            PipeSecurityFactory.Create());

    private async Task RunSessionAsync(NamedPipeServerStream server, SemaphoreSlim slots, CancellationToken stoppingToken)
    {
        try
        {
            await using (server)
            {
                await _sessionHandler.HandleAsync(server, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown while a session was in flight.
        }
        catch (Exception ex)
        {
            // A failure handling one client (bad data, disconnect, timeout) never brings down the service.
            _logger.LogWarning(ex, "Named Pipe session ended with an error.");
        }
        finally
        {
            slots.Release();
        }
    }
}
