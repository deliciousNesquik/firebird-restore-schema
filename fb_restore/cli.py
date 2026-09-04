"""Command line: argument parsing, mode selection, exit codes.

Two modes. ``--plan`` prints the apply order and never opens a connection — the
whole ordering half of the tool is provable without a database, and the import of
:mod:`fb_restore.db` is deferred so that stays literally true on a machine with
no Firebird client at all. Otherwise the plan is applied to the database given by
``-d``, which must already exist.

Exit codes
  0  everything applied
  1  infrastructure: cannot connect, a preflight objection, a fatal engine error,
     a commit whose outcome is unknown, or input that exists but cannot be read
  2  usage error (arguments, or input fb-restore refuses to order)
  3  incomplete: statements were left unapplied
"""

from __future__ import annotations

import argparse
import os
import sys
import traceback
from pathlib import Path
from typing import Any

from . import __version__, log, plan as planner, select
from . import config
from . import source as sources
from .engine import DEFER_CAP, RETRY_ROUNDS, Engine, Outcome
from .errors import Verdict
from .model import TYPE_ALIASES, Phase, Plan, Planned

EXIT_OK, EXIT_INFRA, EXIT_USAGE, EXIT_PARTIAL = 0, 1, 2, 3
PROGRESS_EVERY = 500


def _build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(
        prog="fb-restore",
        description="Apply a Firebird schema from a tree of .sql files or one script.",
        epilog="The target database must already exist and should be empty; fb-restore never "
               "runs CREATE DATABASE and never drops anything. Every transaction is read "
               "committed + record version, NO WAIT. One transaction per phase: a phase is "
               "applied and committed as a unit, so a failure leaves the phases before it "
               "committed. Diagnostics go to stderr; only --plan writes to stdout.",
    )
    p.add_argument("source", metavar="SOURCE",
                   help="fb-dump tree directory, script file, or - for stdin")
    p.add_argument("names", nargs="*", metavar="NAME",
                   help="object names to apply; none = everything in SOURCE (tree only)")
    p.add_argument("--version", action="version", version=f"%(prog)s {__version__}")
    verbosity = p.add_mutually_exclusive_group()
    verbosity.add_argument("-q", "--quiet", action="store_true", help="errors only")
    verbosity.add_argument("-v", "--verbose", action="store_true", help="debug output")

    conn = p.add_argument_group("connection")
    conn.add_argument("-d", "--database", metavar="DSN",
                      help=f"target database: alias, path or HOST:ALIAS_OR_PATH "
                           f"[env {config.ENV_DATABASE}]")
    conn.add_argument("-u", "--user", metavar="USER",
                      help=f"user name [env {config.ENV_USER}]; password only via env "
                           f"{config.ENV_PASSWORD}")
    conn.add_argument("-r", "--role", metavar="ROLE",
                      help=f"SQL role to connect with [env {config.ENV_ROLE}]")
    conn.add_argument("--charset", metavar="CHARSET",
                      help=f"connection character set [env {config.ENV_CHARSET}, "
                           f"default {config.DEFAULT_CHARSET}]")

    run = p.add_argument_group("execution")
    run.add_argument("--plan", action="store_true",
                     help="print the ordered script to stdout and exit; opens no connection")
    run.add_argument("--strict", action="store_true",
                     help="stop at the first statement that fails: no deferred retries, and the "
                          "current phase is rolled back. A dump with a forward reference will "
                          "not survive this")
    run.add_argument("--force", action="store_true",
                     help="continue past a preflight objection: a target that already holds user "
                          "objects, or whose SQL dialect differs from the input's")
    run.add_argument("--retry-rounds", metavar="N", type=int, default=RETRY_ROUNDS,
                     help=f"how often failed statements are retried while the number of them "
                          f"keeps shrinking [default {RETRY_ROUNDS}]")
    run.add_argument("--write-failed", metavar="FILE",
                     help="write the statements that failed as a runnable script (- for stdout)")
    run.add_argument("--max-errors", metavar="N", type=int, default=20,
                     help="how many failures to print in full [default 20]")
    run.add_argument("--stubs", choices=planner.STUB_MODES, default="auto",
                     help="header-only copies of PSQL routines, so a body never waits for another "
                          "body: auto (a tree needs them, a script already has them), always, never")
    run.add_argument("--allow-unknown", action="store_true",
                     help="apply statements fb-restore cannot classify last, instead of refusing")
    run.add_argument("--skip", metavar="PHASE[,PHASE...]", default="",
                     help="leave whole phases out, e.g. --skip grant,comment when the target "
                          "server does not have the same users")
    run.add_argument("--encoding", metavar="ENC", default="utf-8-sig",
                     help="how the input is decoded [default utf-8-sig]")

    sel = p.add_argument_group("selection")
    sel.add_argument("--type", metavar="TYPE", choices=sorted(TYPE_ALIASES),
                     help=f"restrict NAME to one category: {', '.join(sorted(TYPE_ALIASES))}")
    sel.add_argument("--with-database", action="store_true",
                     help="with NAME given, also apply the database-level file (its comment and "
                          "database-wide grants); its dialect and character set are read either way")
    return p


def _validate(parser: argparse.ArgumentParser, args: argparse.Namespace) -> None:
    selecting = bool(args.names) or args.type is not None
    if selecting and not Path(args.source).is_dir():
        # A script carries no object for its GRANT statements — the classifier can
        # tell what kind of statement it is, not whose it is — so selecting from
        # one would silently leave the selected objects without their rights.
        parser.error("NAME and --type need a tree directory: in a script, grants cannot be "
                     "attributed to the object they belong to")
    if args.with_database and not selecting:
        parser.error("--with-database only means something together with NAME")
    if args.plan:
        for flag in ("strict", "force", "write_failed"):
            if getattr(args, flag):
                parser.error(f"--{flag.replace('_', '-')} makes no sense with --plan, "
                             f"which never touches a database")
    if args.retry_rounds < 1:
        parser.error("--retry-rounds must be at least 1")
    if args.max_errors < 0:
        parser.error("--max-errors cannot be negative")
    if args.write_failed and args.write_failed != "-" and args.source != "-":
        if Path(args.write_failed).resolve() == Path(args.source).resolve():
            parser.error("--write-failed would overwrite SOURCE")


def _skipped(raw: str) -> frozenset[str]:
    return frozenset(part.strip().lower() for part in raw.split(",") if part.strip())


def _read(args: argparse.Namespace) -> tuple[sources.Input | None, int]:
    try:
        found = sources.read(args.source, encoding=args.encoding)
    except sources.SourceError as exc:
        log.error(str(exc))
        return None, EXIT_USAGE if "neither a file" in str(exc) else EXIT_INFRA
    for warning in found.warnings:
        log.warning(warning)
    return found, EXIT_OK


def _plan(args: argparse.Namespace, found: sources.Input) -> tuple[Plan | None, int]:
    try:
        result = planner.build(found, stubs=args.stubs, allow_unknown=args.allow_unknown,
                               skip=_skipped(args.skip), names=args.names,
                               type_key=select.resolve_type(args.type) if args.type else None,
                               with_database=args.with_database)
    except planner.PlanError as exc:
        log.error(str(exc))
        return None, EXIT_USAGE
    except Exception as exc:  # noqa: BLE001 — an unexpected failure is a report, not a crash
        log.error(f"{type(exc).__name__}: {exc}")
        log.debug(traceback.format_exc())
        return None, EXIT_INFRA
    if not result.statements:
        log.error("nothing to apply" if args.names else "the input contains no statements")
        return None, EXIT_PARTIAL
    return result, EXIT_OK


class _Progress:
    """One line per phase, a heartbeat inside the long ones, identities at -v."""

    def __init__(self, phases: int, total: int) -> None:
        self.phases, self.total = phases, total
        self.position, self.sent = 0, 0

    def phase(self, phase: Phase | None, total: int, done: int, deferred: int) -> None:
        self.position += 1
        name = phase.name.lower() if phase is not None else "unclassified"
        tail = f", {deferred} deferred" if deferred else ""
        log.info(f"[{self.position:>2}/{self.phases}] {name:<14} {done:>6,} of {total:,} "
                 f"applied{tail}")

    def statement(self, item: Planned) -> None:
        self.sent += 1
        log.debug(f"{item.kind} {item.name} ({item.stmt.origin})".strip())
        if self.sent % PROGRESS_EVERY == 0:
            log.info(f"        {self.sent:,}/{self.total:,} statement(s) sent")


def run_restore(args: argparse.Namespace, result: Plan) -> int:
    """Connect, check, apply, report."""
    from . import db, preflight, report            # deferred: --plan must need no driver

    try:
        settings = config.resolve(os.environ, database=args.database, user=args.user,
                                  role=args.role, charset=args.charset)
    except config.ConfigError as exc:
        log.error(str(exc))
        return EXIT_USAGE

    # The client dialect is fixed when the connection is made and read-only after,
    # so the input's SET SQL DIALECT has to be honoured before connecting.
    if result.dialect is not None:
        db.set_client_dialect(result.dialect)
    log.debug(f"database={settings.database} user={settings.user or '(driver default)'} "
              f"role={settings.role or '-'} charset={settings.charset} "
              f"dialect={db.client_dialect()}")

    con: Any = None
    try:
        log.info("Connecting (read committed, NO WAIT)...")
        con = db.connect(settings)
        target = db.probe(con)
        found = preflight.inspect(result, target, force=args.force)
        report.findings(found)
        if any(item.fatal for item in found):
            return EXIT_INFRA

        runnable = result.executable()
        phases = len({p.sort_key for p in runnable})
        log.info(f"Applying {len(runnable):,} statement(s) in {phases} phase(s)"
                 f"{' (strict)' if args.strict else ''}")
        progress = _Progress(phases, len(runnable))
        engine = Engine(db.writer(con), strict=args.strict, retry_rounds=args.retry_rounds,
                        defer_cap=DEFER_CAP, on_phase=progress.phase, on_round=report.rounds,
                        on_statement=progress.statement)
        out = engine.apply(result.statements)
    except db.ConnectError as exc:
        log.error(str(exc))
        return EXIT_INFRA
    except KeyboardInterrupt:
        log.error("Interrupted; the open phase was rolled back.")
        return EXIT_INFRA
    finally:
        if con is not None:
            db.close(con)

    report.summarise(out, len(result.executable()))
    report.print_failures(out, target, args.max_errors)
    if args.write_failed and out.failures:
        report.write_failed(args.write_failed, out.failures, source=args.source,
                            database=settings.database)
    return _exit_code(out)


def _exit_code(out: Outcome) -> int:
    """A commit that failed is not an outcome of its own: the phase was replayed,
    so what matters is whether anything is still missing."""
    if out.ok:
        return EXIT_OK
    if out.fatal is not None and out.fatal.verdict is Verdict.FATAL:
        return EXIT_INFRA
    return EXIT_PARTIAL


def main(argv: list[str] | None = None) -> int:
    parser = _build_parser()
    args = parser.parse_args(sys.argv[1:] if argv is None else argv)
    _validate(parser, args)
    log.set_level(log.QUIET if args.quiet else log.VERBOSE if args.verbose else log.NORMAL)

    reconfigure = getattr(sys.stdout, "reconfigure", None)
    if callable(reconfigure) and not sys.stdout.isatty():
        # Same bytes as the file it came from: UTF-8 and LF, whatever the platform.
        reconfigure(encoding="utf-8", newline="\n")

    found, code = _read(args)
    if found is None:
        return code
    result, code = _plan(args, found)
    if result is None:
        return code

    if args.plan:
        planner.write_plan(result)
        phases = len({p.phase for p in result.statements if p.phase is not None})
        log.info(f"{len(result.statements):,} statement(s) in {phases} phase(s)")
        return EXIT_PARTIAL if result.missing else EXIT_OK
    code = run_restore(args, result)
    return EXIT_PARTIAL if code == EXIT_OK and result.missing else code
