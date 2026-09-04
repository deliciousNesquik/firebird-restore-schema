# fb-restore

**English** · [Русский](README.ru.md)

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![Firebird 3/4/5](https://img.shields.io/badge/Firebird-3%20%7C%204%20%7C%205-orange)](https://firebirdsql.org/)

`fb-restore` applies a **Firebird** schema from a tree of `.sql` files or one script — in dependency order, into a database that already exists.

It is the other half of [`fb-dump`](https://github.com/deliciousNesquik/fb-dump). A dump tree is a *description* of a schema: one object per file, each file complete with its own constraints, comments and grants. That is the right shape for version control and the wrong shape for restoring, because a table's file carries the foreign keys that reference tables which may not exist yet. Putting those statements back in an order a database will accept is this tool's whole job.

## Quick start

```bash
export ISC_USER=SYSDBA ISC_PASSWORD=masterkey    # standard Firebird client variables

fb-restore -d localhost:/tmp/new.fdb schema/     # apply a tree to an empty database
fb-restore -d localhost:/tmp/new.fdb schema.sql  # …or one script
fb-dump -d SRC | fb-restore -d localhost:/tmp/new.fdb -
fb-restore --plan schema/                        # just print the order; opens no connection
```

The target database must already exist: `fb-restore` never runs `CREATE DATABASE` and never drops
anything. Create it the usual way, with the page size and character set you want:

```sql
CREATE DATABASE 'localhost:/tmp/new.fdb' PAGE_SIZE 8192 DEFAULT CHARACTER SET UTF8;
```

## Transactions, and what a failure leaves behind

**One transaction per phase.** A phase is applied and committed as a unit, so `fb-restore` is
atomic *per phase*, not per run: a failure in the middle leaves the phases before it committed, and
the target is no longer empty. Every message says so, and the fix is to drop the database and start
again rather than re-run.

There are no explicit savepoints, on purpose. Firebird already wraps every statement in an implicit
statement-level savepoint — a failed DDL statement leaves no partial metadata and does not poison
the transaction — so explicit ones would buy the behaviour we already have, at the cost of a round
trip per statement. (This is where Firebird differs from PostgreSQL, where an error does abort the
transaction.)

Every transaction is **read committed + record version, NO WAIT**. `fb-restore` never waits on a
lock: concurrent DDL on the target fails fast instead of hanging.

## Deferred retries

Statements that fail are retried while the number of them keeps shrinking — first inside their own
phase, then once more after every phase has been committed. That is what resolves the two cases
`fb-dump` documents as needing manual ordering: a computed column that selects from another table,
and a view built on another view. No dependency graph is read.

Two guards stand in front of the loop, because its work is quadratic: `--retry-rounds` (10 by
default) and a hard cap on how much may be deferred at all. If thousands of statements fail, the
problem is not ordering, and a report is more useful than another ten thousand attempts.

`--strict` turns all of it off: the first failure of any kind stops the run and rolls its phase
back. It is a gate for CI ("this script applies cleanly, first try"), not the way to restore a real
dump — a dump with either of the forward references above will not survive it.

## Before it writes anything

The input is parsed in full before the database is touched, and the database is read before it is
written to:

| Checked | Mismatch |
| --- | --- |
| the target is reachable, Firebird 3.0 or newer | fatal |
| its SQL dialect against the input's `SET SQL DIALECT` | fatal; a warning with `--force` |
| its default character set against the input's | always only a warning |
| it holds no user objects | fatal; a warning with `--force` |

A dialect mismatch is fatal because dialect 1 changes what double quotes and `DATE` mean: the DDL
would not fail, it would succeed *differently*. A character-set mismatch is only ever a warning
because restoring a WIN1251 dump into a UTF8 database is the most common deliberate migration there
is; where it genuinely breaks — index key sizes — it breaks loudly and the failure report says why.

## How the order is derived

Every statement is classified by its leading keywords into one of the phases `fb-dump` uses when it writes a single script: dialect, roles, collations, character sets, external functions, generators, exceptions, domains, tables, table alterations, primary and unique keys, **routine headers**, checks, foreign keys, indices, inactive indices, views, **routine bodies**, DML triggers, DDL and database triggers, comments, grants.

Two of those deserve a note.

**Routine headers come before bodies.** Every PSQL procedure and function is created twice: first as a header with an empty body, then with the real one. That is what makes call order irrelevant, including for mutually recursive routines. A tree contains no headers — a file is the whole object — so `fb-restore` synthesises them, cutting each routine at the first `AS` outside parentheses.

**DDL and database triggers come last.** Created earlier, they would fire on every statement that follows, which for an audit trigger means logging the entire restore.

Statements that match no rule are not guessed at: the run stops and names them by file and line. `--allow-unknown` applies them last instead. `CREATE DATABASE`, `CONNECT` and every `DROP` are refused outright — `fb-restore` applies a schema to a database somebody else created, and never removes anything.

## Applying part of a tree

```bash
fb-restore -d DSN schema/ ACCOUNT CALC_TOTAL      # two objects
fb-restore -d DSN schema/ ACCOUNT --type table    # just the table of that name
```

A name selects the **whole file** the object is defined in, so its constraints, comments and grants
come with it — a file is the complete object, and applying half of one is never right. The file name
is only a candidate: `fb-dump` puts every name through the same mangling a file system forces
(`A/B` becomes `A_B`), so the match is confirmed against the object name in the DDL, and a match
made on the file name alone says so.

Two things a selection deliberately does not do. It does not work out what else the objects need:
a selected table's foreign key to a table outside the selection cannot succeed, and it is reported
rather than silently dropped. And it does not apply the database-level file — its SQL dialect and
character set are still read, because that is what the preflight compares against, but a
database-wide grant is not something to apply to somebody who asked for two tables (`--with-database`
opts in).

Selecting works on a tree only. In a single script a `GRANT` cannot be attributed to the object it
belongs to — the classifier knows what kind of statement it is, not whose — so a selection there
would quietly leave the objects without their rights.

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

## Exit codes

| Code | Meaning |
| :---: | --- |
| `0` | Success. |
| `1` | Infrastructure: cannot connect, a preflight objection, a fatal engine error, a commit whose outcome is unknown, or input that exists but cannot be read. |
| `2` | Usage: bad arguments, or input `fb-restore` refuses to order. |
| `3` | Incomplete: statements were left unapplied, or a requested `NAME` is not in the tree. |

## Development

```bash
uv sync --dev
uv run pyright fb_restore      # 0 errors expected
uv run pytest -q               # offline suite with coverage gate (≥ 80%)
```

The suite needs neither a database nor `fbclient`. One test installs `fb-dump` and asserts that `fb-restore --plan` over a tree reproduces the script `fb-dump` writes for the same schema — the contract between the two tools, checked in CI rather than by hand.

## License

[MIT](LICENSE)
