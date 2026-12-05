using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SecureTunnel.Client.Agent.Contracts;
using SecureTunnel.Client.Agent.Ipc;
using SecureTunnel.Client.Agent.Service;
using SecureTunnel.Client.Core.Client.Ipc;
using SecureTunnel.Client.Core.Models;
using SecureTunnel.Client.Core.WireGuard;
using SecureTunnel.Client.Infrastructure.Ipc;

namespace SecureTunnel.Client.Agent.Tests.Ipc;

/// <summary>The real hosted pipe server on a unique pipe name, talked to by real clients.</summary>
public sealed class PipeServerHardeningTests : IAsyncLifetime
{
    private readonly string _pipeName = $"SecureTunnelClientAgent.Test.{Guid.NewGuid():N}";
    private readonly RecordingDispatcher _dispatcher = new();
    private NamedPipeHostedService _server = null!;

    public Task InitializeAsync()
    {
        var handler = new PipeSessionHandler(_dispatcher, null, TimeSpan.FromSeconds(1));
        _server = new NamedPipeHostedService(handler, NullLogger<NamedPipeHostedService>.Instance, _pipeName);
        return _server.StartAsync(CancellationToken.None);
    }

    public Task DisposeAsync() => _server.StopAsync(CancellationToken.None);

    private NamedPipePrivilegedClientProxy Proxy() => new(_pipeName, _ => true);

    private async Task<NamedPipeClientStream> ConnectRawAsync()
    {
        var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        return client;
    }

    [Fact]
    public async Task IdleAndNonReadingClients_DoNotBlockOthers()
    {
        await using var idle = await ConnectRawAsync();
        await using var nonReader = await ConnectRawAsync();
        await PipeFraming.WriteFrameAsync(nonReader, JsonSerializer.Serialize(new PipeRequestEnvelope("Status", "abc", null), PipeJsonOptions.Default), CancellationToken.None);

        var result = await Proxy().GetStatusAsync("abc", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.Success, result.UserSafeMessage);
    }

    [Fact]
    public async Task ManyConcurrentClients_AllSucceed()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Proxy().GetStatusAsync("abc", CancellationToken.None)));

        Assert.All(results, r => Assert.True(r.Success, r.UserSafeMessage));
    }

    [Fact]
    public async Task CallerIsIdentifiedFromThePipe_EvenAtIdentificationLevel()
    {
        await Proxy().GetStatusAsync("abc", CancellationToken.None);

        using var identity = WindowsIdentity.GetCurrent();
        Assert.Equal(identity.User!.Value, _dispatcher.Last!.Caller!.Sid);
    }

    [Fact]
    public async Task UnexpectedFailure_ReturnsErrorAndServerKeepsServing()
    {
        _dispatcher.Throw = true;
        var failed = await Proxy().GetStatusAsync("abc", CancellationToken.None);
        _dispatcher.Throw = false;
        var next = await Proxy().GetStatusAsync("abc", CancellationToken.None);

        Assert.Equal("InternalError", failed.ErrorCode);
        Assert.True(next.Success);
    }

    [Theory]
    [InlineData("..\\outside\\planted")]
    [InlineData("C:\\temp\\planted")]
    [InlineData("\\\\attacker\\share\\x")]
    [InlineData("a/b")]
    public async Task PathLikeClientId_IsRejectedBeforeDispatch(string clientId)
    {
        var result = await Proxy().ConnectAsync(clientId, CancellationToken.None);

        Assert.Equal("InvalidRequest", result.ErrorCode);
        Assert.Null(_dispatcher.Last);
    }

    private sealed class RecordingDispatcher : IPrivilegedOperationDispatcher
    {
        public bool Throw { get; set; }
        public PrivilegedRequest? Last { get; private set; }

        public Task<PrivilegedResponse> DispatchAsync(PrivilegedRequest request, CancellationToken cancellationToken)
        {
            Last = request;
            return Throw
                ? throw new ArgumentException("boom")
                : Task.FromResult(new PrivilegedResponse(true, WireGuardOutcome.Disconnected, null, null, ClientState.Disconnected));
        }
    }
}
