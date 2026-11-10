#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
gen_corpus.py -- generate the labeled test corpora used by KeyFlow --selftest / --tune.

Sources: the same public FrequencyWords 50k lists as train.py (cached next to it),
plus curated name / mixed / numeric-punctuation / ambiguous cases.
Everything is deterministic (fixed seed); the dev and selftest corpora use
disjoint frequency-rank windows so thresholds are not tuned on test words.

TSV columns (UTF-8 with BOM, tab separated):
  id  category  layout  typed  label(convert|keep)  expected  note
"""
import os, random, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import layoutmap as L

HERE = os.path.dirname(os.path.abspath(__file__))
CACHE = os.path.join(HERE, "cache")
OUT = os.path.abspath(os.path.join(HERE, "..", "..", "prototype", "testdata"))
rnd = random.Random(20260404)

RU_NAMES = ["Александр", "Дмитрий", "Сергей", "Владимир", "Екатерина", "Москва",
            "Россия", "Новосибирск", "Калининград", "Тольятти", "Челябинск",
            "Женщина", "Мужчина", "Здравствуйте", "Пожалуйста", "Спасибо",
            "Интернет", "Компьютер", "Программа", "Клавиатура"]
EN_NAMES = ["Alexander", "Dmitry", "Sergey", "Vladimir", "Ekaterina", "Moscow",
            "Windows", "Microsoft", "Google", "Friday", "January", "Kazakhstan",
            "Qwerty", "Keyboard", "WhatsApp", "iPhone", "YouTube", "Telegram"]
MIXED_BASE_RU = ["тест", "дом", "файл", "слово", "код", "версия", "проверка"]
MIXED_BASE_EN = ["test", "home", "file", "word", "code", "version", "check"]
NUM_PUNCT = ["192.168.0.1", "3.14", "1+2=3", "100%", "C++", "e-mail", "a_b-c",
             "+7-900-123-45-67", "2*3", "x/y", "http://x", "(test)", "0.5"]


def load(path, alpha, minlen=4):
    words = []
    with open(path, encoding="utf-8", errors="replace") as f:
        for line in f:
            p = line.split()
            if len(p) != 2:
                continue
            w = p[0].lower()
            try:
                c = int(p[1])
            except ValueError:
                continue
            if len(w) >= minlen and all(ch in alpha for ch in w):
                words.append((w, c))
    return words


def load_rank(path, alpha, lo, hi):
    ws = load(path, alpha)
    seen, out = set(), []
    for w, c in ws[lo:hi]:
        if w not in seen:
            seen.add(w)
            out.append(w)
    return out


def take(pool, n, used):
    out = []
    for w in pool:
        if len(out) >= n:
            break
        if w in used:
            continue
        used.add(w)
        out.append(w)
    if len(out) < n:
        raise SystemExit("pool exhausted: need %d got %d" % (n, len(out)))
    return out


def row(i, cat, layout, typed, label, expected, note=""):
    return [str(i), cat, layout, typed, label, expected, note]


def build(kind, ru_lo, ru_hi, en_lo, en_hi):
    """Build one corpus. kind = 'dev' or 'selftest'."""
    ru = load_rank(os.path.join(CACHE, "ru_50k.txt"), L.LETTERS["ru"], ru_lo, ru_hi)
    en = load_rank(os.path.join(CACHE, "en_50k.txt"), L.LETTERS["en"], en_lo, en_hi)
    use_ru, use_en = set(), set()
    n = 40 if kind == "selftest" else 60
    rows = []

    # ---- ordinary valid words (keep) / mistyped words (convert) ----
    for w in take(ru, n, use_ru):
        rows.append(row(0, "ru_valid", "ru", w, "keep", w))
        rows.append(row(0, "ru_mistyped", "en", L.convert(w, "ru", "en"), "convert", w))
    for w in take(en, n, use_en):
        rows.append(row(0, "en_valid", "en", w, "keep", w))
        rows.append(row(0, "en_mistyped", "ru", L.convert(w, "en", "ru"), "convert", w))

    # ---- short (2-3 letters) words ----
    short_ru = [w for w, c in load(os.path.join(CACHE, "ru_50k.txt"), L.LETTERS["ru"], 2)
                if len(w) <= 3][:4000]
    short_en = [w for w, c in load(os.path.join(CACHE, "en_50k.txt"), L.LETTERS["en"], 2)
                if len(w) <= 3][:4000]
    rnd.shuffle(short_ru)
    rnd.shuffle(short_en)
    s_ru, s_en = set(), set()
    m = 12 if kind == "selftest" else 16
    for w in take(short_ru, m, s_ru):
        rows.append(row(0, "short_ru_valid", "ru", w, "keep", w))
        rows.append(row(0, "short_ru_mistyped", "en", L.convert(w, "ru", "en"), "convert", w))
    for w in take(short_en, m, s_en):
        rows.append(row(0, "short_en_valid", "en", w, "keep", w))
        rows.append(row(0, "short_en_mistyped", "ru", L.convert(w, "en", "ru"), "convert", w))

    # ---- names (held out of the word lists, mostly OOV) ----
    names = RU_NAMES if kind == "dev" else RU_NAMES[::-1]
    for w in names[:10]:
        rows.append(row(0, "name_ru_mistyped", "en", L.convert(w, "ru", "en"), "convert", w))
    for w in names[10:20]:
        rows.append(row(0, "name_ru_valid", "ru", w, "keep", w))
    enames = EN_NAMES if kind == "dev" else EN_NAMES[::-1]
    for w in enames[:8]:
        rows.append(row(0, "name_en_mistyped", "ru", L.convert(w, "en", "ru"), "convert", w))
    for w in enames[8:]:
        rows.append(row(0, "name_en_valid", "en", w, "keep", w))

    # ---- mixed alphanumeric ----
    for base in (MIXED_BASE_RU if kind == "dev" else MIXED_BASE_RU[::-1]):
        suf = rnd.choice(["123", "42", "2024", "7"])
        rows.append(row(0, "mixed_ru_mistyped", "en",
                        L.convert(base, "ru", "en") + suf, "convert", base + suf))
    for base in (MIXED_BASE_EN if kind == "dev" else MIXED_BASE_EN[::-1]):
        suf = rnd.choice(["123", "42", "2024", "7"])
        rows.append(row(0, "mixed_en_mistyped", "ru",
                        L.convert(base, "en", "ru") + suf, "convert", base + suf))

    # ---- numbers / punctuation: must never be "corrected" ----
    for s in NUM_PUNCT:
        rows.append(row(0, "numeric_punct", rnd.choice(["ru", "en"]), s, "keep", s))

    # ---- ambiguous: typed text is a real word in the active layout ----
    ru_words = [w for w, c in load(os.path.join(CACHE, "ru_50k.txt"), L.LETTERS["ru"])]
    en_set = set(w for w, c in load(os.path.join(CACHE, "en_50k.txt"), L.LETTERS["en"]))
    ru_set = set(ru_words)
    amb = []
    for w in ru_words:
        if len(w) >= 4 and L.convert(w, "ru", "en") in en_set:
            amb.append(("ru", w, L.convert(w, "ru", "en")))
    rnd.shuffle(amb)
    for lay, w, other in amb[: (10 if kind == "selftest" else 14)]:
        rows.append(row(0, "ambiguous_%s_keep" % lay, lay, w, "keep", w,
                        "other layout spelling exists: " + other))
    en_words = [w for w, c in load(os.path.join(CACHE, "en_50k.txt"), L.LETTERS["en"])]
    amb2 = []
    for w in en_words:
        if len(w) >= 4 and L.convert(w, "en", "ru") in ru_set:
            amb2.append(("en", w, L.convert(w, "en", "ru")))
    rnd.shuffle(amb2)
    for lay, w, other in amb2[: (10 if kind == "selftest" else 14)]:
        rows.append(row(0, "ambiguous_%s_keep" % lay, lay, w, "keep", w,
                        "other layout spelling exists: " + other))

    rnd.shuffle(rows)
    for i, r in enumerate(rows):
        r[0] = str(i + 1)
    return rows


def layout_pairs():
    pairs = []
    for e, r in L._PAIRS:
        pairs.append((e, r, "physical key"))
    # multi-character fixtures are derived from the single-character table,
    # so this file is an oracle only for the physical-key pairs above.
    samples = [
        ("ghbdtn", "word"),
        ("Ghbdtn", "word, capitalised"),
        ("rjvfylf", "word"),
        ("ghbdtn? vbh", "punctuation via shift+/"),
        ("vbh", "word"),
        ("z yt pyf.", "sentence fragment"),
        ("Fktrcfylh", "name"),
        ("qwerty", "keyboard row"),
        ("[email protected]", "shifted @ becomes a quote"),
        ("{}|<>", "shifted brackets and slash"),
        ("~@#$^&", "shifted digit row"),
        ("1234567890", "identity digits"),
    ]
    for en, note in samples:
        pairs.append((en, L.convert(en, "en", "ru"), note))
    return pairs


def main():
    os.makedirs(OUT, exist_ok=True)
    for kind, args in (("dev", (1500, 9000, 1500, 9000)),
                       ("selftest", (12000, 48000, 12000, 46000))):
        rows = build(kind, *args)
        p = os.path.join(OUT, "corpus_%s.tsv" % kind)
        with open(p, "w", encoding="utf-8-sig", newline="\r\n") as f:
            f.write("id\tcategory\tlayout\ttyped\tlabel\texpected\tnote\n")
            for r in rows:
                f.write("\t".join(r) + "\n")
        cats = {}
        for r in rows:
            cats[r[2]] = cats.get(r[2], 0) + 1
        print("%s: %d cases -> %s (layouts %s)" % (kind, len(rows), p, cats))
    p = os.path.join(OUT, "layout_pairs.tsv")
    with open(p, "w", encoding="utf-8-sig", newline="\r\n") as f:
        f.write("en\tru\tnote\n")
        for e, r, note in layout_pairs():
            f.write("%s\t%s\t%s\n" % (e, r, note))
    print("layout pairs -> %s" % p)


if __name__ == "__main__":
    main()
