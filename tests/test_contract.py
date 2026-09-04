"""What fb-restore assumes about fb-dump.

The two tools are separate repositories with no shared library: the phase order,
the renderer and the manifest format are copied. That is a deliberate choice —
each tool stays self-contained — and these tests are its price. When one of them
goes red, fb-dump changed underneath us and the copies have to be brought over.
"""

from __future__ import annotations

import pytest

from fb_restore import render as our_render
from fb_restore.model import CATEGORY_KEYS, Phase
from fb_restore.source import LAYOUT_VERSION

fb_model = pytest.importorskip("fb_dump.model", reason="fb-dump is a dev-only dependency")
fb_layout = pytest.importorskip("fb_dump.layout")
fb_render = pytest.importorskip("fb_dump.render")


def test_the_phase_order_is_the_one_fb_dump_writes():
    assert [p.name for p in Phase] == [p.name for p in fb_model.Phase]
    assert [int(p) for p in Phase] == [int(p) for p in fb_model.Phase]


def test_the_phase_order_is_also_written_down_here():
    """Pinned literally, so the contract survives even without fb-dump installed."""
    assert [p.name for p in Phase] == [
        "DIALECT", "ROLE", "COLLATION", "CHARACTER_SET", "UDF", "GENERATOR", "EXCEPTION",
        "DOMAIN", "TABLE", "TABLE_ALTER", "KEY", "ROUTINE_STUB", "CHECK", "FOREIGN_KEY",
        "INDEX", "INDEX_STATE", "VIEW", "ROUTINE", "TRIGGER", "TRIGGER_DDL", "COMMENT", "GRANT",
    ]


def test_the_renderer_is_the_same_renderer():
    items = [("CREATE TABLE T (A INT)", False), ("CREATE PROCEDURE P AS BEGIN END", True),
             ("-- Default character set: UTF8", False)]
    assert our_render.render(items) == fb_render.render(items)


def test_the_terminator_alphabet_has_not_moved():
    assert our_render._TERMINATORS == fb_render._TERMINATORS == "^~@#!%"


def test_the_categories_and_the_manifest_version_have_not_moved():
    assert CATEGORY_KEYS == fb_layout.CATEGORY_KEYS
    assert LAYOUT_VERSION == fb_layout.LAYOUT_VERSION


def test_a_manifest_fb_dump_writes_is_one_fb_restore_reads(tmp_path):
    from fb_restore.source import load_manifest
    layout = fb_layout.preset("numbered")
    (tmp_path / fb_layout.MANIFEST).write_text(layout.to_toml())
    manifest = load_manifest(tmp_path)
    assert manifest is not None
    assert manifest.dirs == layout.dirs and manifest.database == layout.database
