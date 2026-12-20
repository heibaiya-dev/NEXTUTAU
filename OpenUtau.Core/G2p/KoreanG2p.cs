using System;
using System.Text;
using OpenUtau.Api;

namespace OpenUtau.Core.G2p {
    public class KoreanG2p : G2pPack {
        private static readonly string[] graphemes = new string[] {
            "", "", "", "", "ㄱ", "ㄲ", "ㄳ", "ㄴ", "ㄵ", "ㄶ", "ㄷ",
            "ㄸ", "ㄹ", "ㄺ", "ㄻ", "ㄼ", "ㄾ", "ㅀ", "ㅁ", "ㅂ", "ㅃ",
            "ㅄ", "ㅅ", "ㅆ", "ㅇ", "ㅈ", "ㅉ", "ㅊ", "ㅋ", "ㅌ", "ㅍ",
            "ㅎ", "ㅏ", "ㅐ", "ㅑ", "ㅒ", "ㅓ", "ㅔ", "ㅕ", "ㅖ", "ㅗ",
            "ㅘ", "ㅙ", "ㅚ", "ㅛ", "ㅜ", "ㅝ", "ㅞ", "ㅟ", "ㅠ", "ㅡ",
            "ㅢ", "ㅣ",
        };

        private static readonly string[] phonemes = new string[] {
            "", "", "", "", "K", "L", "M", "N", "NG", "P", "T",
            "a", "b", "ch", "d", "e", "eo", "eu", "g", "h",
            "i", "j", "jj", "k", "kk", "m", "n", "o", "p", "pp",
            "r", "s", "ss", "t", "tt", "u", "w", "y",
        };

        private static readonly BuiltInPack pack = new("g2p-ko.zip");

        public KoreanG2p() : base(pack, graphemes, phonemes,
            s => s.ToLowerInvariant(), s => RemoveTailDigits(s.ToLowerInvariant())) { }

        protected override string[] Predict(string grapheme) {
            var sb = new StringBuilder();
            foreach (var item in grapheme) {
                if (TryDivideHangeul(item, out var jamo)) {
                    sb.Append(jamo);
                } else {
                    sb.Append(item);
                }
            }

            return base.Predict(sb.ToString());
        }

        private static readonly string onset = "ㄱㄲㄴㄷㄸㄹㅁㅂㅃㅅㅆㅇㅈㅉㅊㅋㅌㅍㅎ";
        private static readonly string nucleus = "ㅏㅐㅑㅒㅓㅔㅕㅖㅗㅘㅙㅚㅛㅜㅝㅞㅟㅠㅡㅢㅣ";
        private static readonly string coda = " ㄱㄲㄳㄴㄵㄶㄷㄹㄺㄻㄼㄽㄾㄿㅀㅁㅂㅄㅅㅆㅇㅈㅊㅋㅌㅍㅎ";

        private static readonly ushort UnicodeHangeulBase = 0xAC00;
        private static readonly ushort UnicodeHangeulLast = 0xD79F;

        public bool TryDivideHangeul(char c, out string result) {
            ushort check = Convert.ToUInt16(c);

            if (check > UnicodeHangeulLast || check < UnicodeHangeulBase) {
                result = "";
                return false;
            }

            int Code = check - UnicodeHangeulBase;

            int codaCode = Code % 28;
            Code = (Code - codaCode) / 28;

            int nucleusCode = Code % 21;
            Code = (Code - nucleusCode) / 21;

            int onsetCode = Code;

            result = $"{onset[onsetCode]}{nucleus[nucleusCode]}{coda[codaCode]}";
            return true;
        }
    }
}
