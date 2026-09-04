"""Regressions from the first live run against a real schema.

Sixty procedures of a 1,000-object schema got no stub, all of them reporting
"cannot find the body separator". The cause was a token limit: ``iter_tokens``
takes one so the classifier can peek at the first few words cheaply, and it had
been reused where the code has to *find* something. A reporting procedure that
declares thirty parameters pushes its ``AS`` past the sixty-fourth token, and the
limit turned "not found yet" into "not there".
"""

from __future__ import annotations

import pytest

from fb_restore.classify import classify
from fb_restore.model import Kind, Origin, Phase, Planned, Statement
from fb_restore.script import _ends_in_end
from fb_restore.stubs import stub_for


def routine(params: int, *, outputs: int = 1, external: bool = False, suspend: bool = True) -> str:
    inner = ",\n  ".join(f"P{i} INTEGER" for i in range(params))
    returns = ",\n  ".join(f"R{i} INTEGER" for i in range(outputs))
    body = "BEGIN\n  SUSPEND;\nEND" if suspend else "BEGIN\nEND"
    tail = "EXTERNAL NAME 'mod!fn' ENGINE UDR" if external else f"AS\n{body}"
    return (f"CREATE OR ALTER PROCEDURE BIG (\n  {inner}\n)\n"
            f"RETURNS (\n  {returns}\n)\n{tail}")


def planned(text: str, phase: Phase = Phase.ROUTINE) -> Planned:
    return Planned(Statement(text, True, Origin("11_PROCEDURES/BIG.sql", 3, 0), Kind.SQL),
                   phase, "procedure", "BIG")


@pytest.mark.parametrize("params, outputs", [(5, 1), (30, 1), (40, 20), (200, 100)])
def test_a_long_parameter_list_still_finds_the_body(params, outputs):
    stub = stub_for(planned(routine(params, outputs=outputs)))
    assert stub is not None
    assert stub.text.endswith("AS\nBEGIN\n  SUSPEND;\nEND")
    assert f"P{params - 1} INTEGER" in stub.text          # the whole header is kept


def test_suspend_is_found_however_deep_in_the_body():
    body = "BEGIN\n" + "  X = 1;\n" * 5000 + "  SUSPEND;\nEND"
    stub = stub_for(planned(f"CREATE OR ALTER PROCEDURE BIG\nAS\n{body}"))
    assert stub is not None and "SUSPEND" in stub.text


def test_a_udr_with_a_long_parameter_list_is_still_recognised():
    """EXTERNAL NAME … ENGINE is what tells a UDR from a PSQL routine, and it comes
    after the parameters — so a limited head would misfile it as a body."""
    found = classify(Statement(routine(60, external=True), True, Origin("t.sql", 1, 0), Kind.SQL))
    assert found.phase is Phase.ROUTINE_STUB


def test_the_last_word_of_a_long_body_is_read_correctly():
    long_body = "CREATE PROCEDURE P AS BEGIN\n" + "  X = 1;\n" * 5000 + "END"
    assert _ends_in_end(long_body)
    assert not _ends_in_end(long_body + "\n  X = 2;")
