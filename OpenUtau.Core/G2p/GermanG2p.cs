using OpenUtau.Api;

namespace OpenUtau.Core.G2p {
    public class GermanG2p : G2pPack {
        private static readonly string[] graphemes = new string[] {
            "", "", "", "", "2", "3", "/", "a", "b", "c", "d", "e",
            "f", "g", "h", "i", "j", "k", "l", "m", "n", "o", "p",
            "q", "r", "s", "t", "u", "v", "w", "x", "y", "z",
            "ä", "ë", "ö", "ü", "ß", "ê", "î", "ô", "á", "é",
            "í", "ú", "à", "è", "ù", "ę",
        };

        private static readonly string[] phonemes = new string[] {
            "", "", "", "", "aa", "ae", "ah", "ao", "aw", "ax", "ay",
            "b", "cc", "ch", "d", "dh", "ee", "eh", "er", "ex", "f",
            "g", "hh", "ih", "iy", "jh", "k", "l", "m", "n", "ng",
            "oe", "ohh", "ooh", "oy", "p", "pf", "q", "r", "rr", "s",
            "sh", "t", "th", "ts", "ue", "uh", "uw", "v", "w", "x",
            "y", "yy", "z", "zh",
        };

        private static readonly BuiltInPack pack = new("g2p-de.zip");

        public GermanG2p() : base(pack, graphemes, phonemes) { }
    }
}
