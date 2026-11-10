#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
layoutmap.py -- canonical EN(QWERTY) <-> RU(ЙЦУКЕН) / UK(ЙЦУКЕН-ua) physical-key mapping.

The mapping is defined on *physical keys*: every (en_char, ru_char) pair below is
produced by the same key press with EN vs RU layout active.  Pairs for which both
layouts produce the same character (digits, !, %, *, (, ), _, +, backslash) are
identity and need no entry; everything unlisted is copied through unchanged.

This module is the single source of truth used to generate:
  * prototype/testdata/corpus_*.tsv    (typed strings for both layouts)
  * prototype/testdata/layout_pairs.tsv (fixtures validated by the C# --selftest)
The C# runtime keeps its own independent table (LayoutMap.cs); the TSV fixtures
make any divergence fail the selftest.
"""

import sys

GRAVE = "\u0060"  # backtick, kept as an escape to keep this file shell/template friendly

_PAIRS = [
    # top row
    (GRAVE, "\u0451"), ("~", "\u0401"),
    # digit row, shifted symbols that differ from EN
    ("@", "\""), ("#", "\u2116"), ("$", ";"), ("^", ":"), ("&", "?"),
    # letters
    ("q", "\u0439"), ("w", "\u0446"), ("e", "\u0443"), ("r", "\u043a"), ("t", "\u0435"),
    ("y", "\u043d"), ("u", "\u0433"), ("i", "\u0448"), ("o", "\u0449"), ("p", "\u0437"),
    ("[", "\u0445"), ("]", "\u044a"),
    ("a", "\u0444"), ("s", "\u044b"), ("d", "\u0432"), ("f", "\u0430"), ("g", "\u043f"),
    ("h", "\u0440"), ("j", "\u043e"), ("k", "\u043b"), ("l", "\u0434"), (";", "\u0436"),
    ("'", "\u044d"),
    ("z", "\u044f"), ("x", "\u0447"), ("c", "\u0441"), ("v", "\u043c"), ("b", "\u0438"),
    ("n", "\u0442"), ("m", "\u044c"), (",", "\u0431"), (".", "\u044e"), ("/", "."),
    # shifted letters / symbols
    ("{", "\u0425"), ("}", "\u042a"), ("|", "/"),
    (":", "\u0416"), ("\"", "\u042d"), ("<", "\u0411"), (">", "\u042e"),
    ("?", ","),
]
for _e, _r in list(_PAIRS):
    if _e.isalpha() and _e.isascii():
        _PAIRS.append((_e.upper(), _r.upper()))

# Ukrainian layout = Russian layout with these key/letter swaps (same physical keys)
_UA_SWAPS = {
    "\u0451": "\u0491", "\u0401": "\u0490",
    "\u044b": "\u0456", "\u042b": "\u0406",
    "\u044a": "\u0457", "\u042a": "\u0407",
    "\u044d": "\u0454", "\u042d": "\u0404",
}


def _build(swap=None):
    en2ru, ru2en = {}, {}
    for e, r in _PAIRS:
        if swap and r in swap:
            r = swap[r]
        en2ru[e] = r
        ru2en[r] = e
    return en2ru, ru2en


EN2RU, RU2EN = _build()
EN2UK, UK2EN = _build(_UA_SWAPS)


def to_en(ch, layout):
    """Map a character produced by <layout> to the EN character on the same key."""
    if layout == "en":
        return ch
    if layout == "ru":
        return RU2EN.get(ch, ch)
    if layout == "uk":
        return UK2EN.get(ch, ch)
    return ch


def from_en(ch, layout):
    if layout == "en":
        return ch
    if layout == "ru":
        return EN2RU.get(ch, ch)
    if layout == "uk":
        return EN2UK.get(ch, ch)
    return ch


def convert(text, src, dst):
    """Convert text produced under layout <src> into what <dst> would produce."""
    if src == dst:
        return text
    return "".join(from_en(to_en(ch, src), dst) for ch in text)


LETTERS = {
    "en": set("abcdefghijklmnopqrstuvwxyz"),
    "ru": set("\u0430\u0431\u0432\u0433\u0434\u0435\u0451\u0436\u0437\u0438\u0439\u043a\u043b\u043c\u043d\u043e\u043f\u0440\u0441\u0442\u0443\u0444\u0445\u0446\u0447\u0448\u0449\u044a\u044b\u044c\u044d\u044e\u044f"),
    "uk": set("\u0430\u0431\u0432\u0433\u0491\u0434\u0435\u0454\u0436\u0437\u0438\u0456\u0457\u0439\u043a\u043b\u043c\u043d\u043e\u043f\u0440\u0441\u0442\u0443\u0444\u0445\u0446\u0447\u0448\u0449\u044c\u044e\u044f"),
}
OTHER = {"en": "ru", "ru": "en", "uk": "ru"}


def letter_runs(text, layout):
    """Split text into runs of letters of <layout>; everything else is a separator."""
    alpha = LETTERS[layout]
    runs, cur = [], []
    for ch in text:
        if ch.lower() in alpha:
            cur.append(ch)
        else:
            if cur:
                runs.append("".join(cur))
                cur = []
    if cur:
        runs.append("".join(cur))
    return runs


if __name__ == "__main__":
    bad = 0
    for (e, r) in _PAIRS:
        got = convert(e, "en", "ru")
        if got != r:
            print("FAIL en->ru %r -> %r != %r" % (e, got, r))
            bad += 1
        back = convert(r, "ru", "en")
        if back != e:
            print("FAIL ru->en %r -> %r != %r" % (r, back, e))
            bad += 1
    print("pairs=%d failures=%d" % (len(_PAIRS), bad))
    sys.exit(1 if bad else 0)
