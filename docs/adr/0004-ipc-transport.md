# ADR 0004: IPC transport

Status: accepted (2026-11-26). Security-sensitive.

## Decision
- **Named pipe** `BIMproxy-{pid}-{96 random bits}`, one per Revit process. No TCP port.
- **ACL**: protected (no inheritance), owner and only allowed SID = current user, explicit **deny for NETWORK** logons.
  Created atomically with the ACL (`NamedPipeServerStreamAcl.Create` / net48 constructor). The client uses
  `PipeOptions.CurrentUserOnly` (.NET), which verifies the pipe owner (anti-squatting).
- **Discovery and token**: the add-in writes `%LOCALAPPDATA%\BIMproxy\sessions\{instanceId}.json` (folder and file ACL:
  current user only, no inheritance) with the pipe name, a **256-bit token** (CSPRNG), pid and process start time.
  Stale files (dead process or reused pid) are ignored and deleted. The folder follows `BIMPROXY_DATA_DIR`; override folder: `BIMPROXY_SESSIONS_DIR` (tests).
- **Handshake**: the first frame must be `bimproxy/hello` with token and `protocolVersion`, within 5 s. Token compared in
  constant time. Mismatch of version: explicit `ProtocolMismatch` error. Anything else: connection closed.
- **Framing**: 4-byte little-endian length + UTF-8 JSON, max 16 MiB, length validated before allocation, pooled
  buffers. **JSON-RPC 2.0**, source-generated serialization, `MaxDepth` 32, unknown members rejected.
- **Limits**: 16 concurrent authenticated connections (4 before the 2026-12-08 amendment), 32 in-flight requests per
  connection, call timeout 120 s (server side), cancellation via `$/cancelRequest` propagated to the handler.
- **Backpressure and DoS resilience**: `PlatformPipes.CreateServer` configures explicit 64 KiB in/out kernel
  pipe buffers on both TFMs (avoiding Windows NPFS zero-quota synchronous rendezvous deadlocks on pipelined frames).
  `JsonRpcConnection.RunAsync` never awaits outgoing writes on the read loop: all responses and error replies go through
  a single serialized writer with a bounded queue (128 frames) and a 5 s write timeout (`PipeHostOptions.WriteTimeout`);
  stalled writes or queue overflow log a warning (never the payload) and close the connection, freeing the `PipeHost`
  slot. After 8 protocol errors (parse errors) on one connection (`JsonRpcConnection.MaxProtocolErrors`), the connection
  is closed.
- Transport targets `net48;net8.0-windows` instead of `netstandard2.0` because pipe ACL creation APIs differ between
  runtimes; the only runtime-specific code is `Security/PlatformPipes.cs`.

## Amendment 2026-12-08: connection slots
A client that stays connected without calling (an idle MCP server, or a test that leaked its server process) kept its
slot until its process ended; with 4 slots, four of them locked every new client out ("did not accept the connection in
time", `revit_unavailable`) for 17 minutes. `PipeHost` now:
- takes a slot only **after** the handshake: an accepted peer holds one of `MaxConnections` admissions while it
  authenticates (5 s timeout, unchanged), so an unauthenticated peer can neither hold a slot nor close another connection;
  the pipe allows `2 x MaxConnections` instances (served plus admitted);
- when every slot is taken, lets the **authenticated** newcomer close the connection idle the longest and take its slot.
  Idle means no request from the peer being handled, no host request awaiting its response, no frame left to write, and
  nothing read or written for `PipeHostOptions.MinIdleBeforeEviction` (500 ms). The idle check and the admission of a
  new call share one lock (`JsonRpcConnection.TryCloseIfIdle`): a connection with a call in flight is never closed. When
  every connection is busy, the newcomer waits for the first slot to free;
- logs a warning once per exhaustion episode (event 1104, counts only) and each eviction (event 1105, connection id,
  idle time and counts; never client text);
- defaults `MaxConnections` to 16.
A peer that dies frees its slot at once: the pending read on the server end completes with end-of-stream (or a broken
pipe) as soon as the client handle closes, which the OS does when the process exits. No keepalive is needed for that.
The handshake, token, ACL and protocol are unchanged.

## Threats addressed
Unauthorized local or remote connection, pipe squatting, token theft by other users, oversized or malformed
messages, slow-loris clients. See `docs/security/threat-model.md`.

## Out of scope
A process running as the same Windows user can read the token: the same user is the trust boundary (as for any
desktop application). Documented in the threat model.

## Follow-ups
Fuzzing with larger corpora, benchmarks (BenchmarkDotNet), instance selection (`list_revit_instances`).

## Measurements

Baseline measurements collected with `.\scripts\bench.ps1` (BenchmarkDotNet v0.15.8, .NET 10.0.15 X64 RyuJIT, Windows 10, Intel Core i7-5960X 3.00 GHz):

### `FrameCodec` write + read round trip (`MemoryStream`)

| Payload | Mean | Allocated |
| --- | ---: | ---: |
| 1 KiB (1,024 B) | 204.0 ns | 352 B |
| 64 KiB (65,536 B) | 6.41 us | 352 B |
| 1 MiB (1,048,576 B) | 168.86 us | 352 B |

Managed allocations stay constant at 352 B across payload sizes thanks to `ArrayPool<byte>.Shared` pooling.

### `EgressFilter.Success` (`list_levels`, two-pass serialization)

| Items | Privacy level | Mean | Allocated |
| ---: | --- | ---: | ---: |
| 100 | `Open` | 56.30 us | 51.93 KB |
| 100 | `Protected` | 122.13 us | 188.15 KB |
| 500 | `Open` | 400.46 us | 255.40 KB |
| 500 | `Protected` | 758.88 us | 932.95 KB |

### Named pipe round trip (`PipeClient` -> `PipeHost` echo)

| Operation | Mean | Allocated |
| --- | ---: | ---: |
| 1 KiB JSON-RPC echo | 56.55 us | 8.39 KB |

Transport and serialization overhead (< 1 ms even for a 500-item `Protected` page) is negligible compared to Revit API execution times.
