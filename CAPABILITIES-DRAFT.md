# Capabilities — the baseline

Agreed with the owner on 2026-12-14. C1–C10 plus C11 are the baseline: everything on it is in scope
for the first release, everything off it is out — the plan must not smuggle any of it in.
C12–C14 stay deferred candidates for after the first release. Ordered roughly by value, not by
effort.

## The core (what the Python fb-restore already proves)

- **C1. Apply a dump to an empty database.** A tree, a single script, or stdin (`fb-dump … |`
  pipe), ordered into phases the database accepts; the target must exist — this tool never
  creates or drops a database.
- **C2. Dependency-ordered phases.** The statement classifier maps every statement to one of
  `fb-dump`'s phases by its leading keywords, head-only (a `CREATE` inside a procedure body cannot
  reclassify its own statement); routine headers are synthesised before bodies so call order is
  irrelevant; DDL and database triggers come last so they fire on nothing.
- **C3. One transaction per phase, NO WAIT, no savepoints** — atomic per phase, never per run;
  failures reported honestly (what a failure leaves behind is a phase commit, and the message says
  so).
- **C4. Deferred retries.** Statements that fail are retried while their number shrinks — first in
  their phase, then after every phase — which resolves the forward references the dump documents:
  a computed column reading another table, and a view over a view. Guards on the loop
  (`--retry-rounds`, a deferral cap); fatal engine codes stop the run instead of retrying.
- **C5. Preflight before the first write.** The target is reachable and of Firebird 3.0+; its
  dialect matches the input's `SET SQL DIALECT` (fatal — dialect 1 changes what quotes and DATE
  mean); its default character set mismatches are warnings (WIN1251 into UTF8 is the common
  deliberate migration); it holds no user objects (fatal; `--force` continues as a migration);
  it reads the target's default `SQL SECURITY` and warns what that default will do to every object
  the dump writes without a clause (2026-12-14 addition — the dump carries no source default, so
  nothing can be compared; the gap `applying-the-script.md` notes only in prose).
- **C6. Partial application.** Object names select whole files from a tree (constraints, comments
  and grants come with the object); unknown-grantee and outside-selection failures are reported,
  never silently dropped; the database-level file is opt-in with names given.
- **C7. The plan as a dry run.** `--plan` prints the ordered script byte-for-byte as it would be
  applied, and opens no connection.

## What the C# succession adds (the dump's wins, carried over)

- **C8. Managed wire protocol.** No `fbclient` on the user's machine — the Python tool needs
  `libfbclient` at runtime, the dump does not.
- **C9. NativeAOT single-file binaries** per platform, no runtime to install.
- **C10. The strictness and diagnostics house style**: `[TAG] message` on stderr, stdout carries
  data only, deterministic diagnostics (no timestamps), exit codes with the same contract.
- **C11. Built-in verify** — promoted to the baseline on 2026-12-14: `fb-restore --verify` restores
  into a scratch database, dumps the scratch with `fb-dump`, and byte-compares. The dump is
  deterministic, so the byte compare is honest; this is the proof the tool owes its users.

## Deferred candidates (after the first release, unless the owner reopens)

- **C12. Deferred computed columns as a first-class plan feature**: the Python tool defers by
  retry; the dump's dependency rows (`RDB$DEPENDENCIES`, ADR-0005) could place them deliberately —
  create the table without the column, add it after the partner exists (the column's position then
  differs; the dump documents that honesty already).
- **C13. Statement execution with `isql` fidelity**: `SET SQL DIALECT` is read and applied as a
  connection property, never executed; `-nodbtriggers`-equivalent suppression for DDL triggers
  needs an owner decision (the Python restore lets them fire and documents the blast radius).
- **C14. Config file and filters in the restore's own grammar** — the same patterns the dump has
  (`fb-dump.toml`-style defaults, include/exclude over the objects applied). Only after the core.

## Explicitly out (unless the owner reopens)

- Creating or dropping databases.
- Migrating a populated database up to date (`--force` there is a warning, not a feature).
- Data migration: `INSERT`s in the input are applied, data dumps are not a thing.
- Firebird 2.5.
