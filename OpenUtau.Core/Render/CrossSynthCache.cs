using System;
using System.Collections.Generic;

namespace OpenUtau.Core.Render {
    /// <summary>交叉合成的乐句缓存，按 PCM 大小和访问顺序淘汰。锁内不做渲染、解码或音频复制。</summary>
    internal sealed class CrossSynthCache(long byteBudget) {
        private readonly LinkedList<(string Key, float[] Audio)> order = new();
        private readonly Dictionary<string, LinkedListNode<(string Key, float[] Audio)>> entries = new(StringComparer.Ordinal);
        private long retainedBytes;
        private long revision;

        // Keys begin with the 16-digit phrase hash. Invalidate every voice/quality
        // variant, including a cache miss whose blend is still being computed.
        internal void Invalidate(HashSet<string>? hashes = null) {
            lock (order) {
                ++revision;
                for (var node = order.First; node != null;) {
                    var next = node.Next;
                    if (hashes == null || hashes.Contains(node.Value.Key[..16])) {
                        entries.Remove(node.Value.Key);
                        order.Remove(node);
                        retainedBytes -= node.Value.Audio.LongLength * sizeof(float);
                    }
                    node = next;
                }
            }
        }

        /// <summary>命中时只移动节点，已交给混音器的数组在淘汰后仍然有效。</summary>
        internal bool TryGetValue(string key, out float[] audio) => TryGetValue(key, out audio, out _);

        internal bool TryGetValue(string key, out float[] audio, out long version) {
            lock (order) {
                version = revision;
                if (!entries.TryGetValue(key, out var node)) {
                    audio = [];
                    return false;
                }
                if (node != order.First) {
                    order.Remove(node);
                    order.AddFirst(node);
                }
                audio = node.Value.Audio;
                return true;
            }
        }

        /// <summary>超大乐句只交给当前调用方，避免一次写入挤掉全部短乐句。</summary>
        internal void Put(string key, float[] audio, long? version = null, MixPlanner.RenderTicket? ticket = null) {
            long bytes = audio.LongLength * sizeof(float);
            lock (order) {
                if ((version.HasValue && version != revision) || ticket is { IsCurrent: false }) return;
                if (entries.Remove(key, out var previous)) {
                    order.Remove(previous);
                    retainedBytes -= previous.Value.Audio.LongLength * sizeof(float);
                }
                if (bytes == 0 || bytes > byteBudget) return;
                while (order.Last is { } oldest && (retainedBytes + bytes > byteBudget || order.Count >= 1024)) {
                    order.RemoveLast();
                    entries.Remove(oldest.Value.Key);
                    retainedBytes -= oldest.Value.Audio.LongLength * sizeof(float);
                }
                entries.Add(key, order.AddFirst((key, audio)));
                retainedBytes += bytes;
            }
        }
    }
}
