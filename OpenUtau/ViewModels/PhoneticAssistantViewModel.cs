using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.G2p;
using OpenUtau.Core.Util;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    public partial class PhoneticAssistantViewModel : ViewModelBase {
        public partial class G2pOption {
            public string name;
            public Type klass;
            public G2pOption(Type klass) {
                name = klass.Name;
                this.klass = klass;
            }
            public override string ToString() => name;
        }
        public List<G2pOption> G2ps => g2ps;

        [Reactive] public partial G2pOption? G2p { get; set; }
        [Reactive] public partial string? Grapheme { get; set; }
        [Reactive] public partial string Phonemes { get; set; }

        private readonly List<G2pOption> g2ps = new List<G2pOption>() {
            new G2pOption(typeof(ArpabetG2p)),
            new G2pOption(typeof(ArpabetPlusG2p)),
            new G2pOption(typeof(BrapaG2p)),
            new G2pOption(typeof(FrenchG2p)),
            new G2pOption(typeof(FrenchMillefeuilleG2p)),
            new G2pOption(typeof(GermanG2p)),
            new G2pOption(typeof(GermanMarzipanG2p)),
            new G2pOption(typeof(ItalianG2p)),
            new G2pOption(typeof(PortugueseG2p)),
            new G2pOption(typeof(RussianG2p)),
            new G2pOption(typeof(SpanishG2p)),
            new G2pOption(typeof(ThaiG2p)),
            new G2pOption(typeof(KoreanG2p)),
            new G2pOption(typeof(FilipinoG2p)),
            new G2pOption(typeof(UkrainianG2p)),
        };

        private Lazy<Api.G2pPack>? g2p;
        private int revision;

        public PhoneticAssistantViewModel() {
            G2p = g2ps.FirstOrDefault(x=>x.name == Preferences.Default.PhoneticAssistant) ?? g2ps.First();
            Grapheme = string.Empty;
            Phonemes = string.Empty;
            this.WhenAnyValue(x => x.G2p)
                .Subscribe(option => {
                    g2p = null;
                    if (option != null) {
                        g2p = new Lazy<Api.G2pPack>(() => (Api.G2pPack)Activator.CreateInstance(option.klass)!);
                        Preferences.Default.PhoneticAssistant = option.name;
                        Preferences.Save();
                    }
                    _ = RefreshAsync();
                });
            this.WhenAnyValue(x => x.Grapheme)
                .Subscribe(text => _ = RefreshAsync());
        }

        private async Task RefreshAsync() {
            int request = ++revision;
            var pack = g2p;
            var text = Grapheme;
            Phonemes = string.Empty;
            if (pack == null || string.IsNullOrWhiteSpace(text)) {
                return;
            }
            try {
                // Avoid downloading a model for a transient prefix while the user is typing.
                await Task.Delay(180);
                if (request != revision) {
                    return;
                }
                string[]? phonemes;
                try {
                    phonemes = await Task.Run(() => pack.Value.Query(text));
                } catch (ModelAssetMissingException e) {
                    if (request != revision) {
                        return;
                    }
                    await ModelAssets.EnsureAsync(e.AssetPath, null, CancellationToken.None);
                    if (request != revision) {
                        return;
                    }
                    phonemes = await Task.Run(() => pack.Value.Query(text));
                }
                if (request == revision && phonemes != null) {
                    Phonemes = string.Join(' ', phonemes);
                }
            } catch (Exception e) {
                if (request == revision) {
                    DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(e));
                }
            }
        }
    }
}
