using OpenUtau.Api;

namespace OpenUtau.Core.G2p {
    public class ItalianG2p : G2pPack {
        private static readonly string[] graphemes = new string[] {
            "", "", "", "", "'", "a", "b", "c", "d", "e",
            "f", "g", "h", "i", "j", "k", "l", "m", "n",
            "o", "p", "q", "r", "s", "t", "u", "v", "w",
            "x", "y", "z", "à", "è", "é", "ì", "í", "ò",
            "ù", "ú"
        };

        private static readonly string[] phonemes = new string[] {
            "", "", "", "", "a", "b", "d", "dz", "dZZ", "e",
            "EE", "f", "g", "i", "j", "JJ", "k", "l", "LL",
            "m", "n", "nf", "ng", "o", "OO", "p", "r", "s",
            "SS", "t", "ts", "tSS", "u", "v", "w", "z"
        };

        private static readonly BuiltInPack pack = new("g2p-it.zip");

        public ItalianG2p() : base(pack, graphemes, phonemes, prepPhoneme: RemoveTailDigits) { }
    }
}
