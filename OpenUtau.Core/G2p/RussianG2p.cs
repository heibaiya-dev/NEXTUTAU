using OpenUtau.Api;

namespace OpenUtau.Core.G2p {
    // Dictionary from https://sourceforge.net/projects/cmusphinx/files/Acoustic%20and%20Language%20Models/Russian/zero_ru_cont_8k_v3.tar.gz
    public class RussianG2p : G2pPack {
        private static readonly string[] graphemes = new string[] {
            "", "", "", "", "-", "а", "б", "в", "г", "д", "е", "ж", "з",
            "и", "й", "к", "л", "м", "н", "о", "п", "р", "с", "т", "у",
            "ф", "х", "ц", "ч", "ш", "щ", "ъ", "ы", "ь", "э", "ю", "я", "ё"
        };

        private static readonly string[] phonemes = new string[] {
            "", "", "", "", "a", "aa", "ay", "b", "bb", "c", "ch",
            "d", "dd", "ee", "f", "ff", "g", "gg", "h", "hh", "i", "ii",
            "j", "ja", "je", "jo", "ju", "k", "kk", "l", "ll", "m", "mm",
            "n", "nn", "oo", "p", "pp", "r", "rr", "s", "sch", "sh", "ss",
            "t", "tt", "u", "uj", "uu", "v", "vv", "y", "yy", "z", "zh", "zz"
        };

        private static readonly BuiltInPack pack = new("g2p-ru.zip");

        public RussianG2p() : base(pack, graphemes, phonemes) { }
    }
}
