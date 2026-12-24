using System;
using System.IO;
using System.Threading.Tasks;
using NAudio.Wave;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using Xunit;

namespace OpenUtau.Core.SignalChain {
    public class WavePreparationTest {
        static async Task<UWavePart> LoadWave(UProject project, int channels) {
            string path = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid()}.wav");
            try {
                using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(44100, channels))) {
                    var samples = new float[44100 * channels];
                    for (int i = 0; i < samples.Length; i++) {
                        samples[i] = (i % 251 + 1) / 256f;
                    }
                    writer.WriteSamples(samples, 0, samples.Length);
                }
                var part = new UWavePart { FilePath = path };
                part.Load(project);
                await part.Peaks;
                project.parts.Add(part);
                return part;
            } finally {
                File.Delete(path);
            }
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task PlaybackAndRangeExportShareUnmodifiedSource(int channels) {
            var project = new UProject();
            var part = await LoadWave(project, channels);
            var source = part.Samples;
            var copy = part.GetTrimmedSamples(project).pcm;
            Assert.NotSame(source, copy);
            Assert.Equal(source, copy);
            copy[0] = 0;
            Assert.NotEqual(0f, source[0]);
            copy[0] = source[0];

            var playback = new MixPlanner();
            var export = new MixPlanner();
            RenderCancellation? liveRender = null, offlineRender = null;
            var live = new RenderEngine(project).RenderMixdown(
                TaskScheduler.Default, ref liveRender, wait: false, applyMixFx: true, playback).Item1;
            var offline = new RenderEngine(project, 480, 720).RenderMixdown(
                TaskScheduler.Default, ref offlineRender, wait: true, applyMixFx: true, export).Item1;

            // Read the same interior frames after a seek and from a bounded export, past both fades.
            var player = new MasterAdapter(live);
            player.SetPosition(44100);
            var writer = new ExportAdapter(offline, 500, 750);
            var played = new float[2048];
            var exported = new float[2048];
            Assert.Equal(played.Length, player.Read(played, 0, played.Length));
            Assert.Equal(exported.Length, writer.Read(exported, 0, exported.Length));
            var (left, right) = MusicMath.PanToChannelVolumes(0);
            int sample = (22050 + 512) * channels;
            Assert.Equal(copy[sample] * left, played[1024]);
            Assert.Equal(copy[sample + channels - 1] * right, played[1025]);
            Assert.Equal(played[1024..], exported[1024..]);
            Assert.Equal(copy, source);
            Assert.Same(source, Assert.Single(playback.GetTrackSource(0).CurrentSlots).Data.Buffer);
            Assert.Same(source, Assert.Single(export.GetTrackSource(0).CurrentSlots).Data.Buffer);
        }

        [Theory]
        [InlineData(120, 0, 0, 0)]
        [InlineData(0, 120, 0, 0)]
        [InlineData(0, 0, 120, 0)]
        [InlineData(0, 0, 0, 120)]
        [InlineData(120, 120, 480, 480)]
        public async Task EditsUsePrivatePcmAndUndoRestoresSource(int skip, int trim, int fadeIn, int fadeOut) {
            var project = new UProject();
            var part = await LoadWave(project, 2);
            var original = (float[])part.Samples.Clone();
            var planner = new MixPlanner();
            SampleSlot Restart() {
                part.Validate(new ValidateOptions(), project, project.tracks[0]);
                planner.BeginSession([planner.PrepareWave(part, project)]);
                return Assert.Single(planner.GetTrackSource(0).CurrentSlots);
            }

            var first = Restart();
            Assert.Same(first.Data, Restart().Data);
            (part.skip, part.trim, part.fadein, part.fadeout) = (skip, trim, fadeIn, fadeOut);
            var edited = Restart();
            Assert.NotSame(part.Samples, edited.Data.Buffer);
            Assert.Equal(part.GetTrimmedSamples(project).pcm, edited.Data.Buffer);
            Assert.Same(edited.Data, Restart().Data);
            Assert.Equal(original, first.Data.Buffer);
            Assert.Equal(original, part.Samples);

            part.skip = part.trim = part.fadein = part.fadeout = 0;
            part.position = 480;
            var moved = Restart();
            Assert.Equal(44100, moved.StereoStart);
            Assert.Same(part.Samples, moved.Data.Buffer);
        }
    }
}
