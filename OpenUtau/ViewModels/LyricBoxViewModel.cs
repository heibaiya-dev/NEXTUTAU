using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Ustx;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    partial class LyricBoxViewModel : ViewModelBase {
        public partial class SuggestionItem {
            public string Alias { get; set; } = string.Empty;
            public string Source { get; set; } = string.Empty;
        }

        [Reactive] public partial UVoicePart? Part { get; set; }
        [Reactive] public partial LyricBoxNoteOrPhoneme? NoteOrPhoneme { get; set; }
        [Reactive] public partial bool IsVisible { get; set; }
        [Reactive] public partial string? Text { get; set; }
        /// <summary>When editing phoneme: true = editing only tag; commit builds full = Text + "/" + PhonemeOtherPart.</summary>
        [Reactive] public partial bool EditPhonemeTagOnly { get; set; }
        /// <summary>When editing phoneme: true = editing only phoneme part; commit builds full = (PhonemeOtherPart + "/") + Text.</summary>
        [Reactive] public partial bool EditPhonemePhonemeOnly { get; set; }
        /// <summary>The other part (phoneme-only when EditPhonemeTagOnly, tag when EditPhonemePhonemeOnly).</summary>
        [Reactive] public partial string? PhonemeOtherPart { get; set; }
        [Reactive] public partial string? BlendText { get; set; }
        [Reactive] public partial int BlendWeight { get; set; }
        /// <summary>When true, suggestion list updates/applies to the blend phoneme field.</summary>
        [Reactive] public partial bool SuggestionFromBlend { get; set; }
        [Reactive] public partial SuggestionItem? SelectedSuggestion { get; set; }
        [Reactive] public partial IReadOnlyList<SuggestionItem> Suggestions { get; private set; } = [];
        private int suggestionRequest;

        public bool IsAliasBox => isAliasBox.Value;
        private readonly ObservableAsPropertyHelper<bool> isAliasBox;

        public bool ShowPhonemeBlend => showPhonemeBlend.Value;
        private readonly ObservableAsPropertyHelper<bool> showPhonemeBlend;

        /// <summary>Phoneme edit on a DiffSinger track — tip says Override Phoneme, not Alias.</summary>
        public bool IsDiffSingerPhonemeBox => isDiffSingerPhonemeBox.Value;
        private readonly ObservableAsPropertyHelper<bool> isDiffSingerPhonemeBox;

        public bool ShowAliasOverrideTip => IsAliasBox && !IsDiffSingerPhonemeBox;
        public bool ShowPhonemeOverrideTip => IsAliasBox && IsDiffSingerPhonemeBox;

        public LyricBoxViewModel() {
            Text = string.Empty;
            BlendText = string.Empty;
            this.WhenAnyValue(x => x.Text, x => x.BlendText)
                .Subscribe(_ => UpdateSuggestion());
            // Browse the library on entry, without clearing the current alias or blend draft.
            this.WhenAnyValue(x => x.IsVisible, x => x.SuggestionFromBlend)
                .Subscribe(_ => UpdateSuggestion(browse: true));
            this.WhenAnyValue(x => x.SelectedSuggestion)
                .WhereNotNull()
                .Subscribe(ss => Serilog.Log.Information(ss.Alias));

            isAliasBox = this.WhenAnyValue(x => x.NoteOrPhoneme)
                .Select(v => v is LyricBoxPhoneme)
                .ToProperty(this, x => x.IsAliasBox);

            showPhonemeBlend = this.WhenAnyValue(x => x.Part, x => x.NoteOrPhoneme, x => x.IsVisible)
                .Select(_ => ComputeShowPhonemeBlend())
                .ToProperty(this, x => x.ShowPhonemeBlend);

            isDiffSingerPhonemeBox = this.WhenAnyValue(x => x.Part, x => x.NoteOrPhoneme, x => x.IsVisible)
                .Select(_ => ComputeIsDiffSingerPhonemeBox())
                .ToProperty(this, x => x.IsDiffSingerPhonemeBox);

            this.WhenAnyValue(x => x.IsAliasBox, x => x.IsDiffSingerPhonemeBox)
                .Subscribe(_ => {
                    this.RaisePropertyChanged(nameof(ShowAliasOverrideTip));
                    this.RaisePropertyChanged(nameof(ShowPhonemeOverrideTip));
                });
        }

        USinger? CurrentSinger() {
            if (Part == null || Part.trackNo < 0 || Part.trackNo >= DocManager.Inst.Project.tracks.Count) {
                return null;
            }
            return DocManager.Inst.Project.tracks[Part.trackNo].Singer;
        }

        bool ComputeIsDiffSingerPhonemeBox() {
            if (!IsVisible || NoteOrPhoneme is not LyricBoxPhoneme) {
                return false;
            }
            return CurrentSinger()?.SingerType == USingerType.DiffSinger;
        }

        bool ComputeShowPhonemeBlend() {
            if (!IsVisible || Part == null || NoteOrPhoneme is not LyricBoxPhoneme) {
                return false;
            }
            return DiffSingerPhonemeBlend.Supports(CurrentSinger());
        }

        internal async void UpdateSuggestion(bool browse = false) {
            int request = ++suggestionRequest;
            var target = NoteOrPhoneme;
            var singer = CurrentSinger();
            SelectedSuggestion = null;
            if (singer is Core.Nu.NuSinger nu && target is LyricBoxPhoneme phone) {
                var note = phone.Unwrap().Parent;
                singer = nu.Resolve((note.Extends ?? note).lyric).Singer;
            }
            if (!IsVisible || target == null || singer == null || !singer.Found || !singer.Loaded) {
                Suggestions = [];
                return;
            }
            bool aliases = target is LyricBoxPhoneme;
            string query = aliases && browse ? string.Empty : (SuggestionFromBlend ? BlendText : Text) ?? string.Empty;
            if (browse) Suggestions = [];
            // Resolve resources on the UI thread. Publish a single list for the virtualized ListBox,
            // even if the bank has thousands of aliases. Never let an older request replace it.
            string phonetic = ThemeManager.GetString("oto.phonetic");
            List<SuggestionItem> results;
            try {
                if (aliases && query.Length > 0) {
                    await Task.Delay(70);
                    if (request != suggestionRequest) return;
                }
                results = await Task.Run(() => FindSuggestions(singer, query, aliases, phonetic));
            } catch (Exception ex) {
                Serilog.Log.Warning(ex, "Could not retrieve suggestions for {Singer}", singer.Id);
                results = [];
            }
            if (request != suggestionRequest || target != NoteOrPhoneme || !IsVisible) return;
            if (!aliases && query.Length > 0 && Core.Util.ActiveLyricsHelper.Inst.Current is { } helper) {
                try {
                    string text = helper.Convert(query);
                    results.Insert(0, new SuggestionItem { Alias = text, Source = helper.Source });
                    if (Core.Util.Preferences.Default.LyricsHelperBrackets) {
                        results.Insert(1, new SuggestionItem { Alias = $"[{text}]", Source = helper.Source });
                    }
                    results = results.DistinctBy(item => item.Alias).ToList();
                } catch (ModelAssetMissingException) {
                    // Keep matching singer aliases available while the pronunciation model downloads.
                }
            }
            Suggestions = results;
        }

        static List<SuggestionItem> FindSuggestions(USinger singer, string query, bool aliases, string phonetic) {
            var matches = singer.GetSuggestions(query, aliases);
            // Also accept alternate romanizations (e.g. si/shi). Only offer actual aliases,
            // preserving the singer's prefixes, suffixes, spaces and language tags.
            if (aliases && query.Any(char.IsAsciiLetter)) {
                string kana = WanaKanaNet.WanaKana.ToHiragana(query);
                if (kana != query) {
                    foreach (var match in singer.GetSuggestions(kana, true)) matches.TryAdd(match.Key, match.Value);
                }
            }
            IEnumerable<KeyValuePair<string, UOto>> ordered = matches;
            if (aliases && query.Length > 0) {
                string key = query.ToLowerInvariant().Replace(" ", "");
                ordered = matches.OrderByDescending(pair => pair.Key == query || pair.Value.SearchTerms?.Contains(key) == true)
                    .ThenBy(pair => pair.Key.Length);
            }
            var items = new List<SuggestionItem>(aliases ? matches.Count : Math.Min(32, matches.Count));
            foreach (var (alias, oto) in ordered) {
                if (string.IsNullOrEmpty(alias)) continue;
                items.Add(new SuggestionItem {
                    Alias = alias,
                    Source = string.IsNullOrEmpty(oto.Set) ? singer.Id : alias == oto.Alias ? oto.Set : phonetic,
                });
                if (!aliases && items.Count == 32) break;
            }
            return items;
        }

        public void ApplySuggestion(string alias) {
            if (SuggestionFromBlend) {
                BlendText = alias;
            } else {
                Text = alias;
            }
        }

        public void Commit() {
            if (Part == null || NoteOrPhoneme == null || Text == null) {
                return;
            }
            if (!IsAliasBox) {
                var note = NoteOrPhoneme as LyricBoxNote;
                if (Text == note!.Unwrap().lyric) {
                    return;
                }
                DocManager.Inst.StartUndoGroup("command.note.lyric");
                DocManager.Inst.ExecuteCmd(new ChangeNoteLyricCommand(Part, (NoteOrPhoneme as LyricBoxNote)!.Unwrap(), Text));
                DocManager.Inst.EndUndoGroup();
                return;
            }

            var phoneme = (NoteOrPhoneme as LyricBoxPhoneme)!.Unwrap();
            var currentPhoneme = phoneme.phoneme;
            string textToApply = Text!;
            if (EditPhonemeTagOnly && !string.IsNullOrEmpty(PhonemeOtherPart)) {
                textToApply = Text + "/" + PhonemeOtherPart;
            } else if (EditPhonemePhonemeOnly) {
                textToApply = string.IsNullOrEmpty(PhonemeOtherPart) ? Text : (PhonemeOtherPart + "/" + Text);
            }
            bool aliasChanged = textToApply != currentPhoneme;
            bool showBlend = ComputeShowPhonemeBlend();
            string? blendToApply = string.IsNullOrWhiteSpace(BlendText) ? null : BlendText.Trim();
            int? weightToApply = showBlend ? Math.Clamp(BlendWeight, 0, 100) : null;
            if (weightToApply == 0) {
                weightToApply = null;
            }
            if (blendToApply == null) {
                weightToApply = null;
            }
            string? currentBlend = string.IsNullOrWhiteSpace(phoneme.blendPhoneme) ? null : phoneme.blendPhoneme.Trim();
            int? currentWeight = phoneme.blendWeight > 0 ? phoneme.blendWeight : null;
            bool blendChanged = showBlend && (
                !string.Equals(blendToApply, currentBlend, StringComparison.Ordinal)
                || weightToApply != currentWeight);

            if (!aliasChanged && !blendChanged) {
                return;
            }

            Text = textToApply;
            var noteForCmd = phoneme.Parent.Extends ?? phoneme.Parent;
            int index = phoneme.index;
            DocManager.Inst.StartUndoGroup("command.phoneme.edit");
            if (aliasChanged) {
                DocManager.Inst.ExecuteCmd(new ChangePhonemeAliasCommand(Part, noteForCmd, index, Text!));
            }
            if (showBlend && blendChanged) {
                DocManager.Inst.ExecuteCmd(new ChangePhonemeBlendCommand(
                    Part, noteForCmd, index, blendToApply, weightToApply));
            }
            DocManager.Inst.EndUndoGroup();
        }
    }

    public abstract partial class LyricBoxNoteOrPhoneme { }
    public partial class LyricBoxNote : LyricBoxNoteOrPhoneme {
        public UNote note;
        public LyricBoxNote(UNote note) { this.note = note; }
        public UNote Unwrap() => note;
    }
    public partial class LyricBoxPhoneme : LyricBoxNoteOrPhoneme {
        public UPhoneme phoneme;
        public LyricBoxPhoneme(UPhoneme phoneme) { this.phoneme = phoneme; }
        public UPhoneme Unwrap() => phoneme;
    }
}
