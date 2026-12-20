using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using OpenUtau.Api;
using OpenUtau.Core.Ustx;
using WanaKanaNet;

namespace OpenUtau.Core.PhonemizerExtension {
    /// <summary>日语连音库缺音时，先按音节和前一音的韵尾查找实际存在的采样。</summary>
    internal static class JapaneseAliasBridge {
        static readonly Dictionary<string, string> vowels = new(StringComparer.Ordinal) {
            ["a"] = "あ", ["A"] = "あ", ["{"] = "あ", ["@"] = "あ", ["3"] = "え",
            ["e"] = "え", ["i"] = "い", ["I"] = "い", ["o"] = "お", ["u"] = "う", ["U"] = "う",
            ["oU"] = "お", ["aI"] = "あ", ["eI"] = "え", ["aU"] = "あ",
            ["n"] = "ん", ["N"] = "ん",
        };
        static readonly Regex aliasPattern = new(@"^(tS|dZ|[bdfghjklmnprstvwzSZ]?)(oU|aI|eI|aU|[aA{@3eiIouU])$",
            RegexOptions.CultureInvariant);
        static readonly Regex pinyinPattern = new(@"^(zh|ch|sh|[bpmfdtnlgkhjqxrzcswy]?)(ang|eng|ong|ing|an|en|in|un|ai|ei|ao|ou|ie|uo|ue|iu|ui|ian|iao|iang|iong|uan|uang|ia|ua|er|[aoeiuv])$",
            RegexOptions.CultureInvariant);

        internal static bool Supports(USinger singer, Phonemizer plugin) =>
            singer.SingerType == USingerType.Classic &&
            (string.Equals(plugin.Tag, "JA VCV", StringComparison.OrdinalIgnoreCase) ||
             plugin.GetType().Name == "JapaneseVCVPhonemizer");

        static string? Tail(string kana) {
            string roman = WanaKana.ToRomaji(kana);
            return roman.Length > 0 && "aeioun".Contains(roman[^1]) ? roman[^1].ToString() : null;
        }

        /// <summary>只传递前一个相邻音的末元音，不发送相邻音符的歌词。</summary>
        internal static string PreviousVowel(Phonemizer.Note? previous) {
            if (previous == null) return "-";
            string lyric = (previous.Value.phoneticHint ?? previous.Value.lyric ?? "").Trim();
            if (lyric.Length == 0 || lyric.Length > 96) return "-";
            string last = lyric[(lyric.LastIndexOf(' ') + 1)..];
            if (last[^1] is >= 'ぁ' and <= 'ヿ') return Tail(last) ?? "-";
            var units = Units(last);
            return units.Length > 0 ? Tail(units[^1]) ?? "-" : "-";
        }

        static string Syllable(string consonant, string vowel) {
            string roman = consonant + vowel;
            return roman switch {
                "tu" => "とぅ", "du" => "どぅ", "ti" => "てぃ", "di" => "でぃ",
                "wo" => "うぉ", "wu" => "う", "we" => "うぇ", "wi" => "うぃ",
                "si" => "すぃ", "zi" => "ずぃ", "she" => "しぇ", "che" => "ちぇ", "je" => "じぇ",
                "ye" => "いぇ", "hu" => "ふ", "yi" => "い", "ji" => "じ",
                _ => WanaKana.ToHiragana(roman),
            };
        }

        // 英文采样标签保留大小写。含空格的 VC / VV 只读右侧目标，不重复发左侧的元音。
        static string[] Units(string lyric) {
            if (lyric.Length == 1 && lyric[0] is >= '\u3400' and <= '\u9fff') {
                string py = BaseChinesePhonemizer.Romanize([lyric])[0].ToLowerInvariant();
                return Mandarin(py);
            }
            if (lyric.StartsWith("zh:", StringComparison.OrdinalIgnoreCase))
                return Mandarin(lyric[3..].Trim().ToLowerInvariant().TrimEnd('1', '2', '3', '4', '5'));
            if (vowels.TryGetValue(lyric, out var vowel)) return [vowel];
            var match = aliasPattern.Match(lyric);
            if (!match.Success) return [];
            string consonant = match.Groups[1].Value switch {
                "tS" => "ch", "dZ" or "Z" => "j", "S" => "sh", "l" => "r",
                var onset => onset,
            };
            string nucleus = match.Groups[2].Value;
            string main = Syllable(consonant, Tail(vowels[nucleus])!);
            return nucleus switch {
                "aI" or "eI" => [main, "い"],
                "oU" or "aU" => [main, "う"],
                _ => [main],
            };
        }

        static string[] Mandarin(string py) {
            var match = pinyinPattern.Match(py);
            if (!match.Success) return [];
            string onset = match.Groups[1].Value;
            string final = match.Groups[2].Value;
            if (final == "i" && onset is "zh" or "ch" or "sh" or "r" or "z" or "c" or "s") final = "u";
            string consonant = onset switch {
                "ch" or "q" => "ch", "zh" or "j" => "j", "sh" or "x" => "sh",
                "c" => "ts", "l" => "r", _ => onset,
            };
            string nucleus = final switch {
                "ong" or "iong" or "ou" or "uo" => "o",
                "eng" or "en" or "ei" or "ie" or "ue" or "er" => "e",
                "in" or "ing" => "i", "un" or "iu" or "ui" or "v" => "u",
                _ when final.Length > 1 => "a", _ => final,
            };
            string main = Syllable(consonant, nucleus);
            if (final.EndsWith('n') || final.EndsWith("ng", StringComparison.Ordinal)) return [main, "ん"];
            return final switch {
                "ai" or "ei" or "ui" => [main, "い"],
                "ao" or "iao" or "ou" => [main, "う"],
                _ => [main],
            };
        }

        /// <summary>混合采样工程常用下一音符单独承接双元音的收尾。</summary>
        internal static bool HasWrittenTail(string? lyric, string? next) {
            string syllable = lyric?.Trim() ?? "";
            string tail = next?.Trim() ?? "";
            if (syllable.EndsWith("oU", StringComparison.Ordinal) || syllable.EndsWith("aU", StringComparison.Ordinal))
                return tail is "oU" or "う" or "u う" or "U" or "u" or "oU o";
            if (syllable.EndsWith("eI", StringComparison.Ordinal) || syllable.EndsWith("aI", StringComparison.Ordinal))
                return tail is "い" or "i い" or "I" or "i" or "eI I" or "aI I";
            return false;
        }

        /// <summary>按连音、通用前缀、单独音依次验证。整组不成立则交回原补音流程。</summary>
        internal static string[]? Resolve(string lyric, string previous, Func<string, int, string?> lookup) {
            if (lyric.Length is 0 or > 96) return null;
            if (lyric.Length == 4 && lyric.EndsWith("息 R", StringComparison.Ordinal) && "aeioun".Contains(lyric[0])) {
                var breath = lookup(lyric[0] + " R息", 0) ?? lookup(lyric[0] + " R", 0);
                return breath == null ? null : [breath];
            }
            int space = lyric.IndexOf(' ');
            if (space > 0) {
                string left = lyric[..space];
                if (left == "-") previous = "-";
                else if (vowels.TryGetValue(left, out var leftKana)) previous = Tail(leftKana) ?? previous;
                else return null;
                lyric = lyric[(space + 1)..];
            }
            if (lyric is "k" or "t" or "p" or "s" or "r" or "S" or "Z" or "tS" or "dZ") {
                string consonant = lyric switch { "S" => "sh", "tS" => "ch", "dZ" or "Z" => "j", _ => lyric };
                string? vc = lookup(previous + " " + consonant, 0);
                return vc == null ? null : [vc];
            }
            string[] units = Units(lyric);
            if (units.Length == 0) return null;
            var aliases = new string[units.Length];
            for (int i = 0; i < units.Length; i++) {
                string kana = units[i];
                string? alias = lookup(previous + " " + kana, i) ?? lookup("* " + kana, i)
                    ?? lookup(kana, i) ?? lookup("- " + kana, i);
                if (alias == null) return null;
                aliases[i] = alias;
                previous = Tail(kana) ?? "-";
            }
            return aliases;
        }
    }
}
