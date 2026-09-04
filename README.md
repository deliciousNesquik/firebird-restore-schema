# fb-restore

**English** · [Русский](README.ru.md)

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![Firebird 3/4/5](https://img.shields.io/badge/Firebird-3%20%7C%204%20%7C%205-orange)](https://firebirdsql.org/)

`fb-restore` applies a **Firebird** schema from a tree of `.sql` files or one script — in dependency order, into a database that already exists.

It is the other half of [`fb-dump`](https://github.com/deliciousNesquik/fb-dump). A dump tree is a *description* of a schema: one object per file, each file complete with its own constraints, comments and grants. That is the right shape for version control and the wrong shape for restoring, because a table's file carries the foreign keys that reference tables which may not exist yet. Putting those statements back in an order a database will accept is this tool's whole job.

## Status

Работа в процессе — this repository is being built milestone by milestone. What runs today:

```bash
fb-restore --plan schema/            # print the ordered script; opens no connection
fb-restore --plan schema.sql
fb-dump -d SRC | fb-restore --plan -
```

Applying the plan to a live database is the next milestone.

## How the order is derived

Every statement is classified by its leading keywords into one of the phases `fb-dump` uses when it writes a single script: dialect, roles, collations, character sets, external functions, generators, exceptions, domains, tables, table alterations, primary and unique keys, **routine headers**, checks, foreign keys, indices, inactive indices, views, **routine bodies**, DML triggers, DDL and database triggers, comments, grants.

Two of those deserve a note.

**Routine headers come before bodies.** Every PSQL procedure and function is created twice: first as a header with an empty body, then with the real one. That is what makes call order irrelevant, including for mutually recursive routines. A tree contains no headers — a file is the whole object — so `fb-restore` synthesises them, cutting each routine at the first `AS` outside parentheses.

**DDL and database triggers come last.** Created earlier, they would fire on every statement that follows, which for an audit trigger means logging the entire restore.

Statements that match no rule are not guessed at: the run stops and names them by file and line. `--allow-unknown` applies them last instead. `CREATE DATABASE`, `CONNECT` and every `DROP` are refused outright — `fb-restore` applies a schema to a database somebody else created, and never removes anything.

## Options

| Option | Description |
| --- | --- |
| `SOURCE` | tree directory, script file, or `-` for stdin |
| `--plan` | print the ordered script to stdout and exit; opens no connection |
| `--stubs auto\|always\|never` | header-only copies of PSQL routines; `auto` makes them for a tree, not for a script that already has them |
| `--allow-unknown` | apply unclassifiable statements last instead of refusing |
| `--skip PHASE[,PHASE…]` | leave whole phases out, e.g. `--skip grant,comment` for a server without the same users |
| `--encoding ENC` | how the input is decoded (default `utf-8-sig`) |
| `-q` / `-v` | errors only / debug output (stderr) |

## Exit codes

| Code | Meaning |
| :---: | --- |
| `0` | Success. |
| `1` | Infrastructure: the input exists but cannot be read. |
| `2` | Usage: bad arguments, or input `fb-restore` refuses to order. |
| `3` | Incomplete result. |

## Development

```bash
uv sync --dev
uv run pyright fb_restore      # 0 errors expected
uv run pytest -q               # offline suite with coverage gate (≥ 80%)
```

The suite needs neither a database nor `fbclient`. One test installs `fb-dump` and asserts that `fb-restore --plan` over a tree reproduces the script `fb-dump` writes for the same schema — the contract between the two tools, checked in CI rather than by hand.

## License

[MIT](LICENSE)
