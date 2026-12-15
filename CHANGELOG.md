# Changelog

All notable changes to this project are documented here, in the spirit of
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/). The versions are the succession's:
the C# fb-restore starts at 2.0.0 and replaces the Python fb-restore 1.x line once proven
(the dump's ADR-0002 shape).

## [2.0.0] — 2026-12-15

### Added

- The planning home: the idea, the capability baseline (C1–C11, agreed 2026-12-14), the
  development pipeline, and the frozen phase plan (the сверка плана gate passed 2026-12-14).
- Phase R0 spikes, both passed (`docs/adr/0000-phase-r0-spikes.md`): writable transactions ×
  NativeAOT × FirebirdClient 10.3.4, and the target's default `SQL SECURITY` read path
  (`RDB$DATABASE.RDB$SQL_SECURITY`).
- Phase R1, the offline core: the splitter, the head-only classifier, routine stubs, the tree and
  script sources, the renderer, and the dependency-ordered plan builder, through `--plan`.
  `fb-restore --plan` reproduces `fb-dump` 2.2.0's script byte for byte — from the script, from the
  reconstructed tree, and through the pipe — under NativeAOT. Two contract corrections the goldens
  forced over the predecessor: the synthesized stub body is the dump's single-line `BEGIN END`, and
  the dump's modern-form table triggers (`ON <relation>`, no FOR) classify as DML.
- Phase R3, the live half: the provider module (the only one that knows FirebirdClient) with the
  writable no-wait transaction options and the probe, the preflight (dialect fatal, charset
  warning, emptiness fatal unless --force, and the target's default `SQL SECURITY` warning), the
  full apply path through the CLI with the exit-code contract 0/1/2/3. Everything is proven
  offline over the provider seams; the first live contact is the owner's R5 gate.
- Phase R4, the proof and the packaging: `--verify SCRATCH_DSN` — apply to the owner's
  pre-existing empty scratch, dump it with the installed fb-dump binary, byte-compare with the
  plan; a difference is classified against the shapes the dump documents (a view re-dumped unequal
  is named and passes, anything else is an unexplained difference). The CI matrix (three OS, zero
  warnings, serial suite, NativeAOT publish per push, no Firebird) and the README pair (EN source,
  RU mirror) round out the release-facing surface.
- Phase R5, the live gate (2026-12-14, `docs/live-gate-2026-12-14.md`): the fixture re-seeded and
  re-recorded live (the goldens grew the ADR-0005 dependency pair); L1 passed — 190/190 statements
  applied to a live Firebird 5.0.3 in 21 phases, and `--verify` proved its re-dump byte-for-byte
  equal to the plan; L3 passed — `--plan` reproduces the live fb-dump dump byte for byte; the
  Python predecessor applied the same script (190/190) and its database re-dumped equal. Findings
  fixed: the provider's no-user path fails on macOS through SSPI (the user now defaults to
  SYSDBA, isql's own default), the catalog facts read from `RDB$DATABASE` (not the invented
  MON$DATABASE columns), and the verify's child fb-dump gets an explicit user.
- Phase R4, the proof and the packaging: `--verify SCRATCH_DSN` — apply to the owner's
  pre-existing empty scratch, dump it with the installed fb-dump binary, byte-compare with the
  plan; a difference is classified against the shapes the dump documents (a view re-dumped unequal
  is named and passes, anything else is an unexplained difference). The CI matrix (three OS, zero
  warnings, serial suite, NativeAOT publish per push, no Firebird) and the README pair (EN source,
  RU mirror) round out the release-facing surface.
- Phase R2, the engine and the error verdicts, proven offline on transaction fakes: one transaction
  per phase with no savepoints, the in-phase fixed point and the drain after every phase, the round
  and defer-cap guards, strict mode, and the commit-failure replay that attributes an error to its
  own statement. The inverted error classification — anything not known fatal is retried — pinned by
  the predecessor's live-captured corpus and the R0 spike's NO WAIT numbers. write_failed renders
  the failed statements as a runnable script; the summary says what is durable.
