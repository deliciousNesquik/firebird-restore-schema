# firebird-restore-schema

The C# succession of [`fb-restore`](https://github.com/deliciousNesquik/fb-restore) — the tool that
applies a Firebird schema from a [`firebird-dump-schema`](https://github.com/deliciousNesquik/firebird-dump-schema)
dump, in an order the database accepts.

## Status: baseline agreed (2026-12-14), the plan is next. Nothing is implemented here.

This folder is the planning home: the idea, the capability baseline, the references a future session
needs. The development pipeline and its gates live in [PIPELINE.md](PIPELINE.md) — **read that
first**, then [IDEA.md](IDEA.md), then [CAPABILITIES-DRAFT.md](CAPABILITIES-DRAFT.md) — the
baseline, agreed 2026-12-14. The full link list with one-line "why it matters" notes is
[REFERENCES.md](REFERENCES.md).

## The succession this follows

The same story the dump already went through, and the docs that tell it:

- `fb-dump` (Python) → `firebird-dump-schema` (C# 2.x): same command surface, canonical output,
  succession version number, the Python line preserved — told in
  `firebird-dump-schema/docs/adr/0001-csharp-rewrite.md` and `0002-no-parity-canonical-csharp.md`.
- `fb-restore` (Python 1.0.2, mature, live-proven) → `firebird-restore-schema` (this project).
  The Python tool stays until the C# one replaces it, and it is the oracle this project verifies
  itself against — the same role the parity harness played for the dump.

## The ground rules that carry over

The sibling repository's [AGENTS.md](../firebird-dump-schema/AGENTS.md) is the standing rulebook:
TDD with the failing test first, conventional commits with no AI mentions, zero warnings under
`TreatWarningsAsErrors`, NativeAOT publishing, `[TAG] message` diagnostics on stderr, ordinal name
handling, explicit transaction options on every Firebird connection — and for this tool, a new
decision to make: the transactions are **writable**. The dump's read-only rule does not carry over;
the NO WAIT fail-fast rule does (the Python fb-restore fixed its own answer: read committed +
record version, NO WAIT, "a choice there would be a choice of how to hang").

## What the pair hands this project

- `fb-dump` 2.2.0 writes two artifacts: one ordered apply script for an **empty** database, or a
  tree with a `.fb-dump.toml` manifest. Its phase order, renderer, `safe_component` and manifest
  format are copied into the Python fb-restore and kept from drifting by contract tests — the same
  copies a C# successor inherits.
- `fb-restore` 1.0.2 applies a tree or script in dependency order: phase classification, routine
  stubs, one transaction per phase, deferred retries, preflight, partial selection, `--plan`.
  Its semantics, live lessons and refusals are the spec-source — see [REFERENCES.md](REFERENCES.md).
- The known gap both tools document: computed columns that read other tables, and views over
  views. The Python answer is deferred retries; the dump side now also orders tables and warns
  (ADR-0005 in the dump repo). A C# restore inherits both stories and decides its own.

## The open questions — decided with the owner, 2026-12-14

1. Succession shape: the dump precedent (ADR-0002's shape) — the C# tool takes the succession
   number (2.0), the Python fb-restore retires to a tag once the successor proves itself.
2. Wire protocol: managed (`FirebirdSql.Data.FirebirdClient`, no client library — the dump's win).
3. Transaction model: one transaction per phase, no savepoints — Firebird's implicit
   statement-level savepoints keep a failed DDL from poisoning the transaction; a failed commit is
   replayed per statement (the Python engine's `_isolate` answer).
4. Contract tests: the form is settled by C11 — byte-for-byte against `fb-dump` output; which tests
   pin it is the plan's job (the pipeline's checklist requires them named explicitly).
5. License: MIT, like both siblings.
6. Name in the CLI: `fb-restore`.

The capability baseline went with them: **C1–C10 + C11** ([CAPABILITIES-DRAFT.md](CAPABILITIES-DRAFT.md)),
with `fb-restore --verify` as the built-in proof and a new preflight warning for the target's
default `SQL SECURITY` (the gap `applying-the-script.md` notes in prose — the dump carries no
source default, so the preflight warns what the target's default will do to clause-less objects).
C12–C14 are deferred until after the first release.
