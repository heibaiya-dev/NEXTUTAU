using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Classic {
    class UnixWavtool : IWavtool {
        readonly string filePath;
        readonly string name;

        public UnixWavtool(string filePath, string basePath) {
            this.filePath = filePath;
            name = Path.GetRelativePath(basePath, filePath);
        }

        public float[] Concatenate(List<ResamplerItem> resamplerItems, string tempPath, CancellationTokenSource cancellation) {
            var token = cancellation.Token;
            token.ThrowIfCancellationRequested();
            bool native = NativeTool.IsSharedObject(filePath);
            ClassicRenderer.PrepareResamples(native ? resamplerItems.Where(item => !item.phone.direct) : resamplerItems, token);
            File.Delete(tempPath);
            if (native) {
                File.Delete(tempPath + ".whd");
                File.Delete(tempPath + ".dat");
            }

            // Only the append step depends on previous phones; never reorder it.
            foreach (var item in resamplerItems) {
                token.ThrowIfCancellationRequested();
                if (native) {
                    NativeTool.Run(filePath, "wavtool", NativeArguments.Append(item, tempPath), token);
                    continue;
                }
                string parameters = GenerateParameters(item, tempPath);
                ProcessRunner.Run(filePath, parameters, Log.Logger, workDir: PathManager.Inst.CachePath, timeoutMs: 5 * 60 * 1000);
            }

            string whdFile = tempPath + ".whd";
            string datFile = tempPath + ".dat";

            if (File.Exists(whdFile) && File.Exists(datFile)) {
                using (var outStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write))
                {
                    foreach (string file in new[] { whdFile, datFile })
                    {
                        using (var inStream = new FileStream(file, FileMode.Open, FileAccess.Read))
                        {
                            inStream.CopyTo(outStream);
                        }
                    }
                }

                File.Delete(whdFile);
                File.Delete(datFile);
            }

            if (native) NativeTool.CheckOutput(tempPath);
            using var wavStream = Core.Format.Wave.OpenFile(tempPath);
            return Core.Format.Wave.GetMonoSamples(wavStream);
        }

        string GenerateParameters(ResamplerItem item, string tempPath) {
            string envelope = item.GetWavtoolEnvelope();
            string dur = $"{item.phone.duration:G999}@{item.phone.adjustedTempo:G999}{(item.durCorrection >= 0 ? "+" : "")}{item.durCorrection}";

            if (item.phone.direct) {
                return $"\"{tempPath}\" \"{item.outputFile}\" {item.offset} {item.phone.durationMs:F1} {envelope}";
            }
            
            return $"\"{tempPath}\" \"{item.outputFile}\" {item.skipOver} {dur} {envelope}";
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int chmod(string pathname, int mode);

        public void CheckPermissions() {
            if (OS.IsWindows() || NativeTool.IsSharedObject(filePath) || !File.Exists(filePath)) {
                return;
            }
            int mode = (7 << 6) | (5 << 3) | 5;
            chmod(filePath, mode);
        }

        public override string ToString() => name;
    }
}
