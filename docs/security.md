# Security overview

## How it is split

| Part | Runs as | Does |
|---|---|---|
| **SecureTunnel Connect** (app) | the logged-in user, no elevation | Import, connect/disconnect buttons, status and diagnostics. Never sees a private key after import. |
| **SecureTunnel Agent** (service) | Windows service, LocalSystem | Stores configurations, creates the WireGuard adapter, sets addresses/routes/DNS, reports status. |

The app talks to the Agent only through a local **Named Pipe**. The Agent accepts a small, fixed set of operations (validate/import, connect, disconnect, status); nothing else can be requested.

## Named Pipe access

- Allowed: `BUILTIN\Users` (read/write), `SYSTEM` and `BUILTIN\Administrators` (full control).
- Denied: `ANONYMOUS LOGON` and `NT AUTHORITY\NETWORK`, so remote and anonymous callers cannot connect.
- Messages are size-limited and time-limited (5 s to send a request or read the reply); the pipe name is fixed and cannot be chosen by a caller.
- Requests are served concurrently by a fixed pool of pipe instances. The service never releases the pipe name while running, and the app sends nothing unless the pipe is owned by SYSTEM or Administrators, so another process cannot pose as the service to collect an imported key.
- Any local user account can connect, but a stored configuration may only be used or replaced by the account that imported it, or by an elevated administrator. The Agent determines the caller from the pipe itself. Configurations stored by earlier releases have no owner and stay usable by any local user until they are imported again.
- A client id must be a plain token (letters, digits, `-`, `_`), so it cannot point outside the configuration folder.

## Secrets

- The private key (and preshared key, if any) is stored encrypted with Windows DPAPI (machine scope) in `%ProgramData%\SecureTunnel\Agent\configs`. The folder is restricted to SYSTEM and Administrators, writes are atomic, and a damaged file is reported as an error instead of being overwritten.
- Keys are never written to logs, diagnostics, the clipboard report, or the pipe responses. Error messages are scrubbed of key material.
- The app shows only the Gateway address, your tunnel address and the allowed networks.

## Tunnel behavior

- The status "Connected" is reported only after a WireGuard handshake was observed (and it falls back if the last handshake is stale).
- The virtual adapter lives only while the Agent holds it: disconnecting, stopping the service or a crash removes it.
- Only the networks in `AllowedIPs` are routed through the tunnel. What you may reach inside them is enforced by the Gateway firewall, not by this client.
- Full-tunnel configurations (`0.0.0.0/0`, `::/0`) are rejected by the built-in engine. Ranges shorter than /8 (IPv4) or /16 (IPv6), which could imitate a full tunnel, are rejected at import. `DNS` entries must be IP addresses.

## Bundled component

The service uses `wireguard.dll` from wireguard-nt (WireGuard LLC), loaded from its own folder and used only through its public API. Verify the file you ship against the official download.
