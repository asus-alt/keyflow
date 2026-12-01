#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""KeyFlow log analyzer.

Reads %APPDATA%\KeyFlow\keyflow.log (or a path given on the command line) and
writes a human-readable report: what KeyFlow decided, in which applications,
which words it converted, where conversions were undone (= false positives),
which words look like misses, and where game auto-detection misfires.

Usage:
    python analyze.py [log_path] [--out report.txt]
"""
import os
import re
import sys
from collections import Counter, defaultdict
from datetime import datetime, timedelta

TS_RE = re.compile(r"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3})\s+(.*)$")
DEC_RE = re.compile(
    r"^(active|monitor) app=(.*?) layout=(\w+) typed=\"(.*?)\" diff=([-]?[\d.,]+) "
    r"letters=(\d+) reason=([\w\-.]+) action=(.*)$"
)
CONV_RE = re.compile(r'^convert -> "(.*?)" backspaces=(\d+) targetLayout=(\w+)(?: lead="(.*?)")?$')
WOULD_RE = re.compile(r'^would-convert -> "(.*?)"$')
TOGGLE_RE = re.compile(
    r'^double-shift toggle \((buffer|segment)\): layout=(\w+) -> (\w+) '
    r'"(.*?)" -> "(.*?)" backspaces=(\d+)(?: lead="(.*?)")?$'
)
NOOP_RE = re.compile(r"^double-shift no-op(?::| \((buffer|segment)\):)\s*(.*)$")
LEARN_RE = re.compile(r"^learned: '(.*)' will not be auto-converted again$")
GAME_RE = re.compile(r"^hook suspended: game app=(\S+) reason=(.*?)(?: \(no global hook.*\)?)?$")
RESUME_RE = re.compile(r"^hook resumed: game no longer in focus \(was (.*)\)$")
START_RE = re.compile(r"^---- KeyFlow starting, argv=(.*?) mode=(\w+)")
EXIT_RE = re.compile(r"^exit requested$")


def read_text(path):
    raw = open(path, "rb").read()
    for enc in ("utf-8", "cp1251"):
        try:
            return raw.decode(enc)
        except UnicodeDecodeError:
            continue
    return raw.decode("utf-8", "replace")


def num(s):
    return float(s.replace(",", "."))


def parse(path):
    lines = read_text(path).splitlines()
    ev = []
    for line in lines:
        m = TS_RE.match(line)
        if not m:
            continue
        ts, msg = m.group(1), m.group(2)
        try:
            t = datetime.strptime(ts, "%Y-%m-%d %H:%M:%S.%f")
        except ValueError:
            continue
        rec = {"t": t, "ts": ts, "msg": msg, "kind": "other"}
        d = DEC_RE.match(msg)
        if d:
            mode, app, layout, typed, diff, letters, reason, action = d.groups()
            rec.update(kind="decision", mode=mode, app=app, layout=layout, typed=typed,
                       diff=num(diff), letters=int(letters), reason=reason, action=action)
            c = CONV_RE.match(action)
            if c:
                rec.update(converted=c.group(1), backspaces=int(c.group(2)),
                           target=c.group(3), lead=c.group(4) or "")
            w = WOULD_RE.match(action)
            if w:
                rec.update(converted=w.group(1))
        else:
            g = GAME_RE.match(msg)
            if g:
                rec.update(kind="game", app=g.group(1), reason=g.group(2) or "")
            elif RESUME_RE.match(msg):
                rec.update(kind="resume", app=RESUME_RE.match(msg).group(1))
            elif LEARN_RE.match(msg):
                rec.update(kind="learned", word=LEARN_RE.match(msg).group(1))
            elif TOGGLE_RE.match(msg):
                t2 = TOGGLE_RE.match(msg)
                rec.update(kind="toggle", scope=t2.group(1), from_layout=t2.group(2),
                           to_layout=t2.group(3), before=t2.group(4), after=t2.group(5),
                           backspaces=int(t2.group(6)), lead=t2.group(7) or "")
            elif NOOP_RE.match(msg):
                n = NOOP_RE.match(msg)
                rec.update(kind="noop", scope=(n.group(1) or "buffer"), reason=(n.group(2) or "").strip())
            elif START_RE.match(msg):
                s = START_RE.match(msg)
                rec.update(kind="start", argv=s.group(1), mode=s.group(2))
            elif EXIT_RE.match(msg):
                rec.update(kind="exit")
        ev.append(rec)
    # attach an application to gesture events: use the app of the most recent
    # decision (the gesture always happens while typing in that application)
    last_app, last_t = None, None
    for e in ev:
        if e["kind"] == "decision":
            last_app, last_t = e["app"], e["t"]
        elif e["kind"] in ("toggle", "noop", "learned"):
            if last_app is not None and last_t is not None and (e["t"] - last_t).total_seconds() <= 300:
                e["app"] = last_app
            else:
                e["app"] = "?"
    return ev


def read_current_config(log_path):
    """The live config.json next to the log, so the report can say what is stored NOW
    (the log only shows history, e.g. words learned long ago and already cleared)."""
    cfg_path = os.path.join(os.path.dirname(log_path) or ".", "config.json")
    if not os.path.exists(cfg_path):
        return None
    try:
        import json
        with open(cfg_path, encoding="utf-8") as f:
            return json.load(f)
    except Exception:
        return None


def report(ev, path):
    out = []
    w = out.append
    decisions = [e for e in ev if e["kind"] == "decision"]
    convs = [e for e in decisions if "converted" in e and e["mode"] == "active" and e["action"].startswith("convert")]
    keeps = [e for e in decisions if e["action"].startswith("keep")]
    would = [e for e in decisions if e["action"].startswith("would-convert")]
    toggles = [e for e in ev if e["kind"] == "toggle"]
    noops = [e for e in ev if e["kind"] == "noop"]
    games = [e for e in ev if e["kind"] == "game"]
    learned = [e for e in ev if e["kind"] == "learned"]
    starts = [e for e in ev if e["kind"] == "start"]

    w("=" * 78)
    w("KeyFlow log report")
    w("=" * 78)
    w("log:      " + path)
    if ev:
        w("period:   " + ev[0]["ts"] + "  ..  " + ev[-1]["ts"])
    w("lines:    %d parsed events, %d decisions, %d toggles, %d learn events" % (
        len(ev), len(decisions), len(toggles), len(learned)))
    modes = Counter(e["mode"] for e in decisions)
    w("sessions: %d starts; decisions by mode: %s" % (
        len(starts), ", ".join("%s=%d" % (k, v) for k, v in modes.items())))
    w("")
    w("decisions: active-convert=%d  keep=%d  monitor-would-convert=%d" % (
        len(convs), len(keeps), len(would)))
    if ev:
        last_ts = max(x["t"] for x in ev)
        week_from = last_ts - timedelta(days=7)
        week_conv = sum(1 for x in convs if x["t"] >= week_from)
        week_keep = sum(1 for x in keeps if x["t"] >= week_from)
        week_tog = sum(1 for x in toggles if x["t"] >= week_from)
        w("last 7 days: convert=%d  keep=%d  toggles=%d" % (week_conv, week_keep, week_tog))

    # ---- per application -------------------------------------------------
    w("")
    w("-" * 78)
    w("1. Applications (where the decisions happened)")
    w("-" * 78)
    by_app = defaultdict(lambda: {"convert": 0, "keep": 0, "toggle": 0, "game": 0})
    for e in convs:
        by_app[e["app"]]["convert"] += 1
    for e in keeps:
        by_app[e["app"]]["keep"] += 1
    for e in toggles:
        by_app[e.get("app") or "?"]["toggle"] += 1
    for e in games:
        by_app[e["app"]]["game"] += 1
    w("%-32s %8s %8s %8s %8s" % ("application", "convert", "keep", "toggle", "game-susp"))
    for app, c in sorted(by_app.items(), key=lambda kv: -(kv[1]["convert"] + kv[1]["keep"])):
        w("%-32s %8d %8d %8d %8d" % (app[:32], c["convert"], c["keep"], c["toggle"], c["game"]))

    # ---- top converted words --------------------------------------------
    w("")
    w("-" * 78)
    w("2. Most converted words (typed -> converted)")
    w("-" * 78)
    pairs = Counter((e["typed"], e.get("converted", ""), e["app"]) for e in convs)
    for (typed, conv, app), n in pairs.most_common(25):
        w("%4d  %-22s -> %-22s  in %s" % (n, typed, conv, app))

    # ---- undone conversions (false positives) ---------------------------
    w("")
    w("-" * 78)
    w("3. Conversions that were undone by the double-Shift gesture")
    w("     (these are the strongest candidates for the user dictionary)")
    w("-" * 78)
    last_conv = {}
    undone = []
    for e in sorted(ev, key=lambda x: x["t"]):
        if e["kind"] == "decision" and e.get("converted") and e["action"].startswith("convert"):
            last_conv[(e["app"], e.get("converted"))] = e
        elif e["kind"] == "toggle" and e["scope"] == "segment":
            for (app, conv), c in list(last_conv.items()):
                if e["before"] == conv and (e["t"] - c["t"]).total_seconds() <= 10:
                    undone.append((c["typed"], c["converted"], app, e["ts"]))
                    del last_conv[(app, conv)]
                    break
    if undone:
        for typed, conv, app, ts in undone[-40:]:
            w("%s  %-20s -> %-20s in %s" % (ts, typed, conv, app))
        w("")
        w("suggested userWords (words that were wrongly converted):")
        w("  [" + ", ".join('"%s"' % k for k in sorted({u[0] for u in undone})) + "]")
    else:
        w("none recorded (nobody cancelled an automatic conversion)")

    # ---- repeated conversions of the same word --------------------------
    w("")
    w("-" * 78)
    w("4. Words converted again and again (>= 3 times)")
    w("-" * 78)
    typed_counts = Counter(e["typed"] for e in convs)
    repeated = [(t, n) for t, n in typed_counts.most_common() if n >= 3 and len(t) <= 12]
    if repeated:
        for t, n in repeated[:20]:
            w("%4d  %s" % (n, t))
        w("")
        w("if these are legitimately mistyped every time, ignore; if they are names/brands,")
        w("add them to the user dictionary instead.")
    else:
        w("none")

    # ---- possible misses (kept although the other layout looked better) --
    w("")
    w("-" * 78)
    w("5. Possible misses: kept, but the other layout scored better (near threshold)")
    w("-" * 78)
    misses = [e for e in keeps if e["letters"] >= 3 and e["diff"] <= -1.5]
    mcount = Counter((e["typed"], e["app"]) for e in misses)
    if mcount:
        for (typed, app), n in mcount.most_common(20):
            w("%4d  %-22s in %s" % (n, typed, app))
        w("")
        w("negative diff means the other layout looked more likely; the threshold stopped it.")
        w("lower the threshold for that length bucket only if these really are mistypes.")
    else:
        w("none")

    # ---- gesture noise ---------------------------------------------------
    w("")
    w("-" * 78)
    w("6. Double-Shift gesture: toggles and no-ops")
    w("-" * 78)
    w("toggles: %d (buffer=%d, segment=%d)" % (
        len(toggles), sum(1 for e in toggles if e["scope"] == "buffer"),
        sum(1 for e in toggles if e["scope"] == "segment")))
    if noops:
        reasons = Counter(e["reason"][:60] for e in noops)
        w("no-ops: %d" % len(noops))
        for r, n in reasons.most_common(8):
            w("%4d  %s" % (n, r))

    # ---- game auto-detection ---------------------------------------------
    w("")
    w("-" * 78)
    w("7. Game auto-detection (the hook is fully unloaded while a game is in focus)")
    w("-" * 78)
    if games:
        per_app = Counter(e["app"] for e in games)
        per_reason = Counter(e["reason"][:70] for e in games)
        # recent window: the last 7 days of the log (old entries may describe a bug
        # that has already been fixed, e.g. a process added to the whitelist since then)
        last_ts = max(e["t"] for e in ev)
        recent_from = last_ts - timedelta(days=7)
        recent_games = [e for e in games if e["t"] >= recent_from]
        recent_app = Counter(e["app"] for e in recent_games)
        for app, n in per_app.most_common(10):
            w("%4d  %s   (за 7 дней: %d)" % (n, app, recent_app.get(app, 0)))
        w("")
        for r, n in per_reason.most_common(6):
            w("%4d  reason: %s" % (n, r))
        w("")
        known_games = ("cod.exe", "cod25-cod.exe", "sp26-cod.exe", "steam.exe", "steamwebhelper.exe")
        suspicious = [(a, n) for a, n in recent_app.items()
                      if n >= 3 and a.lower() not in known_games]
        if suspicious:
            w("ATTENTION: in the LAST 7 DAYS these applications were treated as games repeatedly.")
            w("If you typed in them while KeyFlow stayed suspended, it is a false positive:")
            for a, n in suspicious:
                w("  %s (%d times)" % (a, n))
            w("Fix: add the process name to browserWhitelist in config.json")
            w("     (that list excludes a process from the fullscreen heuristic),")
            w("     or set gameFullscreenHeuristic=false.")
        else:
            w("no suspicious repeated detections")
    else:
        w("none")

    # ---- learning ---------------------------------------------------------
    w("")
    w("-" * 78)
    w("8. Learned words (auto-added to the dictionary after an undo)")
    w("-" * 78)
    if learned:
        for e in learned[-30:]:
            w("%s  %s" % (e["ts"], e["word"]))
        w("")
        w("(history from the log; the list below may already be cleared in the config)")
    cfg = read_current_config(path)
    if cfg is not None:
        uw = cfg.get("userWords") or []
        lw = cfg.get("learnedWords") or []
        subs = cfg.get("substitutions") or []
        w("")
        w("current config: userWords=%d  learnedWords=%d  substitutions=%d  schema=v%s"
          % (len(uw), len(lw), len(subs), cfg.get("version", "?")))
        if lw:
            short_now = [str(x) for x in lw if len(str(x)) <= 3]
            if short_now:
                w("SUSPICIOUS current learned words (<= 3 letters): " + ", ".join(sorted(short_now)))
                w("Review in Settings -> User dictionary -> Clear learned words.")
        else:
            w("learnedWords is empty - nothing to clean")
    else:
        w("none")

    # ---- hook health ------------------------------------------------------
    w("")
    w("-" * 78)
    w("9. Hook lifecycle")
    w("-" * 78)
    inst = sum(1 for e in ev if "hook installed" in e["msg"])
    uns = sum(1 for e in ev if e["msg"].startswith("hook uninstalled"))
    susp = sum(1 for e in ev if e["kind"] == "game")
    w("installed=%d  uninstalled=%d  suspended-for-games=%d  resumed=%d" % (
        inst, uns, susp, sum(1 for e in ev if e["kind"] == "resume")))
    if susp > 50:
        w("NOTE: the hook was suspended for games %d times; see section 7." % susp)

    # ---- errors / warnings ------------------------------------------------
    w("")
    w("-" * 78)
    w("10. Errors and warnings in the log")
    w("-" * 78)
    errs = [e for e in ev if "ERROR" in e["msg"].upper() or "WARN" in e["msg"].upper()]
    if errs:
        w("count: %d (last %d shown)" % (len(errs), min(10, len(errs))))
        for e in errs[-10:]:
            w("%s  %s" % (e["ts"], e["msg"][:150]))
    else:
        w("none - the log contains no ERROR/WARN lines")

    return "\n".join(out)


def main(argv):
    default = os.path.join(os.environ.get("APPDATA", ""), "KeyFlow", "keyflow.log")
    path = None
    out = None
    i = 1
    while i < len(argv):
        a = argv[i]
        if a == "--out" and i + 1 < len(argv):
            out = argv[i + 1]
            i += 2
            continue
        path = a
        i += 1
    path = path or default
    if not os.path.exists(path):
        print("log not found: " + path)
        return 2
    if not out:
        out = os.path.join(os.path.dirname(path) or ".", "analysis-report.txt")
    ev = parse(path)
    text = report(ev, path)
    print(text)
    if out:
        d = os.path.dirname(out)
        if d and not os.path.isdir(d):
            os.makedirs(d)
        open(out, "w", encoding="utf-8").write(text + "\n")
        print("\nreport written to " + out)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
