# firebird-restore-schema

**English** | [Русский](README.ru.md)

[![Latest release](https://img.shields.io/github/v/release/deliciousNesquik/firebird-restore-schema?sort=semver)](https://github.com/deliciousNesquik/firebird-restore-schema/releases)
[![CI](https://github.com/deliciousNesquik/firebird-restore-schema/actions/workflows/ci.yml/badge.svg)](https://github.com/deliciousNesquik/firebird-restore-schema/actions/workflows/ci.yml)
[![Downloads](https://img.shields.io/github/downloads/deliciousNesquik/firebird-restore-schema/total)](https://github.com/deliciousNesquik/firebird-restore-schema/releases)
[![Platforms](https://img.shields.io/badge/platforms-Linux%20%7C%20macOS%20%7C%20Windows-blue)](#install)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE.md)
[![standard-readme compliant](https://img.shields.io/badge/readme%20style-standard-brightgreen.svg?style=flat-square)](https://github.com/RichardLitt/standard-readme)

Restore a Firebird schema from a fb-dump dump — in an order the database accepts, with proof.

**A native C# command-line tool — `fb-restore` — that applies a Firebird schema from a
[`firebird-dump-schema`](https://github.com/deliciousNesquik/firebird-dump-schema) dump — a tree
of `.sql` files, one ordered script, or a pipe — into an empty Firebird 3/4/5 database, in 21
dependency phases, and proves the restore with a byte-for-byte roundtrip.**

fb-restore is native and self-contained: .NET 10 published with NativeAOT — a single-file native
executable per OS (`linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`, `win-x64`), no .NET runtime
to install and no Firebird client library on the machine; the wire protocol is managed
([`FirebirdSql.Data.FirebirdClient`](https://www.nuget.org/packages/FirebirdSql.Data.FirebirdClient)).
The target must already exist and should be empty; fb-restore never creates or drops a database
and never removes anything.

It is the C# succession of the Python `fb-restore` 1.0.2 — the same command surface and exit
codes; the Python 1.x line is preserved on the `python` branch and retires when this tool proves
itself (the same succession [`firebird-dump-schema`](https://github.com/deliciousNesquik/firebird-dump-schema)
made from its Python line).

## Table of Contents

- [Security](#security)
- [Background](#background)
- [Install](#install)
  - [Prebuilt binaries](#prebuilt-binaries)
  - [Build from source](#build-from-source)
- [Usage](#usage)
  - [CLI](#cli)
  - [Applying the dump](#applying-the-dump)
  - [The proof: --verify](#the-proof---verify)
- [Development](#development)
- [Maintainers](#maintainers)
- [Thanks](#thanks)
- [Contributing](#contributing)
- [License](#license)

## Security

fb-restore is safe by construction:

- Every transaction is **read committed + record version + WRITE + NO WAIT** — one transaction per
  phase, committed as a unit; a failure leaves every earlier phase committed and the summary says
  so.
- The tool **never creates or drops a database** and never removes anything (`DROP` refuses
  before any walk). The target must exist; a populated target refuses unless `--force`.
- The plan is **deterministic**: the same dump plans to the same statements, every time.
- The password comes from `ISC_PASSWORD`; it is never a command-line option, so it cannot leak
  into shell history or process listings. The other connection settings also read environment
  variables (`FB_DATABASE`, `ISC_USER`, `FB_ROLE`, `FB_CHARSET`); see [Usage](#usage).

Every release carries `SHA256SUMS.txt` over its zips — verify before unpacking. The binaries
carry no Developer ID signature and are not notarized (an ad-hoc local signature only); see
[Install](#install).

## Background

fb-restore applies what [`firebird-dump-schema`](https://github.com/deliciousNesquik/firebird-dump-schema)
writes: a tree of one `.sql` file per object plus a `.fb-dump.toml` manifest, or one ordered
apply script on stdout. The dump's contract is documented in its
[applying-the-script guide](https://github.com/deliciousNesquik/firebird-dump-schema/blob/main/docs/applying-the-script.md);
this tool implements that contract and proves it.

It started as the Python 1.x tool ([`fb-restore`](https://github.com/deliciousNesquik/fb-restore),
1.0.2) and was rewritten in C# for the same reasons its sibling dump was: the same command
surface, canonical output, NativeAOT binaries, and a managed wire protocol. The Python 1.x line
is preserved on the `python` branch and the `v1.0.x` tags; it retires when this tool has proven
itself (the same succession the dump made — its
[ADR-0002](https://github.com/deliciousNesquik/firebird-dump-schema/blob/main/docs/adr/0002-no-parity-canonical-csharp.md)
is this repo's shape).

The design decisions and their reasons live in the [architecture decision records](docs/adr/);
the development plan and its gates in [PLAN.md](PLAN.md); the terms used across the docs, the
code and the ADRs follow the dump's [GLOSSARY](https://github.com/deliciousNesquik/firebird-dump-schema/blob/main/GLOSSARY.md).

## Install

### Prebuilt binaries

Prebuilt per-RID zips are on the [**Releases**](https://github.com/deliciousNesquik/firebird-restore-schema/releases)
page — download, unpack and run. No Firebird client library is needed.

| File | Platform |
| :--- | :--- |
| `fb-restore-<version>-linux-x64.zip` | Linux x64 |
| `fb-restore-<version>-linux-arm64.zip` | Linux ARM64 |
| `fb-restore-<version>-osx-arm64.zip` | macOS Apple Silicon |
| `fb-restore-<version>-osx-x64.zip` | macOS Intel |
| `fb-restore-<version>-win-x64.zip` | Windows x64 |

Every platform installs the same way: unpack, run.

The version in the file name is the release tag without its `v` prefix. Every release also
carries `SHA256SUMS.txt` over the five zips; verify before unpacking:

```bash
sha256sum -c SHA256SUMS.txt      # Linux; on macOS: shasum -a 256 -c SHA256SUMS.txt
```

The binaries carry no Developer ID signature and are not notarized — `codesign -dv` shows an
ad-hoc local signature. On macOS, Gatekeeper quarantines the downloaded zip and refuses the
first run; after unpacking, remove the quarantine attribute:

```bash
xattr -d com.apple.quarantine fb-restore
```

### Build from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download) plus the NativeAOT toolchain
for your OS — the Xcode command line tools on macOS, clang on Linux, and the Visual Studio
"Desktop development with C++" workload on Windows.

```bash
git clone https://github.com/deliciousNesquik/firebird-restore-schema.git
cd firebird-restore-schema

dotnet build                                                # 0 warnings required (TreatWarningsAsErrors)
dotnet test                                                 # the whole suite, runs serially
dotnet publish src/FirebirdRestoreSchema -r osx-arm64 -p:PublishAot=true   # one native binary per RID
```

## Usage

`fb-restore` applies a fb-dump dump — a tree directory, a script file, or a pipe — into an
empty Firebird 3/4/5 database and prints the phase report to stderr; only `--plan` and
`--verify`'s comparison write to stdout:

```bash
# the apply order, printed to stdout — byte-identical to what fb-dump writes; opens no connection
fb-restore schema/ --plan

# apply everything to an empty target (it must already exist; this tool never creates or drops one)
fb-restore schema/ -d localhost/3050:target.fdb -u SYSDBA

# apply a subset, whole files only (a table brings its constraints, comments and grants)
fb-restore schema/ LC_PARENT LC_CHILD -d target.fdb

# the proof: apply into a pre-existing empty scratch database, dump it with the installed
# fb-dump, and byte-compare with the plan
fb-restore schema/ --verify localhost/3050:scratch.fdb --fb-dump /path/to/fb-dump
```

### CLI

Connection settings: `-d/--database`, `-u/--user`, `-r/--role`, `--charset`, or the environment
(`FB_DATABASE`, `ISC_USER`, `ISC_PASSWORD` — the password is never a command-line option,
`FB_ROLE`, `FB_CHARSET`). Run modes and guards: `--plan`, `--verify SCRATCH_DSN` (with
`--fb-dump PATH`), `--strict` (no deferred retries), `--force` (continue past a preflight
objection), `--retry-rounds N`, `--max-errors N`, `--write-failed FILE`, `--stubs
auto|always|never`, `--allow-unknown`, `--skip PHASE[,PHASE...]`, `--type TYPE` + NAME selection
(tree only), `--with-database`, `-q/--quiet`, `-v/--verbose`, `--version`, `--help`.

Exit codes: `0` applied; `1` infrastructure (connect, preflight objection, fatal engine error);
`2` usage error or input the tool refuses to order; `3` incomplete — statements were left
unapplied and are named in the report.

### Applying the dump

The statements are classified by their leading words and sorted into fb-dump's own phases: roles
(grantees) first, tables without their keys so tables never reference each other, routine headers
with empty bodies before the real bodies so call order is irrelevant, DDL and database triggers
dead last so they fire on nothing. One transaction per phase, committed as a unit; deferred
retries with hard guards (`--retry-rounds`, a deferral cap) resolve the forward references the
dump documents. A failed commit is replayed one statement at a time, so the error is attributed
to its own statement instead of whichever ran last. `DROP`, `CREATE DATABASE` and `CONNECT`
refuse before any walk; the tool never removes anything.

## Development

```bash
dotnet build                                                   # 0 warnings required (TreatWarningsAsErrors)
dotnet test                                                    # the whole suite, runs serially
dotnet test -- --filter-class FirebirdRestoreSchema.Tests.RenderTests  # one class
dotnet publish src/FirebirdRestoreSchema -r osx-arm64 -p:PublishAot=true   # one native binary per RID
```

The contract with `fb-dump` is pinned by committed goldens: `--plan` reproduces `fb-dump` 2.2.0's
script byte for byte — from a script, from a tree, and through the pipe. The live gate
(`docs/live-gate-2026-12-14.md`) applied a real production metadata tree to Firebird 5.0.3:
44,906 of 44,942 statements in 21 phases, the re-dump byte-for-byte equal to the plan.

## Maintainers

[@deliciousNesquik](https://github.com/deliciousNesquik)

## Thanks

The [Firebird](https://www.firebirdsql.org/) team; the Python `fb-restore` 1.x line — the
behavioral spec and the oracle this tool was verified against; and the sibling
[`firebird-dump-schema`](https://github.com/deliciousNesquik/firebird-dump-schema) — the dump
this restore was built for, whose docs and workflows this repo mirrors.

## Contributing

PRs welcome — the house rules live in [AGENTS.md](AGENTS.md): TDD with the failing test first,
zero warnings, conventional commits, and the whole suite before done.

## License

[MIT](LICENSE.md)
