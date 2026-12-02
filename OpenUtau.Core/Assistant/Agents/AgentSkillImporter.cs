using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using YamlDotNet.RepresentationModel;

namespace OpenUtau.Core.Assistant.Agents {
    /// <summary>Imports only text documents. No files from a ZIP or Git tree are extracted or run.</summary>
    public sealed class AgentSkillImporter(AgentSkillRegistry registry) {
        const int MaxDocumentBytes = 64 * 1024, MaxSkills = 128, MaxEntries = 4096;
        const int MaxZipBytes = 64 * 1024 * 1024;
        static readonly UTF8Encoding Utf8 = new(false, true);
        sealed record Document(string Name, string Description, string Body);
        public sealed record Result(IReadOnlyList<string> Imported, IReadOnlyList<string> Skipped);

        public Result ImportFile(string path, CancellationToken token = default) {
            using var file = File.OpenRead(path);
            var documents = new List<Document>();
            switch (Path.GetExtension(path).ToLowerInvariant()) {
                case ".md": documents.Add(Parse(ReadText(file, MaxDocumentBytes, token), Path.GetFileNameWithoutExtension(path), Path.GetFileName(Path.GetDirectoryName(path)))); break;
                case ".zip":
                    if (file.Length > MaxZipBytes) throw new InvalidDataException("技能 ZIP 不能超过 64 MiB。");
                    using (var zip = new ZipArchive(file)) {
                        if (zip.Entries.Count > MaxEntries) throw new InvalidDataException("ZIP 内的文件太多。");
                        foreach (var entry in zip.Entries.Where(entry => IsSkillPath(entry.FullName))) {
                            token.ThrowIfCancellationRequested();
                            if (documents.Count >= MaxSkills) throw new InvalidDataException("一个压缩包最多包含 128 个 SKILL.md。");
                            if (entry.Length > MaxDocumentBytes || (entry.ExternalAttributes >> 16 & 0xf000) == 0xa000)
                                throw new InvalidDataException("不接受过大的技能正文或符号链接。");
                            using var content = entry.Open();
                            documents.Add(Parse(ReadText(content, MaxDocumentBytes, token), "SKILL", Parent(entry.FullName)));
                        }
                    }
                    break;
                default: throw new ArgumentException("请选择 Markdown 技能文件（.md）或 ZIP 压缩包。");
            }
            return Save(documents, token);
        }

        public async Task<Result> ImportGitAsync(string url, CancellationToken cancellationToken = default) {
            if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host.Length == 0
                || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
                throw new ArgumentException("只支持公开的 HTTPS Git 仓库地址，不要在地址里填写密钥。");
            var folder = Directory.CreateTempSubdirectory("nextutau-skill-import-");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(90));
            var token = deadline.Token;
            try {
                await Git(folder.FullName, 256 * 1024, token, "clone", "--depth", "1", "--no-checkout", "--no-recurse-submodules", "--", uri.AbsoluteUri, "repo").ConfigureAwait(false);
                string repo = Path.Combine(folder.FullName, "repo");
                string tree = await Git(repo, 1024 * 1024, token, "ls-tree", "-r", "-z", "HEAD").ConfigureAwait(false);
                var documents = new List<Document>();
                foreach (var row in tree.Split('\0', StringSplitOptions.RemoveEmptyEntries)) {
                    int tab = row.IndexOf('\t');
                    if (tab < 0 || !IsSkillPath(row[(tab + 1)..])) continue;
                    var metadata = row[..tab].Split(' ');
                    if (metadata.Length != 3 || metadata[0] is not ("100644" or "100755") || metadata[1] != "blob") continue;
                    if (documents.Count >= MaxSkills) throw new InvalidDataException("一个仓库最多包含 128 个 SKILL.md。");
                    string content = await Git(repo, MaxDocumentBytes, token, "cat-file", "blob", metadata[2]).ConfigureAwait(false);
                    documents.Add(Parse(content, "SKILL", Parent(row[(tab + 1)..]) ?? Path.GetFileNameWithoutExtension(uri.AbsolutePath.TrimEnd('/'))));
                }
                return Save(documents, token);
            } catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
                throw new InvalidOperationException("克隆 Git 仓库超时，请检查网络后重试。");
            } finally {
                try { folder.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        static async Task<string> Git(string dir, int maxBytes, CancellationToken token, params string[] args) {
            var info = new ProcessStartInfo("git") { WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string setting in new[] { "protocol.allow=never", "protocol.https.allow=always", "credential.helper=", "http.followRedirects=false", "core.hooksPath=" + Path.Combine(dir, "disabled-hooks") }) {
                info.ArgumentList.Add("-c"); info.ArgumentList.Add(setting);
            }
            foreach (string arg in args) info.ArgumentList.Add(arg);
            foreach (var key in info.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray()) info.Environment.Remove(key);
            info.Environment["GIT_TERMINAL_PROMPT"] = "0";
            info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            info.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
            Process process;
            try { process = Process.Start(info) ?? throw new InvalidOperationException("无法启动 Git。"); }
            catch (Win32Exception) { throw new InvalidOperationException("没有找到 Git，请先安装 Git 并把它加入 PATH。"); }
            using (process) {
                var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
                try {
                    var data = await ReadLimited(process.StandardOutput.BaseStream, maxBytes, token).ConfigureAwait(false);
                    await process.WaitForExitAsync(token).ConfigureAwait(false);
                    await drain.ConfigureAwait(false);
                    if (process.ExitCode != 0) throw new InvalidOperationException("无法读取 Git 仓库。请检查地址、权限或网络。");
                    return Utf8.GetString(data);
                } finally { if (!process.HasExited) { try { process.Kill(entireProcessTree: true); await process.WaitForExitAsync().ConfigureAwait(false); } catch (InvalidOperationException) { } } }
            }
        }

        static async Task<byte[]> ReadLimited(Stream input, int max, CancellationToken token) {
            var buffer = new byte[8192];
            using var output = new MemoryStream();
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0) {
                if (output.Length + read > max) throw new InvalidDataException("技能来源内容超出大小限制。");
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }
        static string ReadText(Stream stream, int max, CancellationToken token) => Utf8.GetString(ReadLimited(stream, max, token).GetAwaiter().GetResult());
        static string? Parent(string name) => name.Split('/').Reverse().Skip(1).FirstOrDefault();
        static bool IsSkillPath(string path) {
            var parts = path.Split('/');
            return !path.Contains('\\') && parts.All(part => part.Length > 0 && part is not ("." or ".."))
                && parts[^1].Equals("SKILL.md", StringComparison.OrdinalIgnoreCase);
        }
        static Document Parse(string text, string fallback, string? parent) {
            using var input = new StringReader(text.TrimStart('\uFEFF'));
            string title = fallback.Equals("SKILL", StringComparison.OrdinalIgnoreCase) ? parent ?? "imported-skill" : fallback;
            string? first = input.ReadLine(), description = null, explicitName = null;
            string body = text.TrimStart('\uFEFF');
            if (first == "---") {
                var header = new StringBuilder();
                string? line;
                while ((line = input.ReadLine()) != null && line != "---") header.AppendLine(line);
                if (line != "---" || header.Length > 8192) throw new InvalidDataException("技能的 YAML 文件头不完整或太长。");
                var yaml = new YamlStream();
                try { yaml.Load(new StringReader(header.ToString())); }
                catch (YamlDotNet.Core.YamlException) { throw new InvalidDataException("技能的 YAML 文件头格式无效。"); }
                if (yaml.Documents.FirstOrDefault()?.RootNode is YamlMappingNode map) {
                    string? Scalar(string key) => map.Children.TryGetValue(new YamlScalarNode(key), out var value) && value is YamlScalarNode scalar ? scalar.Value : null;
                    explicitName = Scalar("name"); description = Scalar("description");
                }
                body = input.ReadToEnd();
            }
            if (string.IsNullOrWhiteSpace(body) || body.Contains('\0')) throw new InvalidDataException("技能正文为空或无效。");
            if (explicitName != null && !AgentSkillRegistry.IsValidName(explicitName.Trim())) throw new InvalidDataException("技能 name 必须是合法的小写英文标识。");
            string id = explicitName?.Trim() ?? string.Concat(title.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')).Trim('-');
            if (explicitName == null && id.Length > 48) id = id[..48].TrimEnd('-');
            if (!AgentSkillRegistry.IsValidName(id)) id = "imported-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Utf8.GetBytes(body)))[..10].ToLowerInvariant();
            string summary = string.Join(' ', (description ?? "从外部导入的技能").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();
            if (summary.Length > 256) summary = summary[..256];
            return new(id, summary.Length > 0 ? summary : "从外部导入的技能", body);
        }
        Result Save(List<Document> documents, CancellationToken token) {
            if (documents.Count == 0) throw new InvalidDataException("未找到 SKILL.md。");
            var existing = registry.GetSkills().Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
            var added = new List<string>(); var skipped = new List<string>();
            foreach (var document in documents) {
                token.ThrowIfCancellationRequested();
                if (!existing.Add(document.Name)) { skipped.Add(document.Name); continue; }
                registry.Save(document.Name, document.Description, document.Body, enabled: false, overwrite: false);
                added.Add(document.Name);
            }
            return new(added, skipped);
        }
    }
}
