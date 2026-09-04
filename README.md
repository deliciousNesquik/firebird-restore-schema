# fb-restore

**English** · [Русский](README.ru.md)

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![Releases](https://img.shields.io/github/v/release/deliciousNesquik/fb-restore?sort=semver)](https://github.com/deliciousNesquik/fb-restore/releases)
[![Firebird 3/4/5](https://img.shields.io/badge/Firebird-3%20%7C%204%20%7C%205-orange)](https://firebirdsql.org/)

`fb-restore` applies a **Firebird** schema from a tree of `.sql` files or one script — in dependency order, into a database that already exists.

It is the other half of [`fb-dump`](https://github.com/deliciousNesquik/fb-dump). A dump tree is a *description* of a schema: one object per file, each file complete with its own constraints, comments and grants. That is the right shape for version control and the wrong shape for restoring, because a table's file carries the foreign keys that reference tables which may not exist yet. Putting those statements back in an order a database will accept is this tool's whole job.

## Contents

- [Quick start](#quick-start)
- [Installation](#installation)
- [Connection settings](#connection-settings)
- [How the order is derived](#how-the-order-is-derived)
- [Transactions, and what a failure leaves behind](#transactions-and-what-a-failure-leaves-behind)
- [Deferred retries](#deferred-retries)
- [Before it writes anything](#before-it-writes-anything)
- [Applying part of a tree](#applying-part-of-a-tree)
- [Options](#options)
- [Exit codes](#exit-codes)
- [Limitations](#limitations)
- [Development](#development)
- [License](#license)

## Quick start

```bash
export ISC_USER=SYSDBA ISC_PASSWORD=masterkey    # standard Firebird client variables

fb-restore -d localhost:/tmp/new.fdb schema/     # apply a tree to an empty database
fb-restore -d localhost:/tmp/new.fdb schema.sql  # …or one script
fb-dump -d SRC | fb-restore -d localhost:/tmp/new.fdb -
fb-restore --plan schema/                        # just print the order; opens no connection
```

The target database must already exist: `fb-restore` never runs `CREATE DATABASE` and never drops anything. Create it the usual way, with the page size and character set you want:

```sql
CREATE DATABASE 'localhost:/tmp/new.fdb' PAGE_SIZE 8192 DEFAULT CHARACTER SET UTF8;
```

## Installation

### Prebuilt binaries (no Python installed)

Download the executable for your platform from the [Releases](https://github.com/deliciousNesquik/fb-restore/releases) page.

```bash
chmod +x fb-restore-linux-x64 && ./fb-restore-linux-x64 --help
```

The binary still needs the **Firebird client library** (`fbclient.dll` / `libfbclient.so` / `libfbclient.dylib`) at runtime — `firebird-driver` loads it. It is present wherever a Firebird client or server is installed. On macOS, the binary is unsigned; allow it once in *System Settings → Privacy & Security*.

### From source

```bash
git clone https://github.com/deliciousNesquik/fb-restore.git && cd fb-restore
uv run fb-restore --help         # uv builds the environment based on pyproject.toml
```

Python 3.11+, one dependency: `firebird-driver` (2.x). Without `uv`: install the package into a virtual environment and run `fb-restore` or `python -m fb_restore`.

## Connection settings

Flags take precedence over environment variables. The password is **never** accepted from the command line (it would leak via `ps`); set `ISC_PASSWORD` in the environment.

| Flag | Environment variable | Default | Meaning |
| --- | --- | --- | --- |
| `-d`, `--database DSN` | `FB_DATABASE` | *required* | Target: alias, file path, or `HOST:ALIAS_OR_PATH`. Must already exist. |
| `-u`, `--user USER` | `ISC_USER` | driver default | Database user. |
| — | `ISC_PASSWORD` | — | Password. |
| `-r`, `--role ROLE` | `FB_ROLE` | — | SQL role to connect with. |
| `--charset CS` | `FB_CHARSET` | `UTF8` | Connection character set. |

`ISC_USER` and `ISC_PASSWORD` are standard variables that the Firebird client library reads itself; `fb-restore` only passes them through. It does not read `.env` files — use the shell (`set -a; . ./.env; set +a`), `direnv`, or `uv run --env-file .env fb-restore …`. The variables are shown in `.env.example`, and they are `fb-dump`'s, so one file serves both tools.

There is deliberately no isolation setting. The transaction that applies DDL is fixed at read committed + record version + NO WAIT, and a choice there would be a choice of how to hang.

## How the order is derived

Every statement is classified by its leading keywords into one of the phases `fb-dump` uses when it writes a single script: dialect, roles, collations, character sets, external functions, generators, exceptions, domains, tables, table alterations, primary and unique keys, **routine headers**, checks, foreign keys, indices, inactive indices, views, **routine bodies**, DML triggers, DDL and database triggers, comments, grants.

Two of those deserve a note.

**Routine headers come before bodies.** Every PSQL procedure and function is created twice: first as a header with an empty body, then with the real one. That is what makes call order irrelevant, including for mutually recursive routines. A tree contains no headers — a file is the whole object — so `fb-restore` synthesises them, cutting each routine at the first `AS` outside parentheses.

**DDL and database triggers come last.** Created earlier, they would fire on every statement that follows, which for an audit trigger means logging the entire restore.

Matching looks only at the *head* of a statement — everything from the first `AS` at parenthesis depth zero is ignored — so an `ALTER TABLE` inside a procedure body cannot reclassify the `CREATE` that contains it. And only bare words match keywords, so a table called `"PRIMARY"` or a trigger called `"FOR"` is read as a name.

Statements that match no rule are not guessed at: the run stops and names them by file and line. `--allow-unknown` applies them last instead. Data statements (`INSERT`, `UPDATE`, `EXECUTE PROCEDURE`…) are recognised and run after the schema without a flag. `CREATE DATABASE`, `CONNECT` and every `DROP` are refused outright — `fb-restore` applies a schema to a database somebody else created, and never removes anything.

## Transactions, and what a failure leaves behind

**One transaction per phase.** A phase is applied and committed as a unit, so `fb-restore` is atomic *per phase*, not per run: a failure in the middle leaves the phases before it committed, and the target is no longer empty. Every message says so, and the fix is to drop the database and start again rather than re-run.

There are no explicit savepoints, on purpose. Firebird already wraps every statement in an implicit statement-level savepoint — a failed DDL statement leaves no partial metadata and does not poison the transaction — so explicit ones would buy the behaviour we already have, at the cost of a round trip per statement. (This is where Firebird differs from PostgreSQL, where an error does abort the transaction.)

Every transaction is **read committed + record version, NO WAIT**. `fb-restore` never waits on a lock: concurrent DDL on the target fails fast instead of hanging.

## Deferred retries

Statements that fail are retried while the number of them keeps shrinking — first inside their own phase, then once more after every phase has been committed. That is what resolves the two cases `fb-dump` documents as needing manual ordering: a computed column that selects from another table, and a view built on another view. No dependency graph is read.

Two guards stand in front of the loop, because its work is quadratic: `--retry-rounds` (10 by default) and a hard cap on how much may be deferred at all. If thousands of statements fail, the problem is not ordering, and a report is more useful than another ten thousand attempts.

Anything not recognised as fatal is retried. That is the safe default in both directions: a code we fail to recognise costs one extra attempt, while a *missed* fatal code would mean a doomed run hammering a dead connection — so the small set that stops everything is the one that has to be right. Failures are reported with the engine's own words, the SQLSTATE and the codes behind the verdict, and `--write-failed FILE` writes them out as a script you can run again.

`--strict` turns all of it off: the first failure of any kind stops the run and rolls its phase back. It is a gate for CI ("this script applies cleanly, first try"), not the way to restore a real dump — a dump with either of the forward references above will not survive it.

## Before it writes anything

The input is parsed in full before the database is touched, and the database is read before it is written to:

| Checked | Mismatch |
| --- | --- |
| the target is reachable, Firebird 3.0 or newer | fatal |
| its SQL dialect against the input's `SET SQL DIALECT` | fatal; a warning with `--force` |
| its default character set against the input's | always only a warning |
| it holds no user objects | fatal; a warning with `--force` |

A dialect mismatch is fatal because dialect 1 changes what double quotes and `DATE` mean: the DDL would not fail, it would succeed *differently*. A character-set mismatch is only ever a warning because restoring a WIN1251 dump into a UTF8 database is the most common deliberate migration there is; where it genuinely breaks — index key sizes — it breaks loudly and the failure report says why.

`SET SQL DIALECT` itself is never executed: it is an `isql` command, which the server rejects. It is read, compared with the target, and used to set the dialect statements are sent with — which has to happen *before* connecting, because the client dialect is fixed at that moment.

## Applying part of a tree

```bash
fb-restore -d DSN schema/ ACCOUNT CALC_TOTAL      # two objects
fb-restore -d DSN schema/ ACCOUNT --type table    # just the table of that name
```

A name selects the **whole file** the object is defined in, so its constraints, comments and grants come with it — a file is the complete object, and applying half of one is never right. The file name is only a candidate: `fb-dump` puts every name through the same mangling a file system forces (`A/B` becomes `A_B`), so the match is confirmed against the object name in the DDL, and a match made on the file name alone says so.

Two things a selection deliberately does not do. It does not work out what else the objects need: a selected table's foreign key to a table outside the selection cannot succeed, and it is reported rather than silently dropped. And it does not apply the database-level file — its SQL dialect and character set are still read, because that is what the preflight compares against, but a database-wide grant is not something to apply to somebody who asked for two tables (`--with-database` opts in).

Selecting works on a tree only. In a single script a `GRANT` cannot be attributed to the object it belongs to — the classifier knows what kind of statement it is, not whose — so a selection there would quietly leave the objects without their rights.

## Options

| Option | Description |
| --- | --- |
| `SOURCE` | tree directory, script file, or `-` for stdin |
| `NAME…` | object names to apply; none = everything in `SOURCE` (tree only) |
| `-d`, `--database DSN` | target database [env `FB_DATABASE`] |
| `-u`, `--user`, `-r`, `--role`, `--charset` | connection settings [env `ISC_USER`, `FB_ROLE`, `FB_CHARSET`; password only via `ISC_PASSWORD`] |
| `--plan` | print the ordered script to stdout and exit; opens no connection |
| `--strict` | stop at the first failure and roll its phase back |
| `--force` | continue past a preflight objection |
| `--retry-rounds N` | how often failed statements are retried while their number shrinks (default 10) |
| `--write-failed FILE` | write the statements that failed as a runnable script (`-` for stdout) |
| `--max-errors N` | how many failures to print in full (default 20) |
| `--stubs auto\|always\|never` | header-only copies of PSQL routines; `auto` makes them for a tree, not for a script that already has them |
| `--allow-unknown` | apply unclassifiable statements last instead of refusing |
| `--skip PHASE[,PHASE…]` | leave whole phases out, e.g. `--skip grant,comment` for a server without the same users |
| `--encoding ENC` | how the input is decoded (default `utf-8-sig`) |
| `--type TYPE` | restrict `NAME` to one category — the same words `fb-dump --list` prints |
| `--with-database` | with `NAME` given, also apply the database-level file |
| `-q` / `-v` | errors only / debug output (stderr) |

Diagnostics go to **stderr**; only `--plan` writes to stdout. Nothing in the output carries a timestamp or an elapsed time, so two identical runs produce identical diagnostics — use `time fb-restore …` if you want the duration.

## Exit codes

| Code | Meaning |
| :---: | --- |
| `0` | Success. |
| `1` | Infrastructure: cannot connect, a preflight objection, a fatal engine error, a commit whose outcome is unknown, or input that exists but cannot be read. |
| `2` | Usage: bad arguments, or input `fb-restore` refuses to order. |
| `3` | Incomplete: statements were left unapplied, or a requested `NAME` is not in the tree. |

## Limitations

- **Not atomic per run**, only per phase — see above. A failure leaves a partially built database, and the honest fix is to drop it.
- **Object ownership is not restored.** A dump does not record it, so everything belongs to whoever connects. The structure matches the source; the owner, and therefore the owner's implicit privileges, do not.
- **Users are not part of a schema.** Firebird accepts a `GRANT` to a user who does not exist, but `GRANTED BY` naming a grantor who does not exist fails, and such statements are reported. Create the users and roles you need first, or pass `--skip grant`.
- **`--force` into a non-empty database is a migration, not a restore.** About a quarter of the statements `fb-dump` writes have no `CREATE OR ALTER` form in Firebird, so objects that already exist keep their old definition. Bringing a populated database up to date is a different job for a different tool.
- **No dependency graph is read.** The deferred retries cover the cases `fb-dump` documents, routine stubs cover mutual recursion, and anything else is reported rather than guessed at.
- **Data is out of scope.** A dump is a schema; `INSERT`s that happen to be in the input are recognised and applied after it.
- Firebird 2.5 is out of scope (different driver).

## Development

```bash
uv sync --dev
uv run pyright fb_restore      # 0 errors expected
uv run pytest -q               # offline suite with coverage gate (≥ 80%)
```

The suite needs neither a database nor `fbclient`: the engine talks to a protocol with four methods, and the tests give it a fake transaction that records what was executed and models durability, so even "which statements survive a rollback" is asserted offline.

One test installs `fb-dump` and asserts that `fb-restore --plan` over a tree reproduces, byte for byte, the script `fb-dump` writes for the same schema. The two tools are separate repositories with no shared library — the phase order, the renderer, `safe_component` and the manifest format are copied — and that test, with the rest of `tests/test_contract.py`, is what keeps the copies from drifting. When one of them goes red, `fb-dump` changed underneath us.

## License

[MIT](LICENSE)
