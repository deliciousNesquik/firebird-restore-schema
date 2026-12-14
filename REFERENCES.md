# References

Everything a session needs, with the one line that says why. Paths are absolute and true on this
machine as of 2026-12-14.

## The predecessor: fb-restore (Python 1.0.2, live-proven)

`/Users/ugly-rizz/Projects/fb-restore` — the tool this project succeeds. Public repository:
https://github.com/deliciousNesquik/fb-restore (tag `v1.0.2`).

| Path | Why |
| --- | --- |
| `README.md` | The semantics: phases, one transaction per phase, deferred retries, preflight, partial application, options, exit codes, limitations. The spec-source. |
| `CLAUDE.md` | Agent guidance in Russian: the architecture map (cli → source → plan.build → engine), the live-restore lessons (the `iter_tokens` limit trap, commit-failure attribution via `Engine._isolate`, SQLSTATE hint matching, `SQLCODE -104` → hopeless), the contract with `fb-dump`, the note that the Reid internal index lives in a gitignored `uv.toml`. |
| `fb_restore/` | The package: `script.split` (SET TERM, literals, PSQL recovery), `classify` (head-only phase matching), stub synthesis, `plan`, `engine` (per-phase transactions, `_isolate`, retry rounds), `preflight`, `report`. |
| `tests/` | The offline suite (no database, no fbclient — a fake transaction records execution and models durability); `test_contract.py` and `test_invariance.py` pin the byte-for-byte contract with `fb-dump`; `test_errors.py::CAPTURED` holds real `(sqlstate, sqlcode, gds_codes)` tuples captured from a live server. |
| `pyproject.toml` | One runtime dependency: `firebird-driver` 2.x. The internal Reid PyPI index is configured in a gitignored `uv.toml` — a new machine must bring it or `uv sync` fails on the certificate. |

## The twin: firebird-dump-schema (C# 2.2.0, public)

`/Users/ugly-rizz/Projects/firebird-dump-schema` — https://github.com/deliciousNesquik/firebird-dump-schema

| Path | Why |
| --- | --- |
| `README.md` | What the dump produces and how it is installed; the release table now carries five RIDs. |
| `AGENTS.md` | The standing rulebook (TDD, commits, warnings, transactions, versions); the known-restore-limits section is this tool's problem list. |
| `docs/applying-the-script.md` | The apply contract, the empty-database rule, the exit-3 semantics, the five known shapes — the single source of truth the restore implements. |
| `docs/adr/0001` | The rewrite ADR: the succession pattern (same command surface, canonical output, succession version number) this project repeats. |
| `docs/adr/0002` | Canonical output, and the parity-retirement precedent: the predecessor is the oracle until the successor proves itself, then the predecessor retires to a tag. |
| `docs/adr/0004` | The filters, and the grammar of command-line ambiguity (`--i`, `--c` died as ambiguous) a sibling CLI inherits. |
| `docs/adr/0005` | The computed-columns order, and the recorded promise: deferring a column is **this** tool's job. |
| `docs/adr/0006` | The config-file pattern (`fb-dump.toml`): precedence, strictness, no password key — the pattern a restore config would follow. |
| `GLOSSARY.md` | The fixed terms the docs and ADRs use. |
| `src/FirebirdDumpSchema/Ddl/Collector.cs` | `Categories.Of` — the walk order and the `Entry` shape; `Phase` — the phases the restore classifies against. |
| `src/FirebirdDumpSchema/Ddl/TableOrder.cs` | The computed-columns order and warnings — the dump side of the story this tool finishes. |
| `src/FirebirdDumpSchema/ConfigFile.cs` | The config-file pattern: strict TOML, walk-up locate, no password key, relative layout resolution. |
| `src/FirebirdDumpSchema/Cli/`, `SecretPrompt.cs` | The CLI house style: exit codes, `[TAG]` diagnostics, the echo-off prompt, the seams that make it testable. |
| `tools/live-check/README.md` | The private-server recipe (port 30550, SYSDBA/masterkey, `seed.sql`) — the live gate this tool's verification will mirror. The root directory under the opencode temp is volatile: macOS cleared it once already. |
| GitHub release [v2.2.0](https://github.com/deliciousNesquik/firebird-dump-schema/releases/tag/v2.2.0) | The five-RID release: what the dump ships, what a restore consumes. |

## The succession precedent (how the dump replaced its Python line)

- The dump's release notes for 2.0.0: `docs/release/v2.0.0.md` — "the succession release", same
  command surface, canonical output, the Python line preserved on a branch.
- The cutover runbook: `docs/release/cutover.md` — the mechanics (gate → tag → push → workflow →
  verify), reusable nearly whole for this project's first release.
- ADR-0001 and ADR-0002 in `docs/adr/`: the rewrite decision and the canonical-output decision —
  the two ADRs a restore rewrite will mirror (the restore's version: same command surface with
  fb-restore, canonical diagnostics, and its own take on "parity" — the Python fb-restore is the
  oracle, exactly as the parity harness was for the dump).

## Process references

- `PIPELINE.md` in this folder — the development principle and its gates.
- The dump's `docs/history/plans/` — the phase-plan shape the plan stage copies.
- The three advisor consultations of 2026-12-11 (see the session record): the pattern's evidence —
  one consultation flipped a wrong belief with verifiable facts, two turned loose ideas into
  implementable specs.
