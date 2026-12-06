# Failover Destinations and Tunnels

## Failover destinations

A WebProxy Exitpoint can have more than one destination origin.  The list order sets the priority; the first destination has the highest priority.

* WebProxy connects to the first destination that accepts a connection.
* With two or more destinations, each connection attempt times out after **3 seconds** (or the Exitpoint's Connect Timeout, if that is shorter).
* A destination that refuses the connection or times out is **demoted** to the end of the list.  The same request is then tried on the next destination.
* Demoted destinations are health checked about **once per minute**, by opening a TCP connection (through the tunnel, for a tunneled destination).  When a check succeeds, or a real request reaches the destination, it goes back to its configured position.
* Only connection failures cause failover.  A request is never resent once any of it has been sent to a destination.  Error responses, TLS failures and response timeouts are passed to the client as before.
* If every destination fails, the client receives `504 Gateway Timeout`.
* An Exitpoint with a single destination behaves exactly as in previous versions.
* The Dashboard shows each destination's current state, current order and last error.

Configure failover in the Exitpoint editor with **Add Failover Destination**.

## Tunnels

A tunnel lets WebProxy reach software on another computer or network without opening any inbound ports there.  It works much like a Cloudflare tunnel:

```
Browser ──► WebProxy ◄══ outbound HTTPS (WebSocket) ══ WebProxy Tunnel Client ──► local software
```

### Setup

1. In the Admin Console, open **Tunnels** and click **Add New Tunnel**.  Name it, then click **Generate Key**.  Copy the secret key that appears.  **It is shown only once.**  Then click **Save Changes**.
2. Create an Exitpoint of type `TunnelServer`.  Set its Host Binding (e.g. `tunnel.example.com`) and certificate as for any other Exitpoint.  Route an Entrypoint with an HTTPS port to it.
3. On the remote computer, install `WebProxyTunnelClient.exe` (Windows, .NET Framework 4.5).  Click **Install Service**, then **Configure Tunnel**.  Enter the server URL (e.g. `https://tunnel.example.com/WebProxyTunnel`) and the secret key, then start the service.
4. In any WebProxy Exitpoint, set the destination's tunnel to the tunnel you created.  The destination origin is resolved and connected **by the tunnel client**.  For example, `http://127.0.0.1:8080` means port 8080 on the tunnel client's computer.

### Tunnel client options

* **Allow connections to remote hosts** (off by default).  When off, the tunnel only reaches loopback addresses and the client computer's own IP addresses.  The check runs after DNS resolution, and the client connects to the address it checked.
* **Accept any server certificate (UNSAFE).**  This disables validation of WebProxy's certificate.  Anyone who can intercept the traffic could then impersonate WebProxy and use the tunnel.  Use it for testing only.

The settings file (`C:\ProgramData\WebProxyTunnelClient\ClientSettings.json`) contains the secret key.  Access to it is restricted to SYSTEM and Administrators, so the configuration GUI runs elevated.

### Dashboard

The Dashboard lists every tunnel and shows:

* connection state and the number of connections;
* client machine, IP address and version;
* last connected time;
* throughput and total bytes;
* active streams;
* the last rejection, and whether the client needs an update.

Recent connection attempts with unknown keys are also listed.

### Security design

* **Transport.**  HTTPS is required by both sides.  The server refuses tunnel connections that do not arrive over HTTPS, and the client refuses `http://` URLs.  Tunneled traffic relies on that TLS connection.  An `https://` destination is additionally encrypted end to end, from WebProxy to the destination, inside the tunnel.
* **Authentication.**  There is no static shared secret.  Each tunnel has an ECDSA P-256 key pair:
  * WebProxy stores only the public key.
  * The client proves it holds the private key by signing a random challenge that WebProxy issues for each connection.
  * A captured handshake can't be replayed, and WebProxy's settings file contains nothing that would let someone impersonate the client.
  * **Generate New Key** revokes the old key immediately when you save.

### Protocol summary

The tunnel is a standard WebSocket (RFC 6455).  The client may request any path on the TunnelServer Exitpoint.

1. **Handshake** (JSON text messages): `hello` → `challenge` | `reject` → `auth` → `welcome` | `reject`.
2. **Server messages.**  After the welcome, the server may send `config` (a new connection count) or `reject` at any time.
3. **Streams.**  Binary messages carry multiplexed TCP streams: `[1 byte type][4 byte stream id][payload]`.  The frame types are Open, OpenOk, OpenFail, Data, Window, Fin and Close.
4. **Flow control.**  Each stream has its own credit-based window (256 KiB).  One slow stream can't stall the others, and memory use is bounded.  Data is streamed, not stored and forwarded.
5. **Connection count.**  The server sets how many connections the client keeps open (1–32, default 2).  New streams are spread across them round-robin.  Each stream stays on one connection.
6. **Forward compatibility.**
   * The `hello` and `reject` messages are stable.  WebProxy can always tell a client of any version to update (`client_update_required`, with `requiredClientVersion`).
   * A rejected client waits the server-specified `retryAfterSec`: 1 hour for version rejections, 5 minutes for unknown keys.  Then it tries again.  It is never disabled permanently.
   * Unknown message types and frame types are ignored.

## Rolling back to an older WebProxy version

Settings saved by this version can still be loaded by older versions:

* Exitpoints of type `TunnelServer`, and WebProxy Exitpoints whose primary destination uses a tunnel, are written with `"type": "Disabled"`.  Their real type is stored in `"typeV2"`.  Older versions load them as Disabled instead of failing to start or proxying to the wrong place.  This version reads `typeV2`.
* Failover destinations and tunnels are stored in new fields, which older versions ignore.  An older version simply proxies to the primary destination.

**Caveat:** if an older version re-saves the settings, it drops the new fields.  After upgrading again, re-enter the tunnels, keys and failover destinations, and set the affected Exitpoints back to their real type.
