using System.IO.Pipes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SecureTunnel.Client.Core.Client.Ipc;

namespace SecureTunnel.Client.Agent.Ipc;

/// <summary>
/// Long-running background service that accepts Named Pipe connections on the product-owned pipe name with a fixed
/// pool of workers, each owning one pipe instance. One slow or hostile client therefore cannot stall the others, and
/// a burst of callers finds many listening instances rather than queueing for one. A worker creates its next instance
/// before closing the used one, so the pipe name is never released while the service runs - releasing it would let
/// another process claim the name and receive imported configurations. A failure handling one client never brings
/// down a worker.
/// </summary>
public sealed class NamedPipeHostedService : BackgroundService
{
    private const int WorkerCount = 32;
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);

    private readonly PipeSessionHandler _sessionHandler;
    private readonly ILogger<NamedPipeHostedService> _logger;
    private readonly string _pipeName;

    public NamedPipeHostedService(PipeSessionHandler sessionHandler, ILogger<NamedPipeHostedService> logger)
        : this(sessionHandler, logger, PipeProtocol.PipeName)
    {
    }

    internal NamedPipeHostedService(PipeSessionHandler sessionHandler, ILogger<NamedPipeHostedService> logger, string pipeName)
    {
        _sessionHandler = sessionHandler;
        _logger = logger;
        _pipeName = pipeName;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The very first instance must be the first on the system: if someone else holds the name, fail (and retry)
        // rather than join their pipe. The other workers start only once the name is ours.
        NamedPipeServerStream? first = null;
        var retryDelay = InitialRetryDelay;
        while (first is null)
        {
            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                first = CreateServer(firstInstance: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "The Named Pipe '{PipeName}' could not be created; retrying. Another process may be holding the name.", _pipeName);
                retryDelay = await BackOffAsync(retryDelay, stoppingToken);
            }
        }

        await Task.WhenAll(Enumerable.Range(0, WorkerCount).Select(i => RunWorkerAsync(i == 0 ? first : null, stoppingToken)).ToArray());
    }

    private async Task RunWorkerAsync(NamedPipeServerStream? listener, CancellationToken stoppingToken)
    {
        var retryDelay = InitialRetryDelay;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    listener ??= CreateServer(firstInstance: false);
                    await listener.WaitForConnectionAsync(stoppingToken);
                    await _sessionHandler.HandleAsync(listener, stoppingToken);

                    var next = CreateServer(firstInstance: false);
                    await listener.DisposeAsync();
                    listener = next;
                    retryDelay = InitialRetryDelay;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    // Normal shutdown.
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "A Named Pipe session ended with an error.");
                    listener?.Dispose();
                    listener = null;
                    retryDelay = await BackOffAsync(retryDelay, stoppingToken);
                }
            }
        }
        finally
        {
            listener?.Dispose();
        }
    }

    private static async Task<TimeSpan> BackOffAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        await Task.Delay(delay, stoppingToken).ContinueWith(_ => { }, TaskScheduler.Default);
        return TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryDelay.Ticks));
    }

    private NamedPipeServerStream CreateServer(bool firstInstance) =>
        NamedPipeServerStreamAcl.Create(
            _pipeName,
            PipeDirection.InOut,
            // Each worker briefly holds two instances while replacing the used one.
            maxNumberOfServerInstances: WorkerCount * 2,
            PipeTransmissionMode.Byte,
            firstInstance ? PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance : PipeOptions.Asynchronous,
            inBufferSize: 0,
            outBufferSize: 0,
            PipeSecurityFactory.Create());
}
