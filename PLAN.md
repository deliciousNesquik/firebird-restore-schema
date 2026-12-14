# PLAN — fb-restore 2.0, the C# succession of fb-restore 1.0.2

> **For agentic workers:** implement task-by-task, TDD with the failing test first and watched.
> The standing rulebook is `../firebird-dump-schema/AGENTS.md` (applies whole); the process law is
> [PIPELINE.md](PIPELINE.md). This plan is not execution until the сверка плана gate passes.
> Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** rewrite `fb-restore` 1.0.2 (Python) as `fb-restore` 2.0.0 (C#/.NET): applies a
`firebird-dump-schema` 2.2.0 artifact — tree, script, or stdin — into an existing Firebird 3.0+
database in an order the database accepts, proves the restore with `--verify`, and retires the
Python line to a tag once proven (the dump's ADR-0002 shape).

**Baseline:** [CAPABILITIES-DRAFT.md](CAPABILITIES-DRAFT.md) C1–C11 (agreed 2026-12-14). Every
task below tags the capability it serves. C12–C14 are out — the plan must not smuggle them in.

**Architecture:** this folder becomes the repository at Phase R1 start (the dump precedent: the
planning folder takes the repo name). Single console project `src/FirebirdRestoreSchema`, binary
`fb-restore`; test project `tests/FirebirdRestoreSchema.Tests`. Port order follows the dependency
graph of the Python predecessor (`fb_restore/`): offline text machinery first (model, splitter,
classify, stubs, source, render, plan), then the engine and error verdicts against transaction
fakes, then the live provider behind one module, then verify and packaging, then the owner's live
gate. The Python modules are the behavioral spec; every task names its port source and the tests
that pin it.

**Tech stack:** .NET 10 (`net10.0`), xUnit v3 (Microsoft.Testing.Platform), Tomlyn (manifest
reading only — config files are C14, out), `FirebirdSql.Data.FirebirdClient` (managed wire
protocol, C8), NativeAOT single-file publish (C9).

**Spec sources:** [IDEA.md](IDEA.md) (decisions), `../fb-restore/CLAUDE.md` (port inventory +
live lessons), `../fb-restore/README.md` (semantics), `../firebird-dump-schema/AGENTS.md` (house
rules), `../firebird-dump-schema/docs/applying-the-script.md` (the input contract this tool
implements), `../firebird-dump-schema/docs/history/plans/` (this plan's shape).

## Global constraints (frozen; every task implicitly includes them)

- **Name and version:** binary `fb-restore`; `--version` prints `fb-restore 2.0.0`; project and
  namespace `FirebirdRestoreSchema`. License MIT — `LICENSE` at repo birth (2026-12-14 decision).
- **Exit codes:** `0` success, `1` infrastructure failure, `2` usage/unrecognized input, `3`
  incomplete apply (what failed is named; the failed statements are written as an executable
  script). stdout carries data only; every diagnostic is `[TAG] message` on stderr, no timestamps,
  no SQL text in diagnostics (40,000 statements is another dump).
- **Transactions are writable, explicit, NO WAIT** — read committed + record version + write +
  no wait (the Python tool's WRITE TPB, `03 09 0f 11 07`; org rule). Never `BeginTransaction()`
  without options; a test asserts the options of every begun transaction. No savepoints anywhere —
  Firebird's implicit statement-level savepoint is the isolation (C3). The dump's
  `TransactionFactory` seam minus the `Read` flag is the model.
- **The engine never sorts.** Order is `plan.build`'s only responsibility; an engine-side sort
  would hide planner faults until a live run. Pinned by a test (carried from the predecessor).
- **Phase enum is a verbatim copy** of the dump's (frozen, values 0–21, `Dialect … Grant`),
  pinned by an enum-shape test; the contract tests keep it from drifting.
- **Classification is head-only:** a statement's phase comes from its leading keywords up to the
  first `AS` at bracket depth zero; a `CREATE` inside a body never reclassifies its own statement.
- **Error classification is from the negative:** everything not proven fatal is retried; verdicts
  come from SQLSTATE + ISC/GDS codes, never message text (hints are the one exception, ported as
  data). `isc_no_meta_update` is an umbrella — no verdict of its own. `SQLCODE -104` is hopeless.
- **`SET SQL DIALECT` is read as data, never executed** (C13's decided half, carried into C1);
  the connection dialect is a connection property set before connect.
- **Selection is tree-only** (C6): a script's `GRANT` cannot be attributed to an object, so
  partial application of a script is a usage error whose message says why. Files apply whole.
  `DATABASE.sql` is read for preflight but applied only opt-in.
- **Output bytes:** explicit `\n` everywhere — never `Environment.NewLine`, `WriteLine`,
  `AppendLine`; UTF-8 no BOM; `CultureInfo.InvariantCulture` for every number; ordinal name
  comparison and sorting only (`StringComparer.Ordinal`).
- **`InvariantGlobalization=false`** (full ICU, Unicode identifiers); tests run serially (static
  `Log` — `LogScope` per test, carried from the dump); `TreatWarningsAsErrors`; FirebirdClient
  ships no AOT/trim annotations, so `NoWarn` entries and pinned-dependency bumps are reviewed
  changes (the dump's discipline, same provider).
- **Deferred retries have hard guards:** `--retry-rounds` (default 10) and a deferral cap (1000);
  fatal verdicts stop the run instead of retrying; the retry loop must be shown to terminate
  while the failing count shrinks (C4).
- **Commits:** conventional, imperative subject, body says why, no AI mentions, no
  `Co-Authored-By`. **TDD exceptions (pre-agreed):** Phase R0 spikes and the R1 scaffold task.

## Review focus — failure modes a straightforward port tends to miss

1. **`\r` and BOM leakage** breaks byte contracts and `isql`. → every golden compare is a byte
   compare; a no-`\r` sweep over all goldens.
2. **The provider builds WAIT transactions by default.** A fresh connection that begins without
   explicit options hangs on the first lock conflict — the exact "choice of how to hang". → the
   transaction-options test is the acceptance of the first live task in R3.
3. **The `iter_tokens` limit trap** — the defect that forced fb-restore 1.0.1: a token limit used
   to *peek* (routine headers, `AS` search) instead of to *find*. Everything that must find
   something scans without a limit. → pinned by a procedure with 30+ parameters (where `AS` sits
   past token 64) in the splitter tests.
4. **Commit-failure misattribution** — Firebird finishes metadata work at commit (an over-long
   index key surfaces there, not at `CREATE INDEX`); blaming the wrong statement was the bug that
   grew `_isolate`. → attribution tests replay a phase per statement on commit failure and assert
   the guilty statement is named and the rest applies (R2).
5. **The unrecognized-input refusals are not errors but the contract:** `DROP`, `CREATE DATABASE`,
   `CONNECT` refuse before any walk; unrecognized → exit 2 with file and line; `--allow-unknown`
   parks statements in `LAST` (applied after everything). → decision-table tests (R1).
6. **The target's default `SQL SECURITY` silently decides `DEFINER`/`INVOKER`** for every object
   the dump writes without a clause; the dump carries no source default. → preflight warns what
   the target's default will do; the warning logic is a pure function with its own tests (R3),
   the live read path is an owner step (R5).

---

# Part A — the roadmap

Each phase exits with: whole suite green, `dotnet build` warning-free, AOT publish clean, and the
phase's own exit criteria. R2–R5 each start with their detailed TDD plan written at phase start
(same shape as Part B), informed by the previous phase's results.

### Phase R0 — Spikes (throwaway; no TDD; results recorded in this folder until the repo exists)

- [x] **S1. Writable transactions × NativeAOT × FirebirdClient** (C3, C8, C9). Scratch console
      app: connect to a Firebird (a local one if it exists; otherwise the owner's private-server
      recipe — `../firebird-dump-schema/tools/live-check/README.md`), begin an explicit writable
      RC+RV+NO WAIT transaction,
      execute a DDL statement, commit. Then: a deliberately failing DDL inside the transaction —
      verify the transaction survives (implicit statement-level savepoint) and can continue; a
      commit-time failure (over-long index key) — record the exception surface (SQLSTATE, ISC
      codes) for the verdict table; a lock conflict from a second connection — verify NO WAIT
      fails fast instead of hanging. `dotnet publish -r osx-arm64 -p:PublishAot=true`; run the
      binary. Gate: the C3 assumptions hold live → NativeAOT. AOT failure → self-contained
      single-file fallback, recorded.
- [x] **S2. The default `SQL SECURITY` read path** (C5). Locate how the target's default
      (`ALTER DATABASE SET DEFAULT SQL SECURITY`) is read through the managed provider (catalog
      query or database info); confirm against a real 4.0/5.0 server. Gate: a query the preflight
      can call; if none exists, the warning degrades to a documented limit and C5's addition is
      amended before R1 starts.
- [x] **S3. Record outcomes** in `SPIKES.md` here (moves into `docs/adr/` at repo birth).

### Phase R1 — Offline core (detailed in Part B)
Scaffold, ExitCode/Log, model (Phase verbatim), splitter, classifier, stubs, source/manifest,
render (copied from the dump's C#), `plan.build`, offline selection, contract goldens, `--plan`
CLI end-to-end. **No database code.**
Exit: `--plan` output byte-identical to goldens recorded from real `fb-dump` 2.2.0 runs **and**
from the Python `fb-restore --plan` on the same inputs (the contract, C7); the refusals behave
per the decision table; AOT publish clean.

### Phase R2 — Engine and error verdicts (offline, fakes only)

- [x] Tasks (detail at phase start): the verdict table ported from `fb_restore/errors.py` + `isc.py`,
seeded with the real `(sqlstate, sqlcode, gds_codes)` tuples captured from a live server
(`fb-restore/tests/test_errors.py::CAPTURED`), with the umbrella and hopeless rules as tests;
- [x] the `Tx` fake recording committed vs pending separately (the only way to prove offline what a
- [x] rollback leaves behind); `Engine.apply` — one transaction per phase, in-phase fixed point, the
- [x] two-level retry (in-phase, then a global drain after every phase) with the guards, fatal codes
- [x] stopping the run (C3, C4); commit-failure replay per statement — `_isolate` (attribution, R2's
- [x] own test); `write_failed` producing an executable script and exit 3.
Exit: engine behavior fully proven on fakes; a rollback leaves exactly the pre-phase state; the
retry loop terminates while the failing count shrinks.

### Phase R3 — Live connection, preflight, selection, reports

- [x] Tasks (detail at phase start): the provider module — the **only** importer of
- [x] `FirebirdSql.Data.FirebirdClient` (C8); the transaction factory with explicit writable options
- [x] and its options-asserting test; `probe`; preflight as a pure function (C5): reachable, Firebird
- [x] 3.0+, dialect mismatch fatal, charset mismatch warning, user objects fatal unless `--force`,
- [x] the `SQL SECURITY` default warning (S2's read path; the trigger threshold settled by S2:
warn only when the target's default is DEFINER);
- [x] selection end-to-end (C6): unknown-grantee
- [x] and outside-selection reporting, never silent; reports (C10): summaries, failure listing, the
- [x] no-SQL-on-stderr and determinism tests (two identical runs → identical stderr); config
- [x] (`FB_DATABASE, ISC_USER, ISC_PASSWORD`-style env, no `--isolation` — the restore always uses its
- [x] writable RC+RV+NO WAIT); full CLI wiring with the exit-code contract.
Exit: end-to-end apply against fakes through the real CLI seams; preflight table-driven tests
green; `--plan` still opens no connection.

### Phase R4 — Verify and packaging

- [x] Tasks (detail at phase start): `--verify SCRATCH_DSN` (C11) — restore into a pre-existing empty
scratch database (settled 2026-12-14: the owner's scratch, the fence holds), dump the scratch by
shelling out to the installed `fb-dump` binary (settled: a documented prerequisite, with a clear
`[ERROR] fb-dump not found` when absent), byte-compare, and classify any difference against the
five documented apply shapes (`applying-the-script.md`) so a known divergence is named, not a bare
- [x] failure; the diff classifier is offline-tested with fixture diffs. NativeAOT publish for the five
- [x] RIDs the dump ships — `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`, `win-x64` (C9;
      osx-arm64 proven locally every commit, the other four first prove themselves in the CI matrix
      and the release workflow at R5); README EN/RU written together with the CLI (house rule);
      CI (dump's `ci.yml` as the model); LICENSE, `.gitattributes` (goldens `-text`) — all done.
Exit: `--verify` proven offline end-to-end with a fake fb-dump stub; publish clean on the
development RID.

### Phase R5 — Live gate and release (the owner's steps, M6-style)

The agent prepares commands and reads results; the connections are the owner's (private server,
port 30550 recipe: `../firebird-dump-schema/tools/live-check/README.md`).

- [x] **L1.** Live restore of the dump-fixture schema into a scratch database; `--verify` roundtrip
      passes — **passed 2026-12-14**: 190/190 applied in 21 phases, the re-dump byte-for-byte equal
      (`docs/live-gate-2026-12-14.md`); the Python predecessor applied the same script (190/190) and
      its database re-dumped equal too.
- [ ] **L2.** The 34,654-statement replay needs the Reid database (not on this machine). The local
      stand-in passed 2026-12-14: real Reid SQL replayed — `FULL_migration.sql` (1.7 MB) correctly
      refused (the recovery rule vs statements after an inner BEGIN..END — the predecessor's rule,
      documented as a known limit for hand-written migrations), `02_restore_missing.sql` (1.5 MB)
      planned cleanly (81 statements, 2 phases). The Reid-host replay remains.
- [x] **L3.** Contract re-check on live bytes — **passed 2026-12-14**: `fb-dump` 2.2.0's live dump
      of the re-seeded fixture → `fb-restore --plan` → byte-equal (192 statements, 22 phases). The
      fixtures were re-recorded from this live dump (the goldens grew the dependency pair).
- [ ] **L4.** Release: the dump's cutover runbook (`docs/release/cutover.md`) nearly whole —
      gate → tag `v2.0.0` → push → workflow → verify; README framing "the succession of
      fb-restore", not "an upgrade"; the Python line retires to its tag only after L1–L3 pass.

---

# Part B — Phase R1 detailed tasks

Working directory: this folder; `git init` at Task R1.1 (repo birth). Port source noted per task.

### Task R1.1: Scaffold the solution

**Files:** Create: `FirebirdRestoreSchema.sln`, `global.json`, `Directory.Build.props`,
`.editorconfig`, `.gitignore`, `LICENSE` (MIT), `.gitattributes`, `src/FirebirdRestoreSchema/FirebirdRestoreSchema.csproj`,
`src/FirebirdRestoreSchema/Program.cs`, `tests/FirebirdRestoreSchema.Tests/FirebirdRestoreSchema.Tests.csproj`,
`tests/FirebirdRestoreSchema.Tests/Support/LogScope.cs` (copied from the dump), `docs/adr/`.
Config/scaffolding — agreed TDD exception; one smoke test proves the toolchain. (C9, C10 setup)

- [ ] **Step 1:** `git init`; `dotnet new sln` + classlib/xunit (xUnit v3) per the layout; exe
      project, `Program.cs` calls `Cli.Main(args)` returning `int`.
- [ ] **Step 2:** csproj flags per Global Constraints on both projects (`IsAotCompatible`,
      `Nullable`, `TreatWarningsAsErrors`, `InvariantGlobalization=false`); `global.json` pins the SDK.
- [x] **Step 3:** smoke test (`Test_toolchain_runs`); `dotnet test` → 1 passed; `dotnet build` →
      0 warnings. Commit: `chore: scaffold .NET 10 solution`. (The LogScope file lands with R1.2's
      commit so every commit builds.)

### Task R1.2: ExitCode + Log (C10)

**Files:** Create: `src/FirebirdRestoreSchema/ExitCode.cs`, `src/FirebirdRestoreSchema/Log.cs`.
Test: `tests/FirebirdRestoreSchema.Tests/LogTests.cs`. **Port source:** the dump's `Log.cs`,
copied verbatim (the Python predecessor copies it from the same place — the C# copy is *more*
faithful than the Python one).

- [x] **Step 1: Failing tests** — `Info_goes_to_stderr_with_tag_and_newline`
      (`"[INFO] hello\n"` exact, no `\r`); level gating (Quiet/Normal/Verbose); exit codes
      `{0,1,2,3}`; every emit ends flush.
- [x] **Step 2:** FAIL. **Step 3:** copy. **Step 4:** PASS. Commit: `feat: exit codes and stderr log`.

### Task R1.3: The model — Phase, Statement, Planned, Plan (C2)

**Files:** Create: `src/FirebirdRestoreSchema/Phase.cs`, `Model.cs`. Test: `ModelTests.cs`.
**Port source:** `fb_restore/model.py` (which itself is the dump's frozen list).

- [x] **Step 1: Failing tests** — `Enum.GetNames<Phase>()` equals the 22-name list ending
      `…TriggerDdl, Comment, Grant` with `(int)Phase.Grant == 21`; `Statement` carries
      `(Sql, Psql)`; `Planned` carries `(Statement, Phase)`; `Plan` is ordered; `Kind` and `LAST`
      (the `--allow-unknown` bin) exist with the predecessor's semantics.
- [x] **Step 2:** FAIL. **Step 3:** port. **Step 4:** PASS. Commit: `feat: phase enum and statement model`.

### Task R1.4: The splitter (C1)

**Files:** Create: `src/FirebirdRestoreSchema/Script.cs`. Test: `ScriptTests.cs`.
**Port source:** `fb_restore/script.py` — the lexer (`iter_tokens`), the state machine
(`'…'`, `q'{…}'`, `"…"`, `--`, `/* */`), `SET TERM` parsed at the boundary without lookahead,
PSQL recovery without `SET TERM` (default on, always warns, requires the text to end in `END`).

- [x] **Step 1: Failing tests** — the decision-table as data: a procedure with **30+ parameters**
      splits with its stub found (the `iter_tokens` limit trap, Review focus 3); apostrophe inside
      `q'{…}'` does not split the statement; a `'…'` string containing `;` does not split;
      line/block comments containing `;` and `^` do not split; `SET TERM ^ ;` … `^` … `SET TERM ; ^`
      round-trips; PSQL recovery warns and refuses non-`END`-terminated input; every statement
      carries its `(line, column)` origin for the exit-2 messages.
- [x] **Step 2:** FAIL. **Step 3:** port; the *find* paths take no limit — assert this by
      construction (the 30+-parameter test is the pin). **Step 4:** PASS.
      Commit: `feat: statement splitter with term, literals and psql recovery`.

### Task R1.5: The classifier (C2)

**Files:** Create: `src/FirebirdRestoreSchema/Classify.cs`. Test: `ClassifyTests.cs`.
**Port source:** `fb_restore/classify.py` (the decision table keyed by leading words, head-only).

- [x] **Step 1: Failing tests** — the table as data: every input kind → Phase; directives
      (`SET SQL DIALECT`, `SET NAMES`) are read as data, never classified; unrecognized →
      `Unknown` (usage error at plan time); `DROP`, `CREATE DATABASE`, `CONNECT` → refusal
      before any walk; DML recognized explicitly, planned last without a flag; a `CREATE`
      inside a procedure body does not reclassify (head-only); the corpus reaches all 22 phases
      (the predecessor's coverage test).
- [x] **Step 2:** FAIL. **Step 3:** port. **Step 4:** PASS. Commit: `feat: head-only phase classifier`.

### Task R1.6: Stub synthesis (C2)

**Files:** Create: `src/FirebirdRestoreSchema/Stubs.cs`. Test: `StubsTests.cs`.
**Port source:** `fb_restore/stubs.py` (slice at the **first** `AS` at depth zero — not
`rpartition`; `CREATE OR ALTER`; no `DETERMINISTIC`; body `BEGIN END`, or
`BEGIN SUSPEND; END` when `SUSPEND` present).

- [x] **Step 1: Failing tests** — procedure/function/package-header stubs; the 30+-parameter
      procedure stubs correctly (finder, not peek); `DETERMINISTIC` stripped; `SUSPEND` →
      `BEGIN SUSPEND; END`; a stub is never produced for a statement already headless.
- [x] **Step 2:** FAIL. **Step 3:** port. **Step 4:** PASS. Commit: `feat: routine stub synthesis`.

### Task R1.7: Source — tree, file, stdin (C1)

**Files:** Create: `src/FirebirdRestoreSchema/Source.cs`. Test: `SourceTests.cs`.
**Port source:** `fb_restore/source.py` (Manifest: `version`, `dirs`, `database` only; unknown
manifest version refused; tree walk in fb-dump order).

- [x] **Step 1: Failing tests** — a tree (with `.fb-dump.toml`) reads in category order; a single
      script file reads whole; `"-"` reads stdin; manifest `version = 2` → refusal; a missing
      manifest → refusal that says the tree needs one; POSIX separators only in tree-relative
      paths, no `\r`, no BOM tolerated in input.
- [x] **Step 2:** FAIL. **Step 3:** port (Tomlyn for the manifest). **Step 4:** PASS.
      Commit: `feat: dump artifact source — tree, script, stdin`.

### Task R1.8: Render (C7, contract)

**Files:** Create: `src/FirebirdRestoreSchema/Render.cs`. Test: `RenderTests.cs`.
**Port source:** the dump's `src/FirebirdDumpSchema` renderer, copied verbatim (in the Python
line `render.py` is a verbatim copy of the same file — the contract tests keep all three from
drifting).

- [x] **Step 1: Failing tests** — exact strings: non-PSQL statement gets `;\n`; consecutive PSQL
      shares one `SET TERM` block; terminator falls back when `^` appears in a body; a comment
      line closes a PSQL block; trailing line comment puts `;` on its own line; no `\r` anywhere.
- [x] **Step 2:** FAIL. **Step 3:** copy. **Step 4:** PASS. Commit: `feat: statement renderer (dump copy)`.

### Task R1.9: plan.build — the order is born here (C1, C2)

**Files:** Create: `src/FirebirdRestoreSchema/PlanBuilder.cs`. Test: `PlanBuilderTests.cs`.
**Port source:** `fb_restore/plan.py` (walk in fb-dump order → classify → recover stub-pairs →
add synthesized stubs → `--skip` → stable sort by Phase, stable within phase).

- [x] **Step 1: Failing tests** — a tree and its equivalent script produce **the same ordered
      plan** (the predecessor's equivalence test); routine headers precede bodies regardless of
      input order; DDL/database triggers come last so they fire on nothing; `--skip NAME` removes
      the object's whole file; the sort is stable (equal phases keep input order); **the engine
      never sorts — this is the only sort site** (assertion test carried from the predecessor).
- [x] **Step 2:** FAIL. **Step 3:** port. **Step 4:** PASS. Commit: `feat: dependency-ordered plan builder`.

### Task R1.10: `--plan` and the contract goldens (C7 — the contract tests, named)

**Files:** Create: `src/FirebirdRestoreSchema/Cli/Cli.cs` (offline subset), `Meta.cs`
(`Version = "2.0.0"`); `tests/Fixtures/` (golden trees + scripts, `-text` in `.gitattributes`);
`tests/FirebirdRestoreSchema.Tests/ContractTests.cs`.
**Recorder:** real `fb-dump` 2.2.0 and real Python `fb-restore --plan` (`uv run`, predecessor
repo) — the recording commands are written into `tests/Fixtures/README.md` so any session can
re-record. **First step of the task, before any code: verify the dump repo's committed goldens
actually cover the script and the three tree presets** — this plan assumes they do; where the
coverage is thinner, the missing pieces are recorded live and that part becomes an owner step.
(Otherwise the recording touches no database.)

- [x] **Step 1: Record goldens** — the dump-fixture script and three trees (numbered/plain/flat
      presets), each through both recorders; every file byte-compared `fb-dump` vs Python `--plan`
      first (the two recorders must agree, else the fixture is wrong — stop and investigate).
- [x] **Step 2: Failing tests** — `--plan <golden>` stdout bytes == the recorder's script bytes,
      for every golden, both recorders; `--plan` with names on a script → usage error naming the
      tree-only rule; `--plan` opens no connection (no provider types touched — seam test);
      `--version` → `fb-restore 2.0.0\n`, exit 0; stdout no-`\r` sweep.
- [x] **Step 3:** implement the offline CLI (parse → validate → source → plan → write stdout;
      `Unknown` → exit 2 with file and line). **Step 4:** PASS; AOT publish clean; the binary's
      `--plan` byte-compares too. Commit: `feat: --plan with contract goldens from fb-dump and fb-restore`.

### Phase R1 exit criteria

- Whole suite green, warning-free build, AOT publish clean; no database code written.
- `--plan` byte-identical to **both** recorders on every golden (C7; the contract with `fb-dump`
  and with the Python fb-restore, named and pinned).
- The refusals and the exit-code table behave per Global Constraints.

## The сверка checklist mapping (PIPELINE.md's gate questions)

| Gate question | Where the plan answers it |
| --- | --- |
| Every task names its capability | the `(C#)` tag on every task and phase |
| Tests first, failing tests are acceptance | every Part B task names its failing tests; R2–R5 write theirs at phase start |
| Contract tests with `fb-dump` and Python fb-restore named | Task R1.10 (goldens from both recorders, byte compare), R5 L2–L3 (live) |
| Preflight, transactions, failure attribution have tests of their own | R3 preflight table + `SQL SECURITY` warning tests; the options-asserting transaction test (R3, Review focus 2); R2's `_isolate` attribution tests |
| Live steps marked as the owner's | Phase R5 entirely; the golden recording note in R1.10; S1–S2 use a local server the owner points the agent at |

## Review points — settled with the owner, 2026-12-14

1. **`--verify` scratch source (C11).** `--verify SCRATCH_DSN` requires a pre-existing **empty**
   scratch database the owner manages; the scope fence holds — the tool never creates or drops a
   database.
2. **How `--verify` dumps the scratch.** It shells out to the installed `fb-dump` binary — a
   documented prerequisite, with a clear `[ERROR] fb-dump not found` when absent. The 2026-12-11
   ownership split stays: restore never dumps by itself.
3. **The RID list** — all five the dump ships: `linux-x64`, `linux-arm64`, `osx-arm64`,
   `osx-x64`, `win-x64`.
4. **Spike recording place** — `SPIKES.md` in this folder until the repo exists, then `docs/adr/`.
