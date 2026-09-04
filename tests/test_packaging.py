"""What the package promises about itself.

fb-dump keeps its version in two places with nothing to keep them in step, and
its own notes flag that as a hazard; this is the five-line guard it lacks.
"""

from __future__ import annotations

import tomllib
from pathlib import Path

import fb_restore

ROOT = Path(__file__).resolve().parent.parent


def project() -> dict:
    return tomllib.loads((ROOT / "pyproject.toml").read_text())["project"]


def test_the_version_is_the_same_in_both_places():
    assert project()["version"] == fb_restore.__version__


def test_fb_dump_is_a_test_dependency_and_never_a_runtime_one():
    """The invariance test needs fb-dump; the tool must not. A restore reads no
    catalog through firebird-lib, and the binary should not carry it either."""
    runtime = " ".join(project()["dependencies"])
    assert "firebird-driver" in runtime
    assert "fb-dump" not in runtime and "firebird-lib" not in runtime

    groups = tomllib.loads((ROOT / "pyproject.toml").read_text())["dependency-groups"]
    assert any("fb-dump" in item for item in groups["dev"])


def test_the_entry_point_is_the_cli():
    assert project()["scripts"] == {"fb-restore": "fb_restore.cli:main"}


def test_the_release_workflow_builds_what_the_readme_promises():
    workflow = (ROOT / ".github/workflows/release.yml").read_text()
    for asset in ("fb-restore-linux-x64", "fb-restore-windows-x64.exe", "fb-restore-macos-arm64"):
        assert asset in workflow, asset
    assert "fb-restore-linux-x64" in (ROOT / "README.md").read_text()
    # firebird-lib is fb-dump's dependency, not ours: the binary must not collect it,
    # and the build environment should not even install it.
    assert "--collect-all firebird.lib" not in workflow
    assert "--no-default-groups --group build" in workflow
    # A binary can be had without tagging: a tag publishes a release, and a release
    # nobody has run yet is how a known-broken binary gets published.
    assert "workflow_dispatch" in workflow and "upload-artifact" in workflow
