namespace SecureTunnel.Client.Core.Configuration;

/// <summary>
/// A client id arrives over the pipe and becomes part of a file path that the LocalSystem service opens, so only a
/// plain token is accepted: no separators, dots, drive letters or UNC prefixes.
/// </summary>
public static class ClientIdRules
{
    public const int MaxLength = 64;

    public static bool IsValid(string? clientId) =>
        clientId is { Length: > 0 and <= MaxLength } && clientId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
