using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.Classic {
    public class ToolsManager : SingletonBase<ToolsManager> {
        static object _locker = new object();

        private readonly Dictionary<string, NativeRenderer> nativeRenderers = new();
        private readonly List<IResampler> resamplers = new List<IResampler>();
        private readonly List<IWavtool> wavtools = new List<IWavtool>();
        private readonly Dictionary<string, IResampler> resamplersMap
            = new Dictionary<string, IResampler>();
        private readonly Dictionary<string, IWavtool> wavtoolsMap
            = new Dictionary<string, IWavtool>();

        public List<IResampler> Resamplers {
            get {
                lock (_locker) {
                    return resamplers.ToList();
                }
            }
        }

        public List<IWavtool> Wavtools {
            get {
                lock (_locker) {
                    return wavtools.ToList();
                }
            }
        }

        internal string[] NativeRendererIds {
            get { lock (_locker) return nativeRenderers.Keys.Order(StringComparer.Ordinal).ToArray(); }
        }

        internal NativeRenderer? GetNativeRenderer(string id) {
            lock (_locker) return nativeRenderers.GetValueOrDefault(id);
        }

        // Only resolve project IDs through the registry. Never load an arbitrary path from a USTX.
        void SearchRenderers() {
            nativeRenderers.Clear();
            string root = PathManager.Inst.RenderersPath;
            try {
                Directory.CreateDirectory(root);
                foreach (string path in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true })) {
                    if (!IsNativeTool(path)) continue;
                    string id = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                    nativeRenderers[id] = new NativeRenderer(id, path);
                }
            } catch (Exception e) {
                Log.Error(e, "Failed to search native renderers.");
            }
        }

        static bool IsNativeTool(string path) {
            if (!NativeTool.IsSharedObject(path)) return false;
            try {
                NativeTool.Validate(path);
                return true;
            } catch (Exception e) {
                Log.Warning(e, "Skipping incompatible native tool {File}", path);
                return false;
            }
        }

        IResampler LoadResampler(string filePath, string basePath) {
            if (!File.Exists(filePath)) {
                return null;
            }
            string ext = Path.GetExtension(filePath).ToLower();
            if ((OS.IsWindows() || !string.IsNullOrEmpty(Preferences.Default.WinePath)) && (ext == ".exe" || ext == ".bat")) {
                return new ExeResampler(filePath, basePath);
            } 
            if (IsNativeTool(filePath) || (!OS.IsWindows() && (ext == ".sh" || string.IsNullOrEmpty(ext)))) {
                return new ExeResampler(filePath, basePath);
            }
            return null;
        }

        IWavtool LoadWavtool(string filePath, string basePath) {
            if (!File.Exists(filePath)) {
                return null;
            }
            string ext = Path.GetExtension(filePath).ToLower();
            if ((OS.IsWindows() || !string.IsNullOrEmpty(Preferences.Default.WinePath)) && (ext == ".exe" || ext == ".bat")) {
                return new ExeWavtool(filePath, basePath);
            } 
            if (IsNativeTool(filePath) || (!OS.IsWindows() && (ext == ".sh" || string.IsNullOrEmpty(ext)))) {
                return new UnixWavtool(filePath, basePath);
            }
            return null;
        }

        public void Initialize() {
            lock (_locker) {
                SearchRenderers();
                SearchResamplers();
                SearchWavtools();
            }
        }

        public void SearchResamplers() {
            resamplers.Clear();
            resamplersMap.Clear();
            resamplers.Add(new WorldlineResampler());
            resamplers.Add(new HifisamplerResampler());
            var builtInNames = resamplers.Select(r => r.ToString()).ToHashSet();
            string basePath = PathManager.Inst.ResamplersPath;
            try {
                Directory.CreateDirectory(basePath);
                foreach (var file in Directory.EnumerateFiles(basePath, "*", new EnumerationOptions() {
                    RecurseSubdirectories = true
                })) {
                    var driver = LoadResampler(file, basePath);
                    if (driver == null) {
                        continue;
                    }
                    // A file named like a built-in resampler would replace it in resamplersMap.
                    if (builtInNames.Contains(driver.ToString())) {
                        Log.Warning($"Skipped resampler {file}: name conflict.");
                        continue;
                    }
                    resamplers.Add(driver);
                }
            } catch (Exception e) {
                Log.Error(e, "Failed to search resamplers.");
            }
            foreach (var resampler in resamplers) {
                resamplersMap[resampler.ToString()] = resampler;
            }
        }

        public void SearchWavtools() {
            wavtools.Clear();
            wavtoolsMap.Clear();
            wavtools.Add(new SharpWavtool(true));
            wavtools.Add(new SharpWavtool(false));
            string basePath = PathManager.Inst.WavtoolsPath;
            try {
                Directory.CreateDirectory(basePath);
                foreach (var file in Directory.EnumerateFiles(basePath, "*", new EnumerationOptions() {
                    RecurseSubdirectories = true
                })) {
                    var driver = LoadWavtool(file, basePath);
                    if (driver != null) {
                        wavtools.Add(driver);
                    }
                }
            } catch (Exception e) {
                Log.Error(e, "Failed to search wavtools.");
            }
            foreach (var wavtool in wavtools) {
                wavtoolsMap[wavtool.ToString()] = wavtool;
            }
        }

        public IResampler GetResampler(string name) {
            lock (_locker) {
                if (name != null && resamplersMap.TryGetValue(name, out var resampler)) {
                    return resampler;
                } else {
                    return resamplersMap[WorldlineResampler.name];
                }
            }
        }

        public IWavtool GetWavtool(string name) {
            lock (_locker) {
                if (name != null && wavtoolsMap.TryGetValue(name, out var wavtool)) {
                    return wavtool;
                } else {
                    return wavtoolsMap[SharpWavtool.nameConvergence];
                }
            }
        }
    }
}
