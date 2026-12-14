# The development pipeline

The principle, in order, with the gate that closes each stage. A stage is closed by an artifact in
this folder, reviewed with the owner, and the next stage starts only after the gate.

```
идея  →  возможности  →  план  →  сверка плана  →  TDD
```

## 1. Idea — captured

The one-paragraph idea and the decisions already taken: [IDEA.md](IDEA.md). This stage is closed;
reopen it only when a decision below is revoked.

## 2. Capabilities — closed; the baseline is agreed

The gate passed on 2026-12-14: the owner approved **C1–C10 + C11** as the capability baseline
([CAPABILITIES-DRAFT.md](CAPABILITIES-DRAFT.md)), with `fb-restore --verify` as the built-in proof
and a preflight warning for the target's default `SQL SECURITY`. C12–C14 are deferred to after the
first release. Everything not on the baseline is out of scope, and the plan must not smuggle any of
it in. The settled open questions are recorded in [README.md](README.md) and [IDEA.md](IDEA.md).

## 3. Plan — written after the baseline

A plan per phase of work, in the shape the dump's own phase plans used
(`firebird-dump-schema/docs/history/plans/` is the model): tasks, each with what it changes, the
tests that pin it, and the commands that verify. The plan lives here as `PLAN.md` (or
`plans/` if it grows phases) and references the capabilities it implements by number. The plan is
reviewed with the owner — the "сверка плана" gate — before the first line of production code.

The review checklist that the gate asks:

- every task names the capability (or baseline item) it serves — no smuggled scope;
- every task names its tests first (TDD): the failing tests are the task's own acceptance;
- the contract tests with `fb-dump` and with the Python fb-restore are named explicitly;
- the preflight, the transaction model and the failure attribution — the three places this tool
  differs from everything the dump taught — have tests of their own, not prose;
- the live-verification steps (a real Firebird, a real dump) are marked as the owner's steps, the
  way the Python fb-restore's M6 was.

## 4. сверка плана — passed; the plan is frozen

The gate passed on 2026-12-14: the owner accepted [PLAN.md](PLAN.md) with its review points
settled. The plan is frozen — changes go through the owner, and the CHANGELOG in the repository
records what a task changed. A task discovered mid-implementation is a new review, not a hallway
yes.

## 5. TDD — the implementation discipline

The sibling repository's rulebook applies whole:
`../firebird-dump-schema/AGENTS.md` — the failing test first and watched, minimal code to green,
the whole suite before done, conventional commits with no AI mentions, zero warnings,
`[TAG] message` diagnostics on stderr, exit codes as a contract, deterministic output as a value.
The rules that the restore *adds*, not inherits, are the ones [IDEA.md](IDEA.md) marks as the new
invariant: writable transactions, NO WAIT, honest failure attribution.

## The advisor pattern (optional, used well)

For contested design forks, a second opinion from a stronger model — the dump used it three times
in one day (parity retirement, filter semantics, computed-column dependency source), and each
consultation either flipped a wrong belief or sharpened the spec. The rule that made it work: the
advisor reads the files itself, the load-bearing facts of its verdict are verified against the
repository before acting, and the decision stays with the owner.
