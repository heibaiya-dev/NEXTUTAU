using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using OpenUtau.Classic;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Nu {
    public sealed class NuSinger : USinger, IDisposable {
        sealed record Route(NuSingerMember Member, USinger Singer);

        // Keep the route and a stable identity even when a bank is unavailable. A missing
        // language must never be silently rendered by a different member.
        sealed class MissingSource : USinger {
            public override string Id { get; }
            public override string Name { get; }
            public override IList<string> Errors { get; }
            public override IList<USubbank> Subbanks => Array.Empty<USubbank>();

            public MissingSource(string id, string name, string message) {
                Id = id;
                Name = name;
                Errors = new[] { message };
            }
        }

        readonly NuLanguageRouter router;
        readonly Route[] routes;
        readonly USinger[] embedded;
        readonly object loadLock = new();
        volatile Route primary;
        volatile Dictionary<USinger, string> loadErrors = new(ReferenceEqualityComparer.Instance);
        byte[]? avatarData;
        bool disposed;

        public NuSingerDefinition Definition { get; }
        /// <summary>All found sources, including embedded banks, once per instance.</summary>
        public IEnumerable<USinger> Sources { get; }
        public override string Id { get; }
        public override string Name => string.IsNullOrWhiteSpace(Definition.Name) ? Definition.Id : Definition.Name;
        public override string Author => Definition.Author;
        public override string OtherInfo => Definition.Readme;
        public override string Location => Definition.DirectoryPath;
        public override string BasePath => Path.GetDirectoryName(Location) ?? Location;
        public override string Avatar => Definition.Avatar;
        public override byte[] AvatarData => avatarData!;
        public override string Portrait => Definition.Portrait;
        public override float PortraitOpacity => 0.67f;
        public override USingerType SingerType => primary.Singer.Found ? primary.Singer.SingerType : USingerType.Classic;
        public override string DefaultPhonemizer => string.IsNullOrEmpty(primary.Member.PhonemizerId)
            ? primary.Singer.DefaultPhonemizer ?? string.Empty : primary.Member.PhonemizerId;

        // A member's file watcher can replace its oto data independently of the NU singer.
        public override IList<USubbank> Subbanks => Sources.Where(s => s.Loaded)
            .SelectMany(s => s.Subbanks ?? Array.Empty<USubbank>()).ToArray();
        public override IList<UOto> Otos => Sources.Where(s => s.Loaded).SelectMany(s => s.Otos).ToArray();
        public override IList<string> Errors {
            get {
                var failures = loadErrors;
                var errors = new List<string>();
                foreach (var (member, singer) in routes) {
                    string context = $"[{member.Language}] {singer.Name} ({singer.Id})";
                    if (failures.TryGetValue(singer, out string? message)) {
                        errors.Add($"{context} — {message}");
                    }
                    if (singer.Errors != null) {
                        errors.AddRange(singer.Errors.Select(error => $"{context} — {error}"));
                    }
                }
                return errors;
            }
        }

        public NuSinger(NuSingerDefinition definition, IReadOnlyDictionary<string, USinger> singers) {
            Definition = definition;
            Id = "nu:" + definition.Id;
            router = new NuLanguageRouter(definition.Members);
            var banks = new Dictionary<string, USinger>(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            routes = definition.Members.Select((member, index) => {
                string missingId = $"{Id}:missing:{index}";
                USinger source;
                if (!string.IsNullOrEmpty(member.BankPath)) {
                    try {
                        // Package inspection gives archive-relative paths. Only installed banks
                        // can be opened, never an unrelated folder in the working directory.
                        if (!Path.IsPathFullyQualified(member.BankPath)) {
                            throw new InvalidDataException("Expected an absolute path to an installed voicebank.");
                        }
                        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(member.BankPath));
                        if (!banks.TryGetValue(path, out var bank)) {
                            bank = LoadEmbedded(path);
                            banks.Add(path, bank);
                        }
                        source = bank;
                    } catch (Exception e) {
                        Log.Warning(e, "Failed to open embedded voicebank {Path} for {Singer}", member.BankPath, Id);
                        source = new MissingSource(missingId, member.BankPath, e.Message);
                    }
                } else if (!string.IsNullOrWhiteSpace(member.SingerId) &&
                    singers.TryGetValue(member.SingerId, out var singer) && singer.Found && singer is not NuSinger) {
                    source = singer;
                } else {
                    source = new MissingSource(missingId, member.SingerId, "Source singer not found.");
                }
                return new Route(member, source);
            }).ToArray();
            if (routes.Length == 0) {
                routes = new[] { new Route(new NuSingerMember(),
                    new MissingSource($"{Id}:missing", Name, "No language members configured.")) };
            }
            primary = routes.FirstOrDefault(r => r.Singer.Found) ?? routes[0];
            found = primary.Singer.Found;
            embedded = banks.Values.ToArray();
            Sources = routes.Select(r => r.Singer).Where(s => s.Found)
                .Distinct<USinger>(ReferenceEqualityComparer.Instance).ToArray();
        }

        USinger LoadEmbedded(string path) {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            string relative = string.IsNullOrEmpty(Location) ? path : Path.GetRelativePath(Location, path);
            var voicebank = new Voicebank {
                IdOverride = $"{Id}:bank:{relative.Replace(Path.DirectorySeparatorChar, '/')}",
            };
            VoicebankLoader.LoadInfo(voicebank, Path.Combine(path, VoicebankLoader.kCharTxt),
                string.IsNullOrEmpty(Location) ? path : Location);
            return ClassicSingerLoader.CreateSinger(voicebank);
        }

        /// <summary>Resolve before phonemization. Check Singer.Found and Singer.Loaded for this language.</summary>
        public (NuSingerMember Member, USinger Singer, string Lyric) Resolve(string lyric) {
            var (index, text) = router.Resolve(lyric);
            var route = routes[index];
            return (route.Member, route.Singer, text);
        }

        public override void EnsureLoaded() => Load(false);
        public override void Reload() => Load(true);

        void Load(bool reload) {
            lock (loadLock) {
                if (disposed || !Found || (!reload && Loaded)) {
                    return;
                }
                var failures = new Dictionary<USinger, string>(ReferenceEqualityComparer.Instance);
                foreach (var source in Sources) {
                    try {
                        if (reload && source.Loaded) {
                            source.Reload();
                        } else {
                            source.EnsureLoaded();
                        }
                        // Some loaders report failure through Loaded without throwing.
                        if (!source.Loaded) {
                            failures[source] = "Source singer failed to load.";
                        }
                    } catch (Exception e) {
                        failures[source] = e.Message;
                        Log.Warning(e, "Failed to load {Source} for {Singer}", source.Id, Id);
                    }
                }
                loadErrors = failures;
                avatarData = ReadImage(Avatar);
                var ready = routes.FirstOrDefault(r => r.Singer.Loaded && !failures.ContainsKey(r.Singer));
                primary = ready ?? primary;
                loaded = ready != null;
            }
        }

        static byte[]? ReadImage(string path) {
            try {
                return File.Exists(path) ? File.ReadAllBytes(path) : null;
            } catch (Exception e) {
                Log.Warning(e, "Failed to read singer image {Path}", path);
                return null;
            }
        }

        public override byte[] LoadPortrait() => ReadImage(Portrait)!;

        public override bool TryGetOto(string phoneme, out UOto oto) => Lookup(phoneme, null, null, out oto);
        public override bool TryGetMappedOto(string phoneme, int tone, out UOto oto) => Lookup(phoneme, tone, null, out oto);
        public override bool TryGetMappedOto(string phoneme, int tone, string color, out UOto oto) =>
            Lookup(phoneme, tone, color, out oto);

        bool Lookup(string phoneme, int? tone, string? color, out UOto oto) {
            var (_, source, text) = Resolve(phoneme);
            if (!source.Loaded) {
                oto = null!;
                return false;
            }
            if (tone == null) {
                return source.TryGetOto(text, out oto);
            }
            return color == null ? source.TryGetMappedOto(text, tone.Value, out oto)
                : source.TryGetMappedOto(text, tone.Value, color, out oto);
        }

        public override Dictionary<string, UOto> GetSuggestions(string text, bool isAlias) {
            var (_, source, query) = Resolve(text);
            if (!source.Loaded) {
                return new();
            }
            var results = source.GetSuggestions(query, isAlias);
            if (isAlias || string.IsNullOrEmpty(text) || query == text) {
                return results;
            }
            // Accepting a lyric suggestion should retain the explicit language choice.
            string prefix = text[..(text.Length - query.Length)];
            return results.ToDictionary(kv => prefix + kv.Key, kv => kv.Value);
        }

        // The manager tracks registered sources separately, since other tracks can use them.
        public override void FreeMemory() {
            lock (loadLock) {
                if (loaded) {
                    foreach (var source in embedded) {
                        source.FreeMemory();
                    }
                }
                avatarData = null;
                loaded = false;
            }
        }

        public void Dispose() {
            lock (loadLock) {
                if (disposed) {
                    return;
                }
                disposed = true;
                FreeMemory();
                foreach (var source in embedded.OfType<IDisposable>()) {
                    source.Dispose();
                }
            }
        }
    }
}
