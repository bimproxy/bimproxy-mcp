# ADR 0009: Audit journal

Status: accepted

## Decision
- Written by the **add-in** (it produces the exact content returned to the AI and serves the history UI).
- Entry (`AuditEntry`): timestamp, session, call id, client, tool and version, risk, approval decision, document,
  exact arguments, exact response content, error code, affected elements (`id` + `uniqueId`), duration.
- **Append-only hash chain** (`AuditHashChain`): SHA-256 over previous hash, sequence and canonical JSON of the entry.
  `Verify` detects modification, deletion and reordering (tested).
- `InMemoryAuditJournal` (same semantics, for tests); the persistent journal is SQLite in `%LOCALAPPDATA%\BIMproxy\audit\` with
  `Microsoft.Data.Sqlite`; the native `e_sqlite3` library is resolved by the isolated load context (ADR 0010) so it
  never collides with another add-in's copy. Retention purge and exports (JSON, CSV, JSON Lines for SIEM) are audited
  operations that keep the chain verifiable (a purge records a checkpoint of the last removed hash).

## Implementation
- `BIMproxy.Audit.Sqlite` (`netstandard2.0`, referencing `BIMproxy.Core` and `Microsoft.Data.Sqlite`) provides
  `SqliteAuditJournal : IAuditJournal, IDisposable` with default path `%LOCALAPPDATA%\BIMproxy\audit\audit.db`.
- Schema (`PRAGMA user_version = 1`, `PRAGMA journal_mode = WAL`): table
  `entries(sequence INTEGER PRIMARY KEY, previous_hash TEXT NOT NULL, hash TEXT NOT NULL, entry_json TEXT NOT NULL)`
  protected by `BEFORE UPDATE` and `BEFORE DELETE` triggers that abort with `BIMproxy audit journal is append-only`.
- `Append` chains from the last stored record cached at open time via `AuditHashChain.Chain`, serializes `entry_json`
  with a source-generated canonical JSON context (camelCase, not indented), and commits inside a transaction under a lock.
- `VerifyAll()` streams all records in pages of 1000 via keyset pagination into `AuditHashChain.Verify`;
  `ExportJsonLines(Stream)` streams one UTF-8 `\n`-terminated JSON object per record.
- On open/initialization failure, `SqliteAuditJournal` throws `AuditJournalUnavailableException`; `BimproxyApplication`
  logs a warning (without model data) and falls back to `InMemoryAuditJournal` so Revit never fails to start.
