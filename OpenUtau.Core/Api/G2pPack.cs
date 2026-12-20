using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenUtau.Core;
using OpenUtau.Core.Util;

namespace OpenUtau.Api {
    public abstract class G2pPack : IG2p {
        protected readonly static Regex kAllPunct = new Regex(@"^[\p{P}]$");

        protected Dictionary<string, int> GraphemeIndexes { get; set; } = null!;
        protected string[] Phonemes { get; set; } = null!;
        protected IG2p Dict { get; set; } = null!;
        protected InferenceSession? Session { get; set; }
        protected Dictionary<string, string[]> PredCache { get; set; } = null!;

        // One per language, shared by phonemizers, lyric suggestions and the phonetic assistant.
        // The constructor can run in a plugin's static initializer, even before the first download.
        private protected sealed class BuiltInPack(string archive) {
            public readonly string Archive = archive;
            public readonly Dictionary<string, string[]> Predictions = new();
            public Dictionary<string, int>? GraphemeIndexes;
            public IG2p? Dictionary;
            private InferenceSession? session;

            public InferenceSession GetSession() {
                lock (this) {
                    // A missing asset throws and starts an asynchronous download. Only a successful
                    // session is cached so even a long-lived plugin can retry the same word.
                    return session ??= new InferenceSession(Zip.ExtractBytes(
                        ModelAssets.GetPath($"G2p/Data/{Archive}"), "g2p.onnx"));
                }
            }
        }

        private readonly BuiltInPack? builtIn;

        protected G2pPack() { }

        private protected G2pPack(BuiltInPack pack, string[] graphemes, string[] phonemes,
                Func<string, string>? prepGrapheme = null, Func<string, string>? prepPhoneme = null) {
            builtIn = pack;
            lock (pack) {
                Dict = pack.Dictionary ??= LoadDictionary(ReadDictionaryArchive(pack.Archive), prepGrapheme, prepPhoneme);
                GraphemeIndexes = pack.GraphemeIndexes ??= graphemes.Skip(4)
                    .Select((g, i) => (g, i)).ToDictionary(t => t.g, t => t.i + 4);
            }
            Phonemes = phonemes;
            PredCache = pack.Predictions;
        }

        private protected static byte[] ReadDictionaryArchive(string name) {
            using var source = typeof(G2pPack).Assembly.GetManifestResourceStream($"G2p.Dictionary.{name}")
                ?? throw new InvalidDataException($"Missing built-in dictionary {name}");
            using var buffer = new MemoryStream();
            source.CopyTo(buffer);
            return buffer.ToArray();
        }

        // Keep the original API for third-party plugins supplying their own complete pack.
        protected Tuple<IG2p, InferenceSession> LoadPack(
            byte[] data,
            Func<string, string>? prepGrapheme = null,
            Func<string, string>? prepPhoneme = null) {
            return Tuple.Create(LoadDictionary(data, prepGrapheme, prepPhoneme),
                new InferenceSession(Zip.ExtractBytes(data, "g2p.onnx")));
        }

        private static IG2p LoadDictionary(byte[] data,
                Func<string, string>? prepGrapheme, Func<string, string>? prepPhoneme) {
            prepGrapheme = prepGrapheme ?? ((string s) => s);
            prepPhoneme = prepPhoneme ?? ((string s) => s);
            string[] dictTxt = Zip.ExtractText(data, "dict.txt");
            string[] phonesTxt = Zip.ExtractText(data, "phones.txt");
            var builder = G2pDictionary.NewBuilder();
            phonesTxt.Select(line => line.Trim())
                .Select(line => line.Split())
                .Where(parts => parts.Length == 2)
                .ToList()
                .ForEach(parts => builder.AddSymbol(prepPhoneme(parts[0]), parts[1]));
            dictTxt.Where(line => !line.StartsWith(";;;"))
                .Select(line => line.Trim())
                .Select(line => line.Split(new string[] { "  " }, StringSplitOptions.None))
                .Where(parts => parts.Length == 2)
                .ToList()
                .ForEach(parts => builder.AddEntry(
                    prepGrapheme(parts[0]),
                    parts[1].Split().Select(symbol => prepPhoneme(symbol))));
            return builder.Build();
        }

        public static string RemoveTailDigits(string s) {
            while (s.Length > 0 && char.IsDigit(s.Last())) {
                s = s.Substring(0, s.Length - 1);
            }
            return s;
        }

        public bool IsValidSymbol(string symbol) {
            return Dict.IsValidSymbol(symbol);
        }

        public bool IsVowel(string symbol) {
            return Dict.IsVowel(symbol);
        }

        public bool IsGlide(string symbol) {
            return Dict.IsGlide(symbol);
        }

        public string[] Query(string grapheme) {
            if (grapheme.Length == 0 || kAllPunct.IsMatch(grapheme)) {
                return null;
            }
            var phonemes = Dict.Query(grapheme);
            if (phonemes == null) {
                lock (PredCache) {
                    if (!PredCache.TryGetValue(grapheme, out phonemes)) {
                        phonemes = Predict(grapheme);
                        if (phonemes.Length == 0) {
                            return null;
                        }
                        PredCache.Add(grapheme, phonemes);
                    }
                }
            }
            return (string[])phonemes.Clone();
        }

        public string[] UnpackHint(string hint, char separator = ' ') {
            return Dict.UnpackHint(hint, separator);
        }

        protected virtual string[] Predict(string grapheme) {
            Tensor<int> src = EncodeWord(grapheme);
            if (src.Length == 0) {
                return Array.Empty<string>();
            }
            var session = Session ??= builtIn?.GetSession();
            if (session == null) {
                return Array.Empty<string>();
            }
            Tensor<int> tgt = new int[,] { { 2 } }.ToTensor();
            Tensor<int> t = new DenseTensor<int>(1);
            var srcLength = src.Dimensions[1];
            var inputs = new List<NamedOnnxValue>();
            while (t[0] < srcLength && tgt.Length < 48) {
                inputs.Clear();
                inputs.Add(NamedOnnxValue.CreateFromTensor("src", src));
                inputs.Add(NamedOnnxValue.CreateFromTensor("tgt", tgt));
                inputs.Add(NamedOnnxValue.CreateFromTensor("t", t));
                using var outputs = session.Run(inputs);
                var pred = outputs.First().AsTensor<int>()[0];
                if (pred != 2) {
                    var newTgt = new DenseTensor<int>(new int[] { 1, tgt.Dimensions[1] + 1 });
                    for (int i = 0; i < tgt.Dimensions[1]; ++i) {
                        newTgt[0, i] = tgt[0, i];
                    }
                    newTgt[0, tgt.Dimensions[1]] = pred;
                    tgt = newTgt;
                } else {
                    t[0] += 1;
                }
            }
            var phonemes = DecodePhonemes(tgt.Skip(1).ToArray());
            return phonemes;
        }

        protected Tensor<int> EncodeWord(string grapheme) {
            var encoded = new List<int>();
            foreach (char c in grapheme.ToLowerInvariant()) {
                if (GraphemeIndexes.TryGetValue(c.ToString(), out var index)) {
                    encoded.Add(index);
                }
            }
            var tensor = new DenseTensor<int>(new int[] { 1, encoded.Count });
            for (int i = 0; i < encoded.Count; ++i) {
                tensor[0, i] = encoded[i];
            }
            return tensor;
        }

        protected string[] DecodePhonemes(int[] indexes) {
            return indexes.Select(idx => Phonemes[idx]).ToArray();
        }
    }
}
