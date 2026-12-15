# Fixtures — the contract tests' input and how it was recorded

Everything here is **input**, recorded bytes: git must not touch their line endings
(`tests/Fixtures/** -text` in `.gitattributes`), and editors must not "fix" them.

## `goldens/livecheck.script.sql`

`fb-dump` 2.2.0's single-script dump of the livecheck fixture database, **recorded live on
2026-12-14** (the R5 gate, `docs/live-gate-2026-12-14.md`) from the re-seeded fixture. It is
309 bytes larger than the dump repo's committed golden: the current seed carries the ADR-0005
computed-column dependency pair (`LC_DEP_Z`/`LC_DEP_A`), which the older golden predates. This file
is **the input** of the contract tests and the reference `--plan` is compared against:
`fb-restore --plan` must reproduce it byte for byte.

## `trees/livecheck/`

The same schema as the dump's numbered-preset tree, **recorded live on 2026-12-14**: `fb-dump -o`
against the re-seeded fixture wrote the files **and the byte-exact `.fb-dump.toml` manifest** — no
reconstruction. 77 `.sql` files plus the byte-exact manifest (the dump's own `-o` output; the older
tree.txt reconstruction had 75 files: the ADR-0005 dependency pair's tables are the additions).

## Recording again (and the owner steps the plan names)

The plan's R1.10 wants the contract recorded from **both** recorders — `fb-dump` and the Python
`fb-restore`:

- **Python `fb-restore` 1.0.2** — verified 2026-12-14 on this machine, twice: on the older golden
  and on this live-recorded one (`uv run fb-restore --plan …` reproduced the golden bytes exactly;
  its `print` adds one trailing newline — the quirk our `--plan` deliberately does not copy). Its
  live APPLY also passed the R5 gate: 190/190 applied, and its restored database re-dumped equal to
  the golden (`docs/live-gate-2026-12-14.md`).
- **plain and flat tree presets** are still not covered: recording them needs a live `fb-dump` run
  (`fb-dump -d … -o DIR --layout plain|flat`) — **an owner step**. The numbered tree exercises the
  tree path; the other presets differ only in the manifest's `[dirs]`, which this tool reads from
  the manifest and never hardcodes.
