using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Input;
using OpenUtau.App.Controls;
using OpenUtau.Core;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Views {
    public partial class PianoRollDetachedWindow : Window {
        private const double TikTokAspectRatio = 9.0 / 16.0;

        private readonly PianoRoll pianoRoll;
        private bool forceClose;
        private bool tikTokMode;
        private bool skipSaveSize;
        private bool inTikTokResizeLock;
        private Size portraitSize;
        private Size previousClientSize;
        private PixelPoint previousPosition;
        private WindowState previousWindowState;
        private WindowNotificationManager notificationManager;
        internal bool IsTracked { get; private set; }
        bool restoreTips;

        internal void MarkTracking(string? agent, bool current) {
            if (IsTracked != (agent != null)) {
                var notes = pianoRoll.ViewModel.NotesViewModel;
                if (!IsTracked) restoreTips = notes.ShowTips;
                else pianoRoll.HighlightAgentEdits(null, []);
                notes.ShowTips = IsTracked && restoreTips;
                notes.SetTrackingSize(agent != null, ClientSize);
            }
            IsTracked = agent != null;
            TrackingBadge.IsVisible = IsTracked;
            TrackingName.Text = agent;
            ToolTip.SetTip(TrackingBadge, agent);
            TrackingHighlight.IsVisible = IsTracked && current;
        }

        public PianoRollDetachedWindow(PianoRoll pianoRoll) {
            InitializeComponent();
            this.pianoRoll = pianoRoll;
            DataContext = pianoRoll.DataContext;
            IntegratedWindowTitleBar.Attach(this);

            PianoRollContainer.Content = pianoRoll;
            Opened += (_, _) => pianoRoll.NotifyDetachedLayoutChanged();
            SizeChanged += (_, e) => {
                if (IsTracked) pianoRoll.ViewModel.NotesViewModel.SetTrackingSize(true, e.NewSize);
            };

            if (Preferences.Default.PianorollWindowSize.TryGetPosition(out int x, out int y)) {
                Position = new PixelPoint(x, y);
            }
            var ws = Preferences.Default.PianorollWindowSize;
            Width = ws.Width;
            Height = ws.Height;
            WindowState = (WindowState)ws.State;

            notificationManager = new WindowNotificationManager(this) {
                Position = NotificationPosition.BottomCenter,
                MaxItems = 3
            };
        }

        public void WindowGotFocus(object sender, FocusChangedEventArgs e) {
            if (e.Source is PianoRollDetachedWindow) {
                pianoRoll.Focus();
            }
        }

        public void WindowClosing(object? sender, WindowClosingEventArgs e) {
            if (!IsTracked && !skipSaveSize && WindowState != WindowState.Maximized) {
                Preferences.Default.PianorollWindowSize.Set(Width, Height, Position.X, Position.Y, (int)WindowState);
                Preferences.Save();
            }
            Hide();
            e.Cancel = !forceClose;
        }

        public void WindowDeactivated(object sender, EventArgs args) {
            pianoRoll.LyricBox?.EndEdit();
        }

        public void SetTikTokMode(bool enable) {
            if (tikTokMode == enable) return;
            tikTokMode = enable;
            skipSaveSize = enable;
            if (enable) {
                previousWindowState = WindowState;
                previousPosition = Position;
                WindowState = WindowState.Normal;
                previousClientSize = ClientSize;
                var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
                double height = 640 / TikTokAspectRatio;
                if (screen != null) {
                    var area = screen.WorkingArea;
                    double scale = screen.Scaling;
                    double frame = Math.Max(0, (FrameSize?.Height ?? ClientSize.Height) - ClientSize.Height);
                    height = Math.Min(height, Math.Max(MinWidth / TikTokAspectRatio, area.Height / scale - frame));
                    int right = area.Right - (int)Math.Ceiling(height * TikTokAspectRatio * scale);
                    int bottom = area.Bottom - (int)Math.Ceiling((height + frame) * scale);
                    Position = new PixelPoint(Math.Clamp(Position.X, area.X, Math.Max(area.X, right)),
                        Math.Clamp(Position.Y, area.Y, Math.Max(area.Y, bottom)));
                }
                portraitSize = new Size(height * TikTokAspectRatio, height);
                Width = portraitSize.Width;
                Height = portraitSize.Height;
                Resized += OnTikTokResized;
            } else {
                Resized -= OnTikTokResized;
                WindowState = WindowState.Normal;
                Width = previousClientSize.Width;
                Height = previousClientSize.Height;
                Position = previousPosition;
                WindowState = previousWindowState;
            }
        }

        private void OnTikTokResized(object? sender, WindowResizedEventArgs e) {
            if (!tikTokMode || inTikTokResizeLock || WindowState != WindowState.Normal) return;
            var cs = e.ClientSize;
            if (cs.Width <= 0 || cs.Height <= 0) return;
            if (Math.Abs(cs.Width - cs.Height * TikTokAspectRatio) <= 1) {
                portraitSize = cs;
                return;
            }
            bool resizingWidth = Math.Abs(cs.Width - portraitSize.Width) >
                Math.Abs(cs.Height - portraitSize.Height) * TikTokAspectRatio;
            double width = Math.Max(MinWidth, resizingWidth ? cs.Width : cs.Height * TikTokAspectRatio);
            portraitSize = new Size(width, width / TikTokAspectRatio);
            inTikTokResizeLock = true;
            try {
                Width = portraitSize.Width;
                Height = portraitSize.Height;
            } finally {
                inTikTokResizeLock = false;
            }
        }

        public void ForceClose() {
            if (IsTracked) {
                skipSaveSize = true;
                MarkTracking(null, false);
            }
            PianoRollContainer.Content = null;
            if (IsVisible) UpdateLayout();
            forceClose = true;
            Close();
        }

        public bool Toast(ToastNotification toast) {
            if (this.IsActive) {
                notificationManager.Show(ToastControl.GetNotification(toast, this));
                return true;
            }
            return false;
        }
    }
}
