# The idea

`firebird-restore-schema` applies what `firebird-dump-schema` writes, into a database that already
exists, in an order the database accepts — and proves the restore worked.

## Where the idea comes from

The dump tool's own contract created the need:

- Its single-script artifact is ordered so it applies against an **empty** database: roles first,
  tables before their keys, routine stubs before bodies, comments and grants last.
- Its tree artifact is a *description*: one file per object, complete with its own constraints,
  comments and grants — right for git, wrong for a linear apply, because a table's file carries
  foreign keys to tables that may come later.
- Its warnings name what no dump can fix: computed columns reading tables or views, computed
  columns in loops, stale package bodies, views over views that re-dump unequal.

Applying that artifact — with the ordering, the deferral and the proof — is a separate
responsibility, and the dump deliberately has none of it. That separate responsibility is this
tool.

## Decisions already made (this folder records them so a session does not re-litigate)

- **2026-12-11 — the ownership split** (recorded in the dump's ADR-0005): `fb-dump` dumps and
  warns; it never applies. Deferring a computed column, applying in dependency order, and
  verifying the restore belong to the restore tool.
- **2026-12-11 — the name and the folder**: `firebird-restore-schema`, following the dump's
  naming pattern (`firebird-dump-schema` ← `fb-dump`). This folder is the planning home; the
  repository comes when the plan is agreed.
- **2026-12-11 — the Python fb-restore is the predecessor, not the competitor**: it is mature
  (v1.0.2, live-proven on a 34,654-statement Firebird 5 database), and its semantics are the
  spec-source. The C# tool is the succession, the same move the dump made.
- **2026-12-14 — the owner settled the open questions; the baseline is C1–C11**
  ([CAPABILITIES-DRAFT.md](CAPABILITIES-DRAFT.md) is the baseline now). Managed wire protocol
  (`FirebirdSql.Data.FirebirdClient`, no client library — the dump's win); the transaction model is
  the Python engine's answer inherited whole — one transaction per phase, no savepoints, commit
  failures replayed per statement; the CLI name is `fb-restore`, the version follows the succession
  (2.0), and the Python line retires to a tag once the successor proves itself; MIT; verification is
  built in as `fb-restore --verify` (restore into a scratch database, re-dump with `fb-dump`, byte
  compare). C12–C14 are deferred until after the first release.

## The new invariant this tool introduces

The dump's transactions are read-only and NO WAIT — it never writes. The restore **writes**, so
the invariant cannot carry over as written. What carries over: NO WAIT (fail fast on locks, never
hang), explicit transaction options on every begin, and an honest exit code about what a failure
left behind. What had to be decided fresh was decided on 2026-12-14: the transaction model is the
Python predecessor's answer inherited whole — one transaction per phase, no savepoints (Firebird's
implicit statement-level savepoints already keep a failed DDL from poisoning the transaction), and
a failed phase commit is replayed one statement per transaction (`_isolate`'s answer, from the live
34,654-statement run), so the guilty statement is named and the rest still applies.

## The proof the tool owes its users

A restore that says "done" without proof is a claim. The proof is a roundtrip: restore into a
scratch database, dump the scratch with `fb-dump`, and compare — the same discipline the dump's
own live gate used. Decided 2026-12-14: it is built in, as `fb-restore --verify`, and it is on the
baseline (C11).
