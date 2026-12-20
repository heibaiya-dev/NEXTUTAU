using OpenUtau.Api;

namespace OpenUtau.Core.G2p {
    public class ArpabetG2p : G2pPack {
        private static readonly string[] graphemes = new string[] {
            "", "", "", "", "\'", "-", "a", "b", "c", "d", "e",
            "f", "g", "h", "i", "j", "k", "l", "m", "n", "o", "p",
            "q", "r", "s", "t", "u", "v", "w", "x", "y", "z",
        };

        private static readonly string[] phonemes = new string[] {
            "", "", "", "", "aa", "ae", "ah", "ao", "aw", "ay", "b", "ch",
            "d", "dh", "eh", "er", "ey", "f", "g", "hh", "ih", "iy", "jh",
            "k", "l", "m", "n", "ng", "ow", "oy", "p", "r", "s", "sh", "t",
            "th", "uh", "uw", "v", "w", "y", "z", "zh",
        };

        private static readonly BuiltInPack pack = new("g2p-arpabet.zip");

        public ArpabetG2p() : base(pack, graphemes, phonemes,
            s => s.ToLowerInvariant(), s => RemoveTailDigits(s.ToLowerInvariant())) { }
    }
}
