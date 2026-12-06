using System.IO.Pipes;
using System.Text.Json;
using SecureTunnel.Client.Core.Client.Ipc;
using SecureTunnel.Client.Infrastructure.Ipc;

namespace SecureTunnel.Client.Infrastructure.Tests.Ipc;

/// <summary>
/// Tests the WPF-facing Named Pipe proxy against a minimal, test-local
/// fake server bound to the same fixed pipe name the proxy uses (the
/// proxy deliberately does not allow the pipe name to be supplied by the
/// caller, so the test server must use the real, fixed name). Runs
/// sequentially within this class (xUnit's default) to avoid colliding
/// pipe-name instances between tests.
/// </summary>
public class NamedPipePrivilegedClientProxyTests
{
    private static async Task RunFakeServerOnceAsync(PipeResponseEnvelope response, TaskCompletionSource ready)
    {
        using var server = new NamedPipeServerStream(PipeProtocol.PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        ready.SetResult();
        await server.WaitForConnectionAsync();

        await PipeFraming.ReadFrameAsync(server, CancellationToken.None);
        await PipeFraming.WriteFrameAsync(server, JsonSerializer.Serialize(response, PipeJsonOptions.Default), CancellationToken.None);
    }

    [PipeFact]
    public async Task Connect_Success()
    {
        var ready = new TaskCompletionSource();
        var serverTask = RunFakeServerOnceAsync(
            new PipeResponseEnvelope(true, "Unknown", null, "Connect command sent", "Connecting"),
            ready);
        await ready.Task;

        var proxy = new NamedPipePrivilegedClientProxy(_ => true);
        var result = await proxy.ConnectAsync("client-1", CancellationToken.None);
        await serverTask;

        Assert.True(result.Success);
        Assert.Equal("Connecting", result.ObservedState?.ToString());
    }

    [PipeFact]
    public async Task Disconnect_Success()
    {
        var ready = new TaskCompletionSource();
        var serverTask = RunFakeServerOnceAsync(
            new PipeResponseEnvelope(true, "Disconnected", null, null, "Disconnected"),
            ready);
        await ready.Task;

        var proxy = new NamedPipePrivilegedClientProxy(_ => true);
        var result = await proxy.DisconnectAsync("client-1", CancellationToken.None);
        await serverTask;

        Assert.True(result.Success);
    }

    [PipeFact]
    public async Task Status_Success()
    {
        var ready = new TaskCompletionSource();
        var serverTask = RunFakeServerOnceAsync(
            new PipeResponseEnvelope(true, "Connected", null, null, "Connected"),
            ready);
        await ready.Task;

        var proxy = new NamedPipePrivilegedClientProxy(_ => true);
        var result = await proxy.GetStatusAsync("client-1", CancellationToken.None);
        await serverTask;

        Assert.True(result.Success);
        Assert.Equal(Core.Models.ClientState.Connected, result.ObservedState);
    }

    [PipeFact]
    public async Task InvalidConfiguration_Propagates()
    {
        var ready = new TaskCompletionSource();
        var serverTask = RunFakeServerOnceAsync(
            new PipeResponseEnvelope(false, "InvalidConfiguration", "InvalidConfiguration", "The configuration is invalid.", null),
            ready);
        await ready.Task;

        var proxy = new NamedPipePrivilegedClientProxy(_ => true);
        var result = await proxy.ValidateConfigurationAsync("not a real config", CancellationToken.None);
        await serverTask;

        Assert.False(result.Success);
        Assert.Equal("InvalidConfiguration", result.ErrorCode);
    }

    [PipeFact]
    public async Task ServiceNotRunning_ReturnsServiceUnavailable()
    {
        // No fake server is started at all - this is the "service isn't
        // running" scenario.
        var proxy = new NamedPipePrivilegedClientProxy(_ => true);

        var result = await proxy.GetStatusAsync("client-1", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(Core.WireGuard.WireGuardOutcome.ServiceUnavailable, result.Outcome);
    }
}

/// <summary>Pipe-squatting defence: the configuration (with its private key) must never reach an unprivileged server.</summary>
public class NamedPipeServerIdentityTests
{
    private static bool RunningElevated()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    [PipeFact]
    public async Task ProductionProxy_RefusesToSendToPipeOwnedByOrdinaryUser()
    {
        // An elevated test process creates the pipe as Administrators, which production would (rightly) trust.
        if (RunningElevated()) return;

        using var server = new NamedPipeServerStream(PipeProtocol.PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accepted = server.WaitForConnectionAsync();

        var result = await new NamedPipePrivilegedClientProxy().ValidateConfigurationAsync("PrivateKey = secret", CancellationToken.None);
        await accepted;

        Assert.False(result.Success);
        Assert.Equal("UntrustedServer", result.ErrorCode);

        // The "secret" must not have been written to the impostor at all.
        var buffer = new byte[16];
        using var cts = new CancellationTokenSource(300);
        var read = 0;
        try { read = await server.ReadAsync(buffer, cts.Token); } catch (OperationCanceledException) { }
        Assert.Equal(0, read);
    }

    [Fact]
    public void IsPrivilegedOwner_TrustsOnlySystemAndAdministrators()
    {
        Assert.True(NamedPipePrivilegedClientProxy.IsPrivilegedOwner(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null)));
        Assert.True(NamedPipePrivilegedClientProxy.IsPrivilegedOwner(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null)));
        Assert.False(NamedPipePrivilegedClientProxy.IsPrivilegedOwner(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null)));
        Assert.False(NamedPipePrivilegedClientProxy.IsPrivilegedOwner(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.WorldSid, null)));
    }
}
