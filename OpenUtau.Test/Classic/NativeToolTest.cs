using System;
using System.IO;
using System.Runtime.InteropServices;
using Xunit;

namespace OpenUtau.Classic {
    public class NativeToolTest {
        [Fact]
        public void WindowsSoRequiresNativePeDllForThisProcess() {
            if (!OperatingSystem.IsWindows()) return;
            var dir = Directory.CreateTempSubdirectory("nextutau-so-");
            try {
                string path = Path.Combine(dir.FullName, "本机 工具.SO");
                File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), path);
                Assert.True(NativeTool.IsSharedObject(path));
                NativeTool.Validate(path);

                File.Copy(typeof(NativeTool).Assembly.Location, path, overwrite: true);
                Assert.Throws<BadImageFormatException>(() => NativeTool.Validate(path));
                File.WriteAllBytes(path, "MZ"u8.ToArray());
                Assert.Throws<BadImageFormatException>(() => NativeTool.Validate(path));
            } finally {
                dir.Delete(true);
            }
        }

        [Fact]
        public void WindowsRejectsEvenSameArchitectureElfBeforeInstall() {
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
            var dir = Directory.CreateTempSubdirectory("nextutau-elf-");
            try {
                string path = Path.Combine(dir.FullName, "foreign.so");
                // ELF64, x86-64, ET_DYN with one PT_DYNAMIC segment.
                byte[] elf = new byte[64 + 56];
                "\u007fELF\u0002\u0001\u0001"u8.CopyTo(elf);
                elf[16] = 3;
                elf[18] = 62;
                elf[32] = 64;
                elf[54] = 56;
                elf[56] = 1;
                elf[64] = 2;
                File.WriteAllBytes(path, elf);
                var error = Assert.Throws<BadImageFormatException>(() => NativeTool.Validate(path));
                Assert.Contains("Windows", error.Message);
            } finally {
                dir.Delete(true);
            }
        }
    }
}
