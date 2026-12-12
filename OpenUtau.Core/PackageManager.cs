using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;
using SharpCompress.Archives;
using SharpCompress.Readers;
using OpenUtau.Core.Util;

namespace OpenUtau.Core {
    public class RegistryMirror {
        public string url = string.Empty;
        public string hash = string.Empty;
    }
    public class RegistryVersion {
        public string version = string.Empty;
        public RegistryMirror[] mirrors = [];
    }
    public class RegistrySoftware {
        public string id = string.Empty;
        public Dictionary<string, string> names = new Dictionary<string, string>();
        public string category = string.Empty;
        public string[] developers = [];
        public string homepage_url = string.Empty;
        public string download_page_url = string.Empty;
        public string[] tags = [];
        public RegistryVersion[] versions = [];

        public string LocalizedName() {
            if (names.TryGetValue("en", out var n)) return n;
            if (names.Values.FirstOrDefault() is string v) return v;
            return id;
        }
    }

    public class OudepEntrypoint {
        /// <summary>
        /// Loader type that determines how this entry point is processed.
        /// E.g. "ThemeLoader", "DllLoader".
        /// </summary>
        public string loader = string.Empty;

        /// <summary>
        /// Path local to the package root pointing to the entry point file.
        /// </summary>
        public string path = string.Empty;
    }

    public class OudepMetadata {
        public string id = string.Empty;
        [Obsolete] public string? name = null;
        public string version = string.Empty;
        public string description = string.Empty;
        [Obsolete] public string @class = string.Empty;
        public OudepEntrypoint[] entrypoints = [];
    }

    public class PackageManager : SingletonBase<PackageManager> {
        public const string OudepExt = ".oudep";
        const string registryUrl = "https://openutau.github.io/svs-index/registry/v1/softwares/all.json";

        /// <summary>
        /// The RMVPE package as the registry lists it (same URL and hash), for when the registry itself
        /// can't be reached: it is hosted on GitHub Pages, which isn't reachable from every network.
        /// </summary>
        public static RegistrySoftware BuiltinRmvpe { get; } = new RegistrySoftware {
            id = "rmvpe",
            tags = ["oudep"],
            versions = [
                new RegistryVersion {
                    version = "230917",
                    mirrors = [
                        new RegistryMirror {
                            url = "https://github.com/yqzhishen/RMVPE/releases/download/230917/rmvpe.oudep",
                            hash = "sha256:186194e1fdfbf7c19366b90d79642caef0f785f12f56b2ec54994a364c494682",
                        },
                    ],
                },
            ],
        };

        public async Task<List<RegistrySoftware>> FetchRegistryAsync(CancellationToken token = default) {
            using var client = new HttpClient();
            client.DefaultRequestHeaders.Add("Accept", "application/json");
            client.DefaultRequestHeaders.Add("User-Agent", "OpenUtau");
            client.Timeout = TimeSpan.FromSeconds(30);
            using var response = await client.GetAsync(registryUrl, token);
            response.EnsureSuccessStatusCode();
            string body = await response.Content.ReadAsStringAsync(token);

            List<RegistrySoftware> list = new List<RegistrySoftware>();
            try {
                var root = JToken.Parse(body);
                var items = root["items"];
                if (items != null && items.Type == JTokenType.Array) {
                    list = items.ToObject<List<RegistrySoftware>>() ?? new List<RegistrySoftware>();
                }
            } catch (Exception e) {
                Log.Warning(e, "Failed to parse registry JSON");
                list = new List<RegistrySoftware>();
            }

            return list.Where(s => s.tags != null && s.tags.Contains("oudep")).ToList();
        }

        public class InstalledEntrypoint {
            public OudepMetadata Package { get; set; } = null!;
            public OudepEntrypoint Entrypoint { get; set; } = null!;
            public string PackagePath { get; set; } = string.Empty;
            public string EntrypointPath => Path.Combine(PackagePath, Entrypoint.path);
        }

        public Task<List<InstalledEntrypoint>> GetInstalledEntrypointsAsync() => Task.Run(GetInstalledEntrypoints);

        public List<InstalledEntrypoint> GetInstalledEntrypoints() {
            var list = new List<InstalledEntrypoint>();
            var depPath = PathManager.Inst.DependencyPath;
            if (!Directory.Exists(depPath)) {
                return list;
            }
            foreach (var dir in Directory.GetDirectories(depPath)) {
                list.AddRange(GetEntrypoints(dir));
            }
            return list;
        }

        /// <summary>
        /// Reads the entry points of the package extracted in <paramref name="dir"/>.
        /// </summary>
        public static List<InstalledEntrypoint> GetEntrypoints(string dir) {
            var list = new List<InstalledEntrypoint>();
            OudepMetadata? metadata = null;
            var yamlPath = Path.Combine(dir, "oudep.yaml");
            if (!File.Exists(yamlPath)) {
                // Not a package: e.g. a folder holding a model the user placed by hand, or one left
                // behind by a download that failed. Nothing to read, and nothing worth an error.
                return list;
            }
            try {
                using var reader = new StreamReader(yamlPath, Encoding.UTF8);
                metadata = Core.Yaml.DefaultDeserializer.Deserialize<OudepMetadata>(reader) ?? new OudepMetadata();
                if (string.IsNullOrEmpty(metadata.id)) {
                    metadata.id = Path.GetFileName(dir);
                }
                if (string.IsNullOrEmpty(metadata.version)) {
                    metadata.version = string.Empty;
                }
            } catch (Exception e) {
                Log.Error(e, "Failed to read oudep.yaml in {dir}", dir);
                return list;
            }

            // Collect entry points from the entrypoints array
            if (metadata.entrypoints != null) {
                foreach (var ep in metadata.entrypoints) {
                    try {
                        if (string.IsNullOrEmpty(ep.loader) || string.IsNullOrEmpty(ep.path)) {
                            Log.Warning("Skipping entrypoint in package {id} with empty loader or path", metadata.id);
                            continue;
                        }
                        list.Add(new InstalledEntrypoint {
                            Package = metadata,
                            Entrypoint = ep,
                            PackagePath = dir,
                        });
                    } catch (Exception e) {
                        Log.Error(e, "Failed to load entrypoint '{path}' in package {id}", ep.path, metadata.id);
                    }
                }
            }

            // Fallback: if no entrypoints defined but @class is set, treat the package root as a single entry point
            if ((metadata.entrypoints == null || metadata.entrypoints.Length == 0) && !string.IsNullOrEmpty(metadata.@class)) {
                try {
                    list.Add(new InstalledEntrypoint {
                        Package = metadata,
                        Entrypoint = new OudepEntrypoint { loader = metadata.@class, path = string.Empty },
                        PackagePath = dir,
                    });
                } catch (Exception e) {
                    Log.Error(e, "Failed to load fallback @class entrypoint in package {id}", metadata.id);
                }
            }
            return list;
        }

        public async Task<List<OudepMetadata>> GetInstalledAsync() {
            var list = new List<OudepMetadata>();
            var depPath = PathManager.Inst.DependencyPath;
            if (!Directory.Exists(depPath)) {
                return list;
            }
            return await Task.Run(() => {
                var dirs = Directory.GetDirectories(depPath);
                var results = dirs.Select(dir => {
                    var yamlPath = Path.Combine(dir, "oudep.yaml");
                    if (!File.Exists(yamlPath)) {
                        return null;
                    }
                    try {
                        using var reader = new StreamReader(yamlPath, Encoding.UTF8);
                        var metadata = Core.Yaml.DefaultDeserializer.Deserialize<OudepMetadata>(reader) ?? new OudepMetadata();
                        if (string.IsNullOrEmpty(metadata.id)) {
                            metadata.id = Path.GetFileName(dir);
                        }
                        if (string.IsNullOrEmpty(metadata.version)) {
                            metadata.version = string.Empty;
                        }
                        return metadata;
                    } catch (Exception e) {
                        Log.Error($"Failed to read oudep.yaml in {dir} {e}");
                        return null;
                    }
                }).Where(r => r != null).Select(r => r!).ToList();
                return results;
            });
        }

        static string GetSha256Hex(byte[] data) {
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(data);
            var sb = new StringBuilder();
            foreach (var b in hash) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        private class VersionStringComparer : IComparer<string> {
            public int Compare(string? x, string? y) {
                var a = x ?? string.Empty;
                var b = y ?? string.Empty;
                if (Version.TryParse(a, out var va) && Version.TryParse(b, out var vb)) {
                    return va.CompareTo(vb);
                }
                if (Version.TryParse(a, out _)) return 1;
                if (Version.TryParse(b, out _)) return -1;
                return string.Compare(a, b, StringComparison.Ordinal);
            }
        }

        private static readonly IComparer<string> VersionComparer = new VersionStringComparer();

        internal static bool IsValidPackageName(string id) {
            if (id.Contains("..") || Path.IsPathRooted(id)) return false;
            return !Path.GetInvalidFileNameChars().Any(c => id.Contains(c));
        }

        private static bool IsValidRelativePath(string path) {
            if (string.IsNullOrEmpty(path)) return false;
            if (path.Contains("..") || Path.IsPathRooted(path)) return false;
            return !Path.GetInvalidPathChars().Any(c => path.Contains(c));
        }

        public static string GetLatestVersionString(RegistryVersion[] versions) {
            if (versions == null || versions.Length == 0) return string.Empty;
            return versions.OrderByDescending(v => v.version, VersionComparer).First().version;
        }

        public async Task InstallAsync(RegistrySoftware software, IProgress<int>? progress = null, CancellationToken token = default) {
            ArgumentNullException.ThrowIfNull(software);
            if (software.versions == null || software.versions.Length == 0) throw new ArgumentException("No versions available");
            var version = software.versions.OrderByDescending(v => v.version, VersionComparer).First();
            if (version.mirrors == null || version.mirrors.Length == 0) throw new ArgumentException("No mirrors available");
            var mirror = version.mirrors[0];
            string cacheDir = PathManager.Inst.CachePath;
            Directory.CreateDirectory(cacheDir);
            var data = await DownloadAsync(mirror, progress, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            using (var ms = new MemoryStream(data)) {
                await InstallFromStreamAsync(ms, software.id, version.version).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Proxies in front of GitHub, for networks where github.com is unreachable (it is blackholed,
        /// not refused, in parts of mainland China). Only tried after the direct download fails, and the
        /// SHA-256 from the registry is verified whatever the source, so a proxy cannot swap the file.
        /// </summary>
        static readonly string[] GitHubProxies = {
            "https://ghfast.top/",
            "https://gh-proxy.com/",
            "https://ghproxy.net/",
        };

        static bool IsGitHub(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Host == "github.com" || uri.Host == "raw.githubusercontent.com");

        static IEnumerable<string> CandidateUrls(string url) {
            // Once a direct GitHub download has failed, it will fail for every other package too.
            if (!githubBlocked || !IsGitHub(url)) {
                yield return url;
            }
            if (!IsGitHub(url)) {
                yield break;
            }
            foreach (var proxy in GitHubProxies) {
                yield return proxy + url;
            }
        }

        static volatile bool githubBlocked;

        static bool HashMatches(string hash, byte[] data) {
            if (string.IsNullOrEmpty(hash) || !hash.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
            return string.Equals(hash.Substring("sha256:".Length), GetSha256Hex(data), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The start of a download has to arrive at a usable speed, or the source is abandoned:
        /// a blackholed host doesn't refuse the connection, it trickles bytes, which no idle timeout catches.
        /// The first megabyte (or the whole package) is timed: 20 s from GitHub itself (about 50 KB/s),
        /// 60 s from a proxy.
        /// </summary>
        const int StartupBytes = 1024 * 1024;

        static async Task ReadStartupAsync(Stream source, Stream destination, long? contentLength,
                TimeSpan window, CancellationToken token) {
            int wanted = contentLength is > 0 && contentLength < StartupBytes ? (int)contentLength.Value : StartupBytes;
            var buffer = new byte[wanted];
            int filled = 0;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(window);
            try {
                while (filled < buffer.Length) {
                    int read = await source.ReadAsync(buffer.AsMemory(filled), deadline.Token).ConfigureAwait(false);
                    if (read == 0) {
                        break;
                    }
                    filled += read;
                }
            } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
                throw new TimeoutException("The package download is too slow to start.");
            }
            destination.Write(buffer, 0, filled);
        }

        async Task<byte[]> DownloadAsync(RegistryMirror mirror, IProgress<int>? progress, CancellationToken token) {
            Exception? error = null;
            bool hashFailed = false;
            foreach (var url in CandidateUrls(mirror.url)) {
                bool direct = url == mirror.url;
                try {
                    using var client = new HttpClient();
                    // Headers only: the body is read under the idle timeout of CopyPackageAsync.
                    // A blocked GitHub never answers, so don't wait long before trying a proxy.
                    client.Timeout = direct && IsGitHub(url)
                        ? TimeSpan.FromSeconds(20)
                        : TimeSpan.FromSeconds(45);
                    using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    var contentLength = response.Content.Headers.ContentLength;
                    using var responseStream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    using var ms = new MemoryStream();
                    // A blackholed host doesn't refuse the connection: it trickles a few bytes a
                    // minute, which no idle timeout catches. GitHub itself gets the short window.
                    await ReadStartupAsync(responseStream, ms, contentLength,
                            direct ? TimeSpan.FromSeconds(20) : TimeSpan.FromSeconds(60), token)
                        .ConfigureAwait(false);
                    await CopyPackageAsync(responseStream, ms, contentLength, progress, TimeSpan.FromSeconds(45), token).ConfigureAwait(false);
                    var data = ms.ToArray();
                    if (!HashMatches(mirror.hash, data)) {
                        hashFailed = true;
                        error = new InvalidDataException("Downloaded file hash does not match expected value");
                        Log.Warning("Package hash mismatch from {Url}", url);
                        continue;
                    }
                    return data;
                } catch (Exception e) when (!token.IsCancellationRequested
                    && e is HttpRequestException or IOException or OperationCanceledException or TimeoutException) {
                    // HttpClient's own timeout surfaces as TaskCanceledException without the user's token.
                    Log.Warning(e, "Package download failed from {Url}", url);
                    if (direct && IsGitHub(url)) {
                        githubBlocked = true;
                    }
                    error = e;
                }
            }
            throw new IOException(
                "无法下载软件包，官方地址和镜像都失败了，请检查网络后重试。"
                + (hashFailed ? "（下载的文件校验未通过。）" : string.Empty),
                error);
        }

        // ResponseHeadersRead bypasses HttpClient.Timeout while reading the body.
        internal static async Task CopyPackageAsync(Stream source, Stream destination, long? contentLength,
                IProgress<int>? progress, TimeSpan idleTimeout, CancellationToken token) {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            var buffer = new byte[81920];
            long total = 0;
            int previous = 0;
            if (contentLength is > 0) progress?.Report(0);
            try {
                while (true) {
                    idle.CancelAfter(idleTimeout);
                    int read = await source.ReadAsync(buffer.AsMemory(), idle.Token).ConfigureAwait(false);
                    idle.CancelAfter(Timeout.InfiniteTimeSpan);
                    if (read == 0) break;
                    destination.Write(buffer, 0, read);
                    total += read;
                    if (contentLength is > 0) {
                        int percent = (int)Math.Min(99, total * 100.0 / contentLength.Value);
                        if (percent > previous) progress?.Report(previous = percent);
                    }
                }
            } catch (OperationCanceledException e) when (idle.IsCancellationRequested && !token.IsCancellationRequested) {
                throw new TimeoutException("The package download stopped receiving data. Please retry.", e);
            }
            token.ThrowIfCancellationRequested();
            progress?.Report(100);
        }

        public async Task UninstallAsync(string id) {
            if (string.IsNullOrEmpty(id)) throw new ArgumentNullException(nameof(id));
            var basePath = Path.Combine(PathManager.Inst.DependencyPath, id);
            if (!Directory.Exists(basePath)) return;
            try {
                await Task.Run(() => Directory.Delete(basePath, true));
            } catch (Exception e) {
                Log.Warning(e, "Failed to uninstall dependency {id}", id);
                throw;
            } finally {
                DocManager.Inst.ExecuteCmd(new PackagesChangedNotification());
            }
        }

        public async Task InstallFromFileAsync(string archivePath) {
            using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read);
            await InstallFromStreamAsync(stream, string.Empty, string.Empty);
        }

        public async Task InstallFromStreamAsync(Stream stream, string expectedId, string expectedVersion) {
            using var archive = ArchiveFactory.OpenArchive(stream, new ReaderOptions());
            DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, "Installing dependency"));
            var metadataEntry = archive.Entries.FirstOrDefault(e => e.Key == "oudep.yaml");
            if (metadataEntry == null) {
                throw new ArgumentException("Missing oudep.yaml");
            }
            OudepMetadata metadata;
            using (var entryStream = metadataEntry.OpenEntryStream()) {
                using var reader = new StreamReader(entryStream, Encoding.UTF8);
                metadata = Core.Yaml.DefaultDeserializer.Deserialize<OudepMetadata>(reader);
            }
            if (!string.IsNullOrEmpty(expectedId) && metadata.id != expectedId ||
                !string.IsNullOrEmpty(expectedVersion) && metadata.version != expectedVersion) {
                throw new ArgumentException("Archive metadata does not match expected id/version");
            }
            var id = metadata.id;
            if (string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(metadata.name)) {
                id = metadata.name;
            }
            if (string.IsNullOrEmpty(id) || !IsValidPackageName(id)) {
                throw new ArgumentException("Invalid package id");
            }

            // Validate entrypoints if present
            if (metadata.entrypoints != null && metadata.entrypoints.Length > 0) {
                foreach (var ep in metadata.entrypoints) {
                    if (string.IsNullOrEmpty(ep.loader)) {
                        throw new ArgumentException($"Entrypoint is missing 'loader' field: {ep.path}");
                    }
                    if (string.IsNullOrEmpty(ep.path) || !IsValidRelativePath(ep.path)) {
                        throw new ArgumentException($"Invalid entrypoint path: {ep.path}");
                    }
                }
            } else if (string.IsNullOrEmpty(metadata.@class)) {
                throw new ArgumentException("Missing entrypoints and @class in oudep.yaml");
            }

            await Task.Run(() => {
                var basePath = Path.Combine(PathManager.Inst.DependencyPath, id);
                try {
                    if (Directory.Exists(basePath)) {
                        Directory.Delete(basePath, true);
                    }
                } catch (Exception e) {
                    Log.Error(e, $"Failed to remove old dependency folder {basePath}");
                }
                foreach (var entry in archive.Entries) {
                    if (string.IsNullOrEmpty(entry.Key) || !IsValidRelativePath(entry.Key)) {
                        continue;
                    }
                    var filePath = Path.GetFullPath(Path.Combine(basePath, entry.Key));
                    if (!filePath.StartsWith(Path.GetFullPath(basePath), StringComparison.OrdinalIgnoreCase)) {
                        continue;
                    }
                    var dir = Path.GetDirectoryName(filePath);
                    if (!entry.IsDirectory && !string.IsNullOrEmpty(dir)) {
                        Directory.CreateDirectory(dir);
                        entry.WriteToFile(filePath);
                    }
                }
            });
            DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, $"Installed dependency \"{id}\""));
            DocManager.Inst.ExecuteCmd(new PackagesChangedNotification());
        }

        public string? GetInstalledPath(string id) {
            var path = Path.Combine(PathManager.Inst.DependencyPath, id);
            if (Directory.Exists(path)) {
                return path;
            }
            return null;
        }
    }
}
