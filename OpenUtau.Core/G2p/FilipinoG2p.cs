using OpenUtau.Api;

namespace OpenUtau.Core.G2p {
    public class FilipinoG2p : G2pPack {
        private static readonly string[] graphemes = new string[] {
            "", "", "", "", "\'", "-", "a", "b", "c", "d", "e", "f", "g",
            "h", "i", "j", "k", "l", "m", "n", "o", "p", "q", "r", "s", "t",
            "u", "v", "w", "x", "y", "z", "ñ"
        };

        private static readonly string[] phonemes = new string[] {
            "", "", "", "", "a", "b", "d", "dx", "dy", "e", "f", "g", "h", "hh", "i",
            "j", "k", "l", "m", "n", "ng", "ny", "o", "p", "q", "s",
            "sy", "t", "th", "ts", "u", "v", "w", "z"
        };

        private static readonly BuiltInPack pack = new("g2p-fil.zip");

        public FilipinoG2p() : base(pack, graphemes, phonemes,
            s => s.ToLowerInvariant(), s => RemoveTailDigits(s.ToLowerInvariant())) { }
    }
}
