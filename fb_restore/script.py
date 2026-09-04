"""Split a .sql script back into statements.

This is the inverse of fb-dump's ``render``: it must accept everything that
writes — ``SET TERM`` blocks whose terminator is chosen per document from
``^~@#!%``, terminators on their own line, ``--`` lines emitted verbatim with no
terminator at all — and it must also survive a file somebody edited by hand.

The driver offers nothing here: ``firebird-driver`` has no script splitter and no
``SET TERM`` at all, so every rule below is ours to keep.

Two rules earn their complexity:

* **Alternative literals** (``q'{it's}'``, Firebird 3+). Ignoring them is not
  neutral, it corrupts: the apostrophe in ``it's`` is not doubled, so a naive
  scanner leaves the literal there, and the next terminator cuts the statement in
  half — silently, producing two invalid statements.
* **PSQL recovery.** A hand-edited file may define a routine with no ``SET TERM``
  around it. Split on bare ``;`` that body becomes a pile of fragments, and
  applying them creates half-objects, so a `BEGIN`/`END` counter holds the
  statement together. It engages only when the file already lacks the ``SET TERM``
  fb-dump always writes, it always warns, and the result must end in ``END``.
"""

from __future__ import annotations

from bisect import bisect_right
from dataclasses import dataclass, field
from typing import Iterator

from .model import Kind, Origin, Statement

_IDENT = frozenset("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_$")
_IDENT_START = _IDENT - frozenset("0123456789")
_ALT_CLOSERS = {"(": ")", "{": "}", "[": "]", "<": ">"}

# Heads after which a depth-0 AS introduces a PSQL body (used by recovery only).
_PSQL_OBJECTS = frozenset({"PROCEDURE", "FUNCTION", "TRIGGER", "PACKAGE"})
_PSQL_VERBS = frozenset({"CREATE", "RECREATE", "ALTER", "EXECUTE"})


class SplitError(Exception):
    """The input cannot be split: an unterminated literal, comment or body."""

    def __init__(self, message: str, source: str, line: int) -> None:
        super().__init__(f"{source}:{line}: {message}")
        self.source, self.line = source, line


@dataclass(frozen=True)
class Token:
    """A bare word or quoted identifier in the head of a statement."""

    word: str        # upper-cased for bare words, inner text for quoted ones
    quoted: bool
    depth: int       # parenthesis nesting
    pos: int


@dataclass
class SplitResult:
    statements: list[Statement] = field(default_factory=list)
    warnings: list[str] = field(default_factory=list)


def _lines(text: str) -> list[int]:
    """Offsets at which each line starts, for turning a position into a line number."""
    starts = [0]
    pos = text.find("\n")
    while pos >= 0:
        starts.append(pos + 1)
        pos = text.find("\n", pos + 1)
    return starts


def _normalise(text: str) -> str:
    return text.replace("\r\n", "\n").replace("\r", "\n")


def iter_tokens(text: str, limit: int | None = 32) -> Iterator[Token]:
    """Bare words and quoted identifiers of ``text``, skipping literals and comments.

    Only what the classifier needs: numbers, operators and string contents are not
    reported, so a keyword can never be matched inside a literal, and a quoted
    identifier is never mistaken for one (``quoted`` says which it is).

    ``limit`` is for a *peek* at the first few words. Anything that has to find
    something — the body separator of a routine, the last word of a statement —
    passes ``None``: a parameter list can be arbitrarily long, and a limit there
    silently turns "not found yet" into "not there".
    """
    i, n, depth, seen = 0, len(text), 0, 0
    while i < n and (limit is None or seen < limit):
        ch = text[i]
        if ch == "-" and text.startswith("--", i):
            i = _line_end(text, i)
        elif ch == "/" and text.startswith("/*", i):
            end = text.find("*/", i + 2)
            i = n if end < 0 else end + 2
        elif ch == "'":
            i = _string_end(text, i)
        elif ch == '"':
            end = _quoted_end(text, i)
            yield Token(text[i + 1:end - 1].replace('""', '"'), True, depth, i)
            seen += 1
            i = end
        elif ch == "(":
            depth += 1
            i += 1
        elif ch == ")":
            depth -= 1
            i += 1
        elif ch in _IDENT_START:
            end = _word_end(text, i)
            word = text[i:end]
            if len(word) == 1 and word in "qQ" and end < n and text[end] == "'":
                i = _alt_string_end(text, end)
                continue
            yield Token(word.upper(), False, depth, i)
            seen += 1
            i = end
        else:
            i += 1


def _line_end(text: str, i: int) -> int:
    end = text.find("\n", i)
    return len(text) if end < 0 else end


def _word_end(text: str, i: int) -> int:
    n = len(text)
    while i < n and text[i] in _IDENT:
        i += 1
    return i


def _string_end(text: str, i: int) -> int:
    """Index just past a ``'…'`` literal starting at ``i``; ``''`` is an escaped quote."""
    n = len(text)
    i += 1
    while i < n:
        if text[i] == "'":
            if i + 1 < n and text[i + 1] == "'":
                i += 2
                continue
            return i + 1
        i += 1
    return -1


def _quoted_end(text: str, i: int) -> int:
    """Index just past a ``"…"`` identifier; ``""`` is an escaped quote."""
    n = len(text)
    i += 1
    while i < n:
        if text[i] == '"':
            if i + 1 < n and text[i + 1] == '"':
                i += 2
                continue
            return i + 1
        i += 1
    return -1


def _alt_string_end(text: str, i: int) -> int:
    """Index just past ``q'X…X'`` whose opening quote is at ``i``."""
    n = len(text)
    if i + 1 >= n:
        return -1
    delim = text[i + 1]
    closer = _ALT_CLOSERS.get(delim, delim)
    end = text.find(closer + "'", i + 2)
    return -1 if end < 0 else end + 2


def _psql_head(head: str) -> bool:
    """True if a depth-0 ``AS`` in this head starts a PSQL body."""
    words = [t.word for t in iter_tokens(head, limit=6) if not t.quoted]
    if not words or words[0] not in _PSQL_VERBS:
        return False
    if words[0] == "EXECUTE":
        return len(words) > 1 and words[1] == "BLOCK"
    rest = [w for w in words[1:] if w not in ("OR", "ALTER")]
    return bool(rest) and rest[0] in _PSQL_OBJECTS


def _ends_in_end(text: str) -> bool:
    """True if the statement's last word is ``END`` (the PSQL recovery check)."""
    words = [t.word for t in iter_tokens(text, limit=None) if not t.quoted]
    return bool(words) and words[-1] == "END"


def _peel(raw: str) -> tuple[list[tuple[int, str]], str, int]:
    """Leading ``--`` lines, then the statement, then the line the statement starts on.

    fb-dump writes a comment as an item of its own with no terminator, so a chunk
    between two terminators can begin with several of them — and the statement
    after them can be anything, ``SET TERM`` included."""
    lines = raw.split("\n")
    comments: list[tuple[int, str]] = []
    k = 0
    while k < len(lines):
        stripped = lines[k].strip()
        if not stripped:
            k += 1
            continue
        if not stripped.startswith("--"):
            break
        comments.append((k, stripped))
        k += 1
    while k < len(lines) and not lines[k].strip():
        k += 1
    return comments, "\n".join(lines[k:]).strip(), k


def _new_terminator(raw: str) -> str | None:
    """The terminator ``SET TERM x`` asks for, or None if this is not that statement."""
    stripped = _peel(raw)[1]
    words = stripped.split(None, 2)
    if len(words) < 3 or words[0].upper() != "SET" or words[1].upper() != "TERM":
        return None
    return words[2].split()[0][:8] or None


def split(text: str, source: str, *, start_index: int = 0, recover: bool = True) -> SplitResult:
    """Statements of one script, in file order.

    ``start_index`` continues the numbering across the files of a tree, so a
    statement's index is its position in the whole input."""
    text = _normalise(text)
    starts = _lines(text)
    result = SplitResult()
    index = start_index

    def line_at(pos: int) -> int:
        return bisect_right(starts, pos)

    def flush(raw: str, at: int, *, psql: bool, recovered: bool,
              comments_only: bool = False) -> list[Statement]:
        nonlocal index
        made = _statements(raw, source, line_at(at), psql=psql, recovered=recovered,
                           comments_only=comments_only)
        for stmt in made:
            result.statements.append(_reindex(stmt, index))
            index += 1
        return made

    i, n = 0, len(text)
    term = ";"
    begin = 0
    seen_begin = False
    guard = False
    depth = 0
    start = 0
    while i < n:
        ch = text[i]
        if text.startswith(term, i) and (not guard or (seen_begin and begin <= 0)):
            raw = text[start:i]
            old_term, new_term = term, _new_terminator(raw)
            if new_term is not None:
                # The directive itself is consumed; anything written above it is not.
                flush(raw, start, psql=False, recovered=False, comments_only=True)
                term = new_term
            else:
                if guard and raw.strip() and not _ends_in_end(raw):
                    raise SplitError("looks like a PSQL body but does not end in END; "
                                     "wrap it in SET TERM", source, line_at(start))
                if guard:
                    result.warnings.append(f"{source}:{line_at(start)}: PSQL body read without "
                                           f"a SET TERM block")
                flush(raw, start, psql=(term != ";" or guard), recovered=guard)
            i += len(old_term)
            start, begin, seen_begin, guard, depth = i, 0, False, False, 0
            continue
        if ch == "-" and text.startswith("--", i):
            i = _line_end(text, i)
        elif ch == "/" and text.startswith("/*", i):
            end = text.find("*/", i + 2)
            if end < 0:
                raise SplitError("unterminated block comment", source, line_at(i))
            i = end + 2
        elif ch == "'":
            end = _string_end(text, i)
            if end < 0:
                raise SplitError("unterminated string literal", source, line_at(i))
            i = end
        elif ch == '"':
            end = _quoted_end(text, i)
            if end < 0:
                raise SplitError("unterminated quoted identifier", source, line_at(i))
            i = end
        elif ch == "(":
            depth += 1
            i += 1
        elif ch == ")":
            depth -= 1
            i += 1
        elif ch in _IDENT_START:
            end = _word_end(text, i)
            word = text[i:end]
            if len(word) == 1 and word in "qQ" and end < n and text[end] == "'":
                nxt = _alt_string_end(text, end)
                if nxt < 0:
                    raise SplitError("unterminated alternative string literal", source, line_at(i))
                i = nxt
                continue
            upper = word.upper()
            if upper in ("BEGIN", "CASE"):
                begin += 1
                seen_begin = True
            elif upper == "END":
                begin -= 1
            elif upper == "AS" and depth == 0 and recover and term == ";" and not guard:
                guard = _psql_head(text[start:i])
            i = end
        else:
            i += 1

    tail = text[start:]
    if tail.strip():
        if guard and not _ends_in_end(tail):
            raise SplitError("looks like a PSQL body but does not end in END; "
                             "wrap it in SET TERM", source, line_at(start))
        made = flush(tail, start, psql=(term != ";" or guard), recovered=guard)
        if any(stmt.kind is Kind.SQL for stmt in made):
            result.warnings.append(f"{source}:{line_at(start)}: statement not terminated")
    return result


def _reindex(stmt: Statement, index: int) -> Statement:
    return Statement(stmt.text, stmt.psql, Origin(stmt.origin.source, stmt.origin.line, index),
                     stmt.kind, stmt.recovered)


def _statements(raw: str, source: str, line: int, *, psql: bool, recovered: bool,
                comments_only: bool = False) -> list[Statement]:
    """One chunk between terminators: its leading ``--`` lines, then the statement.

    Keeping the comments separate is what lets ``--plan`` print them back verbatim
    and lets the classifier read the character-set line."""
    comments, body, offset = _peel(raw)
    out = [Statement(text, False, Origin(source, line + at), Kind.COMMENT)
           for at, text in comments]
    if body and not comments_only:
        out.append(Statement(body, psql, Origin(source, line + offset), Kind.SQL, recovered))
    return out
