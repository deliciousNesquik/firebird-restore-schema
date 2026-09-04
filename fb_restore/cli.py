"""Command line: argument parsing, mode selection, exit codes.

This version builds the apply plan and prints it. Reading the input, ordering it
and proving that order are the whole risk of the tool, so they come first and are
provable without a database: ``--plan`` never opens a connection.

Exit codes
  0  success
  1  the input exists but cannot be read
  2  usage error (arguments, or input fb-restore refuses to order)
  3  incomplete result
"""

from __future__ import annotations

import argparse
import sys
import traceback

from . import __version__, log, plan as planner
from . import source as sources

EXIT_OK, EXIT_INFRA, EXIT_USAGE, EXIT_PARTIAL = 0, 1, 2, 3


def _build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(
        prog="fb-restore",
        description="Apply a Firebird schema from a tree of .sql files or one script.",
        epilog="Diagnostics go to stderr; only --plan writes to stdout.",
    )
    p.add_argument("source", metavar="SOURCE",
                   help="fb-dump tree directory, script file, or - for stdin")
    p.add_argument("--version", action="version", version=f"%(prog)s {__version__}")
    verbosity = p.add_mutually_exclusive_group()
    verbosity.add_argument("-q", "--quiet", action="store_true", help="errors only")
    verbosity.add_argument("-v", "--verbose", action="store_true", help="debug output")

    p.add_argument("--plan", action="store_true",
                   help="print the ordered script to stdout and exit; opens no connection")
    p.add_argument("--stubs", choices=planner.STUB_MODES, default="auto",
                   help="header-only copies of PSQL routines, so a body never waits for another "
                        "body: auto (a tree needs them, a script already has them), always, never")
    p.add_argument("--allow-unknown", action="store_true",
                   help="apply statements fb-restore cannot classify last, instead of refusing")
    p.add_argument("--skip", metavar="PHASE[,PHASE...]", default="",
                   help="leave whole phases out, e.g. --skip grant,comment when the target "
                        "server does not have the same users")
    p.add_argument("--encoding", metavar="ENC", default="utf-8-sig",
                   help="how the input is decoded [default utf-8-sig]")
    return p


def _validate(parser: argparse.ArgumentParser, args: argparse.Namespace) -> None:
    if not args.plan:
        parser.error("this version only builds the plan: pass --plan")


def _skipped(raw: str) -> frozenset[str]:
    return frozenset(part.strip().lower() for part in raw.split(",") if part.strip())


def main(argv: list[str] | None = None) -> int:
    parser = _build_parser()
    args = parser.parse_args(sys.argv[1:] if argv is None else argv)
    _validate(parser, args)
    log.set_level(log.QUIET if args.quiet else log.VERBOSE if args.verbose else log.NORMAL)

    reconfigure = getattr(sys.stdout, "reconfigure", None)
    if callable(reconfigure) and not sys.stdout.isatty():
        # Same bytes as the file it came from: UTF-8 and LF, whatever the platform.
        reconfigure(encoding="utf-8", newline="\n")

    try:
        found = sources.read(args.source, encoding=args.encoding)
    except sources.SourceError as exc:
        log.error(str(exc))
        return EXIT_INFRA if args.source == "-" or "cannot decode" in str(exc) else EXIT_USAGE
    for warning in found.warnings:
        log.warning(warning)

    try:
        result = planner.build(found, stubs=args.stubs, allow_unknown=args.allow_unknown,
                               skip=_skipped(args.skip))
    except planner.PlanError as exc:
        log.error(str(exc))
        return EXIT_USAGE
    except Exception as exc:  # noqa: BLE001 — an unexpected failure is still a report, not a crash
        log.error(f"{type(exc).__name__}: {exc}")
        log.debug(traceback.format_exc())
        return EXIT_INFRA

    if not result.statements:
        log.error("the input contains no statements")
        return EXIT_PARTIAL

    planner.write_plan(result)
    phases = len({p.phase for p in result.statements if p.phase is not None})
    log.info(f"{len(result.statements)} statement(s) in {phases} phase(s)")
    return EXIT_OK
