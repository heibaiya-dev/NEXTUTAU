using OpenUtau.Api;

namespace OpenUtau.Core.G2p {
    public class FrenchG2p : G2pPack {
        private static readonly string[] graphemes = new string[] {
            "", "", "", "", "-", "a", "b", "c", "d", "e", "f", "g",
            "h", "i", "j", "k", "l", "m", "n", "o", "p", "q", "r",
            "s", "t", "u", "v", "w", "x", "y", "z", "à", "á", "â", "ä",
            "æ", "ç", "è", "é", "ê", "ë", "î", "ï", "ñ", "ô", "ö",
            "ù", "ú", "û", "ü", "ÿ"
        };

        private static readonly string[] phonemes = new string[] {
            "", "", "", "", "aa", "ai", "an", "au", "bb", "ch", "dd",
            "ee", "ei", "eu", "ff", "gg", "gn", "ii", "in", "jj", "kk",
            "ll", "mm", "nn", "oe", "on", "oo", "ou", "pp", "rr", "ss",
            "tt", "un", "uu", "uy", "vv", "ww", "yy", "zz"
        };

        private static readonly BuiltInPack pack = new("g2p-fr.zip");

        public FrenchG2p() : base(pack, graphemes, phonemes) { }
    }
}
