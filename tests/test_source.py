"""Reading a tree, a file or stdin — and what a tree's manifest is trusted for."""

from __future__ import annotations

import io

import pytest

from fb_restore import source as sources

MANIFEST = """# Written by fb-dump: the layout of this tree.
version = 1
file = "{name}.sql"
database = "DATABASE.sql"

[dirs]
role = "01_ROLES"
table = "07_TABLES"
index = "07_TABLES/INDICES"
"""


def tree(tmp_path, manifest: str | None = MANIFEST):
    if manifest is not None:
        (tmp_path / sources.MANIFEST).write_text(manifest)
    (tmp_path / "DATABASE.sql").write_text("SET SQL DIALECT 3;\n")
    (tmp_path / "07_TABLES").mkdir()
    (tmp_path / "07_TABLES/ACCOUNT.sql").write_text("CREATE TABLE ACCOUNT (ID INT);\n")
    (tmp_path / "07_TABLES/INDICES").mkdir()
    (tmp_path / "07_TABLES/INDICES/IDX.sql").write_text("CREATE INDEX IDX ON ACCOUNT (ID);\n")
    return tmp_path


def test_a_tree_is_read_with_its_categories(tmp_path):
    found = sources.read(str(tree(tmp_path)))
    assert found.tree
    assert {(s.name, s.category, s.database) for s in found.sources} == {
        ("DATABASE.sql", "", True),
        ("07_TABLES/ACCOUNT.sql", "table", False),
        ("07_TABLES/INDICES/IDX.sql", "index", False),
    }


def test_a_nested_directory_resolves_to_its_own_category(tmp_path):
    found = sources.read(str(tree(tmp_path)))
    index = next(s for s in found.sources if s.name.endswith("IDX.sql"))
    assert index.category == "index"


def test_a_directory_shared_by_several_categories_says_nothing(tmp_path):
    flat = "version = 1\ndatabase = \"DATABASE.sql\"\n\n[dirs]\ntable = \"\"\nview = \"\"\n"
    (tmp_path / sources.MANIFEST).write_text(flat)
    (tmp_path / "DATABASE.sql").write_text("SET SQL DIALECT 3;\n")
    (tmp_path / "A.table.sql").write_text("CREATE TABLE A (ID INT);\n")
    found = sources.read(str(tmp_path))
    assert next(s for s in found.sources if s.name == "A.table.sql").category == ""


def test_a_tree_without_a_manifest_still_reads(tmp_path):
    found = sources.read(str(tree(tmp_path, manifest=None)))
    assert len(found.sources) == 3 and all(s.category == "" for s in found.sources)
    assert "has no .fb-dump.toml" in found.warnings[0]


def test_files_outside_the_layout_are_kept_and_announced(tmp_path):
    root = tree(tmp_path)
    (root / "notes").mkdir()
    (root / "notes/extra.sql").write_text("CREATE TABLE X (ID INT);\n")
    found = sources.read(str(root))
    assert any(s.name == "notes/extra.sql" for s in found.sources)
    assert "does not account for" in found.warnings[0]


def test_a_manifest_from_a_newer_fb_dump_is_refused(tmp_path):
    with pytest.raises(sources.SourceError, match="layout version"):
        sources.read(str(tree(tmp_path, manifest="version = 2\n")))


@pytest.mark.parametrize("manifest, message", [
    ("version = 1\n[dirs]\nnonsense = \"X\"\n", "known categories"),
    ("version = 1\ndatabase = 3\n", "must be a file name"),
    ("= broken toml\n", "Invalid statement"),
])
def test_a_broken_manifest_is_an_error(tmp_path, manifest, message):
    with pytest.raises(sources.SourceError, match=message):
        sources.read(str(tree(tmp_path, manifest=manifest)))


def test_a_single_file_and_stdin(tmp_path, monkeypatch):
    path = tmp_path / "schema.sql"
    path.write_text("CREATE TABLE T (A INT);\n")
    found = sources.read(str(path))
    assert not found.tree and found.sources[0].name == "schema.sql"

    monkeypatch.setattr("sys.stdin", io.StringIO("CREATE TABLE T (A INT);\n"))
    piped = sources.read("-")
    assert piped.sources[0].name == "<stdin>" and not piped.tree


def test_a_missing_path_and_an_empty_tree(tmp_path):
    with pytest.raises(sources.SourceError, match="neither a file"):
        sources.read(str(tmp_path / "nope"))
    (tmp_path / "empty").mkdir()
    with pytest.raises(sources.SourceError, match="no .sql files"):
        sources.read(str(tmp_path / "empty"))


def test_undecodable_input_names_the_file_and_the_way_out(tmp_path):
    path = tmp_path / "bad.sql"
    path.write_bytes(b"CREATE TABLE T (A CHAR(1) DEFAULT '\xff');\n")
    with pytest.raises(sources.SourceError, match="--encoding"):
        sources.read(str(path))
    assert sources.read(str(path), encoding="cp1251").sources[0].text.startswith("CREATE")
