using OpenUtau.Api;

namespace OpenUtau.Core.G2p {
    public class PortugueseG2p : G2pPack {
        private static readonly string[] graphemes = new string[] {
            "", "", "", "", "-", "a", "b", "c", "d", "e", "f", "g", "h",
            "i", "j", "k", "l", "m", "n", "o", "p", "q", "r", "s", "t",
            "u", "v", "w", "x", "y", "z", "à", "á", "â", "ã", "ç",
            "è", "é", "ê", "í", "î", "ó", "ô", "õ", "ú", "û", "ü",
        };

        private static readonly string[] phonemes = new string[] {
            "", "", "", "", "E", "J", "L", "O", "R", "S", "X", "Z",
            "a", "a~", "b", "d", "dZ", "e", "e~", "f", "g",
            "i", "i~", "j", "j~", "k", "l", "m", "n", "o", "o~",
            "p", "r", "s", "t", "tS", "u", "u~", "v", "w", "w~", "z",
        };

        private static readonly BuiltInPack pack = new("g2p-pt.zip");

        public PortugueseG2p() : base(pack, graphemes, phonemes) { }
    }
}
