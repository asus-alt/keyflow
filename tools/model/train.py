#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
train.py -- build a compact RU/EN character-n-gram + word-frequency model for KeyFlow.

Data source (public, downloaded, cached under tools/model/cache/):
  https://raw.githubusercontent.com/hermitdave/FrequencyWords/master/content/2018/{ru,en,uk}/{lang}_50k.txt
  (FrequencyWords, derived from OpenSubtitles; MIT-licensed repository.)

Model = per-language:
  * dense character 3-gram / 2-gram / 1-gram count tables over alphabet
    (letters + two boundary symbols '^' and '$')
  * a word -> log10 P(word) dictionary (top N words, from frequency counts)

The binary layout is documented in README.md and mirrored by prototype/src/Model.cs.
Written little-endian, no external dependencies.

Usage:
  python train.py --out ../../prototype/model/model.bin \
                  --cache cache --words-top 18000
"""
import argparse, json, os, struct, sys, urllib.request, datetime

LANG_ALPHA = {
    "ru": "\u0430\u0431\u0432\u0433\u0434\u0435\u0451\u0436\u0437\u0438\u0439\u043a\u043b\u043c\u043d\u043e\u043f\u0440\u0441\u0442\u0443\u0444\u0445\u0446\u0447\u0448\u0449\u044a\u044b\u044c\u044d\u044e\u044f",
    "en": "abcdefghijklmnopqrstuvwxyz",
}
LANG_URLS = {
    "ru": "https://raw.githubusercontent.com/hermitdave/FrequencyWords/master/content/2018/ru/ru_50k.txt",
    "en": "https://raw.githubusercontent.com/hermitdave/FrequencyWords/master/content/2018/en/en_50k.txt",
}
BOUNDARY = "^$"
MAGIC = b"KFM1"
VERSION = 1


def log(msg):
    sys.stderr.write(msg + "\n")
    sys.stderr.flush()


def download(url, dst):
    if os.path.exists(dst) and os.path.getsize(dst) > 1000:
        return False
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    log("downloading %s" % url)
    req = urllib.request.Request(url, headers={"User-Agent": "KeyFlow-train/1.0"})
    with urllib.request.urlopen(req, timeout=120) as r, open(dst, "wb") as f:
        f.write(r.read())
    return True


def load_freq(path, alpha):
    """Yield (word_lower, count) keeping only words fully inside the alphabet."""
    seen = set()
    good, bad = 0, 0
    with open(path, "r", encoding="utf-8", errors="replace") as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            parts = line.split()
            if len(parts) != 2:
                continue
            w, c = parts[0].lower(), parts[1]
            try:
                cnt = int(c)
            except ValueError:
                continue
            if cnt <= 0:
                continue
            if not w or any(ch not in alpha for ch in w):
                bad += 1
                continue
            if w in seen:
                continue
            seen.add(w)
            good += 1
            yield w, cnt
    log("  %s: kept %d words, skipped %d" % (os.path.basename(path), good, bad))


def build(alpha, words, words_top):
    """words: iterable of (word, count). Returns dict with dense count tables."""
    n = len(alpha) + len(BOUNDARY)
    full_alpha = BOUNDARY + alpha
    idx = {ch: i for i, ch in enumerate(full_alpha)}
    tri = [0] * (n * n * n)
    bi = [0] * (n * n)
    uni = [0] * n
    dic = {}
    total_word_count = 0
    for w, cnt in words:
        total_word_count += cnt
        dic[w] = cnt
        padded = BOUNDARY[0] + BOUNDARY[0] + w + BOUNDARY[1]
        ids = [idx.get(ch) for ch in padded]
        nlen = len(padded)
        for i in range(2, nlen):
            a = ids[i - 2]
            b = ids[i - 1]
            c = ids[i]
            tri[(a * n + b) * n + c] += cnt
            uni[c] += cnt
        # bigrams need (prev, cur) pairs; same loop but count each pair once
        for i in range(1, nlen):
            a = ids[i - 1]
            c = ids[i]
            bi[a * n + c] += cnt
    total_tokens = sum(uni)
    # word dictionary: top words by count, log10 p
    items = sorted(dic.items(), key=lambda kv: -kv[1])[:words_top]
    wdict = [(w, (cnt / float(total_word_count)) if total_word_count else 0.0) for w, cnt in items]
    return {
        "alpha": full_alpha, "n": n,
        "tri": tri, "bi": bi, "uni": uni,
        "total_tokens": total_tokens,
        "words": wdict,
        "total_word_count": total_word_count,
        "unique_trigrams": sum(1 for x in tri if x),
        "unique_bigrams": sum(1 for x in bi if x),
    }


def write_model(path, langs):
    with open(path, "wb") as f:
        f.write(MAGIC)
        f.write(struct.pack("<BB", VERSION, len(langs)))
        for lang, m in langs:
            a = m["alpha"].encode("utf-8")
            f.write(struct.pack("<B", len(a)))
            f.write(a)
            f.write(lang.encode("ascii"))
            f.write(struct.pack("<I", m["total_tokens"]))
            tri = m["tri"]
            f.write(struct.pack("<I", len(tri)))
            f.write(struct.pack("<%dI" % len(tri), *tri))
            bi = m["bi"]
            f.write(struct.pack("<I", len(bi)))
            f.write(struct.pack("<%dI" % len(bi), *bi))
            uni = m["uni"]
            f.write(struct.pack("<I", len(uni)))
            f.write(struct.pack("<%dI" % len(uni), *uni))
            words = m["words"]
            f.write(struct.pack("<I", len(words)))
            for w, p in words:
                b = w.encode("utf-8")
                f.write(struct.pack("<B", len(b)))
                f.write(b)
                f.write(struct.pack("<f", p))
    log("wrote %s (%d bytes)" % (path, os.path.getsize(path)))


def main():
    ap = argparse.ArgumentParser()
    here = os.path.dirname(os.path.abspath(__file__))
    ap.add_argument("--out", default=os.path.join(here, "..", "..", "prototype", "model", "model.bin"))
    ap.add_argument("--cache", default=os.path.join(here, "cache"))
    ap.add_argument("--words-top", type=int, default=18000)
    ap.add_argument("--langs", default="ru,en")
    args = ap.parse_args()

    langs = [x.strip() for x in args.langs.split(",") if x.strip()]
    built = []
    for lang in langs:
        url = LANG_URLS[lang]
        path = os.path.join(args.cache, os.path.basename(url))
        download(url, path)
        log("building %s model ..." % lang)
        words = list(load_freq(path, LANG_ALPHA[lang]))
        m = build(LANG_ALPHA[lang], words, args.words_top)
        log("  n=%d unique tri=%d bi=%d words=%d tokens=%d" % (
            m["n"], m["unique_trigrams"], m["unique_bigrams"], len(m["words"]), m["total_tokens"]))
        built.append((lang, m))

    out = os.path.abspath(args.out)
    os.makedirs(os.path.dirname(out), exist_ok=True)
    write_model(out, built)

    info = {
        "created_utc": datetime.datetime.utcnow().strftime("%Y-%m-%dT%H:%M:%SZ"),
        "generator": "tools/model/train.py",
        "source": "hermitdave/FrequencyWords (content/2018, 50k lists), derived from OpenSubtitles",
        "source_urls": [LANG_URLS[l] for l in langs],
        "words_top": args.words_top,
        "languages": {},
    }
    for lang, m in built:
        info["languages"][lang] = {
            "alphabet": m["alpha"],
            "alphabet_size_with_boundaries": m["n"],
            "unique_trigrams": m["unique_trigrams"],
            "unique_bigrams": m["unique_bigrams"],
            "word_dictionary_entries": len(m["words"]),
            "training_tokens": m["total_tokens"],
            "word_count_sum": m["total_word_count"],
        }
    ip = os.path.splitext(out)[0] + "_info.json"
    with open(ip, "w", encoding="utf-8") as f:
        json.dump(info, f, ensure_ascii=False, indent=2)
    log("wrote %s" % ip)
    print("OK model=%s bytes=%d" % (out, os.path.getsize(out)))


if __name__ == "__main__":
    main()
