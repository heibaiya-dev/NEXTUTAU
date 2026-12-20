using OpenUtau.Api;

namespace OpenUtau.Core.G2p {
    public class GermanMarzipanG2p : G2pPack {
        private static readonly string[] graphemes = new string[] {
            "", "", "", "", "a", "b", "c", "d", "e", "f", "g", "h",
            "i", "j", "k", "l", "m", "n", "o", "p", "q", "r", "s",
            "t", "u", "v", "w", "x", "y", "z", "ä", "ë", "ö", "ü", "ß",
        };

        private static readonly string[] phonemes = new string[] {
            "", "", "", "", "a", "er", "eh", "e", "ih", "i", "uh",
            "u", "oh", "o", "ueh", "ue", "oeh", "oe", "ex", "ei", "au",
            "eu", "w", "j", "p", "t", "k", "f", "s", "sh", "ch",
            "xh", "h", "pf", "ts", "tsh", "th", "m", "n", "ng", "b",
            "d", "g", "v", "z", "l", "r", "dsh", "zh", "rh", "rr",
            "rx", "dh", "q", "vf", "cl",
        };

        private static readonly BuiltInPack pack = new("g2p-de-marzipan.zip");

        public GermanMarzipanG2p() : base(pack, graphemes, phonemes) { }
    }
}
