using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using OpenUtau.Api;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.PhonemizerExtension {
    public enum PhonemizerExtensionMode { Off, Normal, Active }

    /// <summary>Immutable request data. Never retain the result array that the runner offsets in place.</summary>
    internal sealed class PronunciationGap {
        public const int MaxPhones = 12;
        public USinger Singer { get; }
        public string Lyric { get; }
        public string Language { get; }
        public string Tag { get; }
        public string? PreviousVowel { get; }
        readonly int tailTicks;
        public string Key { get; }
        // A whole missing word has no constraints. For a partial failure each null needs exactly one alias.
        public string?[]? Slots { get; }
        readonly int[] indexes;
        readonly Phonemizer.Note note;
        readonly Phonemizer.PhonemeAttributes defaults;

        PronunciationGap(USinger singer, Phonemizer phonemizer, Phonemizer.Note note,
                string?[]? slots, int[] indexes, string modelId, Phonemizer.PhonemeAttributes defaults,
                Phonemizer.Note? previous, int tailTicks) {
            Singer = singer;
            Lyric = note.lyric.Trim();
            Language = phonemizer.Language ?? string.Empty;
            Tag = phonemizer.Tag ?? string.Empty;
            PreviousVowel = JapaneseAliasBridge.Supports(singer, phonemizer)
                ? JapaneseAliasBridge.PreviousVowel(previous) : null;
            this.tailTicks = tailTicks;
            Slots = slots;
            this.indexes = indexes;
            this.note = note;
            this.defaults = defaults;
            // Only Classic has pitch/color-specific aliases. Empty results and a single implicit
            // error slot describe the same missing word. Recompute timing on each cache hit.
            Key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new {
                singer = new { singer.Id, singer.Location, singer.Version, singer.SingerType },
                phonemizer = new { phonemizer.Id, Language, Tag },
                modelId, Lyric, Slots, PreviousVowel,
                subbank = singer.SingerType != USingerType.Classic ? null : new {
                    note.tone, defaults.voiceColor, defaults.toneShift, defaults.alternate,
                    indexes = indexes.Select((index, slot) => new { index, slot }).Where(p => p.index != p.slot),
                    overrides = (note.phonemeAttributes ?? []).Where(a => a.voiceColor != null || a.toneShift != null || a.alternate != null)
                        .OrderBy(a => a.index).Select(a => new { a.index, a.voiceColor, a.toneShift, a.alternate }),
                },
            })));
        }

        static bool IsControl(string s) => s is "-" or "R" or "R2" or "SP" or "AP" or "BR" or "bre"
            or "pau" or "sil" or "<sil>" or "<pad>" or "<unk>" or "<rest>"
            || s.StartsWith('+') || s.StartsWith('?') || s.StartsWith('!');

        internal static bool ValidAlias(string? value) => !string.IsNullOrWhiteSpace(value)
            && value.Length <= 64 && !value.Any(char.IsControl)
            && !value.Equals("error", StringComparison.OrdinalIgnoreCase) && !IsControl(value);

        static bool Known(USinger singer, string? alias) {
            if (string.IsNullOrWhiteSpace(alias) || alias.Equals("error", StringComparison.OrdinalIgnoreCase)) return false;
            // DiffSinger and Vogen deliberately return a dummy OTO for arbitrary input.
            if (singer is DiffSingerSinger ds) return ds.TryPhonemeTokenize(alias, out _);
            if (singer.SingerType is USingerType.DiffSinger or USingerType.Vogen)
                return singer.Otos.Any(oto => oto.Alias == alias);
            return singer.TryGetOto(alias, out var match) && match != null;
        }

        static string? Map(USinger singer, string alias, Phonemizer.Note note, int index,
                Phonemizer.PhonemeAttributes defaults) {
            if (singer.SingerType == USingerType.Classic) {
                var attr = note.phonemeAttributes?.FirstOrDefault(a => a.index == index) ?? default;
                int tone = note.tone + (attr.toneShift ?? defaults.toneShift ?? 0);
                string color = attr.voiceColor ?? defaults.voiceColor ?? string.Empty;
                int? alt = attr.alternate ?? defaults.alternate;
                if (alt.HasValue && singer.TryGetMappedOto(alias + alt, tone, color, out var alternate)
                        && Known(singer, alternate?.Alias)) return alternate!.Alias;
                if (singer.TryGetMappedOto(alias, tone, color, out var mapped)
                        && Known(singer, mapped?.Alias)) return mapped!.Alias;
            }
            return Known(singer, alias) ? alias : null;
        }

        public static PronunciationGap? Detect(USinger singer, Phonemizer phonemizer, Phonemizer.Note note,
                ref Phonemizer.Result original, PhonemizerExtensionMode mode, string modelId,
                Phonemizer.Note? previous = null, int tailTicks = 0) {
            if (mode is not (PhonemizerExtensionMode.Normal or PhonemizerExtensionMode.Active)
                    || !singer.Loaded || singer.Otos.Count == 0 || note.phoneticHint != null || note.hasManualAlias
                    || string.IsNullOrWhiteSpace(note.lyric) || note.lyric.Length > 96
                    || note.lyric.Any(char.IsControl) || IsControl(note.lyric.Trim()) || note.duration <= 0) return null;
            var phones = original.phonemes ?? Array.Empty<Phonemizer.Phoneme>();
            if (phones.Length > MaxPhones) return null;
            int missing = 0;
            for (int i = 0; i < phones.Length; i++) {
                var p = phones[i];
                if (p.error != null || !Known(singer, p.phoneme)) missing++;
            }
            if (missing == 0 && phones.Length > 0) return null;

            var slots = new string?[phones.Length];
            var indexes = new int[phones.Length];
            var defaults = new Phonemizer.PhonemeAttributes {
                voiceColor = phonemizer.GetParentVoiceColor(),
                toneShift = phonemizer.GetParentToneShift(),
                alternate = phonemizer.GetParentAlternate(),
            };
            Phonemizer.Phoneme[]? mapped = null;
            for (int i = 0; i < phones.Length; i++) {
                var p = phones[i];
                indexes[i] = p.index ?? i;
                if (p.error != null) continue;
                if (Known(singer, p.phoneme)) {
                    slots[i] = p.phoneme;
                } else if (singer.SingerType == USingerType.Classic && ValidAlias(p.phoneme)) {
                    // UPhoneme validates exact aliases. Resolve an available subbank alias locally first.
                    if (Map(singer, p.phoneme, note, indexes[i], defaults) is string alias) {
                        mapped ??= (Phonemizer.Phoneme[])phones.Clone();
                        mapped[i].phoneme = slots[i] = alias;
                        missing--;
                    }
                }
            }
            if (mapped != null) original.phonemes = mapped;
            bool wholeWord = missing == phones.Length;
            if (!wholeWord && (missing == 0 || mode != PhonemizerExtensionMode.Active)) return null;
            if (slots.Any(s => s != null && (s.Length > 64 || s.Any(char.IsControl)))) return null;
            var gap = new PronunciationGap(singer, phonemizer, note, wholeWord ? null : slots, indexes, modelId, defaults,
                previous, tailTicks);
            if (wholeWord && Map(singer, gap.Lyric, note, indexes.FirstOrDefault(), gap.defaults) is string local) {
                original = gap.Apply(original, new[] { local });
                return null;
            }
            if (wholeWord && gap.PreviousVowel is string vowel) {
                var localAliases = JapaneseAliasBridge.Resolve(gap.Lyric, vowel, (candidate, index) =>
                    Map(singer, candidate, note, index < indexes.Length ? indexes[index] : index, defaults));
                if (localAliases != null) {
                    original = gap.Apply(original, note.hasWrittenTail && localAliases.Length == 2 ? [localAliases[0]] : localAliases);
                    return null;
                }
                // 不能把缺失的气口、独立辅音或过渡音当成英文单词让模型重新拼读。
                if (gap.Lyric.EndsWith("息 R", StringComparison.Ordinal) ||
                        gap.Lyric is "k" or "t" or "p" or "s" or "r" or "S" or "Z" or "tS" or "dZ") return null;
            }
            return gap;
        }

        internal bool IsUsable(string[] aliases) => aliases.Length is > 0 and <= MaxPhones
            && (Slots == null || Slots.Count(s => s == null) == aliases.Length)
            && aliases.All(alias => ValidAlias(alias) && Known(Singer, alias));

        // Resolve pitch/color subbanks before persisting. Require membership even if a plugin accepts any OTO.
        internal string[]? Validate(string[] answer) {
            if (answer.Length is 0 or > MaxPhones || !answer.All(ValidAlias)) return null;
            int[] holes = Slots == null ? Array.Empty<int>()
                : Enumerable.Range(0, Slots.Length).Where(i => Slots[i] == null).ToArray();
            if (Slots != null && answer.Length != holes.Length) return null;
            var aliases = new string[answer.Length];
            for (int i = 0; i < answer.Length; i++) {
                int slot = Slots == null ? i : holes[i];
                int index = slot < indexes.Length ? indexes[slot] : slot;
                var alias = Map(Singer, answer[i], note, index, defaults);
                if (!ValidAlias(alias) || !Singer.Otos.Any(o => o.Alias == alias)) return null;
                aliases[i] = alias!;
            }
            return aliases;
        }

        internal Phonemizer.Result Apply(Phonemizer.Result original, string[] aliases) {
            var phones = original.phonemes ?? Array.Empty<Phonemizer.Phoneme>();
            if (Slots != null || (phones.Length == aliases.Length && phones.Length > 0)) {
                var result = (Phonemizer.Phoneme[])phones.Clone();
                int next = 0;
                for (int i = 0; i < result.Length; i++) {
                    if (Slots?[i] != null) continue;
                    result[i].phoneme = aliases[next++];
                    result[i].error = null;
                }
                return new Phonemizer.Result { phonemes = result };
            }
            // Explicit indices/expressions are retained when possible. All positions remain note-relative.
            if (aliases.Length > 1 && note.duration < 10 * aliases.Length) return original;
            var replacement = new Phonemizer.Phoneme[aliases.Length];
            for (int i = 0; i < replacement.Length; i++) {
                replacement[i].phoneme = aliases[i];
                replacement[i].position = (int)((long)i * note.duration / aliases.Length);
                if (i == 1 && aliases.Length == 2 && PreviousVowel != null && tailTicks > 0) {
                    int tail = Math.Clamp(note.duration / 4, 10, Math.Max(10, tailTicks));
                    replacement[i].position = note.duration - tail;
                }
                if (i < phones.Length) replacement[i].expressions = phones[i].expressions;
                if (phones.Length > 0 && phones[0].index is int first) replacement[i].index = first + i;
            }
            return new Phonemizer.Result { phonemes = replacement };
        }
    }
}
