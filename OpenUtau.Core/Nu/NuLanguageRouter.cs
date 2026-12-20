using System;
using System.Collections.Generic;
using System.Text;

namespace OpenUtau.Core.Nu {
    /// <summary>Routes one lyric to a member in definition order, independently of bank availability.</summary>
    internal sealed class NuLanguageRouter {
        readonly Dictionary<string, int> byLanguage = new(StringComparer.OrdinalIgnoreCase);

        public NuLanguageRouter(IReadOnlyList<NuSingerMember> members) {
            // An explicit base language wins over a regional variant, even when listed later.
            for (int i = 0; i < members.Count; i++) {
                string code = Normalize(members[i].Language);
                if (code.Length > 0) {
                    byLanguage.TryAdd(code, i);
                }
            }
            for (int i = 0; i < members.Count; i++) {
                string code = Normalize(members[i].Language);
                int dash = code.IndexOf('-');
                if (dash > 0) {
                    byLanguage.TryAdd(code[..dash], i);
                }
            }
        }

        static string Normalize(string language) => language.Trim().Replace('_', '-');

        public (int Index, string Lyric) Resolve(string lyric) {
            lyric ??= string.Empty;
            int colon = lyric.AsSpan().IndexOfAny(':', '：');
            if (colon > 0 && byLanguage.TryGetValue(Normalize(lyric[..colon]), out int index)) {
                return (index, lyric[(colon + 1)..].TrimStart());
            }
            // UNote strips bracketed phonetic hints before phonemization. Make the same
            // choice when validation/rendering passes the original lyric, preserving it verbatim.
            int start = lyric.IndexOf('[');
            int end = start < 0 ? -1 : lyric.LastIndexOf(']');
            string text = end > start ? lyric.Remove(start, end - start + 1) : lyric;
            return (Detect(text), lyric);
        }

        int Detect(string text) {
            int han = 0, kana = 0, hangul = 0, cyrillic = 0, latin = 0;
            int thai = 0, arabic = 0, greek = 0, devanagari = 0;
            bool ukrainian = false;
            string? distinctive = null, accent = null;
            foreach (var rune in text.EnumerateRunes()) {
                if (!Rune.IsLetter(rune)) {
                    continue;
                }
                int c = Rune.ToLowerInvariant(rune).Value;
                switch (c) {
                    case >= 0x3400 and <= 0x9fff or >= 0xf900 and <= 0xfaff
                        or >= 0x20000 and <= 0x2fa1f or >= 0x30000 and <= 0x3347f:
                        han++;
                        break;
                    case >= 0x3040 and <= 0x30ff or >= 0x31f0 and <= 0x31ff
                        or >= 0xff66 and <= 0xff9f or >= 0x1b000 and <= 0x1b16f:
                        kana++;
                        break;
                    case >= 0x1100 and <= 0x11ff or >= 0x3130 and <= 0x318f
                        or >= 0xa960 and <= 0xa97f or >= 0xac00 and <= 0xd7ff or >= 0xffa0 and <= 0xffdc:
                        hangul++;
                        break;
                    case >= 0x0400 and <= 0x052f:
                        cyrillic++;
                        ukrainian |= c is 'і' or 'ї' or 'є' or 'ґ';
                        break;
                    case >= 0x0e00 and <= 0x0e7f:
                        thai++;
                        break;
                    case >= 0x0600 and <= 0x06ff or >= 0x0750 and <= 0x077f or >= 0x08a0 and <= 0x08ff:
                        arabic++;
                        break;
                    case >= 0x0370 and <= 0x03ff or >= 0x1f00 and <= 0x1fff:
                        greek++;
                        break;
                    case >= 0x0900 and <= 0x097f:
                        devanagari++;
                        break;
                    case >= 'a' and <= 'z' or >= 0x00c0 and <= 0x024f
                        or >= 0x1e00 and <= 0x1eff or >= 0xff41 and <= 0xff5a:
                        latin++;
                        distinctive ??= c switch {
                            'ă' or 'đ' or 'ơ' or 'ư' or >= 0x1ea0 and <= 0x1ef9 => "vi",
                            'ñ' => "es",
                            'œ' or 'ë' or 'ï' or 'ÿ' => "fr",
                            'ß' or 'ä' or 'ö' => "de",
                            'ã' or 'õ' => "pt",
                            'ł' or 'ą' or 'ę' or 'ś' or 'ź' or 'ż' => "pl",
                            'ğ' or 'ı' or 'ş' => "tr",
                            _ => null,
                        };
                        accent ??= c switch {
                            'á' or 'í' or 'ó' or 'ú' => "es",
                            'ç' or 'é' or 'è' or 'ê' or 'â' or 'î' or 'ô' or 'û' => "fr",
                            'à' or 'ì' or 'ò' or 'ù' => "it",
                            'ü' => "de",
                            _ => null,
                        };
                        break;
                }
            }

            // Kana and Hangul disambiguate adjacent Han characters. Other mixed scripts
            // use the largest share of letters among the configured languages.
            int best = 0, score = 0;
            void Consider(string? code, int count) {
                if (count > score && code != null && byLanguage.TryGetValue(code, out int index)) {
                    best = index;
                    score = count;
                }
            }
            if (kana > 0) Consider("ja", kana + han);
            if (hangul > 0) Consider("ko", hangul + han);
            Consider("zh", han);
            Consider("ja", han);
            if (ukrainian) Consider("uk", cyrillic);
            Consider("ru", cyrillic);
            Consider("th", thai);
            Consider("ar", arabic);
            Consider("el", greek);
            Consider("hi", devanagari);
            Consider(distinctive, latin);
            Consider(accent, latin);
            Consider("en", latin);
            return best;
        }
    }
}
