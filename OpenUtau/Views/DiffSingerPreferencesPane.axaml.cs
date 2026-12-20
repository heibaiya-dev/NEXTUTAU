using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenUtau.App;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.Util;
using ReactiveUI;

namespace OpenUtau.App.Views {
    public partial class DiffSingerPreferencesPane : UserControl {
        int scrollStyleApplyGeneration;
        IDisposable? scrollStyleSubscription;

        public DiffSingerPreferencesPane() {
            InitializeComponent();
            AttachedToVisualTree += (_, _) => {
                scrollStyleSubscription = MessageBus.Current.Listen<ScrollbarsStyleChangedEvent>()
                    .Subscribe(_ => ScheduleApplyScrollStyle());
                ClosePanelButton.IsVisible = IsHostedInPianoRollDock();
                ScheduleApplyScrollStyle();
                if (DataContext is PreferencesViewModel prefs) {
                    prefs.RefreshDiffSingerPitchSourceOptions();
                }
            };
            DetachedFromVisualTree += (_, _) => {
                scrollStyleApplyGeneration++;
                scrollStyleSubscription?.Dispose();
                scrollStyleSubscription = null;
            };
        }

        void ScheduleApplyScrollStyle() {
            if (!WorkspaceScrollbarHelper.IsInVisualTree(this)) {
                return;
            }
            int generation = ++scrollStyleApplyGeneration;
            Dispatcher.UIThread.Post(() => {
                if (generation != scrollStyleApplyGeneration || !WorkspaceScrollbarHelper.IsInVisualTree(this)) {
                    return;
                }
                ApplyScrollStyle();
            }, DispatcherPriority.Loaded);
        }

        void ApplyScrollStyle() {
            if (!WorkspaceScrollbarHelper.IsInVisualTree(this)) {
                return;
            }
            WorkspaceScrollbarHelper.ApplyScrollViewer(ContentScroll, WorkspaceScrollbarHelper.UseClassicScrollbars);
        }

        bool IsHostedInPianoRollDock() {
            return this.GetVisualAncestors().OfType<PianoRoll>().Any();
        }

        void OnCloseDockedPanel(object? sender, RoutedEventArgs e) {
            var pianoRoll = this.GetVisualAncestors().OfType<PianoRoll>().FirstOrDefault();
            if (pianoRoll?.ViewModel != null) {
                pianoRoll.ViewModel.ShowDiffSingerPanel = false;
            }
        }
    }
}
