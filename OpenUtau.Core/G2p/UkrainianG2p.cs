using OpenUtau.Api;

namespace OpenUtau.Core.G2p {
    public class UkrainianG2p : G2pPack {
        private static readonly string[] graphemes = new string[] {
            "", "", "", "", "'", "а", "б", "в", "г", "д", "е",
            "ж", "з", "и", "й", "к", "л", "м", "н", "о", "п", "р", "с", "т", "у",
            "ф", "х", "ц", "ч", "ш", "щ", "ь", "ю", "я", "є", "і", "ї", "ґ"
        };

        private static readonly string[] phonemes = new string[] {
            "", "", "", "", "a", "b", "bj", "c", "ch", "cj",
            "d", "dj", "e", "f", "fj", "g", "gh", "ghj", "gj", "h", "hj", "i",
            "j", "k", "kj", "l", "lj", "m", "mj", "n", "nj", "o", "p", "pj", "r",
            "rj", "s", "sh", "shj", "sj", "t", "tj", "u", "v", "vj", "y", "z",
            "zh", "zhj", "zj"
        };

        private static readonly BuiltInPack pack = new("g2p-uk.zip");

        public UkrainianG2p() : base(pack, graphemes, phonemes) { }
    }
}
