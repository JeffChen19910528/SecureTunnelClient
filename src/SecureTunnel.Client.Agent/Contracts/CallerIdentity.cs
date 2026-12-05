namespace SecureTunnel.Client.Agent.Contracts;

/// <summary>The Windows account on the other end of the pipe, as established by the server (never sent by the client).</summary>
public sealed record CallerIdentity(string Sid, bool IsAdministrator)
{
    public bool MayUse(string? ownerSid) => ownerSid is null || IsAdministrator || string.Equals(ownerSid, Sid, StringComparison.Ordinal);
}
