using System;
using System.IO;
using System.Threading.Tasks;

namespace OpenUtau.Core.Api
{
    public class PhonemizerInstaller
    {
        public static void Install(string filePath) {
            using var source = File.OpenRead(filePath);
            InstallAsync(source, Path.GetFileName(filePath), replace: true).GetAwaiter().GetResult();
        }

        // A partial copy must never be picked up by the startup DLL scan.
        public static async Task InstallAsync(Stream source, string fileName, bool replace) {
            if (Path.GetFileName(fileName) != fileName || !fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) {
                throw new InvalidDataException(fileName);
            }
            string root = PathManager.Inst.PluginsPath;
            Directory.CreateDirectory(root);
            string temporary = Path.Combine(root, $".{Guid.NewGuid():N}.installing");
            try {
                await using (var target = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        bufferSize: 81920, useAsync: true)) {
                    await source.CopyToAsync(target).ConfigureAwait(false);
                    target.Flush(flushToDisk: true);
                }
                File.Move(temporary, Path.Combine(root, fileName), replace);
            } finally {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }
}