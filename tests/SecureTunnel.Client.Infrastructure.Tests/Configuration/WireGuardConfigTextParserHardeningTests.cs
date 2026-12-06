using SecureTunnel.Client.Infrastructure.Configuration;

namespace SecureTunnel.Client.Infrastructure.Tests.Configuration;

/// <summary>Penetration-style cases: configurations a hostile or careless Gateway operator could hand to a user.</summary>
public class WireGuardConfigTextParserHardeningTests
{
    private const string PrivateKey = "hyCu4faV33FeOhqiRoy9bRSV30qH/XO0K98N3Mg7uD8=";
    private const string PublicKey = "R+Ufn0v6FOWSyar+vtYvKOiZpXB/QM03LKhqdJUbBZY=";

    private static string Config(string allowed = "10.10.0.0/24", string dns = "1.1.1.1", string mtu = "1420", string keepalive = "25") => $"""
        [Interface]
        PrivateKey = {PrivateKey}
        Address = 10.0.0.2/32
        DNS = {dns}
        MTU = {mtu}

        [Peer]
        PublicKey = {PublicKey}
        AllowedIPs = {allowed}
        Endpoint = gateway.example.com:51820
        PersistentKeepalive = {keepalive}
        """;

    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("0.0.0.0/1, 128.0.0.0/1")]   // full tunnel split in two halves
    [InlineData("10.0.0.0/7")]
    [InlineData("::/0")]
    [InlineData("::/1, 8000::/1")]
    public void Parse_FullTunnelInAnyForm_Rejected(string allowed)
    {
        var result = new WireGuardConfigTextParser().Parse(Config(allowed: allowed));

        Assert.False(result.Success);
    }

    [Theory]
    [InlineData("10.0.0.0/8")]
    [InlineData("172.16.0.0/12, 192.168.0.0/16")]
    public void Parse_LegitimateCorporateRanges_Accepted(string allowed) =>
        Assert.True(new WireGuardConfigTextParser().Parse(Config(allowed: allowed)).Success);

    [Theory]
    [InlineData("evil.example.com")]
    [InlineData("1.1.1.1/8")]
    [InlineData("1.1.1.1, 2.2.2.2, 3.3.3.3, 4.4.4.4, 5.5.5.5, 6.6.6.6, 7.7.7.7, 8.8.8.8, 9.9.9.9")]
    public void Parse_InvalidDns_Rejected(string dns) =>
        Assert.False(new WireGuardConfigTextParser().Parse(Config(dns: dns)).Success);

    [Theory]
    [InlineData("0")]
    [InlineData("100")]
    [InlineData("65000")]
    [InlineData("-5")]
    public void Parse_OutOfRangeMtu_Rejected(string mtu) =>
        Assert.False(new WireGuardConfigTextParser().Parse(Config(mtu: mtu)).Success);

    [Theory]
    [InlineData("70000")]
    [InlineData("2147483647")]
    public void Parse_OutOfRangeKeepalive_Rejected(string keepalive) =>
        Assert.False(new WireGuardConfigTextParser().Parse(Config(keepalive: keepalive)).Success);
}
