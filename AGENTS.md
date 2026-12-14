# AGENTS.md

Planning home only — nothing is implemented here. Markdown files only: no code, no build, no git
repository yet (it comes when the plan is agreed, per IDEA.md). There are no commands to run; the
deliverables are documents.

## Read first, in this order

1. [PIPELINE.md](PIPELINE.md) — the stage gates; the law of this folder.
2. [IDEA.md](IDEA.md) — the idea and the decisions already taken. Do not re-litigate them.
3. [CAPABILITIES-DRAFT.md](CAPABILITIES-DRAFT.md) — the capability baseline (agreed 2026-12-14).
4. [REFERENCES.md](REFERENCES.md) — every external source with a why-line. Its paths are
   machine-local absolute and were verified 2026-12-14.

## Where the project stands

Stage 5 of `идея → возможности → план → сверка плана → TDD`: [PLAN.md](PLAN.md) passed the
сверка плана gate on 2026-12-14 and is **frozen** — every change to it is a new review with the
owner. The baseline (C1–C10 + C11) and the open questions are settled and recorded in
CAPABILITIES-DRAFT.md, README.md and IDEA.md — do not re-litigate them. Work follows the plan's
phases R0–R5; R0 (spikes) is the current phase, its results go to `SPIKES.md`.

- **PLAN.md is frozen.** Implementation follows it task-by-task — every task names the capability
  it serves and its failing tests first (TDD). Anything not on the capability baseline — C12–C14
  included — is out of scope; no task smuggles it in.
- Deferred candidates (C12–C14) and any new fork go back through the owner.

## Rules that will govern implementation

`../firebird-dump-schema/AGENTS.md` is the standing rulebook — TDD with the failing test first,
conventional commits with no AI mentions, zero warnings under `TreatWarningsAsErrors`,
`[TAG] message` diagnostics on stderr, ordinal name handling, explicit transaction options on
every Firebird connection, exit codes as a contract. It applies whole; read it before writing
code instead of restating it.

**The one place this tool differs from everything the sibling taught:** the restore **writes**.
The dump's read-only transaction rule does not carry over — but NO WAIT does (fail fast on locks,
never hang), and every transaction still begins with explicit options. Decided 2026-12-14: one
transaction per phase, no savepoints (Firebird's implicit statement-level savepoints), and a failed
phase commit is replayed per statement — the Python engine's `_isolate` answer, inherited whole.

## Sources of truth outside this folder

- `/Users/ugly-rizz/Projects/fb-restore` (Python 1.0.2, live-proven) — the predecessor and the
  **spec-source**: its `README.md` holds the semantics, its `CLAUDE.md` the architecture map and
  live-restore lessons.
- `/Users/ugly-rizz/Projects/firebird-dump-schema` — the twin that writes what this tool applies;
  `docs/applying-the-script.md` there is the apply contract this tool implements.
- Full map with why-lines: [REFERENCES.md](REFERENCES.md).

## Scope fences (out unless the owner reopens)

The tool never creates or drops a database — the target must exist and hold no user objects
(preflight; `--force` is the migration escape). No data migration, no populated-database
migration, no Firebird 2.5.

## Advisor pattern

For contested design forks, a stronger model may be consulted — but the advisor reads the files
itself, its load-bearing facts are verified against the repository before acting, and the decision
stays with the owner (PIPELINE.md).
