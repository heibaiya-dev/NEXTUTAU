using OpenUtau.Api;
using System;

namespace OpenUtau.Core.Vogen {
    [Phonemizer("Vogen Chinese Yue Phonemizer", "Chinese Yue", language: "VOGEN")]
    public class VogenYuePhonemizer : VogenBasePhonemizer {
        private static TrieNode? trie;

        public VogenYuePhonemizer() {
            trie ??= TrieNode.LoadDictionary(
                Data.VogenRes.yue
                    .Split(new string[] { "\r\n", "\r", "\n" }, StringSplitOptions.None));
        }

        protected override string LangPrefix => "yue:";

        protected override string[] Romanize(string[] lyrics) {
            var result = new string[lyrics.Length];
            int index = 0;
            while (index < lyrics.Length) {
                string[]? romanized = trie!.Query(new Span<string>(lyrics, index, lyrics.Length - index));
                if (romanized == null) {
                    result[index] = lyrics[index];
                    index++;
                } else {
                    Array.Copy(romanized, 0, result, index, romanized.Length);
                    index += romanized.Length;
                }
            }
            return result;
        }
    }
}
