#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
eval_proto.py -- reference implementation of the KeyFlow detection formula, used to
validate the approach and tune per-length thresholds before porting to C#.

Formula (mirrored 1:1 by prototype/src/Detector.cs):
  score(text, L) = sum over letter-runs r of log10( lamW * Pword_L(r) + (1-lamW) * Pngram_L(r) )
  where Pngram(r) = prod over characters c of [ L3*c3(a,b,c)/c2(a,b)
                                               + L2*c2(b,c)/c1(b)
                                               + L1*c1(c)/total ]  with '^' padding,
  Pword_L(r) = freq(r)/totalFreq from the 50k word list (0 if OOV).
  diff = score(typed, active) - score(converted, other);
  convert  iff  diff < -threshold[letter_count].
Usage:
  python eval_proto.py --tune     # tune thresholds on corpus_dev.tsv
  python eval_proto.py --eval     # evaluate on corpus_selftest.tsv
"""
import argparse, json, math, os, struct, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import layoutmap as L

L3, L2, L1 = 0.60, 0.30, 0.10
FLOOR = 1e-9


class Model:
    def __init__(self, path):
        with open(path, "rb") as f:
            buf = f.read()
        pos = 0
        magic = buf[pos:pos + 4]; pos += 4
        if magic != b"KFM1":
            raise SystemExit("bad magic")
        ver, nlang = struct.unpack_from("<BB", buf, pos); pos += 2
        if ver != 1:
            raise SystemExit("bad version")
        self.langs = {}
        for _ in range(nlang):
            (alen,) = struct.unpack_from("<B", buf, pos); pos += 1
            alpha = buf[pos:pos + alen].decode("utf-8"); pos += alen
            code = buf[pos:pos + 2].decode("ascii"); pos += 2
            n = len(alpha)
            (total,) = struct.unpack_from("<I", buf, pos); pos += 4
            (tlen,) = struct.unpack_from("<I", buf, pos); pos += 4
            tri = struct.unpack_from("<%dI" % tlen, buf, pos); pos += 4 * tlen
            (blen,) = struct.unpack_from("<I", buf, pos); pos += 4
            bi = struct.unpack_from("<%dI" % blen, buf, pos); pos += 4 * blen
            (ulen,) = struct.unpack_from("<I", buf, pos); pos += 4
            uni = struct.unpack_from("<%dI" % ulen, buf, pos); pos += 4 * ulen
            (wcount,) = struct.unpack_from("<I", buf, pos); pos += 4
            words = {}
            for _ in range(wcount):
                (wl,) = struct.unpack_from("<B", buf, pos); pos += 1
                w = buf[pos:pos + wl].decode("utf-8"); pos += wl
                (p,) = struct.unpack_from("<f", buf, pos); pos += 4
                words[w] = p
            self.langs[code] = dict(alpha=alpha, n=n, tri=tri, bi=bi,
                                               uni=uni, total=total, words=words,
                                               idx={ch: i for i, ch in enumerate(alpha)})
    def lang_for(self, code):
        return self.langs[code]


def ngram_logp(run, m):
    s = "^^" + run + "$"
    n = m["n"]
    idx, tri, bi, uni = m["idx"], m["tri"], m["bi"], m["uni"]
    total_tokens = m["total"]
    total = 0.0
    for i in range(2, len(s)):
        a, b, c = idx[s[i - 2]], idx[s[i - 1]], idx[s[i]]
        c3 = tri[(a * n + b) * n + c]
        c2 = bi[a * n + b]
        c1 = uni[b]
        p = 0.0
        if c2:
            p += L3 * (c3 / float(c2))
        if c1:
            p += L2 * (bi[b * n + c] / float(c1))
        if total_tokens:
            p += L1 * (uni[c] / float(total_tokens))
        if p < FLOOR:
            p = FLOOR
        total += math.log10(p)
    return total


def score_text(text, lang, model, lam_word, mode="blend", oov_penalty=0.0):
    m = model.lang_for(lang)
    runs = L.letter_runs(text, lang)
    total = 0.0
    for r in runs:
        rl = r.lower()
        pl = ngram_logp(rl, m)
        pw = m["words"].get(rl)
        if mode == "backoff":
            if pw is not None and pw > 0:
                total += math.log10(pw)
            else:
                total += pl + oov_penalty
        else:
            p = lam_word * (pw or 0.0) + (1.0 - lam_word) * (10.0 ** pl)
            total += math.log10(p) if p > 0 else -30.0
    return total


def letter_count(text, lang):
    return sum(len(r) for r in L.letter_runs(text, lang))


def diff_for(typed, layout, model, lam_word, mode="blend", oov_penalty=0.0):
    other = L.OTHER[layout]
    other_text = L.convert(typed, layout, other)
    n = letter_count(typed, layout)
    if n == 0 or other_text == typed:
        return 0.0, None, 0
    return (score_text(typed, layout, model, lam_word, mode, oov_penalty)
            - score_text(other_text, other, model, lam_word, mode, oov_penalty)), other_text, n


def bucket(n):
    if n <= 2:
        return 0
    if n <= 3:
        return 1
    if n <= 4:
        return 2
    if n <= 5:
        return 3
    if n <= 6:
        return 4
    return 5


def load_corpus(path):
    rows = []
    with open(path, encoding="utf-8-sig") as f:
        head = f.readline()
        for line in f:
            p = line.rstrip("\r\n").split("\t")
            if len(p) < 6:
                continue
            rows.append(dict(id=p[0], cat=p[1], layout=p[2], typed=p[3],
                             label=p[4], expected=p[5],
                             note=p[6] if len(p) > 6 else ""))
    return rows


def prepare(rows, model, lam_word, mode="blend", oov_penalty=0.0):
    out = []
    for r in rows:
        if r["layout"] not in ("en", "ru"):
            continue
        d, other, n = diff_for(r["typed"], r["layout"], model, lam_word, mode, oov_penalty)
        r = dict(r)
        r["diff"] = d
        r["other"] = other
        r["n"] = n
        r["want"] = 1 if r["label"] == "convert" else 0
        out.append(r)
    return out


def evaluate(rows, thr, minlen, verbose=False):
    tp = fp = fn = tn = 0
    fails = []
    bycat = {}
    for r in rows:
        if r["n"] == 0 or r["other"] is None or r["other"] == r["typed"]:
            got = 0
        elif r["n"] < minlen:
            got = 0
        else:
            got = 1 if r["diff"] < -thr[bucket(r["n"])] else 0
        ok = got == r["want"]
        if r["want"] and got:
            tp += 1
        elif r["want"] and not got:
            fn += 1
        elif not r["want"] and got:
            fp += 1
        else:
            tn += 1
        c = bycat.setdefault(r["cat"], [0, 0])
        c[0] += 1
        c[1] += 1 if ok else 0
        if not ok:
            fails.append((r, got))
    total = tp + fp + fn + tn
    acc = (tp + tn) / float(total) if total else 0
    prec = tp / float(tp + fp) if tp + fp else 0
    rec = tp / float(tp + fn) if tp + fn else 0
    f1 = 2 * prec * rec / (prec + rec) if prec + rec else 0
    return dict(total=total, tp=tp, fp=fp, fn=fn, tn=tn, acc=acc, prec=prec, rec=rec,
                f1=f1, fails=fails, bycat=bycat)


def tune(rows, minlen):
    lo, hi, step = 0.0, 4.0, 0.02
    best = [0.0] * 6
    for b in range(6):
        cand = [r for r in rows if r["n"] >= minlen and bucket(r["n"]) == b
                and r["other"] is not None and r["other"] != r["typed"]]
        if not cand:
            continue
        best_score, best_t = -1, 0.0
        t = lo
        while t <= hi + 1e-9:
            ok = 0
            for r in cand:
                got = 1 if r["diff"] < -t else 0
                ok += 1 if got == r["want"] else 0
            if ok > best_score:
                best_score, best_t = ok, t
            t += step
        best[b] = round(best_t, 2)
    return best


def main():
    ap = argparse.ArgumentParser()
    here = os.path.dirname(os.path.abspath(__file__))
    ap.add_argument("--model", default=os.path.join(here, "..", "..", "prototype", "model", "model.bin"))
    ap.add_argument("--dev", default=os.path.join(here, "..", "..", "prototype", "testdata", "corpus_dev.tsv"))
    ap.add_argument("--test", default=os.path.join(here, "..", "..", "prototype", "testdata", "corpus_selftest.tsv"))
    ap.add_argument("--tune", action="store_true")
    ap.add_argument("--eval", action="store_true")
    ap.add_argument("--minlen", type=int, default=4)
    ap.add_argument("--lam-word", type=float, default=0.5)
    ap.add_argument("--mode", default="blend", choices=["blend", "backoff"])
    ap.add_argument("--oov-penalty", type=float, default=0.0)
    ap.add_argument("--grid", action="store_true")
    ap.add_argument("--verbose", action="store_true")
    args = ap.parse_args()

    model = Model(args.model)
    dev = load_corpus(args.dev)
    test = load_corpus(args.test)

    if args.grid:
        combos = [("blend", 0.0), ("blend", 0.5), ("blend", 0.8), ("blend", 1.0)]
        combos += [("backoff", p) for p in (0.0, -1.0, -2.0, -3.0, -4.0, -6.0)]
        for mode, pen in combos:
            lam = 0.5 if mode == "blend" else 1.0
            d = prepare(dev, model, lam, mode, pen)
            thr = tune(d, args.minlen)
            t = prepare(test, model, lam, mode, pen)
            m = evaluate(t, thr, args.minlen)
            print("mode=%-7s lam=%.1f pen=%+.0f thr=%s test: acc=%.3f prec=%.3f rec=%.3f f1=%.3f (tp=%d fp=%d fn=%d tn=%d)"
                  % (mode, lam, pen, thr, m["acc"], m["prec"], m["rec"], m["f1"],
                     m["tp"], m["fp"], m["fn"], m["tn"]))
        return

    d = prepare(dev, model, args.lam_word, args.mode, args.oov_penalty)
    if args.tune:
        thr = tune(d, args.minlen)
        md = evaluate(d, thr, args.minlen)
        print("TUNED thresholds (minlen=%d, lamW=%.2f): %s" % (args.minlen, args.lam_word, thr))
        print("dev: acc=%.3f prec=%.3f rec=%.3f f1=%.3f" % (md["acc"], md["prec"], md["rec"], md["f1"]))
        print(json.dumps(thr))
    if args.eval:
        t = prepare(test, model, args.lam_word, args.mode, args.oov_penalty)
        thr = tune(d, args.minlen)
        m = evaluate(t, thr, args.minlen)
        print(json.dumps({"thresholds": thr, "metrics": {k: v for k, v in m.items() if k not in ("fails", "bycat")}}, ensure_ascii=False))
        print("test: acc=%.4f prec=%.4f rec=%.4f f1=%.4f  tp=%d fp=%d fn=%d tn=%d" %
              (m["acc"], m["prec"], m["rec"], m["f1"], m["tp"], m["fp"], m["fn"], m["tn"]))
        for cat in sorted(m["bycat"]):
            n, ok = m["bycat"][cat]
            print("  %-22s %3d/%3d = %.1f%%" % (cat, ok, n, 100.0 * ok / n))
        if args.verbose:
            for r, got in m["fails"]:
                print("  FAIL %-22s layout=%s typed=%r want=%s got=%s diff=%.2f n=%d -> %r" %
                      (r["cat"], r["layout"], r["typed"], r["label"], "convert" if got else "keep",
                       r["diff"], r["n"], r["other"]))


if __name__ == "__main__":
    main()
