// LangModel.cs -- loads the compact binary language model produced by
// tools/model/train.py and implements the character n-gram / word scoring.
//
// File format (little endian, optionally gzip-compressed):
//   "KFM1", u8 version=1, u8 languageCount
//   per language:
//     u8 alphabetByteLength, alphabet UTF-8 (first two characters are '^' and '$')
//     char[2] languageCode  ("en"/"ru"/"uk")
//     u32 totalTokens
//     u32 triCount,  u32 triCount x u32   (dense, index = (a*N+b)*N+c)
//     u32 biCount,   u32 biCount x u32    (index = a*N+b)
//     u32 uniCount,  u32 uniCount x u32
//     u32 wordCount, wordCount x (u8 utf8Length, bytes, f32 log10(P(word)))
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace KeyFlow
{
    public sealed class LangModel
    {
        public string Code;                 // "en" / "ru" / "uk"
        public string Alphabet;             // includes the two boundary markers
        public int N;                       // alphabet.Length
        public uint[] Tri;
        public uint[] Bi;
        public uint[] Uni;
        public uint TotalTokens;
        public Dictionary<string, double> WordLog10;
        public Dictionary<char, int> Index;

        // interpolation weights for the character n-gram model
        public const double L3 = 0.60;
        public const double L2 = 0.30;
        public const double L1 = 0.10;
        public const double Floor = 1e-9;

        public double ScoreRun(string run, bool useDictionary, double oovPenalty)
        {
            string lower = run.ToLowerInvariant();
            if (useDictionary && WordLog10 != null)
            {
                double wordLog;
                if (WordLog10.TryGetValue(lower, out wordLog)) return wordLog;
                // v0.15: Detector.IsKnownWord folds U+0451 (yo) to U+0435 (ye) because the
                // 30k frequency lists often store only the plain spelling. ScoreRun did not,
                // so such words were treated as OOV here and got the oovPenalty on top of
                // their n-gram score. Use the same folded lookup as the dictionary path.
                if (lower.IndexOf('\u0451') >= 0)
                {
                    string folded = lower.Replace('\u0451', '\u0435');
                    if (WordLog10.TryGetValue(folded, out wordLog)) return wordLog;
                }
            }
            return NgramLog10(lower) + oovPenalty;
        }

        public double NgramLog10(string runLower)
        {
            string s = "^^" + runLower + "$";
            double total = 0.0;
            for (int i = 2; i < s.Length; i++)
            {
                int a, b, c;
                if (!Index.TryGetValue(s[i - 2], out a)) continue;
                if (!Index.TryGetValue(s[i - 1], out b)) continue;
                if (!Index.TryGetValue(s[i], out c)) continue;
                uint c3 = Tri[(a * N + b) * N + c];
                uint c2 = Bi[a * N + b];
                uint c1 = Uni[b];
                double p = 0.0;
                if (c2 > 0) p += L3 * ((double)c3 / (double)c2);
                if (c1 > 0) p += L2 * ((double)Bi[b * N + c] / (double)c1);
                if (TotalTokens > 0) p += L1 * ((double)Uni[c] / (double)TotalTokens);
                if (p < Floor) p = Floor;
                total += Math.Log10(p);
            }
            return total;
        }
    }

    public sealed class ModelSet
    {
        public LangModel En;
        public LangModel Ru;
        public LangModel Uk;
        public string Path;
        public long FileBytes;

        public LangModel Get(string code)
        {
            if (code == LayoutMap.En) return En;
            if (code == LayoutMap.Ru) return Ru;
            if (code == LayoutMap.Uk) return Uk;
            return null;
        }

        /// <summary>Load model.bin.gz (preferred) or model.bin (fallback).</summary>
        public static ModelSet Load(string path)
        {
            string actual = path;
            bool gz = false;
            // prefer the gzip-compressed artifact (compact model), fall back to plain
            if (!actual.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) && File.Exists(path + ".gz"))
            {
                actual = path + ".gz";
                gz = true;
            }
            else if (File.Exists(actual))
            {
                gz = actual.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
            }
            if (!File.Exists(actual))
                throw new FileNotFoundException("language model not found: " + path + " (or .gz). Run tools/model/train.py");

            byte[] data;
            if (gz)
            {
                using (FileStream fs = File.OpenRead(actual))
                using (GZipStream zip = new GZipStream(fs, CompressionMode.Decompress))
                using (MemoryStream ms = new MemoryStream())
                {
                    byte[] buf = new byte[65536];
                    int n;
                    while ((n = zip.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
                    data = ms.ToArray();
                }
            }
            else
            {
                data = File.ReadAllBytes(actual);
            }

            ModelSet set = new ModelSet();
            set.Path = actual;
            set.FileBytes = new FileInfo(actual).Length;
            using (MemoryStream ms = new MemoryStream(data, false))
            using (BinaryReader br = new BinaryReader(ms, Encoding.UTF8))
            {
                string magic = Encoding.ASCII.GetString(br.ReadBytes(4));
                if (magic != "KFM1") throw new InvalidDataException("bad model magic: " + magic);
                int version = br.ReadByte();
                if (version != 1) throw new InvalidDataException("unsupported model version: " + version);
                int langCount = br.ReadByte();
                for (int li = 0; li < langCount; li++)
                {
                    int alen = br.ReadByte();
                    string alphabet = Encoding.UTF8.GetString(br.ReadBytes(alen));
                    string code = Encoding.ASCII.GetString(br.ReadBytes(2));
                    LangModel m = new LangModel();
                    m.Code = code;
                    m.Alphabet = alphabet;
                    m.N = alphabet.Length;
                    m.TotalTokens = br.ReadUInt32();
                    int tlen = (int)br.ReadUInt32();
                    m.Tri = new uint[tlen];
                    for (int i = 0; i < tlen; i++) m.Tri[i] = br.ReadUInt32();
                    int blen = (int)br.ReadUInt32();
                    m.Bi = new uint[blen];
                    for (int i = 0; i < blen; i++) m.Bi[i] = br.ReadUInt32();
                    int ulen = (int)br.ReadUInt32();
                    m.Uni = new uint[ulen];
                    for (int i = 0; i < ulen; i++) m.Uni[i] = br.ReadUInt32();
                    int wcount = (int)br.ReadUInt32();
                    m.WordLog10 = new Dictionary<string, double>(wcount, StringComparer.Ordinal);
                    for (int i = 0; i < wcount; i++)
                    {
                        int wlen = br.ReadByte();
                        string w = Encoding.UTF8.GetString(br.ReadBytes(wlen));
                        float p = br.ReadSingle();
                        m.WordLog10[w] = Math.Log10((double)p);
                    }
                    m.Index = new Dictionary<char, int>(m.N);
                    for (int i = 0; i < alphabet.Length; i++) m.Index[alphabet[i]] = i;
                    if (code == "en") set.En = m;
                    else if (code == "ru") set.Ru = m;
                    else if (code == "uk") set.Uk = m;
                }
            }
            if (set.En == null || set.Ru == null)
                throw new InvalidDataException("model file lacks en or ru language section");
            return set;
        }
    }
}