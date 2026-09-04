"""Connection settings: command-line flags first, environment second.

``ISC_USER`` / ``ISC_PASSWORD`` are the standard Firebird client variables —
``fbclient`` itself honours them — so fb-restore only passes them through. The
password is never accepted on the command line (it would leak via ``ps``).

The variable names are fb-dump's, so one ``.env`` serves both tools. What is
deliberately absent is an isolation setting: the transaction that applies DDL is
fixed at read committed + record version + WRITE + NO WAIT, and offering a choice
there would mean offering ways to hang or to block writers.
"""

from __future__ import annotations

from dataclasses import dataclass
from typing import Mapping

ENV_DATABASE = "FB_DATABASE"
ENV_CHARSET = "FB_CHARSET"
ENV_USER = "ISC_USER"
ENV_PASSWORD = "ISC_PASSWORD"
ENV_ROLE = "FB_ROLE"
DEFAULT_CHARSET = "UTF8"


class ConfigError(Exception):
    """Missing or contradictory connection settings."""


@dataclass(frozen=True)
class Settings:
    database: str
    user: str | None
    password: str | None
    role: str | None
    charset: str


def _norm_charset(value: str) -> str:
    return value.strip().upper().replace("-", "")


def resolve(env: Mapping[str, str], *, database: str | None = None, user: str | None = None,
            role: str | None = None, charset: str | None = None) -> Settings:
    db = database or env.get(ENV_DATABASE) or ""
    if not db.strip():
        raise ConfigError(f"no database given: use --database or set {ENV_DATABASE}")
    return Settings(
        database=db.strip(),
        user=(user or env.get(ENV_USER) or None),
        password=(env.get(ENV_PASSWORD) or None),
        role=(role or env.get(ENV_ROLE) or None),
        charset=_norm_charset(charset or env.get(ENV_CHARSET) or DEFAULT_CHARSET),
    )
