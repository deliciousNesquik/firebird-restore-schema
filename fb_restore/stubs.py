"""Header-only routines, so a body never waits for another body.

fb-dump's single script creates every PSQL routine twice: first as a header with
an empty body, then with the real one. That is what makes call order irrelevant,
including for mutually recursive routines. A *tree* has no stubs — a file is the
whole object — so fb-restore makes them itself.

The cut is at the **first** ``AS`` at parenthesis depth zero. fb-dump's own
``_routine_header`` uses ``rpartition("\\nAS\\n")``, which is right only for its
input (a body-less header); applied to a real body it would cut at the last
``AS``, and a body may well contain one (``FROM T\\nAS\\nT2``).
"""

from __future__ import annotations

from .model import Origin, Phase, Planned, Statement
from .script import iter_tokens

_VERBS = ("CREATE OR ALTER ", "RECREATE ", "CREATE ", "ALTER ")
_DETERMINISTIC = " DETERMINISTIC"


def stub_for(planned: Planned) -> Statement | None:
    """The header-only form of a PSQL routine, or None when there is nothing to make.

    None for a package (its header statement already *is* the stub), for a routine
    in an external engine (header-only by nature), and for a body whose separator
    cannot be found — that last one is what the deferred retries are for."""
    if planned.kind not in ("procedure", "function") or planned.phase is not Phase.ROUTINE:
        return None
    text = planned.stmt.text
    cut = _body_start(text)
    if cut is None:
        return None

    header = text[:cut].rstrip()
    for verb in _VERBS:
        if header.upper().startswith(verb):
            header = "CREATE OR ALTER " + header[len(verb):]
            break
    # firebird-lib builds its own stub from create(no_code=True), which never carries
    # DETERMINISTIC; dropping it here keeps the two stubs identical.
    if header.upper().endswith(_DETERMINISTIC):
        header = header[:-len(_DETERMINISTIC)].rstrip()

    body = "BEGIN\n  SUSPEND;\nEND" if _selectable(text[cut:]) else "BEGIN\nEND"
    origin = Origin(planned.stmt.origin.source, planned.stmt.origin.line, planned.stmt.origin.index)
    return Statement(f"{header}\nAS\n{body}", True, origin)


def _body_start(text: str) -> int | None:
    """Position of the first depth-0 ``AS`` token, or None if there is none.

    Unbounded on purpose: a reporting procedure can declare dozens of parameters
    and dozens of output columns before its body starts, and a token limit here
    would report a body separator that is merely far away as one that is missing.
    """
    for token in iter_tokens(text, limit=None):
        if not token.quoted and token.depth == 0 and token.word == "AS":
            return token.pos
    return None


def _selectable(body: str) -> bool:
    """A procedure is selectable exactly when its body contains SUSPEND, which is
    how the engine sets RDB$PROCEDURE_TYPE — and what firebird-lib's stub checks."""
    return any(t.word == "SUSPEND" and not t.quoted for t in iter_tokens(body, limit=None))
