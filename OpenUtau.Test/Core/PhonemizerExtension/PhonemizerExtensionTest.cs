#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using OpenUtau.Api;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Nu;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;
using Mode = OpenUtau.Core.PhonemizerExtension.PhonemizerExtensionMode;

namespace OpenUtau.Core.PhonemizerExtension.Tests {
    public class PhonemizerExtensionTest {
        static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
        static readonly AgentModelConfiguration Model = new("https://unit.invalid/v1", "test-model", "test-key", true) {
            Id = "independent-model",
        };

        sealed class Bank : USinger {
            public override string Id { get; }
            public override string Location => "private-bank-folder/" + Id;
            public override USingerType SingerType { get; }
            public override IList<UOto> Otos { get; } = new List<UOto>();
            public Bank(string id = "private-singer", USingerType type = USingerType.Classic) {
                Id = id;
                SingerType = type;
                found = loaded = true;
                foreach (string alias in new[] { "k", "a", "k a", "zh/k", "zh/a", "SP", "ka2Power" }) {
                    Otos.Add(UOto.OfDummy(alias));
                }
            }
            public override bool TryGetOto(string phoneme, out UOto oto) {
                oto = SingerType == USingerType.DiffSinger ? UOto.OfDummy(phoneme)
                    : Otos.FirstOrDefault(o => o.Alias == phoneme)!;
                return oto != null;
            }
            public override bool TryGetMappedOto(string phoneme, int tone, string color, out UOto oto) =>
                TryGetOto(phoneme == "ka2" && tone == 62 && color == "Power" ? "ka2Power" : phoneme, out oto);
        }

        static Phonemizer.Note Note(string lyric = "未识别") => new() {
            lyric = lyric, position = 1920, tone = 60, duration = 480,
        };

        static Phonemizer.Result Original(params string[] aliases) => new() {
            phonemes = aliases.Select((alias, i) => new Phonemizer.Phoneme {
                phoneme = alias, position = i * 50,
            }).ToArray(),
        };

        static PronunciationGap Gap(USinger singer, Phonemizer.Note note, string model = "id", string tag = "ZH") {
            var empty = Original();
            return Assert.IsType<PronunciationGap>(PronunciationGap.Detect(singer,
                new DefaultPhonemizer { Tag = tag }, note, ref empty, Mode.Normal, model));
        }

        [Fact]
        public void OffByDefaultAndNeverUsesChatAsAnImplicitFallback() {
            var prefs = new Preferences.SerializablePreferences();
            Assert.Equal(Mode.Off, prefs.PhonemizerExtensionMode);
            Assert.Empty(prefs.PhonemizerExtensionModelId);
            Assert.False(new ExtensionSettings(Mode.Off, "model").Enabled);
            Assert.False(new ExtensionSettings((Mode)88, "model").Enabled);
            Assert.False(new ExtensionSettings(Mode.Active, "").Enabled);
            Assert.True(new ExtensionSettings(Mode.Normal, "model").Enabled);
        }

        [Fact]
        public void HonorsHintsControlLyricsAndExistingHitsInBothModes() {
            var singer = new Bank();
            var plugin = new DefaultPhonemizer();
            var hinted = Note();
            hinted.phoneticHint = "manual";
            foreach (var mode in new[] { Mode.Normal, Mode.Active }) {
                foreach (var note in new[] { hinted, Note(""), Note("+~"), Note("R"), Note("SP"), Note("-"), Note("?alias") }) {
                    var result = Original("unknown");
                    Assert.Null(PronunciationGap.Detect(singer, plugin, note, ref result, mode, "id"));
                    Assert.Equal("unknown", Assert.Single(result.phonemes).phoneme);
                }
                var valid = Original("k", "a");
                var existing = valid.phonemes;
                Assert.Null(PronunciationGap.Detect(singer, plugin, Note(), ref valid, mode, "id"));
                Assert.Same(existing, valid.phonemes);
            }
            singer.Otos.Clear();
            var missing = Original("unknown");
            Assert.Null(PronunciationGap.Detect(singer, plugin, Note(), ref missing, Mode.Active, "id"));
        }

        [Fact]
        public void RespectsSubbankShiftColorAlternateAndUsesLocalMatchesFirst() {
            var singer = new Bank();
            var note = Note();
            note.phonemeAttributes = [new() { index = 0, toneShift = 2, alternate = 2, voiceColor = "Power" }];
            var result = Original("ka");
            var original = result.phonemes;
            Assert.Null(PronunciationGap.Detect(singer, new DefaultPhonemizer(), note, ref result, Mode.Normal, "id"));
            Assert.Equal("ka2Power", Assert.Single(result.phonemes).phoneme);
            Assert.Equal("ka", original[0].phoneme);
            Assert.Equal("ka2Power", Assert.Single(Gap(singer, note).Validate(["ka"])!));
            var empty = Original();
            Assert.Null(PronunciationGap.Detect(singer, new DefaultPhonemizer(), Note("k a"), ref empty, Mode.Normal, "id"));
            Assert.Equal("k a", Assert.Single(empty.phonemes).phoneme);
        }

        [Theory]
        [InlineData("走", "た", "a ぞ", "o う")]
        [InlineData("zoU", "た", "a ぞ", "o う")]
        [InlineData("tSoU", "い", "i ちょ", "o う")]
        [InlineData("zh:men", "い", "i め", "e ん")]
        [InlineData("3 N", "う", "e ん", null)]
        [InlineData("t", "い", "i t", null)]
        [InlineData("o息 R", "い", "o R息", null)]
        public void JapaneseVcvUsesLocalMixedAliasesAndShortTails(string lyric, string previous, string first, string? second) {
            var singer = new Bank();
            singer.Otos.Add(UOto.OfDummy(first));
            if (second != null) singer.Otos.Add(UOto.OfDummy(second));
            var plugin = new DefaultPhonemizer { Tag = "JA VCV", Language = "JA" };
            var original = Original("error");
            var gap = PronunciationGap.Detect(singer, plugin, Note(lyric), ref original, Mode.Normal,
                "model", Note(previous), 80);
            Assert.Null(gap);
            Assert.Equal(first, original.phonemes[0].phoneme);
            Assert.Equal(0, original.phonemes[0].position);
            if (second != null) {
                Assert.Equal(second, original.phonemes[1].phoneme);
                Assert.Equal(400, original.phonemes[1].position);
            } else Assert.Single(original.phonemes);
        }

        [Fact]
        public void JapaneseVcvKeepsHandEditedTailsAndOverrides() {
            var singer = new Bank();
            singer.Otos.Add(UOto.OfDummy("a ぼ"));
            singer.Otos.Add(UOto.OfDummy("o う"));
            var plugin = new DefaultPhonemizer { Tag = "JA VCV", Language = "JA" };
            var note = Note("boU");
            note.hasWrittenTail = JapaneseAliasBridge.HasWrittenTail("boU", "う ");
            var original = Original("error");
            Assert.Null(PronunciationGap.Detect(singer, plugin, note, ref original, Mode.Normal, "id", Note("た"), 80));
            Assert.Equal("a ぼ", Assert.Single(original.phonemes).phoneme);
            note.hasManualAlias = true;
            original = Original("error");
            Assert.Null(PronunciationGap.Detect(singer, plugin, note, ref original, Mode.Active, "id", Note("た"), 60));
            Assert.Equal("error", Assert.Single(original.phonemes).phoneme);
        }

        [Fact]
        public void VcvUsesDifferentCacheKeysAndDoesNotChangeRecordedAliases() {
            var singer = new Bank();
            var plugin = new DefaultPhonemizer { Tag = "JA VCV", Language = "JA" };
            var note = Note("zoU");
            var original = Original("error");
            var a = PronunciationGap.Detect(singer, plugin, note, ref original, Mode.Normal, "m", Note("ま"));
            var i = PronunciationGap.Detect(singer, plugin, note, ref original, Mode.Normal, "m", Note("み"));
            Assert.NotEqual(a!.Key, i!.Key);
            singer.Otos.Add(UOto.OfDummy("zoU"));
            Assert.Null(PronunciationGap.Detect(singer, plugin, note, ref original, Mode.Normal, "m", Note("み")));
            Assert.Equal("zoU", Assert.Single(original.phonemes).phoneme);
        }

        [Fact]
        public void OnlyActiveRepairsPartialFailuresAndKeepsTimingIndexesAndExpressions() {
            var singer = new Bank();
            var plugin = new DefaultPhonemizer();
            var original = Original("k", "error", "a");
            original.phonemes[0].position = -60;
            original.phonemes[1].index = 5;
            original.phonemes[1].error = new InvalidOperationException();
            original.phonemes[1].expressions = [new() { abbr = "vel", value = 88 }];
            Assert.Null(PronunciationGap.Detect(singer, plugin, Note(), ref original, Mode.Normal, "id"));
            var gap = PronunciationGap.Detect(singer, plugin, Note(), ref original, Mode.Active, "id")!;
            Assert.Equal(new string?[] { "k", null, "a" }, gap.Slots);
            Assert.Null(gap.Validate(["k", "a"]));
            var fixedPhones = gap.Apply(original, gap.Validate(["k a"])!).phonemes;
            Assert.Equal(new[] { "k", "k a", "a" }, fixedPhones.Select(p => p.phoneme));
            Assert.Equal(new[] { -60, 50, 100 }, fixedPhones.Select(p => p.position));
            Assert.Equal(5, fixedPhones[1].index);
            Assert.Same(original.phonemes[1].expressions, fixedPhones[1].expressions);
            Assert.Null(fixedPhones[1].error);
            Assert.NotNull(original.phonemes[1].error);
            Assert.Equal("error", original.phonemes[1].phoneme);
        }

        [Fact]
        public void WholeWordHandlesNullEmptyAndErrorWithoutTrustingDummyOtos() {
            var singer = new Bank(type: USingerType.DiffSinger);
            Assert.True(singer.TryGetOto("made-up", out _));
            foreach (var input in new[] { default(Phonemizer.Result), Original(), Original(""), Original("error"), Original("made-up") }) {
                var result = input;
                var gap = PronunciationGap.Detect(singer, new DefaultPhonemizer(), Note(), ref result, Mode.Normal, "id")!;
                Assert.Null(gap.Validate(["zh/k", "made-up"]));
                Assert.Null(gap.Validate(["SP"]));
                Assert.Null(gap.Validate(Enumerable.Repeat("a", 13).ToArray()));
                var output = gap.Apply(result, gap.Validate(["zh/k", "zh/a"])!);
                Assert.Equal(new[] { "zh/k", "zh/a" }, output.phonemes.Select(p => p.phoneme));
                Assert.Equal(new[] { 0, 240 }, output.phonemes.Select(p => p.position));
            }
        }

        [Fact]
        public void KeyIncludesVoicePluginWordModelAndPitchButNotAbsoluteTiming() {
            var bank = new Bank();
            var note = Note();
            string key = Gap(bank, note).Key;
            note.duration = 240;
            note.position += 480;
            Assert.Equal(key, Gap(bank, note).Key);
            Assert.NotEqual(key, Gap(new Bank("other"), note).Key);
            Assert.NotEqual(key, Gap(bank, note, tag: "JA").Key);
            Assert.NotEqual(key, Gap(bank, Note("同音字")).Key);
            Assert.NotEqual(key, Gap(bank, note, model: "other").Key);
            var failed = Original("error");
            Assert.Equal(key, PronunciationGap.Detect(bank, new DefaultPhonemizer { Tag = "ZH" }, note,
                ref failed, Mode.Normal, "id")!.Key);
            note.tone++;
            Assert.NotEqual(key, Gap(bank, note).Key);
            var neural = new Bank(type: USingerType.DiffSinger);
            Assert.Equal(Gap(neural, Note()).Key, Gap(neural, note).Key);
        }

        sealed class Handler : HttpMessageHandler {
            public int Calls;
            public string Body = "";
            public string Answer = "[\"k\",\"a\"]";
            public string Finish = "stop";
            public bool Offline;
            public TaskCompletionSource? Hold;
            public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
                Interlocked.Increment(ref Calls);
                Body = await request.Content!.ReadAsStringAsync(token);
                Started.TrySetResult();
                if (Hold != null) await Hold.Task.WaitAsync(token);
                if (Offline) throw new HttpRequestException("offline");
                var json = JsonSerializer.Serialize(new { choices = new[] {
                    new { finish_reason = Finish, message = new { role = "assistant", content = Answer } },
                } });
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }
        }

        [Theory]
        [InlineData("[\"a\"]", "length")]
        [InlineData("[\"k\",\"nonexistent\"]", "stop")]
        [InlineData("[\"k\",null]", "stop")]
        [InlineData("[\"a\\n\"]", "stop")]
        [InlineData("```json\n[\"a\"]\n```", "stop")]
        [InlineData("{\"alias\":\"a\"}", "stop")]
        [InlineData("[]", "stop")]
        public async Task RejectsPartialInvalidOrUnstructuredModelOutput(string answer, string finish) {
            using var http = new HttpClient(new Handler { Answer = answer, Finish = finish });
            var gap = Gap(new Bank(), Note());
            Assert.Null(await PronunciationModel.RequestAsync(gap, Model, CancellationToken.None, http));
        }

        sealed class Clock : TimeProvider {
            public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
            public override DateTimeOffset GetUtcNow() => Now;
        }

        // A manually drained UI queue makes stale replies, cancellation and deduplication deterministic.
        // Each test owns its model transport, cache directory, document and settings.
        sealed class Session : IDisposable {
            readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
            readonly HttpClient http;
            public readonly Handler Server = new();
            public readonly Bank Singer = new();
            public readonly DefaultPhonemizer Plugin = new() { Tag = "ZH", Language = "zh" };
            public readonly Clock Time = new();
            public readonly Channel<Action> Ui = Channel.CreateUnbounded<Action>();
            public readonly List<UVoicePart> Refreshed = new();
            public UProject Project = new();
            public readonly UVoicePart Part;
            public readonly PronunciationQueue Queue;
            public ExtensionSettings Settings = new(Mode.Normal, Model.Id);
            public bool HasModel = true;
            public string FilePath => Path.Combine(directory.FullName, "cache.json");
            public Session() {
                http = new HttpClient(Server);
                Project.tracks[0].Singer = Singer;
                Project.tracks[0].Phonemizer = Plugin;
                Part = AddPart(1920);
                Queue = CreateQueue();
            }
            public UVoicePart AddPart(int position) {
                var part = new UVoicePart { position = position, duration = 960, trackNo = 0 };
                var n = Project.CreateNote(60, 0, 480);
                n.lyric = Note().lyric;
                part.notes.Add(n);
                Project.parts.Add(part);
                return part;
            }
            public PronunciationQueue CreateQueue() => new(FilePath, () => Settings,
                id => HasModel && id == Model.Id ? Model : null, () => Project, a => Ui.Writer.TryWrite(a),
                (_, part) => Refreshed.Add(part), http, Time);
            public Phonemizer.Result Resolve(UVoicePart? part = null, PronunciationQueue? queue = null, int duration = 480) {
                part ??= Part;
                var note = Note();
                note.position = part.position;
                note.duration = duration;
                return (queue ?? Queue).Resolve(Singer, Plugin, note, Original("error"), part, part.NotesTimestampForExtension);
            }
            public async Task DrainNext() => (await Ui.Reader.ReadAsync().AsTask().WaitAsync(Timeout))();
            public async Task FinishRequest() {
                var work = Queue.WhenIdleAsync();
                await DrainNext(); // preflight
                await work.WaitAsync(Timeout);
            }
            public void Dispose() {
                Queue.CancelOutstanding();
                http.Dispose();
                directory.Delete(recursive: true);
            }
        }

        [Fact]
        public async Task DeduplicatesConcurrentMissesRefreshesEachPartAndReusesDiskWithoutCredentials() {
            using var s = new Session();
            var second = s.AddPart(3840);
            var firstPass = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => s.Resolve(i % 2 == 0 ? s.Part : second))));
            Assert.All(firstPass, r => Assert.Equal("error", Assert.Single(r.phonemes).phoneme));
            Assert.Equal(1, s.Queue.Status.Pending);
            Assert.Equal(0, s.Server.Calls);
            await s.FinishRequest();
            Assert.Equal(1, s.Server.Calls);
            Assert.Empty(s.Refreshed);
            await s.DrainNext();
            Assert.Equal(2, s.Refreshed.Count);
            Assert.Contains(s.Part, s.Refreshed);
            Assert.Contains(second, s.Refreshed);
            Assert.Equal(Note().lyric, s.Part.notes.Single().lyric);
            Assert.Equal(1, s.Queue.Status.Entries);
            using var request = JsonDocument.Parse(s.Server.Body);
            var root = request.RootElement;
            Assert.False(root.TryGetProperty("tools", out _));
            Assert.Equal(Model.Model, root.GetProperty("model").GetString());
            Assert.Equal(2, root.GetProperty("messages").GetArrayLength());
            using var prompt = JsonDocument.Parse(root.GetProperty("messages")[1].GetProperty("content").GetString()!);
            Assert.Equal(Note().lyric, prompt.RootElement.GetProperty("lyric").GetString());
            Assert.DoesNotContain(s.Singer.Id, s.Server.Body);
            Assert.DoesNotContain(Model.ApiKey, s.Server.Body);
            var stored = await File.ReadAllTextAsync(s.FilePath);
            Assert.DoesNotContain(Model.ApiKey, stored);
            Assert.DoesNotContain(s.Singer.Id, stored);
            using var saved = JsonDocument.Parse(stored);
            var entry = Assert.Single(saved.RootElement.EnumerateObject());
            Assert.Equal(64, entry.Name.Length);
            Assert.Equal(new[] { "k", "a" }, entry.Value.Deserialize<string[]>());
            var reopened = s.CreateQueue();
            await reopened.WhenIdleAsync().WaitAsync(Timeout);
            var hit = s.Resolve(queue: reopened, duration: 240);
            Assert.Equal(new[] { 0, 120 }, hit.phonemes.Select(p => p.position));
            Assert.Equal(1, s.Server.Calls);
            Assert.False(s.Ui.Reader.TryRead(out _));
            Assert.True(await reopened.ClearAsync());
            Assert.False(File.Exists(s.FilePath));
        }

        [Theory]
        [InlineData("project")]
        [InlineData("part")]
        [InlineData("lyric")]
        [InlineData("singer")]
        [InlineData("hint")]
        [InlineData("mode")]
        public async Task QueuedCompletionDoesNotRefreshObsoleteEdits(string change) {
            using var s = new Session();
            s.Resolve();
            await s.FinishRequest();
            switch (change) {
                case "project": s.Project = new UProject(); break;
                case "part": s.Project.parts.Remove(s.Part); break;
                case "lyric": s.Part.notes.Single().lyric = "changed"; break;
                case "singer": s.Project.tracks[0].Singer = new Bank(); break;
                case "hint": s.Part.notes.Single().GetPhonemeOverride(0).phoneme = "a"; break;
                case "mode": s.Settings = new(Mode.Off, Model.Id); break;
            }
            await s.DrainNext();
            Assert.Empty(s.Refreshed);
        }

        [Fact]
        public async Task RechecksCachedAliasesAfterAnOtoReload() {
            using var s = new Session();
            s.Resolve();
            await s.FinishRequest();
            await s.DrainNext();
            Assert.Equal(2, s.Resolve().phonemes.Length);
            s.Singer.Otos.Remove(s.Singer.Otos.Single(o => o.Alias == "a"));
            s.Server.Answer = "[\"k a\"]";
            Assert.Equal("error", Assert.Single(s.Resolve().phonemes).phoneme);
            await s.FinishRequest();
            await s.DrainNext();
            Assert.Equal(2, s.Server.Calls);
            Assert.Equal(1, s.Queue.Status.Entries);
            Assert.Equal("k a", Assert.Single(s.Resolve().phonemes).phoneme);
        }

        [Fact]
        public async Task SkipsStaleTimestampsAndVerifiesNuLanguageMember() {
            using var s = new Session();
            var other = new Bank("other");
            using var aggregate = new NuSinger(new NuSingerDefinition { Members = [
                new() { Language = "zh", SingerId = s.Singer.Id }, new() { Language = "ja", SingerId = other.Id },
            ] }, new Dictionary<string, USinger> { [s.Singer.Id] = s.Singer, [other.Id] = other });
            s.Project.tracks[0].Singer = aggregate;
            s.Part.notes.Single().lyric = "zh:" + Note().lyric;
            var target = new PronunciationTarget(s.Project, s.Part, s.Part.NotesTimestampForExtension,
                Note().position, Note().tone, Note().lyric, s.Singer, s.Plugin);
            Assert.True(target.IsCurrent(s.Project));
            Assert.False((target with { Timestamp = target.Timestamp + 1 }).IsCurrent(s.Project));
            s.Part.notes.Single().lyric = "ja:" + Note().lyric;
            Assert.False(target.IsCurrent(s.Project));
            s.Resolve();
            await s.FinishRequest();
            Assert.Equal(0, s.Server.Calls);
            Assert.Empty(s.Refreshed);
        }

        [Theory]
        [InlineData("disabled", PhonemizerExtensionOutcome.NoModel)]
        [InlineData("offline", PhonemizerExtensionOutcome.RequestFailed)]
        [InlineData("invented", PhonemizerExtensionOutcome.NoMatch)]
        public async Task FailureBacksOffWithoutNegativeCacheOrValidationLoop(string failure, PhonemizerExtensionOutcome expected) {
            using var s = new Session();
            s.HasModel = failure != "disabled";
            s.Server.Offline = failure == "offline";
            s.Server.Answer = "[\"invented\"]";
            s.Resolve();
            await s.FinishRequest();
            Assert.Equal(expected, s.Queue.Status.LastOutcome);
            Assert.Equal(1, s.Queue.Status.Backoff);
            Assert.False(File.Exists(s.FilePath));
            int calls = s.Server.Calls;
            Assert.Equal(s.HasModel ? 1 : 0, calls);
            Assert.Equal("error", Assert.Single(s.Resolve().phonemes).phoneme);
            Assert.Equal(0, s.Queue.Status.Pending);
            Assert.False(s.Ui.Reader.TryRead(out _));
            s.Time.Now = s.Time.Now.AddMinutes(3);
            s.HasModel = true;
            s.Server.Offline = false;
            s.Server.Answer = "[\"k a\"]";
            s.Resolve();
            await s.FinishRequest();
            await s.DrainNext();
            Assert.Equal(calls + 1, s.Server.Calls);
            Assert.Equal(0, s.Queue.Status.Backoff);
            Assert.Equal("k a", Assert.Single(s.Resolve().phonemes).phoneme);
            Assert.Single(s.Refreshed);
        }

        [Fact]
        public async Task ClearCancelsPendingHttpAndDiscardsLateResults() {
            using var s = new Session();
            s.Server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            s.Resolve();
            var work = s.Queue.WhenIdleAsync();
            await s.DrainNext();
            await s.Server.Started.Task.WaitAsync(Timeout);
            Assert.True(await s.Queue.ClearAsync());
            s.Server.Hold.TrySetResult();
            await work.WaitAsync(Timeout);
            Assert.False(File.Exists(s.FilePath));
            Assert.Equal(default(PhonemizerExtensionStatus), s.Queue.Status);
            Assert.False(s.Ui.Reader.TryRead(out _));
        }
    }
}
