using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using OpenUtau.Api;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.DiffSinger {
    // Keep the prebuilt plugin's type ID for USTX, preferences and NU references. Its assembly
    // contains the trained Polish network. Discovery must not fetch or initialize it.
    [Phonemizer("DiffSinger Polish Phonemizer", "DIFFS PL", language: "PL")]
    public sealed class DiffSingerPolishPhonemizer : Phonemizer {
        static Type? implementation;
        Phonemizer? inner;

        static Type LoadImplementation() {
            var image = ModelAssets.ReadBytes(ModelCatalog.Polish);
            // Verify the actual executable bytes even on a cache hit. Never load by directory name.
            if (!ModelCatalog.Get(ModelCatalog.Polish).Sha256.Equals(Convert.ToHexString(SHA256.HashData(image)), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("波兰语音素器校验失败。");
            return Assembly.Load(image).GetType(typeof(DiffSingerPolishPhonemizer).FullName!, throwOnError: true)!;
        }

        public override void SetSinger(USinger singer) {
            if (singer == null || !singer.Found) return;
            inner ??= (Phonemizer)Activator.CreateInstance(implementation ??= LoadImplementation())!;
            inner.Name = Name;
            inner.Tag = Tag;
            inner.Language = Language;
            inner.SetSinger(singer);
        }

        public override void SetUp(Note[][] notes, UProject project, UTrack track) {
            base.SetUp(notes, project, track);
            inner?.SetTiming(timeAxis);
            inner?.SetUp(notes, project, track);
        }

        public override Result Process(Note[] notes, Note? prev, Note? next, Note? prevNeighbour, Note? nextNeighbour, Note[] prevNeighbours) =>
            inner?.Process(notes, prev, next, prevNeighbour, nextNeighbour, prevNeighbours) ?? MakeSimpleResult(notes[0].lyric);

        public override void CleanUp() => inner?.CleanUp();
    }
}
