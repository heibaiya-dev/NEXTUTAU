using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using OpenUtau.Classic;
using OpenUtau.Classic.Hifisampler;
using OpenUtau.Core.SingerHub;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Serilog;
using Microsoft.ML.OnnxRuntime;

namespace OpenUtau.Core.DiffSinger {
    class DiffSingerSinger : USinger {
        public override string Id => voicebank.Id;
        public override string Name => voicebank.Name;
        public override Dictionary<string, string> LocalizedNames => voicebank.LocalizedNames;
        public override IList<string> SearchTerms => voicebank.SearchTerms;
        public override USingerType SingerType => voicebank.SingerType;
        public override string BasePath => voicebank.BasePath;
        public override string Author => voicebank.Author;
        public override string Voice => voicebank.Voice;
        public override string Location => Path.GetDirectoryName(voicebank.File);
        public override string Web => voicebank.Web;
        public override string Version => voicebank.Version;
        public override string OtherInfo => voicebank.OtherInfo;
        public override IList<string> Errors => errors;
        public override string Avatar => voicebank.Image == null ? null : Path.Combine(Location, voicebank.Image);
        public override byte[] AvatarData => avatarData;
        public override string Portrait => voicebank.Portrait == null ? null : Path.Combine(Location, voicebank.Portrait);
        public override float PortraitOpacity => voicebank.PortraitOpacity;
        public override int PortraitHeight => voicebank.PortraitHeight;
        public override string Sample => voicebank.Sample == null ? null : Path.Combine(Location, voicebank.Sample);
        public override string DefaultPhonemizer => voicebank.DefaultPhonemizer;
        public override Encoding TextFileEncoding => voicebank.TextFileEncoding;
        public override IList<USubbank> Subbanks => subbanks;
        public override IList<UOto> Otos => otos;

        Voicebank voicebank;
        List<string> errors = new List<string>();
        public byte[] avatarData;
        List<USubbank> subbanks = new List<USubbank>();
        List<UOto> otos = new List<UOto>();
        Dictionary<string, UOto> otoMap = new Dictionary<string, UOto>();
        public List<string> phonemes = new List<string>();
        Dictionary<string, int> phonemeTokens;
        public Dictionary<string, int> languageIds = new Dictionary<string, int>();
        internal HashSet<string> unvoicedPhonemes = new HashSet<string>(StringComparer.Ordinal);
        public DsConfig dsConfig;
        public ulong acousticHash;
        public InferenceSession acousticSession = null;
        public DsVocoder vocoder = null;
        public DsPitch pitchPredictor = null;
        public DiffSingerSpeakerEmbedManager speakerEmbedManager = null;
        public DsVariance variancePredictor = null;
        bool? pitchUsesExpr;
        /// <summary>
        /// Guards the lazily created native models above: building one, using one and freeing one
        /// are mutually exclusive per singer. Locking the model instances themselves cannot do
        /// that, because the instance to lock does not exist until it has been built and is set to
        /// null when it is freed — so two threads could build the same model at once, or one could
        /// go on using a model a concurrent <see cref="FreeMemory"/> had already disposed. The
        /// result was an access violation inside onnxruntime rather than a managed exception.
        /// </summary>
        public object SessionLock { get; } = new object();
        public bool HasPitchPredictor => File.Exists(Path.Join(Location, "dspitch", "dsconfig.yaml"));
        // 仅作为编辑器的能力提示；真正推理时仍重新检查文件。重新扫描声库时刷新。
        internal bool PitchPredictorAtScan { get; }
        public bool HasVariancePredictor => File.Exists(Path.Join(Location,"dsvariance", "dsconfig.yaml"));

        /// <summary>
        /// Reads <c>dspitch/dsconfig.yaml</c> <c>use_expr</c> without constructing ONNX sessions.
        /// Expression suggestion sync runs on the UI thread when a part opens; loading the pitch
        /// model there has terminated the process with an access violation inside OnnxRuntime.
        /// </summary>
        public bool PitchPredictorUsesExpr {
            get {
                if (pitchPredictor != null) {
                    return pitchPredictor.UseExpr;
                }
                if (pitchUsesExpr.HasValue) {
                    return pitchUsesExpr.Value;
                }
                if (!HasPitchPredictor) {
                    pitchUsesExpr = false;
                    return false;
                }
                try {
                    var path = Path.Join(Location, "dspitch", "dsconfig.yaml");
                    var config = Yaml.DefaultDeserializer.Deserialize<DsConfig>(
                        File.ReadAllText(path, Encoding.UTF8));
                    pitchUsesExpr = config.use_expr;
                } catch (Exception e) {
                    Log.Warning(e, "Failed to read pitch use_expr for {Singer}", Id);
                    pitchUsesExpr = false;
                }
                return pitchUsesExpr.Value;
            }
        }

        public DiffSingerSinger(Voicebank voicebank) {
            this.voicebank = voicebank;
            PitchPredictorAtScan = HasPitchPredictor;
            //Load Avatar
            if (Avatar != null && File.Exists(Avatar)) {
                try {
                    using (var stream = new FileStream(Avatar, FileMode.Open, FileAccess.Read)) {
                        using (var memoryStream = new MemoryStream()) {
                            stream.CopyTo(memoryStream);
                            avatarData = memoryStream.ToArray();
                        }
                    }
                } catch (Exception e) {
                    avatarData = null;
                    Log.Error(e, "Failed to load avatar data.");
                }
            } else {
                avatarData = null;
                Log.Information("Avatar not found");
            }

            subbanks.Clear();
            subbanks.AddRange(voicebank.Subbanks
                .Select(subbank => new USubbank(subbank)));

            //Load diffsinger config of a voicebank
            string configPath = Path.Combine(Location, "dsconfig.yaml");
            bool dsConfigLoaded = false;
            if(configPath != null && File.Exists(configPath)){
                try {
                    dsConfig = Core.Yaml.DefaultDeserializer.Deserialize<DsConfig>(
                        File.ReadAllText(configPath, Encoding.UTF8));
                    dsConfigLoaded = true;
                } catch (Exception e) {
                    Log.Error(e, $"Failed to load dsconfig.yaml for {Name} from {configPath}");
                    errors.Add($"Failed to load dsconfig.yaml: {e.Message}");
                    dsConfig = new DsConfig();
                }
            } else {
                Log.Error($"dsconfig.yaml not found for {Name} at {configPath}");
                errors.Add($"dsconfig.yaml not found at {configPath}");
                dsConfig = new DsConfig();
            }

            if(dsConfigLoaded) {
                //Load phoneme tokens for acoustic model (render-time tokenization)
                string phonemesPath = Path.Combine(Location, dsConfig.phonemes);
                if(phonemesPath != null && File.Exists(phonemesPath)){
                    try {
                        phonemeTokens = DiffSingerUtils.LoadPhonemes(phonemesPath);
                        phonemes = phonemeTokens.Keys.ToList();
                    } catch (Exception e){
                        Log.Error(e, $"Failed to load phoneme tokens for {Name} from {phonemesPath}");
                        errors.Add($"Failed to load phoneme tokens: {e.Message}");
                        phonemeTokens = new Dictionary<string, int>();
                    }
                } else {
                    Log.Error($"phonemes file not found for {Name} at {phonemesPath}");
                    errors.Add($"Phonemes file not found at {phonemesPath}");
                    phonemeTokens = new Dictionary<string, int>();
                }

                //Load language Id if needed
                if(dsConfig.use_lang_id){
                    if(dsConfig.languages == null){
                        Log.Error("\"languages\" field is not specified in dsconfig.yaml");
                        errors.Add("\"languages\" field is not specified in dsconfig.yaml but use_lang_id is true");
                    } else {
                        var langIdPath = Path.Join(Location, dsConfig.languages);
                        try {
                            languageIds = DiffSingerUtils.LoadLanguageIds(langIdPath);
                        } catch (Exception e) {
                            Log.Error(e, $"failed to load language id from {langIdPath}");
                            errors.Add($"Failed to load language IDs: {e.Message}");
                        }
                    }
                }

                LoadUnvoicedPhonemes();
            }

            var dummyOtoSet = new UOtoSet(new OtoSet(), Location);
            foreach (var phone in phonemes) {
                var uOto = UOto.OfDummy(phone);
                if (!otoMap.ContainsKey(uOto.Alias)) {
                    otos.Add(uOto);
                    otoMap.Add(uOto.Alias, uOto);
                } else {
                    //Errors.Add($"oto conflict {Otos[oto.Alias].Set}/{oto.Alias} and {otoSet.Name}/{oto.Alias}");
                }
            }

            found = true;
            loaded = true;
        }

        public override bool TryGetOto(string phoneme, out UOto oto) {
            // We always return true here just not to let OTO get in our way.
            // Phonemizer and acoustic model work independently and both can report missing phonemes by their own,
            // so do other submodules.
            oto = UOto.OfDummy(phoneme);
            return true;
        }

        public override Dictionary<string, UOto> GetSuggestions(string text, bool isAlias) {
            // Acoustic tokens are valid phoneme overrides, not lyric suggestions.
            if (!isAlias) return new Dictionary<string, UOto>();
            string query = (text ?? string.Empty).Replace(" ", "");
            return otoMap.Where(entry => query.Length == 0 ||
                    entry.Key.Replace(" ", "").Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(entry => entry.Key, entry => entry.Value);
        }

        public override byte[] LoadPortrait() {
            return string.IsNullOrEmpty(Portrait)
                ? null
                : File.ReadAllBytes(Portrait);
        }

        void LoadUnvoicedPhonemes() {
            unvoicedPhonemes.Clear();
            string relativePath = string.IsNullOrWhiteSpace(dsConfig.unvoiced_phonemes)
                ? "dsunvoiced.yaml"
                : dsConfig.unvoiced_phonemes.Trim();
            string path = Path.Combine(Location, relativePath);
            if (File.Exists(path)) {
                try {
                    LoadUnvoicedPhonemesFromYaml(File.ReadAllText(path, Encoding.UTF8), path);
                } catch (Exception e) {
                    Log.Error(e, "Failed to load unvoiced phoneme list from {Path}", path);
                    errors.Add($"Failed to load unvoiced phoneme list: {e.Message}");
                }
            }
            if (unvoicedPhonemes.Count == 0 && SingerHubClient.IsLunaiSinger(Location)) {
                if (LunaiDsUnvoicedDefaults.TryLoadPhonemes(unvoicedPhonemes)) {
                    Log.Information(
                        "Loaded {Count} bundled Lunai unvoiced phonemes (fallback for {File})",
                        unvoicedPhonemes.Count, relativePath);
                }
            } else if (unvoicedPhonemes.Count == 0 && !File.Exists(path)) {
                Log.Information("Unvoiced phoneme list not found at {Path}", path);
            }
        }

        void LoadUnvoicedPhonemesFromYaml(string yamlText, string sourceLabel) {
            var config = Core.Yaml.DefaultDeserializer.Deserialize<DsUnvoicedConfig>(yamlText);
            if (config?.phonemes == null) {
                return;
            }
            foreach (var phoneme in config.phonemes) {
                if (string.IsNullOrWhiteSpace(phoneme)) {
                    continue;
                }
                unvoicedPhonemes.Add(phoneme.Trim());
            }
            Log.Information("Loaded {Count} unvoiced phonemes from {Path}", unvoicedPhonemes.Count, sourceLabel);
        }

        public InferenceSession getAcousticSession() {
            // DirectML session creation, Run and disposal must not overlap.
            using var dmlScope = Onnx.EnterDmlScope();
            lock (SessionLock) {
                if (acousticSession is null) {
                    var acousticPath = Path.Combine(Location, dsConfig.acoustic);
                    acousticSession = DiffSingerInference.Load(acousticPath, out acousticHash);
                    acousticRetake = DiffSingerAcousticRetake.Supports(acousticSession)
                        ? RetakeSupport.Supported : RetakeSupport.Unsupported;
                }
                return acousticSession;
            }
        }

        public bool IsAcousticSessionLoaded {
            get { lock (SessionLock) { return acousticSession != null; } }
        }

        public bool IsVocoderLoaded {
            get { lock (SessionLock) { return vocoder != null; } }
        }

        public bool IsVariancePredictorLoaded {
            get { lock (SessionLock) { return variancePredictor != null; } }
        }

        // The note menu runs on the UI thread, including during inference. Publish only
        // the model capability, never a session that FreeMemory could dispose.
        enum RetakeSupport { Unknown, Unsupported, Supported }
        volatile RetakeSupport acousticRetake;
        internal bool? KnownAcousticRetakeSupport => acousticRetake switch {
            RetakeSupport.Unknown => null,
            RetakeSupport.Supported => true,
            _ => false,
        };

        public bool SupportsAcousticRetake {
            get {
                if (acousticRetake == RetakeSupport.Unknown) getAcousticSession();
                return acousticRetake == RetakeSupport.Supported;
            }
        }

        public bool SupportsPhonemeBlend {
            get {
                try {
                    return DiffSingerPhonemeBlend.Supports(getAcousticSession());
                } catch (Exception e) {
                    Log.Warning(e, "Failed to detect phoneme blend support for {Singer}", Name);
                    return false;
                }
            }
        }

        internal string ResolvePhonemeOverride(string alias, string original) {
            if (TryPhonemeTokenize(alias, out _)) return alias;
            // The editor can hide language tags. Only infer one from this exact phone,
            // never from another language in a multilingual bank.
            int separator = original.IndexOf('/');
            if (separator > 0 && !alias.Contains('/')) {
                string tagged = original[..(separator + 1)] + alias;
                if (TryPhonemeTokenize(tagged, out _)) return tagged;
            }
            // A Classic override may survive a singer change. Do not hide a genuine
            // vocabulary mismatch when the phonemizer output is also unsupported.
            return TryPhonemeTokenize(original, out _) ? original : alias;
        }

        public bool TryPhonemeTokenize(string phoneme, out int token) {
            token = 0;
            if (phonemeTokens == null || phonemeTokens.Count == 0) {
                return false;
            }
            return phonemeTokens.TryGetValue(phoneme, out token);
        }

        public DsVocoder getVocoder() {
            // DirectML session creation, Run and disposal must not overlap.
            using var dmlScope = Onnx.EnterDmlScope();
            lock (SessionLock) {
                if(vocoder is null) {
                    if(File.Exists(Path.Join(Location, "dsvocoder", "vocoder.yaml"))) {
                        // Voicebank bundles its own vocoder.
                        vocoder = new DsVocoder(Path.Join(Location, "dsvocoder"));
                    } else if(!string.IsNullOrEmpty(dsConfig.vocoder)) {
                        // The author named a vocoder dependency; use it when installed.
                        var named = Path.Combine(PathManager.Inst.DependencyPath, dsConfig.vocoder);
                        if(File.Exists(Path.Combine(named, "vocoder.yaml"))) {
                            vocoder = new DsVocoder(named);
                        } else {
                            // The named vocoder (e.g. an early "nsf_hifigan") is missing:
                            // fall back to the universal pc-nsf-hifigan so older voicebanks
                            // still render (and gain SHFC). If even that is absent, the install
                            // prompt offers it instead of a stack trace.
                            var pc = HifiVocoder.PackageId;
                            var pcPath = Path.Combine(PathManager.Inst.DependencyPath, pc);
                            if(File.Exists(Path.Combine(pcPath, "vocoder.yaml"))) {
                                vocoder = new DsVocoder(pcPath);
                            } else {
                                throw new MissingPackageException(pc);
                            }
                        }
                    } else {
                        // No vocoder declared; keep the original "download a vocoder" hint.
                        vocoder = new DsVocoder(Path.Combine(PathManager.Inst.DependencyPath, dsConfig.vocoder));
                    }
                }
                return vocoder;
            }
        }

        public DsPitch? getPitchPredictor(){
            // DirectML session creation, Run and disposal must not overlap.
            using var dmlScope = Onnx.EnterDmlScope();
            lock (SessionLock) {
                if(pitchPredictor is null) {
                    if(HasPitchPredictor){
                        try {
                            pitchPredictor = new DsPitch(Path.Join(Location, "dspitch"));
                            pitchUsesExpr = pitchPredictor.UseExpr;
                        } catch (Exception e) {
                            Log.Error(e, "Failed to load pitch predictor for {Singer}", Id);
                            pitchUsesExpr = false;
                            return null;
                        }
                    }
                }
                return pitchPredictor;
            }
        }

        public DiffSingerSpeakerEmbedManager getSpeakerEmbedManager(){
            using var dmlScope = Onnx.EnterDmlScope();
            lock (SessionLock) {
                if(speakerEmbedManager is null) {
                    speakerEmbedManager = new DiffSingerSpeakerEmbedManager(dsConfig, Location);
                }
                return speakerEmbedManager;
            }
        }

        public DsVariance? getVariancePredictor(){
            // DirectML session creation, Run and disposal must not overlap.
            using var dmlScope = Onnx.EnterDmlScope();
            lock (SessionLock) {
                if(variancePredictor is null) {
                    if(HasVariancePredictor){
                        variancePredictor = new DsVariance(Path.Join(Location, "dsvariance"));
                    }
                }
                return variancePredictor;
            }
        }

        public int PhonemeTokenize(string phoneme){
            if(phonemeTokens == null || phonemeTokens.Count == 0){
                throw new Exception(
                    $"Phoneme vocabulary is not loaded for singer \"{Name}\". " +
                    "Please check that dsconfig.yaml and the phonemes file are valid.");
            }
            bool success = phonemeTokens.TryGetValue(phoneme, out int token);
            if(!success){
                throw new Exception($"Phoneme \"{phoneme}\" isn't supported by acoustic model. Please check {Path.Combine(Location, dsConfig.phonemes)}");
            }
            return token;
        }

        readonly ReaderWriterLockSlim renderLifetime = new();
        int renderProfile = -1;

        /// <summary>每句只持有歌手的读租约。换档和释放会话独占写锁，始终先于设备锁和 SessionLock。</summary>
        internal void BeginRender(CancellationToken token) {
            while (true) {
                token.ThrowIfCancellationRequested();
                if (!renderLifetime.TryEnterReadLock(50)) continue;
                if (renderProfile == PerformanceProfile.Level) return;
                renderLifetime.ExitReadLock();
                if (!renderLifetime.TryEnterWriteLock(50)) continue;
                try {
                    int level = PerformanceProfile.Level;
                    if (renderProfile >= 0 && renderProfile != level) ReleaseSessions();
                    renderProfile = level;
                } finally {
                    renderLifetime.ExitWriteLock();
                }
            }
        }

        internal void EndRender() => renderLifetime.ExitReadLock();

        public override void FreeMemory() {
            renderLifetime.EnterWriteLock();
            try {
                ReleaseSessions();
                renderProfile = -1;
            } finally {
                renderLifetime.ExitWriteLock();
            }
        }

        void ReleaseSessions() {
            Log.Information($"Freeing memory for singer {Id}");
            using (Onnx.EnterDmlScope()) {
                lock (SessionLock) {
                    acousticSession?.Dispose();
                    acousticSession = null;
                    vocoder?.Dispose();
                    vocoder = null;
                    pitchPredictor?.Dispose();
                    pitchPredictor = null;
                    variancePredictor?.Dispose();
                    variancePredictor = null;
                    DiffSingerRealCurveScheduler.CancelAll();
                }
            }
        }
    }
}
