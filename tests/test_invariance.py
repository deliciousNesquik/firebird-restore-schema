"""The contract between the two tools, checked without a database.

fb-dump can write the same schema two ways: as a tree (one object per file, no
order at all) and as one script sorted into apply phases. fb-restore's job is to
turn the first into the second. This test builds both with fb-dump's own writer
from one fake schema and asserts that ``--plan`` over the tree reproduces the
script byte for byte.

It is the only place where the phase table, the tree walk order, the stub
synthesiser and the splitter are all judged together, and it needs neither a
database nor ``fbclient``.
"""

from __future__ import annotations

import io
from contextlib import redirect_stdout

import pytest
from fakes import FChild, FConstraint, FObj, FPriv, FSchema

from fb_restore import plan as planner
from fb_restore import source as sources

fb_cli = pytest.importorskip("fb_dump.cli", reason="fb-dump is a dev-only dependency")
fb_layout = pytest.importorskip("fb_dump.layout")
fb_model = pytest.importorskip("fb_dump.model")


def _schema() -> dict:
    """One small schema that reaches every phase fb-dump can emit."""
    account = FObj(
        "ACCOUNT", "table",
        columns=[FChild("ID", "the key", owner="ACCOUNT"), FChild("OWNER_ID", owner="ACCOUNT")],
        constraints=[
            FConstraint("PK_ACCOUNT", "pkey", ["ID"]),
            FConstraint("UQ_ACCOUNT", "unique", ["OWNER_ID"]),
            FConstraint("CK_ACCOUNT", "check", expression="CHECK (ID > 0)"),
            FConstraint("FK_ACCOUNT", "fkey", ["OWNER_ID"], partner=("CUSTOMER", ["ID"])),
        ],
        description="accounts")
    customer = FObj("CUSTOMER", "table", columns=[FChild("ID", owner="CUSTOMER")])
    return dict(
        roles=[FObj("READERS", "role", description="read-only")],
        collations=[FObj("NOCASE", "collation")],
        generators=[FObj("GEN_ACCOUNT", "generator", increment=2, initial=100)],
        exceptions=[FObj("E_BUSY", "exception", message="busy")],
        domains=[FObj("D_MONEY", "domain", datatype="NUMERIC(15,2)")],
        tables=[account, customer],
        indices=[FObj("IDX_ACCOUNT", "index", table="ACCOUNT", segments=["OWNER_ID"]),
                 FObj("IDX_OFF", "index", table="ACCOUNT", segments=["ID"], inactive=True)],
        functions=[FObj("F_ONE", "function", source="BEGIN\n  RETURN 1;\nEND"),
                   FObj("F_UDR", "function",
                        attributes={"RDB$ENGINE_NAME": "UDR", "RDB$ENTRYPOINT": "mod!fn"},
                        source=None)],
        views=[FObj("V_ACCOUNT", "view", columns=[FChild("ID", owner="V_ACCOUNT")],
                    query="SELECT ID FROM ACCOUNT")],
        procedures=[FObj("P_LIST", "procedure",
                         input_params=[FChild("LIMIT_", owner="@P_LIST")],
                         output_params=[FChild("ID", "the id", owner="@P_LIST")],
                         source="BEGIN\n  SUSPEND;\nEND"),
                    FObj("P_PLAIN", "procedure", source="BEGIN\n  EXECUTE PROCEDURE P_LIST;\nEND")],
        packages=[FObj("PKG", "package", source="BEGIN\nEND", body="BEGIN\nEND")],
        triggers=[FObj("TR_ACCOUNT", "trigger", relation=account, source="BEGIN\nEND"),
                  FObj("TR_AUDIT", "trigger", ddl=True, source="BEGIN\nEND",
                       attributes={"RDB$TRIGGER_TYPE": 8195})],
        privileges=[FPriv("READERS", "S", "ACCOUNT", user_type=13)],
        character_sets=[],
    )


def _tree_and_script(tmp_path, preset_name: str) -> tuple:
    layout = fb_layout.preset(preset_name)
    tree = tmp_path / preset_name
    assert fb_cli.run_full(fb_model.Context(FSchema(**_schema()), layout, dialect=3),
                           tree, allow_partial=False, force=False) == 0
    buffer = io.StringIO()
    with redirect_stdout(buffer):
        assert fb_cli.run_full(fb_model.Context(FSchema(**_schema()), layout, dialect=3),
                               None, allow_partial=False, force=False) == 0
    return tree, buffer.getvalue()


def _rendered(built) -> str:
    buffer = io.StringIO()
    planner.write_plan(built, buffer)
    return buffer.getvalue()


@pytest.mark.parametrize("preset_name", ["numbered", "plain", "flat"])
def test_plan_over_a_tree_reproduces_the_script(tmp_path, preset_name):
    tree, script = _tree_and_script(tmp_path, preset_name)
    assert _rendered(planner.build(sources.read(str(tree)), stubs="auto")) == script


def test_plan_over_the_script_is_the_identity(tmp_path):
    _, script = _tree_and_script(tmp_path, "numbered")
    path = tmp_path / "schema.sql"
    path.write_text(script, encoding="utf-8", newline="\n")
    assert _rendered(planner.build(sources.read(str(path)), stubs="auto")) == script


def test_the_tree_alone_is_not_in_apply_order(tmp_path):
    """Guards the premise: if concatenating the tree already worked, fb-restore
    would have nothing to do."""
    tree, script = _tree_and_script(tmp_path, "numbered")
    concatenated = "".join(p.read_text() for p in sorted(tree.rglob("*.sql")))
    assert concatenated != script
