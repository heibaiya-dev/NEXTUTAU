using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Api;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core.Nu {
    internal static class NuPhonemizerRouting {
        // Keep an extender and its parent together. Never pass neighbouring lyrics from a
        // different language into a phonemizer's dictionary, SetUp or transition logic.
        internal static PhonemizerRequest[] Split(PhonemizerRequest request, UTrack track, NuSinger nu,
                Dictionary<string, Phonemizer> cache) {
            var routes = request.notes.Select(group => nu.Resolve(group[0].lyric)).ToArray();
            var runs = new List<PhonemizerRequest>();
            var memberTracks = new Dictionary<(USinger, Phonemizer), UTrack>();
            for (int start = 0; start < routes.Length;) {
                var (member, singer, _) = routes[start];
                int end = start + 1;
                while (end < routes.Length && routes[end].Member == member) end++;
                var run = new PhonemizerRequest {
                    part = request.part, timestamp = request.timestamp, timeAxis = request.timeAxis,
                    singer = singer, noteIndexes = request.noteIndexes[start..end], notes = request.notes[start..end],
                    notePhonemizerIndices = new int[end - start],
                };
                try {
                    if (!singer.Found || !singer.Loaded) {
                        throw new InvalidOperationException($"NU 声库未能加载 {member.Language} 音源 {member.SingerId}");
                    }
                    var phonemizers = new List<Phonemizer>();
                    var indices = new Dictionary<int, int>();
                    for (int i = start; i < end; i++) {
                        run.notes[i - start][0].lyric = routes[i].Lyric;
                        int originalIndex = request.notePhonemizerIndices[i];
                        if (!indices.TryGetValue(originalIndex, out int index)) {
                            var p = originalIndex == 0 ? GetPhonemizer(singer, member, track, cache)
                                : request.phonemizers[originalIndex];
                            indices[originalIndex] = index = phonemizers.Count;
                            phonemizers.Add(p);
                        }
                        run.notePhonemizerIndices[i - start] = index;
                    }
                    run.phonemizers = phonemizers.ToArray();
                    var key = (singer, run.phonemizers[0]);
                    if (!memberTracks.TryGetValue(key, out var memberTrack)) {
                        memberTrack = track.ForNuMember(singer);
                        memberTrack.Phonemizer = run.phonemizers[0];
                        memberTracks.Add(key, memberTrack);
                    }
                    run.memberTrack = memberTrack;
                } catch (Exception error) {
                    // A missing local dependency should only silence the affected language.
                    run.setupError = error;
                }
                runs.Add(run);
                start = end;
            }
            return runs.ToArray();
        }

        private static Phonemizer GetPhonemizer(USinger singer, NuSingerMember member, UTrack track,
                Dictionary<string, Phonemizer> cache) {
            PhonemizerFactory? factory;
            if (!string.IsNullOrEmpty(member.PhonemizerId)) {
                factory = PhonemizerFactory.Get(member.PhonemizerId)
                    ?? throw new InvalidOperationException($"未安装音素器 {member.PhonemizerId}");
            } else {
                Preferences.Default.SingerPhonemizers.TryGetValue(member.SingerId, out var saved);
                factory = PhonemizerFactory.Get(saved ?? "") ?? PhonemizerFactory.Get(singer.DefaultPhonemizer);
                if (factory == null && track.Phonemizer.Language?.Equals(member.Language, StringComparison.OrdinalIgnoreCase) == true) {
                    factory = PhonemizerFactory.Get(track.Phonemizer.Id);
                }
                factory ??= PhonemizerFactory.Get(singer.SingerType switch {
                    USingerType.DiffSinger => typeof(DiffSinger.DiffSingerPhonemizer),
                    USingerType.Enunu => typeof(Enunu.EnunuPhonemizer),
                    USingerType.Voicevox => typeof(Voicevox.VoicevoxPhonemizer),
                    _ => typeof(DefaultPhonemizer),
                });
            }
            string key = $"nu:{singer.Id}:{member.Language}:{factory.Id}";
            if (!cache.TryGetValue(key, out var phonemizer)) {
                phonemizer = factory.Create();
                if (string.IsNullOrWhiteSpace(phonemizer.Language)) phonemizer.Language = member.Language;
                cache[key] = phonemizer;
            }
            return phonemizer;
        }
    }
}
