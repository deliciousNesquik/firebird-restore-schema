# Fixtures — the contract tests' input and how it was recorded

Everything here is **input**, recorded bytes: git must not touch their line endings
(`tests/Fixtures/** -text` in `.gitattributes`), and editors must not "fix" them.

## `goldens/livecheck.script.sql`

`fb-dump` 2.2.0's single-script dump of the dump repo's `livecheck` fixture database — copied
byte-for-byte from the dump repository's committed self-goldens (`tests/Fixtures/goldens/` there),
whose byte-guard (`diff` against a live re-dump) the dump re-proves on every fixture change. This
file is **the input** of the restore's contract tests and the reference their `--plan` output is
compared against: `fb-restore --plan` must reproduce it byte for byte.

## `trees/livecheck/`

The same schema as the dump's numbered-preset tree: reconstructed from the dump's committed tree
golden (`livecheck.tree.txt`) with the splitting recipe in the dump's `tools/live-check/README.md`
(75 `.sql` files plus `DATABASE.sql`), plus `.fb-dump.toml` written from the numbered preset's
definition (`01_ROLES` … `13_TRIGGERS`, `database = "DATABASE.sql"`).

**Recorded by:** the awk recipe over the dump's committed goldens, 2026-12-14. No database was
touched: both artifacts are the dump repo's own committed bytes.

## Recording again (and the owner steps the plan names)

The plan's R1.10 wants the contract recorded from **both** recorders — `fb-dump` and the Python
`fb-restore`:

- **Python `fb-restore` 1.0.2** — verified 2026-12-14 on this machine:
  `cd ../fb-restore && uv run fb-restore --plan tests/Fixtures/goldens/livecheck.script.sql`
  reproduced the golden's 338 513 bytes exactly (its `print` adds one trailing newline — the
  quirk our `--plan` deliberately does not copy). A live re-check belongs to the R5 live gate.
- **plain and flat tree presets** are *not* covered by committed goldens: recording them needs a
  live `fb-dump` run (`fb-dump -d … -o DIR --layout plain|flat` against the private server, port
  30550 recipe in the dump's `tools/live-check/README.md`) — **an owner step**. The numbered tree
  above exercises the tree path; the other presets differ only in the manifest's `[dirs]`, which
  this tool reads from the manifest and never hardcodes.
- **the byte-exact `.fb-dump.toml`** for the tree above is reconstructed from the preset, not
  copied from a live run; a live `fb-dump --print-layout` comparison is part of the same owner
  step. Our reader accepts any valid manifest, so the contract does not depend on those bytes.
