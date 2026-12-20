using OpenUtau.Api;

namespace OpenUtau.Core.G2p {
    public class ThaiG2p : G2pPack {
        private static readonly string[] graphemes = new string[] {
            "", "", "", "", "ก", "ข", "ฃ", "ค", "ฅ", "ฆ", "ง", "จ",
            "ฉ", "ช", "ซ", "ฌ", "ญ", "ฎ", "ฏ", "ฐ", "ฑ", "ฒ", "ณ",
            "ด", "ต", "ถ", "ท", "ธ", "น", "บ", "ป", "ผ", "ฝ", "พ", "ฟ",
            "ภ", "ม", "ย", "ร", "ฤ", "ล", "ฦ", "ว", "ศ", "ษ", "ส", "ห",
            "ฬ", "อ", "ฮ", "ฯ", "ะ", "ั", "า", "ำ", "ิ", "ี", "ึ", "ื",
            "ุ", "ู", "ฺ", "฿", "เ", "แ", "โ", "ใ", "ไ", "ๅ", "ๆ", "็", "่",
            "้", "๊", "๋", "์", "ํ", "๎",
        };

        private static readonly string[] phonemes = new string[] {
            "", "", "", "", "a", "i", "u", "e", "o", "A", "O", "E",
            "Ua", "U", "ia", "ua", "I", "au", "b", "ch", "d", "f", "h",
            "j", "k", "kk", "l", "m", "n", "ng", "p", "pp", "r", "s", "t",
            "tt", "w", "W", "y", "Y", "B", "D", "K",
        };

        private static readonly BuiltInPack pack = new("g2p-th.zip");

        public ThaiG2p() : base(pack, graphemes, phonemes) { }
    }
}
