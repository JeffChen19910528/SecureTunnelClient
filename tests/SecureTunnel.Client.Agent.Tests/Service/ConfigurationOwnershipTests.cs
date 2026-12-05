using SecureTunnel.Client.Agent.Contracts;
using SecureTunnel.Client.Agent.Service;
using SecureTunnel.Client.Core.WireGuard;
using SecureTunnel.Client.Infrastructure.Configuration;
using SecureTunnel.Client.TestSupport;

namespace SecureTunnel.Client.Agent.Tests.Service;

public class ConfigurationOwnershipTests
{
    private static readonly string Config = $"""
        [Interface]
        PrivateKey = {Key(1)}
        Address = 10.0.0.2/32

        [Peer]
        PublicKey = {Key(2)}
        AllowedIPs = 10.20.0.0/24
        Endpoint = vpn.example.com:51820
        """;

    private static readonly CallerIdentity Alice = new("S-1-5-21-1-1-1-1001", false);
    private static readonly CallerIdentity Mallory = new("S-1-5-21-1-1-1-1002", false);
    private static readonly CallerIdentity Admin = new("S-1-5-21-1-1-1-500", true);

    private static string Key(byte fill) => Convert.ToBase64String(Enumerable.Repeat(fill, 32).ToArray());

    [Fact]
    public async Task OnlyTheImporterOrAnAdministratorMayUseOrReplaceAConfiguration()
    {
        var service = new ClientAgentServiceFoundation(new FakeWireGuardClientService(), new FakeClientConfigurationStore(), new WireGuardConfigTextParser());
        var imported = await service.HandleValidateConfigurationAsync(new ValidateConfigurationRequest(string.Empty, Config) { Caller = Alice }, default);
        var id = imported.Configuration!.ClientId;

        var connect = await service.HandleConnectAsync(new ConnectRequest(id) { Caller = Mallory }, default);
        var disconnect = await service.HandleDisconnectAsync(new DisconnectRequest(id) { Caller = Mallory }, default);
        var status = await service.HandleStatusAsync(new StatusRequest(id) { Caller = Mallory }, default);
        var replace = await service.HandleValidateConfigurationAsync(new ValidateConfigurationRequest(string.Empty, Config) { Caller = Mallory }, default);

        Assert.All(new[] { connect, disconnect, status, replace }, r => Assert.Equal(WireGuardOutcome.AccessDenied, r.Outcome));
        Assert.NotEqual(WireGuardOutcome.AccessDenied, (await service.HandleStatusAsync(new StatusRequest(id) { Caller = Alice }, default)).Outcome);
        Assert.NotEqual(WireGuardOutcome.AccessDenied, (await service.HandleStatusAsync(new StatusRequest(id) { Caller = Admin }, default)).Outcome);
    }
}
