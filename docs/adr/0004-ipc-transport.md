# ADR 0004: IPC transport

Status: accepted (2026-11-26). Security-sensitive.

## Decision
- **Named pipe** `BIMproxy-{pid}-{96 random bits}`, one per Revit process. No TCP port.
- **ACL**: protected (no inheritance), owner and only allowed SID = current user, explicit **deny for NETWORK** logons.
  Created atomically with the ACL (`NamedPipeServerStreamAcl.Create` / net48 constructor). The client uses
  `PipeOptions.CurrentUserOnly` (.NET), which verifies the pipe owner (anti-squatting).
- **Discovery and token**: the add-in writes `%LOCALAPPDATA%\BIMproxy\sessions\{instanceId}.json` (folder and file ACL:
  current user only, no inheritance) with the pipe name, a **256-bit token** (CSPRNG), pid and process start time.
  Stale files (dead process or reused pid) are ignored and deleted. Override folder: `BIMPROXY_SESSIONS_DIR` (tests).
- **Handshake**: the first frame must be `bimproxy/hello` with token and `protocolVersion`, within 5 s. Token compared in
  constant time. Mismatch of version: explicit `ProtocolMismatch` error. Anything else: connection closed.
- **Framing**: 4-byte little-endian length + UTF-8 JSON, max 16 MiB, length validated before allocation, pooled
  buffers. **JSON-RPC 2.0**, source-generated serialization, `MaxDepth` 32, unknown members rejected.
- **Limits**: 4 concurrent connections, 32 in-flight requests per connection, call timeout 120 s (server side),
  cancellation via `$/cancelRequest` propagated to the handler.
- **Backpressure and DoS resilience**: `PlatformPipes.CreateServer` configures explicit 64 KiB in/out kernel
  pipe buffers on both TFMs (avoiding Windows NPFS zero-quota synchronous rendezvous deadlocks on pipelined frames).
  `JsonRpcConnection.RunAsync` never awaits outgoing writes on the read loop: all responses and error replies go through
  a single serialized writer with a bounded queue (128 frames) and a 5 s write timeout (`PipeHostOptions.WriteTimeout`);
  stalled writes or queue overflow log a warning (never the payload) and close the connection, freeing the `PipeHost`
  slot. After 8 protocol errors (parse errors) on one connection (`JsonRpcConnection.MaxProtocolErrors`), the connection
  is closed.
- Transport targets `net48;net8.0-windows` instead of `netstandard2.0` because pipe ACL creation APIs differ between
  runtimes; the only runtime-specific code is `Security/PlatformPipes.cs`.

## Threats addressed
Unauthorized local or remote connection, pipe squatting, token theft by other users, oversized or malformed
messages, slow-loris clients. See `docs/threat-model.md`.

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
