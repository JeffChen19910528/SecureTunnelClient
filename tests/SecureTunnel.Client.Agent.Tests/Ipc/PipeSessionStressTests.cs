using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using SecureTunnel.Client.Agent.Ipc;
using SecureTunnel.Client.Core.Client.Ipc;
using SecureTunnel.Client.Core.Models;
using SecureTunnel.Client.Core.WireGuard;

namespace SecureTunnel.Client.Agent.Tests.Ipc;

/// <summary>Load / abuse tests against the real session handler over real pipes.</summary>
public class PipeSessionStressTests
{
    private static string UniquePipeName() => $"SecureTunnelClientAgent.Stress.{Guid.NewGuid():N}";

    private static FakeOperationDispatcher OkDispatcher() => new()
    {
        NextResponse = new SecureTunnel.Client.Agent.Contracts.PrivilegedResponse(true, WireGuardOutcome.Disconnected, null, "ok", ClientState.Disconnected)
    };

    private static async Task<PipeResponseEnvelope> CallAsync(string pipeName)
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        var json = JsonSerializer.Serialize(new PipeRequestEnvelope("Status", "c1", null), PipeJsonOptions.Default);
        await PipeFraming.WriteFrameAsync(client, json, CancellationToken.None);
        var resp = await PipeFraming.ReadFrameAsync(client, CancellationToken.None);
        return JsonSerializer.Deserialize<PipeResponseEnvelope>(resp, PipeJsonOptions.Default)!;
    }

    [Fact]
    public async Task SilentClient_DoesNotBlockOtherClients()
    {
        var name = UniquePipeName();
        var handler = new PipeSessionHandler(OkDispatcher());

        // Two concurrently listening server instances, as the hosted service now provides.
        var servers = new[]
        {
            new NamedPipeServerStream(name, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous),
            new NamedPipeServerStream(name, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous)
        };
        var sessions = servers.Select(s => Task.Run(async () =>
        {
            await s.WaitForConnectionAsync();
            await handler.HandleAsync(s, CancellationToken.None);
        })).ToArray();

        // The first client connects and then says nothing at all.
        using var silent = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await silent.ConnectAsync(5000);

        var sw = Stopwatch.StartNew();
        var response = await CallAsync(name);
        sw.Stop();

        Assert.True(response.Success);
        Assert.True(sw.ElapsedMilliseconds < PipeProtocol.ServerReadWriteTimeoutMs, $"served after {sw.ElapsedMilliseconds} ms - blocked by the silent client");

        foreach (var s in servers) s.Dispose();
    }

    [Fact]
    public async Task SilentClient_IsDroppedAfterReadTimeout()
    {
        var name = UniquePipeName();
        var handler = new PipeSessionHandler(OkDispatcher());
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var session = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            await handler.HandleAsync(server, CancellationToken.None);
        });

        using var silent = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await silent.ConnectAsync(5000);

        var finished = await Task.WhenAny(session, Task.Delay(PipeProtocol.ServerReadWriteTimeoutMs + 3000));
        Assert.Same(session, finished);
    }

    [Fact]
    public async Task ManyConcurrentClients_AllServed_AndDispatchIsSerialised()
    {
        var name = UniquePipeName();
        var dispatcher = new ConcurrencyProbeDispatcher();
        var handler = new PipeSessionHandler(dispatcher);
        const int clients = 40;

        var servers = Enumerable.Range(0, clients)
            .Select(_ => new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            .ToList();
        var sessions = servers.Select(s => Task.Run(async () =>
        {
            await s.WaitForConnectionAsync();
            await handler.HandleAsync(s, CancellationToken.None);
        })).ToList();

        var sw = Stopwatch.StartNew();
        var responses = await Task.WhenAll(Enumerable.Range(0, clients).Select(_ => CallAsync(name)));
        await Task.WhenAll(sessions);
        sw.Stop();

        Assert.All(responses, r => Assert.True(r.Success));
        Assert.Equal(clients, dispatcher.Calls);
        Assert.Equal(1, dispatcher.MaxConcurrent); // privileged operations never overlap
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"{clients} clients took {sw.Elapsed}");
        foreach (var s in servers) s.Dispose();
    }

    [Fact]
    public async Task OversizedLengthPrefix_IsRejectedWithoutAllocatingOrCrashing()
    {
        var name = UniquePipeName();
        var handler = new PipeSessionHandler(OkDispatcher());
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var session = Task.Run(async () => { await server.WaitForConnectionAsync(); await handler.HandleAsync(server, CancellationToken.None); });

        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        await client.WriteAsync(BitConverter.GetBytes(int.MaxValue)); // claims a 2 GB body
        await client.FlushAsync();

        var resp = JsonSerializer.Deserialize<PipeResponseEnvelope>(await PipeFraming.ReadFrameAsync(client, CancellationToken.None), PipeJsonOptions.Default)!;
        await session;

        Assert.False(resp.Success);
        Assert.Equal("InvalidRequest", resp.ErrorCode);
    }

    [Fact]
    public async Task DispatcherException_IsContained_AndDoesNotLeakDetails()
    {
        var name = UniquePipeName();
        var handler = new PipeSessionHandler(new ThrowingDispatcher());
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var session = Task.Run(async () => { await server.WaitForConnectionAsync(); await handler.HandleAsync(server, CancellationToken.None); });

        var resp = await CallAsync(name);
        await session; // must complete normally, not fault

        Assert.False(resp.Success);
        Assert.DoesNotContain("SECRET-DETAIL", resp.UserSafeMessage ?? string.Empty);
    }

    private sealed class ConcurrencyProbeDispatcher : SecureTunnel.Client.Agent.Service.IPrivilegedOperationDispatcher
    {
        private int _current, _max, _calls;
        public int MaxConcurrent => _max;
        public int Calls => _calls;

        public async Task<SecureTunnel.Client.Agent.Contracts.PrivilegedResponse> DispatchAsync(SecureTunnel.Client.Agent.Contracts.PrivilegedRequest request, CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _current);
            int snapshot;
            while (now > (snapshot = Volatile.Read(ref _max))) Interlocked.CompareExchange(ref _max, now, snapshot);
            await Task.Delay(10, cancellationToken);
            Interlocked.Decrement(ref _current);
            Interlocked.Increment(ref _calls);
            return new(true, WireGuardOutcome.Disconnected, null, "ok", ClientState.Disconnected);
        }
    }

    private sealed class ThrowingDispatcher : SecureTunnel.Client.Agent.Service.IPrivilegedOperationDispatcher
    {
        public Task<SecureTunnel.Client.Agent.Contracts.PrivilegedResponse> DispatchAsync(SecureTunnel.Client.Agent.Contracts.PrivilegedRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("SECRET-DETAIL");
    }
}
