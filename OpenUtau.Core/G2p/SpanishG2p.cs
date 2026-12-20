using OpenUtau.Api;

namespace OpenUtau.Core.G2p {
    public class SpanishG2p : G2pPack {
        private static readonly string[] graphemes = new string[] {
            "", "", "", "", "\'", "-", "a", "b", "c", "d", "e",
            "f", "g", "h", "i", "j", "k", "l", "m", "n", "o", "p",
            "q", "r", "s", "t", "u", "v", "w", "x", "y", "z",
            "Á", "É", "Í", "Ó", "Ú", "á", "ã", "é", "ë", "ê", "í",
            "ñ", "ó", "ú", "ü"
        };

        private static readonly string[] phonemes = new string[] {
            "", "", "", "", "a", "b", "B", "ch", "d", "D", "e", "f",
            "g", "G", "gn", "i", "I", "k", "l", "ll", "m", "n", "o",
            "p", "r", "rr", "s", "t", "u", "U", "w", "x", "y", "Y", "z"
        };

        private static readonly BuiltInPack pack = new("g2p-es.zip");

        public SpanishG2p() : base(pack, graphemes, phonemes, s => s.ToLowerInvariant()) { }
    }
}
