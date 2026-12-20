using OpenUtau.Api;

namespace OpenUtau.Core.G2p {
    public class ArpabetPlusG2p : G2pPack {
        private static readonly string[] graphemes = new string[] {
            "", "", "", "", "\'", "-", "a", "b", "c", "d", "e",
            "f", "g", "h", "i", "j", "k", "l", "m", "n", "o", "p",
            "q", "r", "s", "t", "u", "v", "w", "x", "y", "z",
            "A", "B", "C", "D", "E",
            "F", "G", "H", "I", "J", "K", "L", "M", "N", "O", "P",
            "Q", "R", "S", "T", "U", "V", "W", "X", "Y", "Z",
        };

        private static readonly string[] phonemes = new string[] {
            "", "", "", "", "aa", "ae", "ah", "ao", "aw", "ax", "ay", "b", "ch",
            "d", "dh", "dr", "dx", "eh", "er", "ey", "f", "g", "hh", "ih", "iy", "jh",
            "k", "l", "m", "n", "ng", "ow", "oy", "p", "q", "r", "s", "sh", "t",
            "th", "tr", "uh", "uw", "v", "w", "y", "z", "zh",
        };

        private static readonly BuiltInPack pack = new("g2p-arpabet-plus.zip");

        public ArpabetPlusG2p() : base(pack, graphemes, phonemes,
            s => s.ToLowerInvariant(), s => RemoveTailDigits(s.ToLowerInvariant())) { }
    }
}
