using OpenUtau.Api;

namespace OpenUtau.Core.G2p {
    public class FrenchMillefeuilleG2p : G2pPack {
        private static readonly string[] graphemes = new string[] {
            "", "", "", "", "'", "-", "a", "b", "c", "d", "e", "f",
            "g", "h", "i", "j", "k", "l", "m", "n", "o", "p", "q",
            "r", "s", "t", "u", "v", "w", "x", "y", "z", "é",
            "è", "ê", "à", "â", "î", "ô", "ù", "û", "ç", "œ",
            "ï", "(", ")", "0", "1", "2", "3", "4", "5", "6",
            "7", "8", "9",
        };

        private static readonly string[] phonemes = new string[] {
            "", "", "", "", "ah", "eh", "ae", "ee", "oe", "ih", "oh", "oo", "ou",
            "uh", "en", "in", "on", "uy", "y", "w", "f", "k", "p", "s", "sh",
            "t", "h", "b", "d", "g", "l", "m", "n", "r", "v", "z", "j", "ng", "q",
        };

        private static readonly BuiltInPack pack = new("g2p-fr-millefeuille.zip");

        public FrenchMillefeuilleG2p() : base(pack, graphemes, phonemes) { }
    }
}
