# SPIKES — Phase R0 results (2026-12-14)

Engine: Firebird 5.0.3, the private server per the dump's live-check recipe (port 30550, this
machine). Provider: `FirebirdSql.Data.FirebirdClient` 10.3.4, .NET SDK 10.0.301, osx-arm64.
Spike app (throwaway): `<tmp>/opencode/spike-s1app/`. This file moves into `docs/adr/` at repo
birth (Task R1.1). The plan's frozen text is not amended here; where a finding disagrees with a
plan line, the discrepancy is stated and flagged to the owner.

## Recreating the live environment (the recipe, including what the dump's README no longer covers)

The temp root was cleared by macOS and rebuilt from scratch; two steps the README assumes are
recorded here because they were rediscovered the hard way:

1. Root: `<tmp>/opencode/spike-fb/root` — `plugins`, `intl`, `tzdata`, `lib` copied recursively from
   `/Library/Frameworks/firebird.framework/Versions/A/Resources`, plus `firebird.msg`,
   `plugins.conf`, `fbtrace.conf`, `databases.conf`, `firebird.conf` (framework's own + appended:
   `RemotePort = 30550`, `SecurityDatabase = $(this)/security5.fdb`, `DatabaseAccess = Full`,
   `TempDirectories = $(this)/tmp`).
2. **The security database is NOT copied and NOT auto-created.** The framework's own
   `security5.fdb` is root-group-only (copy → Permission denied); the server does not initialize a
   missing one (login fails with an I/O error, `firebird.log` says so). The working sequence
   (from `doc/README.security_database.txt` + the embedded trick the dump's README hints at):
   - embedded isql (no host in the DSN, no auth needed): `CREATE DATABASE '<root>/security5.fdb'` —
     a plain empty database;
   - **still embedded, with `FIREBIRD=$ROOT` in the environment** (otherwise the engine reads the
     framework's own conf and the wrong security db): open any local database with
     `isql -user sysdba` and run `CREATE USER SYSDBA PASSWORD 'masterkey'`;
   - start the server: `FIREBIRD=$ROOT $FB/bin/firebird -p 30550 &` — network logins then work.
3. Check: `isql -user SYSDBA -password masterkey 'localhost/30550:<root>/db/spike-s1.fdb'`.

Server state at writing: running on 30550; the temp dir is volatile — the whole recipe reruns in
minutes.

## S1 — writable transactions × NativeAOT × FirebirdClient (C3, C8, C9)

The transaction in every check: `FbTransactionBehavior.NoWait | ReadCommitted | RecVersion` —
writable (no `Read` flag), explicit options, per the org rule and the dump's
`TransactionOptions` minus `Read`.

1. **A writable explicit transaction applies DDL and commits.** `CREATE TABLE` + `Commit()` →
   the table exists. ✓
2. **A failed DDL does not poison its transaction** — the C3 load-bearing assumption holds live.
   A duplicate `CREATE TABLE` inside an open transaction failed (`SQLSTATE 42000`, ISC
   `335544351` = the `isc_no_meta_update` umbrella, "Table already exists"); the **same
   transaction** then created another table and **committed both**. Firebird's implicit
   statement-level savepoint behaves exactly as the predecessor recorded; no explicit savepoints
   needed. ✓
3. **Where a too-long index key surfaces: at the statement, on 5.0.3 — NOT at commit.** All three
   shapes failed at statement time (`SQLSTATE 42000`, `335544351`, "key size too big for index"):
   a standalone `CREATE INDEX`, an inline `CONSTRAINT … PRIMARY KEY` in `CREATE TABLE`, and the
   dump's own `ALTER TABLE … ADD CONSTRAINT`. After the failed statement, the commit **succeeded**
   with the rest of the phase's work applied (the failed statement was rolled back alone).
   **This amends the predecessor's commit-failure lesson** (the 34,654-statement run blamed
   key size at commit): not reproduced on 5.0.3 with these shapes. The discrepancy is flagged to
   the owner — `Engine._isolate` (commit-failure replay) stays in the plan as defense in depth,
   and the R2 verdict table pins the real captured tuples rather than this spike's shapes; the
   live Reid replay (R5 L2) is where the commit-time surface, if any, will be observed again.
4. **NO WAIT fails fast.** A second connection's `UPDATE` of a row held uncommitted by the first
   failed in **1–2 ms**: `SQLSTATE 40001`, ISC `335544336` (`isc_deadlock`), "update conflicts
   with concurrent update". Never hangs. ✓
   - Probe trap, recorded for the engine tests: a lock-conflict probe over an **uncommitted
     INSERT shows no conflict** — read committed cannot see the row, the second `UPDATE` matches
     nothing and never needs the lock. The conflict must target a committed row.
5. **Provider surface:** `FbException` (and inner `IscException`) expose `SQLSTATE` and
   `ErrorCode` (the ISC number) **as properties** — the R2 verdict table reads them directly; no
   message-text matching anywhere, as the house rule demands. After a failed `Commit()` the
   provider completes the transaction: a further `Rollback()` throws
   `InvalidOperationException` — the engine's post-commit-failure path must not assume the
   transaction is still usable.
6. **NativeAOT holds on the write side.** `dotnet publish -r osx-arm64 -p:PublishAot=true`
   succeeds with exactly the dump's documented pair of provider warnings (IL2104, IL3053 — the
   `NoWarn` candidates), and the 5.9 MB native binary runs every check identically to
   `dotnet run`. ✓

**S1 gate: PASSED.** C3's assumptions hold live; C8's managed protocol writes; C9's NativeAOT
publishes and runs.

## S2 — the default `SQL SECURITY` read path (C5's addition)

- **The database default lives in `RDB$DATABASE.RDB$SQL_SECURITY`** — a single-row system
  relation, readable by the managed provider over a normal attachment:
  `<null>` = engine default (INVOKER), `<true>` = DEFINER, `<false>` = explicit INVOKER.
  `isql SHOW DATABASE` prints the same as "SQL SECURITY DEFINER".
- **Clause-less objects keep `<null>` in their own `RDB$SQL_SECURITY` before and after the
  default changed** (`S2_T1` created before `ALTER DATABASE SET DEFAULT SQL SECURITY DEFINER`,
  `S2_T2` after — both `<null>`). The engine evaluates the default lazily and never materializes
  it at create time.
- **Consequences:**
  1. A restored catalog stays text-stable: re-dumping a scratch restored under a different
     default yields the same clause-less objects — the divergence the dump's doc warns about is
     *behavioral*, invisible to any dump comparison. Only a preflight warning can catch it.
  2. The preflight reads `SELECT RDB$SQL_SECURITY FROM RDB$DATABASE` on the target and warns when
     it is `<true>`: every clause-less object in the input will run as DEFINER. `<null>`/`<false>`
     → silent. **This settles the R3 threshold question with engine facts** (warn only when the
     target's default deviates from the engine default; no comparison against the source is
     possible — the dump carries no source default, as `applying-the-script.md` says).

**S2 gate: PASSED.** C5's addition is implementable exactly as planned; the warning's trigger is
now pinned to `RDB$DATABASE.RDB$SQL_SECURITY IS TRUE`.
