using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtau.Core.Nu;
using OpenUtau.Core.Ustx;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    public partial class SingerSetupViewModel : ViewModelBase {
        readonly Encoding[] encodings = VoicebankInstaller.SupportedEncodings;
        readonly string[] types = SingerTypeUtils.SingerTypeFromName.Keys.ToArray();
        CancellationTokenSource? activeCheck;
        VoicebankAnalysis? analysis;

        [Reactive] public partial string ArchiveFilePath { get; set; } = string.Empty;
        [Reactive] public partial string FileName { get; private set; } = string.Empty;
        [Reactive] public partial string Status { get; private set; } = string.Empty;
        [Reactive] public partial string Warning { get; private set; } = string.Empty;
        [Reactive] public partial string SettingsSummary { get; private set; } = string.Empty;
        [Reactive] public partial string Preview { get; private set; } = string.Empty;
        [Reactive] public partial bool IsChecking { get; private set; }
        [Reactive] public partial bool IsNuSinger { get; private set; }
        [Reactive] public partial bool IsIncomplete { get; private set; }
        [Reactive] public partial bool AllowIncomplete { get; set; }
        [Reactive] public partial bool CanInstall { get; private set; }
        [Reactive] public partial int ArchiveEncodingIndex { get; set; }
        [Reactive] public partial int TextEncodingIndex { get; set; }
        [Reactive] public partial int SingerTypeIndex { get; set; }
        public string[] EncodingNames { get; }
        public string[] SingerTypes { get; }

        static string Text(string key) => ThemeManager.GetString("singersetup." + key);
        static string Label(Encoding encoding) => encoding.CodePage switch {
            932 => "Shift-JIS",
            936 => "GBK / GB2312",
            949 => "Korean (CP949)",
            950 => "Big5",
            _ => encoding.WebName.ToUpperInvariant(),
        };

        public SingerSetupViewModel() {
            EncodingNames = encodings.Select(Label).Prepend(Text("automatic")).ToArray();
            SingerTypes = types.Prepend(Text("automatic")).ToArray();
            PropertyChanged += (_, e) => {
                if (e.PropertyName is nameof(ArchiveFilePath) or nameof(ArchiveEncodingIndex)
                    or nameof(TextEncodingIndex) or nameof(SingerTypeIndex)) {
                    _ = CheckAsync();
                } else if (e.PropertyName == nameof(AllowIncomplete)) {
                    CanInstall = analysis != null && (analysis.CanInstall || AllowIncomplete);
                }
            };
        }

        public void CancelCheck() => activeCheck?.Cancel();

        async Task CheckAsync() {
            CancelCheck();
            using var check = new CancellationTokenSource();
            activeCheck = check;
            analysis = null;
            CanInstall = IsIncomplete = AllowIncomplete = false;
            IsChecking = true;
            Warning = SettingsSummary = Preview = string.Empty;
            Status = Text("checking");
            try {
                var path = ArchiveFilePath;
                FileName = Path.GetFileName(path);
                if (string.IsNullOrEmpty(path)) return;
                IsNuSinger = Path.GetExtension(path).Equals(".nus", StringComparison.OrdinalIgnoreCase);
                if (IsNuSinger) {
                    var bank = await Task.Run(() => NuSingerPackage.Inspect(path), check.Token);
                    if (check.IsCancellationRequested) return;
                    Status = $"NU SINGER · {bank.Name} · {string.Join(" / ", bank.Members.Select(m => m.Language))}";
                    var missing = bank.Members.Where(m => string.IsNullOrEmpty(m.BankPath)
                        && !SingerManager.Inst.Singers.ContainsKey(m.SingerId.Replace('/', Path.DirectorySeparatorChar)))
                        .Select(m => m.SingerId).Distinct().ToArray();
                    if (missing.Length > 0) Warning = string.Format(Text("nusmissing"), string.Join(", ", missing));
                    SettingsSummary = string.Join(" · ", new[] { bank.Name, bank.Author }.Where(s => !string.IsNullOrWhiteSpace(s)));
                    Preview = string.Join(Environment.NewLine, bank.Members.Select(m => $"{m.Language}  →  {m.SingerId}"))
                        + Environment.NewLine + bank.Readme;
                    CanInstall = true;
                    return;
                }
                var archive = ArchiveEncodingIndex > 0 ? encodings[ArchiveEncodingIndex - 1] : null;
                var text = TextEncodingIndex > 0 ? encodings[TextEncodingIndex - 1] : null;
                var type = SingerTypeIndex > 0 ? types[SingerTypeIndex - 1] : null;
                var result = await Task.Run(() => VoicebankInstaller.Analyze(path, archive, text, type, check.Token), check.Token);
                if (check.IsCancellationRequested) return;
                Status = result.OtoFiles == 0 && !result.NeedsOto
                    ? string.Format(Text("nootorequired"), result.SingerType)
                    : string.Format(Text("checkresult"), result.OtoFiles, result.ValidOtos, result.FoundAudio, result.ReferencedAudio);
                if (!result.CanInstall) {
                    Warning = Text(result.OtoFiles == 0 ? "nooto" : result.ValidOtos == 0 ? "invalidoto" : "noaudio");
                } else if (result.InvalidOtos > 0 || result.FoundAudio < result.ReferencedAudio) {
                    Warning = string.Format(Text("partial"), result.InvalidOtos, result.ReferencedAudio - result.FoundAudio);
                }
                SettingsSummary = result.BankCount == 1
                    ? string.Format(Text("settingssummary"), Label(result.ArchiveEncoding), Label(result.TextEncoding), result.SingerType)
                    : string.Format(Text("multiple"), result.BankCount, Label(result.ArchiveEncoding));
                Preview = string.Join(Environment.NewLine, result.Issues.Concat(result.AudioPaths).Concat(result.Preview));
                analysis = result;
                IsIncomplete = !result.CanInstall;
                CanInstall = result.CanInstall;
            } catch (Exception error) {
                if (check.IsCancellationRequested) return;
                Status = Text("checkfailed");
                Warning = error is MessageCustomizableException known
                    ? ThemeManager.ExpandTranslateTags(known.TranslatableMessage) : error.Message;
            } finally {
                if (activeCheck == check) {
                    activeCheck = null;
                    IsChecking = false;
                }
            }
        }

        public async Task Install() {
            if (!CanInstall) return;
            CanInstall = false;
            var result = analysis;
            var path = ArchiveFilePath;
            bool allowIncomplete = AllowIncomplete;
            var basePath = PathManager.Inst.SingersInstallPath;
            try {
                if (IsNuSinger) {
                    DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, FileName));
                    await Task.Run(() => NuSingerPackage.Install(path, basePath));
                } else if (result != null) {
                    int previous = -1;
                    var installer = new VoicebankInstaller(basePath, (percent, info) => {
                        if ((int)percent == previous) return;
                        previous = (int)percent;
                        DocManager.Inst.ExecuteCmd(new ProgressBarNotification(percent, info));
                    }, result.ArchiveEncoding, result.TextEncoding);
                    await Task.Run(() => installer.Install(path, result, allowIncomplete));
                }
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, Text("succeeded")));
            } catch {
                DocManager.Inst.ExecuteCmd(new ProgressBarNotification(0, Text("failed")));
                throw;
            } finally {
                DocManager.Inst.ExecuteCmd(new SingersChangedNotification());
            }
        }
    }
}
