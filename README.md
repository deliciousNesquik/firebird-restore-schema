# firebird-restore-schema

The C# succession of [`fb-restore`](https://github.com/deliciousNesquik/fb-restore) — the tool that
applies a Firebird schema from a [`firebird-dump-schema`](https://github.com/deliciousNesquik/firebird-dump-schema)
dump, in an order the database accepts — and proves the restore worked.

**Status: the offline core and the engine are implemented and contract-tested; the live gate
(restoring into a real Firebird) is the owner's step, not yet passed.** The predecessor stays the
oracle until this tool proves itself — the same succession the dump made, and it retires to a tag
the same way.

## Install

Native and self-contained: .NET 10 published with NativeAOT — a single-file native executable per
OS, no .NET runtime to install and no Firebird client library on the machine (the wire protocol is
managed, [`FirebirdSql.Data.FirebirdClient`](https://www.nuget.org/packages/FirebirdSql.Data.FirebirdClient)).

| Release | Platform |
| --- | --- |
| `fb-restore-<version>-linux-x64.zip` | Linux x64 |
| `fb-restore-<version>-linux-arm64.zip` | Linux ARM64 |
| `fb-restore-<version>-osx-arm64.zip` | macOS Apple Silicon |
| `fb-restore-<version>-osx-x64.zip` | macOS Intel |
| `fb-restore-<version>-win-x64.zip` | Windows x64 |

Build from source: `dotnet publish src/FirebirdRestoreSchema -r <RID> -p:PublishAot=true` (a
.NET 10 SDK; `global.json` pins it).

## What it does

`fb-dump` writes one of two artifacts: the whole schema as one script, or a tree of one `.sql` file
per object plus a `.fb-dump.toml` manifest. The script is ordered for an **empty** database; the
tree is a description, with no apply order. fb-restore turns either back into that order and
applies it — and proves the restore:

```bash
# the apply order, printed to stdout — byte-identical to what fb-dump would have written; no connection
fb-restore schema/ --plan
fb-restore schema.sql --plan
fb-dump -d source.fdb | fb-restore - --plan

# apply everything to an empty target (it must already exist; this tool never creates or drops one)
fb-restore schema/ -d localhost/3050:target.fdb -u SYSDBA

# apply a subset, whole files only (a table brings its constraints, comments and grants)
fb-restore schema/ LC_PARENT LC_CHILD -d target.fdb

# the proof: restore into a pre-existing empty scratch database, dump it with fb-dump, byte-compare
fb-restore schema/ --verify localhost/3050:scratch.fdb
```

Connection settings: `-d` / `-u` / `-r` / `--charset`, or the environment
(`FB_DATABASE`, `ISC_USER`, `ISC_PASSWORD`, `FB_ROLE`, `FB_CHARSET` — the names fb-dump uses, so one
`.env` serves both tools). The password only ever comes from the environment.

## The order

Statements are classified by their leading words and sorted into fb-dump's own phases: roles
(grantees) first, tables without their keys so tables never reference each other, routine headers
with empty bodies before the real bodies so call order is irrelevant, DDL and database triggers
dead last so they fire on nothing. `--skip grant,comment` leaves whole phases out. Statements that
cannot be classified stop the run (exit 2) unless `--allow-unknown` applies them last; `DROP`,
`CREATE DATABASE` and `CONNECT` refuse always — the tool applies a schema and never removes
anything.

## Durability and honesty

One transaction per phase: a phase is applied and committed as a unit, so a failure leaves every
earlier phase committed — and the summary says so. A failed commit is replayed one statement at a
time, so the error is attributed to its own statement instead of whichever ran last. Failed
statements that keep failing after the retry rounds are reported and written as a runnable script
(`--write-failed FILE`); the exit code is 3, incomplete. Every transaction is read committed +
record version + **NO WAIT** — the tool never waits on a lock, it fails fast. No savepoints:
Firebird's implicit statement-level savepoint already keeps a failed DDL from poisoning the
transaction.

Exit codes: `0` applied, `1` infrastructure, `2` usage or input the tool refuses to order, `3`
incomplete.

Diagnostics go to stderr as `[TAG] message` lines; stdout carries data only; there are no
timestamps — two identical runs produce identical output.

## Before the first write

Preflight reads the target: the engine (Firebird 3.0 or newer), the dialect (a mismatch down is
fatal — dialect 1 does not fail loudly, it succeeds *differently*; `--force` continues), the default
character set (a mismatch is only a warning — WIN1251 into UTF8 is the common deliberate
migration), the user objects (a populated target refuses; `--force` continues, and objects that
already exist keep their old definition), and the target's default `SQL SECURITY` (a DEFINER
default is warned about: every object the dump writes without an explicit clause will run as
DEFINER).

## Known limits

The five shapes `firebird-dump-schema` documents in its `docs/applying-the-script.md` are this
tool's problem list too: a computed column that calls a PSQL routine cannot apply (remove it,
apply, add it back by hand); a view over another view may re-dump unequal — `--verify` names that
shape instead of failing; a stale package body is dumped as stored and may be refused; DDL
triggers see only the creations that follow them. Data (`INSERT`s) in the input is applied; data
dumps are not a thing. Firebird 2.5 is out of scope.

## Development

```bash
dotnet build                                                   # 0 warnings required (TreatWarningsAsErrors)
dotnet test                                                    # the whole serial suite
dotnet test -- --filter-class FirebirdRestoreSchema.Tests.RenderTests  # one class
dotnet publish src/FirebirdRestoreSchema -r osx-arm64 -p:PublishAot=true
```

The contract with `fb-dump` is pinned by committed goldens: `--plan` reproduces `fb-dump` 2.2.0's
script byte for byte, from a script, from a tree, and through the pipe. The predecessor — the
Python `fb-restore` 1.0.2 — is the behavioral spec and the oracle; its semantics live in this tool
by port, its decisions by reference. Decisions live in `docs/adr/`; the plan and its gates in
[PLAN.md](PLAN.md); the pipeline in [PIPELINE.md](PIPELINE.md).

## License

[MIT](LICENSE.md) — like both siblings.

## Русская версия

[README.ru.md](README.ru.md)
