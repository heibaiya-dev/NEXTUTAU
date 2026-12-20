using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia.Media.Imaging;
using OpenUtau.Api;
using OpenUtau.Core.Nu;
using OpenUtau.Core.Ustx;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    public sealed record NuSingerOption(string Id, string Label) {
        public override string ToString() => Label;
    }

    public sealed record NuSingerBank(string Id, string Label, USinger? Singer, string BankPath = "", bool Missing = false) {
        public override string ToString() => Label;
    }

    public sealed partial class NuSingerMemberViewModel : ViewModelBase {
        public static IReadOnlyList<NuSingerOption> Languages { get; } = [
            new("zh", "中文 · zh"), new("ja", "日语 · ja"), new("en", "英语 · en"),
            new("ko", "韩语 · ko"), new("ru", "俄语 · ru"), new("es", "西班牙语 · es"),
            new("fr", "法语 · fr"), new("de", "德语 · de"), new("it", "意大利语 · it"),
            new("pt", "葡萄牙语 · pt"), new("vi", "越南语 · vi"), new("th", "泰语 · th"),
            new("uk", "乌克兰语 · uk"), new("ar", "阿拉伯语 · ar"), new("el", "希腊语 · el"),
            new("hi", "印地语 · hi"), new("pl", "波兰语 · pl"), new("tr", "土耳其语 · tr"),
            new("yue", "粤语 · yue"), new("", "自定语言代码…"),
        ];

        public IReadOnlyList<NuSingerOption> LanguageOptions => Languages;
        public IReadOnlyList<NuSingerBank> Banks { get; }
        [Reactive] public partial NuSingerOption? Language { get; set; }
        [Reactive] public partial string CustomCode { get; set; } = string.Empty;
        [Reactive] public partial NuSingerBank? Bank { get; set; }
        [Reactive] public partial NuSingerOption? Phonemizer { get; set; }
        [Reactive] public partial NuSingerOption[] Phonemizers { get; private set; } = [];
        [Reactive] public partial bool IsDefault { get; set; }
        [Reactive] public partial bool CanRemove { get; set; }
        [Reactive] public partial bool DuplicateLanguage { get; set; }
        public bool IsCustom => Language?.Id == "";
        public string Code => IsCustom ? Normalize(CustomCode) : Language?.Id ?? "";
        static string Normalize(string? value) => (value ?? "").Trim().Replace('_', '-').ToLowerInvariant();

        public NuSingerMemberViewModel(NuSingerMember member, IReadOnlyList<NuSingerBank> banks, bool missingEmbedded = false) {
            var code = Normalize(member.Language);
            Language = Languages.FirstOrDefault(option => option.Id == code) ?? Languages[^1];
            if (IsCustom) CustomCode = code;

            Banks = banks;
            Bank = banks.FirstOrDefault(option => option.Id == member.SingerId);
            // An embedded member and a local singer can have the same ID. Only the
            // embedded choice carries its path, so choosing any local singer detaches it.
            if (!string.IsNullOrEmpty(member.BankPath) || (Bank == null && !string.IsNullOrEmpty(member.SingerId))) {
                bool embedded = !string.IsNullOrEmpty(member.BankPath);
                var source = embedded ? "内嵌" : "未安装";
                var original = new NuSingerBank(member.SingerId, $"{source} · {member.SingerId}", null,
                    member.BankPath, Missing: !embedded || missingEmbedded);
                Banks = [original, .. banks];
                Bank = original;
            }
            UpdatePhonemizers(member.PhonemizerId);
            PropertyChanged += (_, e) => {
                if (e.PropertyName == nameof(Bank)) UpdatePhonemizers("");
                if (e.PropertyName == nameof(Language)) this.RaisePropertyChanged(nameof(IsCustom));
            };
        }

        void UpdatePhonemizers(string selectedId) {
            var factories = Bank?.Singer is USinger singer
                ? PhonemizerFactory.EnumerateForSinger(singer)
                : PhonemizerFactory.GetAll();
            var options = factories.Select(f => new NuSingerOption(f.Id, $"[{f.tag}] {f.name}"))
                .Prepend(new NuSingerOption("", "声库默认")).ToList();
            if (!string.IsNullOrEmpty(selectedId) && options.All(option => option.Id != selectedId)) {
                options.Add(new NuSingerOption(selectedId, $"未找到 · {selectedId}"));
            }
            Phonemizers = options.ToArray();
            Phonemizer = options.FirstOrDefault(option => option.Id == selectedId) ?? options[0];
        }

        public NuSingerMember GetMember(bool requireBank) {
            if (!Regex.IsMatch(Code, @"\A[a-z]{2,8}(-[a-z0-9]{1,8})*\z")) {
                throw new InvalidDataException("请填写有效的语言代码，例如 zh、ja 或 es-419。");
            }
            if (DuplicateLanguage) throw new InvalidDataException($"语言 {Code} 重复了。每种语言只能选择一个声库。");
            if (Bank == null) throw new InvalidDataException($"请为 {Code} 选择声库。");
            if (Bank.Id.StartsWith("nu:", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("聚合声库不能嵌套使用。");
            if (requireBank && Bank.Missing) {
                throw new InvalidDataException($"找不到 {Code} 的声库「{Bank.Id}」。请重新选择，或取消打包原声库。");
            }
            return new NuSingerMember {
                Language = Code, SingerId = Bank.Id, BankPath = Bank.BankPath,
                PhonemizerId = Phonemizer?.Id ?? "",
            };
        }
    }

    public sealed partial class NuSingerArtwork : ViewModelBase {
        public string Title { get; }
        [Reactive] public partial string FilePath { get; private set; } = string.Empty;
        [Reactive] public partial Bitmap? Preview { get; private set; }
        public string FileName => string.IsNullOrEmpty(FilePath) ? "未选择图片"
            : Preview == null ? $"无法预览 · {Path.GetFileName(FilePath)}" : Path.GetFileName(FilePath);

        public NuSingerArtwork(string title) => Title = title;

        public void SetImage(string filePath, Bitmap? bitmap) {
            var old = Preview;
            FilePath = filePath;
            Preview = bitmap;
            this.RaisePropertyChanged(nameof(FileName));
            old?.Dispose();
        }
    }

    public sealed partial class NuSingerPageViewModel : ViewModelBase {
        NuSingerDefinition original = new();
        IReadOnlyList<NuSingerBank> banks = [];
        public ObservableCollection<NuSingerMemberViewModel> Members { get; } = new();
        public NuSingerArtwork[] Artwork { get; } = [new("头像"), new("立绘")];
        [Reactive] public partial string Name { get; set; } = string.Empty;
        [Reactive] public partial string Author { get; set; } = string.Empty;
        [Reactive] public partial string Readme { get; set; } = string.Empty;
        [Reactive] public partial bool IncludeBanks { get; set; } = true;
        [Reactive] public partial bool NoBanks { get; private set; }
        [Reactive] public partial bool IsDirty { get; private set; }
        [Reactive] public partial bool IsBusy { get; set; }
        [Reactive] public partial bool IsError { get; set; }
        [Reactive] public partial bool FooterStatus { get; set; }
        [Reactive] public partial string Status { get; set; } = string.Empty;

        public NuSingerPageViewModel() {
            PropertyChanged += (_, e) => {
                if (e.PropertyName is nameof(Name) or nameof(Author) or nameof(Readme)) Edited();
            };
            foreach (var image in Artwork) {
                image.PropertyChanged += (_, e) => {
                    if (e.PropertyName == nameof(NuSingerArtwork.FilePath)) Edited();
                };
            }
        }

        void Edited() {
            IsDirty = true;
            if (!IsBusy) Status = "";
        }

        public void Edit(NuSingerDefinition definition, IReadOnlyList<NuSingerBank> localBanks,
                IReadOnlySet<string>? missingEmbedded = null) {
            original = definition;
            banks = localBanks;
            Name = definition.Name;
            Author = definition.Author;
            Readme = definition.Readme;
            Artwork[0].SetImage(definition.Avatar, null);
            Artwork[1].SetImage(definition.Portrait, null);
            Members.Clear();
            foreach (var member in definition.Members) Append(member, missingEmbedded?.Contains(member.BankPath) == true);
            if (Members.Count == 0) Append(new NuSingerMember { Language = "zh" });
            UpdateRows();
            IsDirty = false;
        }

        void Append(NuSingerMember member, bool missingEmbedded = false) {
            var row = new NuSingerMemberViewModel(member, banks, missingEmbedded);
            row.PropertyChanged += (_, e) => {
                if (e.PropertyName is nameof(row.Language) or nameof(row.CustomCode)) {
                    UpdateRows();
                } else if (e.PropertyName is nameof(row.Bank) or nameof(row.Phonemizer)) {
                    Edited();
                }
            };
            Members.Add(row);
        }

        public void AddMember() {
            var next = NuSingerMemberViewModel.Languages.FirstOrDefault(option => Members.All(m => m.Code != option.Id));
            Append(new NuSingerMember { Language = next?.Id ?? "" });
            UpdateRows();
        }

        public void RemoveMember(NuSingerMemberViewModel row) {
            if (Members.Count > 1 && Members.Remove(row)) UpdateRows();
        }

        public void MakeDefault(NuSingerMemberViewModel row) {
            int index = Members.IndexOf(row);
            if (index <= 0) return;
            Members.Move(index, 0);
            UpdateRows();
        }

        void UpdateRows() {
            NoBanks = Members.Any(row => row.Banks.Count == 0);
            var codes = Members.GroupBy(row => row.Code).Where(group => group.Count() > 1)
                .Select(group => group.Key).ToHashSet();
            foreach (var row in Members) {
                row.IsDefault = row == Members[0];
                row.CanRemove = Members.Count > 1;
                row.DuplicateLanguage = row.Code.Length > 0 && codes.Contains(row.Code);
            }
            Edited();
        }

        public NuSingerDefinition GetDefinition(bool requireBanks) {
            if (string.IsNullOrWhiteSpace(Name)) throw new InvalidDataException("请填写聚合声库名称。");
            if (Members.Count == 0) throw new InvalidDataException("请至少添加一种语言和对应声库。");
            return new NuSingerDefinition {
                Id = original.Id, DirectoryPath = original.DirectoryPath,
                Name = Name.Trim(), Author = Author?.Trim() ?? "", Readme = Readme ?? "",
                Avatar = Artwork[0].FilePath, Portrait = Artwork[1].FilePath,
                Members = Members.Select(row => row.GetMember(requireBanks)).ToList(),
            };
        }
    }
}
