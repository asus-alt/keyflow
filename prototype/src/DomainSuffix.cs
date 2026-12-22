// DomainSuffix.cs -- v0.14: after a dot the token is a domain suffix (TLD), not a word.
//
// The reported bug: typing "reg.ru" in the EN layout made the detector convert "ru"
// (diff -0.57: "ru" is OOV in EN, "\u043a\u0433" is a common RU word) into "\u043a\u0433".
// After a dot the token is a TLD: a real ccTLD (ru, su, by, ... -- the CC list below is
// every two-letter TLD from the IANA root zone) or a well-known generic TLD is KEPT as typed;
// if the other layout's spelling is a TLD (typing the physical keys r-u in the RU layout
// gives "\u043a\u0433") it is CONVERTED -- but only when the word before the dot is a
// Latin host label (v0.15): "\u0434\u0430.\u043d\u0435" typed in RU must never become "\u0434\u0430.yt".
// Pure and unit-testable: no Win32, no I/O.
using System;
using System.Collections.Generic;

namespace KeyFlow
{
    public static class DomainSuffix
    {
        private static readonly HashSet<string> Generic = new HashSet<string>(StringComparer.Ordinal)
        {
            "com", "net", "org", "info", "biz", "pro", "io", "me", "tv", "cc", "co",
            "dev", "app", "site", "online", "shop", "xyz", "top", "club", "mobi", "travel",
            "name", "blog", "cloud", "tech", "store", "media", "news", "life", "fun", "link",
            "click", "space", "website", "email", "drive", "expert", "guru", "world", "today",
            "center", "agency", "company", "group", "solutions", "services", "digital", "studio",
            "design", "games", "game", "video", "photo", "pictures", "network", "systems",
            "software", "tools", "work", "live", "page", "one", "vip", "win", "bet", "lol",
            "mom", "dad", "ink", "pub", "bar", "cafe", "house", "land", "garden", "farm",
            "city", "town", "plus", "best", "cool", "wow", "academy", "auto", "baby", "band",
            "bank", "beer", "bid", "bike", "bingo", "bio", "black", "blue", "boats", "boutique",
            "build", "builders", "business", "cab", "camera", "camp", "capital", "cards", "care",
            "career", "careers", "cash", "casino", "catering", "ceo", "cheap", "church", "claims",
            "cleaning", "clinic", "clothing", "coach", "codes", "coffee", "college", "community",
            "computer", "condos", "construction", "consulting", "contractors", "cooking", "country",
            "coupons", "courses", "credit", "cricket", "cruises", "dance", "date", "dating", "day",
            "deals", "degree", "delivery", "dental", "dentist", "diet", "direct", "directory",
            "discount", "dog", "domains", "download", "earth", "education", "energy", "engineer",
            "engineering", "enterprises", "equipment", "estate", "events", "exchange", "executive",
            "family", "fans", "fashion", "finance", "financial", "fish", "fishing", "fit", "fitness",
            "flights", "florist", "flowers", "football", "forsale", "foundation", "fund", "furniture",
            "fyi", "gallery", "gold", "golf", "graphics", "gratis", "green", "gripe", "guide",
            "guitars", "healthcare", "help", "hockey", "holdings", "holiday", "homes", "horse",
            "hospital", "host", "hosting", "how", "industries", "institute", "insure", "international",
            "investments", "irish", "jobs", "kaufen", "kim", "kitchen", "kiwi", "law", "lawyer",
            "lease", "legal", "limited", "limo", "loan", "loans", "london", "love", "ltd", "luxe",
            "luxury", "management", "market", "marketing", "mba", "memorial", "men", "menu", "miami",
            "mobile", "moda", "money", "mortgage", "moscow", "movie", "museum", "navy", "new",
            "ninja", "nyc", "observer", "old", "orange", "partners", "parts", "party", "pet", "pics",
            "pink", "pizza", "place", "plumbing", "poker", "press", "productions", "properties",
            "property", "protection", "racing", "recipes", "red", "rehab", "rent", "rentals", "repair",
            "report", "republican", "rest", "review", "reviews", "rich", "rocks", "rodeo", "rsvp",
            "run", "sale", "salon", "school", "science", "security", "seller", "senior", "shoes",
            "shopping", "show", "singles", "ski", "soccer", "social", "solar", "spa", "sport", "spot",
            "style", "supplies", "supply", "support", "surf", "surgery", "tax", "taxi", "team",
            "technology", "tennis", "theater", "tickets", "tienda", "tips", "tires", "tours", "trade",
            "training", "tube", "university", "uno", "vacations", "vegas", "ventures", "vet",
            "viajes", "villas", "vin", "vision", "vodka", "vote", "voting", "voyage", "watch",
            "webcam", "wedding", "wiki", "wild", "wine", "works", "wtf", "yoga", "zone"
        };

        // v0.15: every two-letter TLD that actually exists in the IANA root zone
        // (data.iana.org/TLD/tlds-alpha-by-domain.txt, 248 entries at the time of writing).
        // v0.14 treated ANY two Latin letters as a ccTLD, so "\u043a\u043e\u043d\u0435\u0446.\u043e\u043d"
        // (physical keys -> "jy") was converted into the nonsense "\u043a\u043e\u043d\u0435\u0446.jy".
        private const string CcTldList =
            "ac ad ae af ag ai al am ao aq ar as at au aw ax az ba bb bd be bf bg bh bi bj bm bn bo br bs bt bv bw by bz ca cc cd cf cg ch ci ck cl cm cn co cr cu cv cw cx cy cz de dj dk dm do dz ec ee eg er es et eu fi fj fk fm fo fr ga gb gd ge gf gg gh gi gl gm gn gp gq gr gs gt gu gw gy hk hm hn hr ht hu id ie il im in io iq ir is it je jm jo jp ke kg kh ki km kn kp kr kw ky kz la lb lc li lk lr ls lt lu lv ly ma mc md me mg mh mk ml mm mn mo mp mq mr ms mt mu mv mw mx my mz na nc ne nf ng ni nl no np nr nu nz om pa pe pf pg ph pk pl pm pn pr ps pt pw py qa re ro rs ru rw sa sb sc sd se sg sh si sj sk sl sm sn so sr ss st su sv sx sy sz tc td tf tg th tj tk tl tm tn to tr tt tv tw tz ua ug uk us uy uz va vc ve vg vi vn vu wf ws ye yt za zm zw";

        private static readonly HashSet<string> CcTlds = new HashSet<string>(
            CcTldList.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

        /// <summary>True when the lower-case token is a domain suffix: a real two-letter
        /// ccTLD (ru, su, by, uk, ...), the Cyrillic \u0440\u0444, or a well-known generic TLD.</summary>
        public static bool IsTld(string token)
        {
            if (string.IsNullOrEmpty(token)) return false;
            string t = token.ToLowerInvariant();
            if (t == "\u0440\u0444") return true;
            if (t.Length == 2) return CcTlds.Contains(t);
            return Generic.Contains(t) || CcTlds.Contains(t);
        }

        /// <summary>Number of real two-letter ccTLDs known to the rule (diagnostics/tests).</summary>
        public static int CcTldCount { get { return CcTlds.Count; } }

        /// <summary>v0.15: a Latin host label: ASCII letters/digits/hyphen, at least one letter,
        /// no Cyrillic. Used to allow TLD conversion only inside an already-Latin address.</summary>
        public static bool IsLatinHostLabel(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            bool letter = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c >= 'a' && c <= 'z') letter = true;
                else if (c >= 'A' && c <= 'Z') letter = true;
                else if (c >= '0' && c <= '9') { }
                else if (c == '-' || c == '.') { }
                else return false;
            }
            return letter;
        }

        /// <summary>Can the token be a TLD candidate at all (lower-case letters, 2..15 chars)?</summary>
        public static bool LooksLikeSuffix(string token)
        {
            if (string.IsNullOrEmpty(token)) return false;
            if (token.Length < 2 || token.Length > 15) return false;
            for (int i = 0; i < token.Length; i++)
            {
                char c = token[i];
                if (!char.IsLetter(c)) return false;
            }
            return true;
        }
    }
}