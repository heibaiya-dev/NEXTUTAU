using System.Collections.Generic;
using System.Runtime.CompilerServices;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Controls {
    /// <summary>
    /// UVoicePart 换入音素器结果时会重填列表，音素对象全部更新。按父音符记录范围，
    /// 只缓存对应关系；拖动时可能原地变化的错误标志仍从音素对象实时读取。
    /// </summary>
    internal sealed class NotePhonemes {
        private static readonly ConditionalWeakTable<UVoicePart, NotePhonemes> cache = new();
        private readonly Dictionary<UNote, (int first, int last)> ranges = new(ReferenceEqualityComparer.Instance);
        private UPhoneme? first, last;
        private int count;

        internal static NotePhonemes For(UVoicePart part) {
            var index = cache.GetValue(part, static _ => new NotePhonemes());
            var phones = part.phonemes;
            int size = phones?.Count ?? 0;
            if (index.count == size && (size == 0 ||
                (ReferenceEquals(phones![0], index.first) && ReferenceEquals(phones[^1], index.last)))) {
                return index;
            }
            index.ranges.Clear();
            index.count = size;
            index.first = size == 0 ? null : phones![0];
            index.last = size == 0 ? null : phones![^1];
            for (int i = 0; i < size; i++) {
                var parent = phones![i].Parent;
                if (parent == null) continue;
                int start = index.ranges.TryGetValue(parent, out var range) ? range.first : i;
                index.ranges[parent] = (start, i);
            }
            return index;
        }

        internal bool HasError(UVoicePart part, UNote note) {
            if (note.Error) return true;
            if (part.phonemes == null) return false;
            if (!ranges.TryGetValue(note, out var range)) {
                return part.PhonemesUpToDate && !note.lyric.StartsWith("+") && !note.lyric.StartsWith("-");
            }
            for (int i = range.first; i <= range.last; i++) {
                var phone = part.phonemes[i];
                if (phone.Parent == note && phone.Error) return true;
            }
            return false;
        }

        internal int LastIndex(UNote note) => ranges.TryGetValue(note, out var range) ? range.last : -1;
    }
}
