using System;
using System.Diagnostics;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.Wave;

namespace OpenUtau.Classic {
    public static class NativeTool {
        enum Kind { Library, Executable, WslLibrary, WslExecutable }

        public static bool IsSharedObject(string? path) =>
            string.Equals(Path.GetExtension(path), ".so", StringComparison.OrdinalIgnoreCase);

        public static void Validate(string path) => Inspect(path);

        static Kind Inspect(string path) {
            using var stream = File.OpenRead(path);
            Span<byte> magic = stackalloc byte[4];
            stream.ReadExactly(magic);
            if (magic.SequenceEqual("\u007fELF"u8) && (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())) {
                bool wsl = OperatingSystem.IsWindows();
                bool exe = NativeLibraryEntry.IsElfExecutable(stream, wsl ? RuntimeInformation.OSArchitecture : RuntimeInformation.ProcessArchitecture);
                if (wsl) return exe ? Kind.WslExecutable : Kind.WslLibrary;
                return exe ? Kind.Executable : Kind.Library;
            }
            if (OperatingSystem.IsWindows() && magic.StartsWith("MZ"u8)) {
                stream.Position = 0;
                using var pe = new PEReader(stream);
                var headers = pe.PEHeaders;
                var arch = headers.CoffHeader.Machine switch {
                    Machine.Amd64 => Architecture.X64,
                    Machine.Arm64 => Architecture.Arm64,
                    Machine.I386 => Architecture.X86,
                    _ => (Architecture?)null,
                };
                if (headers.IsDll && headers.CorHeader == null && arch == RuntimeInformation.ProcessArchitecture) return Kind.Library;
            }
            if (OperatingSystem.IsMacOS() && BitConverter.ToUInt32(magic) is 0xfeedfacf or 0xbebafeca or 0xbfbafeca) {
                return Kind.Library;
            }
            throw new BadImageFormatException($"{Path.GetFileName(path)}: incompatible native library ({RuntimeInformation.RuntimeIdentifier}).");
        }

        internal static void Run(string file, string role, string[] args, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            file = Path.GetFullPath(file);
            var kind = Inspect(file);
            var symbols = NativeLibraryEntry.Symbols(role);
            if (kind is Kind.WslLibrary or Kind.WslExecutable) {
                WslTool.Run(file, symbols, args, kind == Kind.WslExecutable, token);
            } else if (kind == Kind.Executable && OperatingSystem.IsLinux()) {
                File.SetUnixFileMode(file, File.GetUnixFileMode(file) | UnixFileMode.UserExecute);
                var start = new ProcessStartInfo(file) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(file)! };
                foreach (string arg in args) start.ArgumentList.Add(arg);
                using var process = Process.Start(start) ?? throw new InvalidOperationException($"Failed to start {file}.");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromMinutes(5));
                try {
                    process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
                } catch (OperationCanceledException) {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    token.ThrowIfCancellationRequested();
                    throw new TimeoutException(file);
                }
                if (process.ExitCode != 0) throw new InvalidOperationException($"{file}: exit code {process.ExitCode}.");
            } else {
                NativeLibraryEntry.Invoke(file, symbols, args, token);
            }
            token.ThrowIfCancellationRequested();
        }

        internal static void CheckOutput(string path) {
            using var reader = new WaveFileReader(path);
            if (reader.WaveFormat.SampleRate != 44100 || reader.WaveFormat.Channels != 1 || reader.SampleCount == 0) {
                throw new InvalidDataException($"Expected non-empty 44100 Hz mono WAV: {path}");
            }
        }
    }
}
