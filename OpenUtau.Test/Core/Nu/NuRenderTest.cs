using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Pipeline;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.Nu {
    public class NuRenderTest {
        sealed class Voice : USinger {
            public override string Id { get; }
            public override USingerType SingerType { get; }
            public override IList<USubbank> Subbanks => [];
            public Voice(string id, USingerType type) { Id = id; SingerType = type; loaded = found = true; }
            public override bool TryGetOto(string phoneme, out UOto oto) {
                oto = UOto.OfDummy(phoneme);
                return true;
            }
        }

        [Fact]
        public void AdjacentNotesUseTheirOwnEnginesAndTheExtenderStaysWithItsParent() {
            var (project, track, part) = PhraseSourceHashTest.BuildFixture();
            using var aggregate = new NuSinger(new NuSingerDefinition {
                Members = [new() { Language = "zh", SingerId = "a" }, new() { Language = "en", SingerId = "b" }],
            }, new Dictionary<string, USinger> {
                ["a"] = new Voice("a", USingerType.Classic), ["b"] = new Voice("b", USingerType.DiffSinger),
            });
            aggregate.EnsureLoaded();
            track.Singer = aggregate;
            track.TrackExpressions.Add(new UExpressionDescriptor("gender", "gen", -100, 100, 0, "g"));
            part.phonemes[1].SetExpression(project, track, "gen", 17);
            track.RendererSettings.renderer = Renderers.WORLDLINE_R;
            track.RendererSettings.Renderer = Renderers.GetOrCreate(Renderers.WORLDLINE_R);
            string[] lyrics = ["风", "light", "zh:ai", "+o"];
            for (int i = 0; i < lyrics.Length; ++i) {
                var phone = part.phonemes[i];
                phone.Parent.lyric = lyrics[i];
                phone.Validate(default, project, track, part, phone.Parent);
                Assert.False(phone.Error);
            }
            var phrases = RenderPhrase.FromPart(project, track, part);
            var phones = phrases.SelectMany(phrase => phrase.phones).ToArray();
            for (int i = 0; i < phones.Length; i++) {
                var phoneme = part.phonemes[i];
                var member = track.ForNuMember(phoneme.MemberSinger!);
                Assert.Equal(phoneme.GetResamplerFlags(project, member), phones[i].flags);
            }
            Assert.Equal(17, Assert.Single(phones[1].flags).Item2);
            Assert.Equal(new[] { "a", "b", "a" }, phrases.Select(p => p.singer.Id));
            Assert.Equal(new[] { Renderers.WORLDLINE_R, Renderers.DIFFSINGER, Renderers.WORLDLINE_R },
                phrases.Select(p => p.renderer.ToString()));
            Assert.Equal(2, phrases.Last().phones.Length);
            Assert.Contains(phrases.Last().notes, n => n.lyric == "ai");
            Assert.Same(aggregate, track.Singer);
        }
    }
}
