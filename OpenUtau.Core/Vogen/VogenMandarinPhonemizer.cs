using OpenUtau.Api;

namespace OpenUtau.Core.Vogen {
    [Phonemizer("Vogen Chinese Mandarin Phonemizer", "Chinese Mandarin", language: "VOGEN")]
    public class VogenMandarinPhonemizer : VogenBasePhonemizer {
        protected override string LangPrefix => "man:";

        protected override string[] Romanize(string[] lyrics) {
            return BaseChinesePhonemizer.Romanize(lyrics);
        }
    }
}
