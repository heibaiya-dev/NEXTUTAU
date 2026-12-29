using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using NAudio.Flac;
using NAudio.Vorbis;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NLayer.NAudioSupport;
using NWaves.Signals;

namespace OpenUtau.Core.Format {
    public static class Wave {
        public static Func<string, WaveStream> OverrideMp3Reader;

        public static WaveStream OpenFile(string filepath) {
            var ext = Path.GetExtension(filepath);
            byte[] buffer = new byte[128];
            string tag = "";
            using (var stream = File.Open(filepath, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                if (stream.CanSeek) {
                    stream.Read(buffer, 0, 128);
                    tag = System.Text.Encoding.UTF8.GetString(buffer.AsSpan(0, 4));
                }
            }
            if (tag == "RIFF") {
                return new WaveFileReader(filepath);
            }
            if (ext == ".mp3") {
                if (OverrideMp3Reader != null) {
                    return OverrideMp3Reader(filepath);
                }
                return new Mp3FileReaderBase(filepath, wf => new Mp3FrameDecompressor(wf));
            }
            if (tag == "OggS") {
                string text = System.Text.Encoding.ASCII.GetString(buffer);
                if (text.Contains("vorbis")) {
                    return new VorbisWaveReader(filepath);
                }
                if (text.Contains("OpusHead")) {
                    return new OpusOggWaveReader(filepath);
                }
            }
            if (tag == "fLaC") {
                return new FlacReader(filepath);
            }
            if (ext == ".aiff" || ext == ".aif" || ext == ".aifc") {
                return new AiffFileReader(filepath);
            }
            // M4A/AAC: MP4 container has a "ftyp" box at bytes 4–7
            string ftyp = System.Text.Encoding.ASCII.GetString(buffer.AsSpan(4, 4));
            if (ftyp == "ftyp" || ext == ".m4a" || ext == ".mp4") {
#if WINDOWS
                return new MediaFoundationReader(filepath);
#else
                return new AACWaveReader(filepath);
#endif
            }
            throw new Exception("Unsupported audio file format.");
        }

        public static float[] GetStereoSamples(WaveStream waveStream) {
            ISampleProvider provider = waveStream.ToSampleProvider();
            if (provider.WaveFormat.SampleRate != 44100) {
                provider = new WdlResamplingSampleProvider(provider, 44100);
            }
            if (provider.WaveFormat.Channels > 2) {
                provider = provider.ToStereo();
            }
            return GetSamples(provider);
        }

        /// <summary>Writes a 44.1 kHz mono float buffer as a 16-bit WAV — the renderer cache file format.</summary>
        public static void WriteMono16Wav(string path, float[] samples) => WriteMono16(path, samples, false);

        /// <summary>用于写完立即回读的采样器。把实际写出的 PCM16 原位解码到调用方独占的数组。</summary>
        internal static void WriteMono16WavAndReadBack(string path, float[] samples) => WriteMono16(path, samples, true);

        static void WriteMono16(string path, float[] samples, bool readBack) {
            using var writer = new WaveFileWriter(path, new WaveFormat(44100, 16, 1));
            byte[] pcm = ArrayPool<byte>.Shared.Rent(32 * 1024);
            try {
                for (int start = 0; start < samples.Length;) {
                    int count = Math.Min(pcm.Length / 2, samples.Length - start);
                    var block = samples.AsSpan(start, count);
                    int i = 0;
                    if (Vector.IsHardwareAccelerated && BitConverter.IsLittleEndian) {
                        var scale = new Vector<float>(short.MaxValue);
                        var data = MemoryMarshal.Cast<byte, short>(pcm.AsSpan());
                        for (; i <= count - Vector<short>.Count; i += Vector<short>.Count) {
                            var a = new Vector<float>(block[i..]);
                            var b = new Vector<float>(block[(i + Vector<float>.Count)..]);
                            var lo = Vector.ConvertToInt32(Vector.Clamp(a, -Vector<float>.One, Vector<float>.One) * scale);
                            var hi = Vector.ConvertToInt32(Vector.Clamp(b, -Vector<float>.One, Vector<float>.One) * scale);
                            Vector.Narrow(lo, hi).CopyTo(data[i..]);
                            if (readBack) {
                                (Vector.ConvertToSingle(lo) * (1f / 32768)).CopyTo(block[i..]);
                                (Vector.ConvertToSingle(hi) * (1f / 32768)).CopyTo(block[(i + Vector<float>.Count)..]);
                            }
                        }
                    }
                    for (; i < count; i++) {
                        var s = (short)(Math.Clamp(block[i], -1f, 1f) * short.MaxValue);
                        pcm[i * 2] = (byte)s;
                        pcm[i * 2 + 1] = (byte)(s >> 8);
                        if (readBack) block[i] = s * (1f / 32768);
                    }
                    writer.Write(pcm, 0, count * 2);
                    start += count;
                }
            } finally {
                ArrayPool<byte>.Shared.Return(pcm);
            }
        }

        /// <summary>动态处理前的干声可能超过 0 dBFS。保留浮点峰值，避免缓存命中后出现削波。</summary>
        internal static void WriteMonoFloatWav(string path, float[] samples) {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                using (var writer = new WaveFileWriter(temp, WaveFormat.CreateIeeeFloatWaveFormat(44100, 1))) {
                    if (BitConverter.IsLittleEndian) {
                        byte[] block = ArrayPool<byte>.Shared.Rent(64 * 1024);
                        try {
                            var bytes = MemoryMarshal.AsBytes(samples.AsSpan());
                            while (!bytes.IsEmpty) {
                                int count = Math.Min(bytes.Length, block.Length);
                                bytes[..count].CopyTo(block);
                                writer.Write(block, 0, count);
                                bytes = bytes[count..];
                            }
                        } finally {
                            ArrayPool<byte>.Shared.Return(block);
                        }
                    } else {
                        writer.WriteSamples(samples, 0, samples.Length);
                    }
                }
                File.Move(temp, path, true);
            } catch {
                try { File.Delete(temp); } catch (IOException) { }
                throw;
            }
        }

        /// <summary>已知为 WAV 的渲染缓存无需另开一次文件检测格式。</summary>
        internal static float[] ReadMonoWav(string path) {
            using var reader = new WaveFileReader(path);
            return GetMonoSamples(reader);
        }

        static void DecodePcm16(ReadOnlySpan<short> source, Span<float> dest) {
            int i = 0;
            if (Vector.IsHardwareAccelerated) {
                for (; i <= source.Length - Vector<short>.Count; i += Vector<short>.Count) {
                    Vector.Widen(new Vector<short>(source[i..]), out var lo, out var hi);
                    (Vector.ConvertToSingle(lo) * (1f / 32768)).CopyTo(dest[i..]);
                    (Vector.ConvertToSingle(hi) * (1f / 32768)).CopyTo(dest[(i + Vector<float>.Count)..]);
                }
            }
            for (; i < source.Length; i++) dest[i] = source[i] * (1f / 32768);
        }

        /// <summary>读取渲染用左声道。已知长度的 44.1 kHz WAV 直接解码到结果数组。</summary>
        public static float[] GetMonoSamples(WaveStream stream) {
            var format = stream.WaveFormat;
            if (stream is not WaveFileReader || format.SampleRate != 44100 ||
                    format.Encoding is not (WaveFormatEncoding.Pcm or WaveFormatEncoding.IeeeFloat) ||
                    format.Channels is not (1 or 2) || format.BlockAlign <= 0) {
                return GetSamples(stream.ToSampleProvider().ToMono(1, 0));
            }
            long remaining = (stream.Length - stream.Position) / format.BlockAlign;
            if (remaining is < 0 or > 16_777_216) return GetSamples(stream.ToSampleProvider().ToMono(1, 0));
            float[] samples = new float[(int)remaining];
            int used = 0;
            bool pcm16 = format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 16 && format.BlockAlign == 2;
            bool float32 = format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32 && format.BlockAlign == 4;
            if (BitConverter.IsLittleEndian && format.Channels == 1 && (pcm16 || float32)) {
                int stride = format.BlockAlign;
                byte[] pcm = ArrayPool<byte>.Shared.Rent(64 * 1024);
                try {
                    while (used < samples.Length) {
                        int n = stream.Read(pcm, 0, Math.Min((samples.Length - used) * stride, pcm.Length));
                        if (n < stride) break;
                        if (float32) Buffer.BlockCopy(pcm, 0, samples, used * stride, n);
                        else DecodePcm16(MemoryMarshal.Cast<byte, short>(pcm.AsSpan(0, n)), samples.AsSpan(used));
                        used += n / stride;
                    }
                } finally {
                    ArrayPool<byte>.Shared.Return(pcm);
                }
            } else {
                var provider = stream.ToSampleProvider().ToMono(1, 0);
                while (used < samples.Length) {
                    int n = provider.Read(samples, used, Math.Min(samples.Length - used, 8192));
                    if (n == 0) break;
                    used += n;
                }
            }
            if (used != samples.Length) Array.Resize(ref samples, used);
            return samples;
        }

        public static float[] GetSamples(ISampleProvider sampleProvider) {
            if (sampleProvider.WaveFormat.SampleRate != 44100) {
                sampleProvider = new WdlResamplingSampleProvider(sampleProvider, 44100);
            }
            return ReadSamples(sampleProvider, 44100);
        }

        /// <summary>未知长度或需重采样的音频保留原读取块长，整块复制有效样本。</summary>
        private static float[] ReadSamples(ISampleProvider provider, int blockSize) {
            List<float> samples = [];
            float[] buffer = ArrayPool<float>.Shared.Rent(blockSize);
            try {
                int n;
                while ((n = provider.Read(buffer, 0, blockSize)) > 0) {
                    samples.AddRange(buffer.AsSpan(0, n));
                }
                return [.. samples];
            } finally {
                ArrayPool<float>.Shared.Return(buffer);
            }
        }

        public static DiscreteSignal GetSignal(ISampleProvider sampleProvider) =>
            new DiscreteSignal(sampleProvider.WaveFormat.SampleRate,
                ReadSamples(sampleProvider, sampleProvider.WaveFormat.SampleRate));

        public static float[] BuildPeaks(WaveStream stream, IProgress<int> progress) {
            const double peaksRate = 4000;
            float[] peaks;
            int channels = stream.WaveFormat.Channels;
            double peaksSamples = (int)((double)stream.Length / stream.WaveFormat.BlockAlign / stream.WaveFormat.SampleRate * peaksRate);
            peaks = new float[(int)(peaksSamples + 1) * channels];
            double blocksPerPixel = stream.Length / stream.WaveFormat.BlockAlign / peaksSamples;

            var sampleProvider = stream.ToSampleProvider();

            float[] buffer = new float[128 * 1024];

            int readPos = 0;
            int peaksPos = 0;
            double bufferPos = 0;
            float lmax = 0, lmin = 0, rmax = 0, rmin = 0;
            int lastProgress = 0;
            int n;
            while ((n = sampleProvider.Read(buffer, 0, buffer.Length)) != 0) {
                readPos += n;
                for (int i = 0; i < n; i += channels) {
                    lmax = Math.Max(lmax, buffer[i]);
                    lmin = Math.Min(lmin, buffer[i]);
                    if (channels > 1) {
                        rmax = Math.Max(rmax, buffer[i + 1]);
                        rmin = Math.Min(rmin, buffer[i + 1]);
                    }
                    if (i > bufferPos) {
                        lmax = -lmax; lmin = -lmin; rmax = -rmax; rmin = -rmin; // negate peaks to fipped waveform
                        peaks[peaksPos * channels] = lmax == 0 ? lmin : lmin == 0 ? lmax : (lmin + lmax) / 2;
                        peaks[peaksPos * channels + 1] = rmax == 0 ? rmin : rmin == 0 ? rmax : (rmin + rmax) / 2;
                        peaksPos++;
                        lmax = lmin = rmax = rmin = 0;
                        bufferPos += blocksPerPixel * stream.WaveFormat.Channels;
                    }
                }
                bufferPos -= n;
                int newProgress = (int)((double)readPos * sizeof(float) * 100 / stream.Length);
                if (newProgress != lastProgress) {
                    progress.Report(newProgress);
                }
            }
            return peaks;
        }

        public static void CorrectSampleScale(float[] samples) {
            float max = samples.Max();
            float scale = 1;
            if (max > Math.Pow(2, 23)) {
                scale = (float)Math.Pow(0.5, 31); // 32 bit
            } else if (max > 8) {
                scale = (float)Math.Pow(0.5, 15); // 16 bit
            }
            for (int i = 0; i < samples.Length; i++) {
                samples[i] *= scale;
            }
        }
    }
}
