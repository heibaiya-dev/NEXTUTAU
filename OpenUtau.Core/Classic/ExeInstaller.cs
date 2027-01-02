using System;
using System.IO;
using OpenUtau.Classic;
using OpenUtau.Core;

namespace Classic {
    public enum ExeType { resampler, wavtool, renderer }
    public class ExeInstaller {
        public static void Install(string filePath, ExeType exeType) {
            var extension = Path.GetExtension(filePath).ToLowerInvariant();
            if (extension == ".so") {
                NativeTool.Validate(filePath);
            } else if (extension != ".exe" || exeType == ExeType.renderer) {
                throw new ArgumentException($"Unsupported {exeType} file: {filePath}", nameof(filePath));
            }

            string directory = exeType switch {
                ExeType.renderer => PathManager.Inst.RenderersPath,
                ExeType.resampler => PathManager.Inst.ResamplersPath,
                ExeType.wavtool => PathManager.Inst.WavtoolsPath,
                _ => throw new ArgumentOutOfRangeException(nameof(exeType)),
            };
            Directory.CreateDirectory(directory);
            // Rename within the target directory; never truncate a library mapped by a running process.
            string temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
            try {
                File.Copy(filePath, temporary);
                File.Move(temporary, Path.Combine(directory, Path.GetFileName(filePath)), overwrite: true);
            } finally {
                File.Delete(temporary);
            }
            ToolsManager.Inst.Initialize();
        }
    }
}
