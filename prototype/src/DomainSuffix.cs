// DomainSuffix.cs -- v0.14: after a dot the token is a domain suffix (TLD), not a word.
//
// The reported bug: typing "reg.ru" in the EN layout made the detector convert "ru"
// (diff -0.57: "ru" is OOV in EN, "\u043a\u0433" is a common RU word) into "\u043a\u0433".
// After a dot the token is a TLD: a two-letter ccTLD in any case (ru, su, by, ...)
// or one of the well-known generic TLDs is KEPT as typed; if the other layout's spelling
// is a TLD (typing the physical keys r-u in the RU layout gives "\u043a\u0433") it is CONVERTED.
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

        /// <summary>True when the lower-case token is a domain suffix: any two-letter ccTLD
        /// (ru, su, by, uk, ...), the Cyrillic \u0440\u0444, or a well-known generic TLD.</summary>
        public static bool IsTld(string token)
        {
            if (string.IsNullOrEmpty(token)) return false;
            string t = token.ToLowerInvariant();
            if (t == "\u0440\u0444") return true;
            if (t.Length == 2)
            {
                return (t[0] >= 'a' && t[0] <= 'z') && (t[1] >= 'a' && t[1] <= 'z');
            }
            return Generic.Contains(t);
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
