# Changelog

All notable changes to this project are documented here, in the spirit of
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/). The versions are the succession's:
the C# fb-restore starts at 2.0.0 and replaces the Python fb-restore 1.x line once proven
(the dump's ADR-0002 shape).

## [Unreleased]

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
