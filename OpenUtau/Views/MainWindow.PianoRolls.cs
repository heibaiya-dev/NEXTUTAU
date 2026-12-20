using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Views {
    public partial class MainWindow {
        // Closed floating windows can be reopened or reused, without creating more document subscribers.
        readonly List<(PianoRoll Editor, PianoRollDetachedWindow Window)> floatingEditors = new();
        PianoRoll? activeEditor;

        internal (PianoRoll? Editor, PianoRollDetachedWindow? Window) FindPianoRoll(UVoicePart part) {
            if (ReferenceEquals(pianoRoll?.ViewModel.NotesViewModel.Part, part)) return (pianoRoll, pianoRollWindow);
            var floating = floatingEditors.FirstOrDefault(entry => ReferenceEquals(entry.Editor.ViewModel.NotesViewModel.Part, part));
            return (floating.Editor, floating.Window);
        }

        PianoRoll CreatePianoRoll() {
            var model = new PianoRollViewModel { PlaybackViewModel = viewModel.PlaybackViewModel };
            var editor = new PianoRoll(model) { MainWindow = this };
            editor.ScopeEditorNotifications();
            editor.InitializePianoRollWindowAsync();
            return editor;
        }

        PianoRollDetachedWindow CreateFloatingWindow(PianoRoll editor) {
            var window = new PianoRollDetachedWindow(editor);
            window.Activated += (_, _) => activeEditor = editor;
            return window;
        }

        (PianoRoll Editor, PianoRollDetachedWindow Window) CreateAdditionalPianoRoll() {
            var editor = CreatePianoRoll();
            var window = CreateFloatingWindow(editor);
            floatingEditors.Add((editor, window));
            return (editor, window);
        }

        PianoRollDetachedWindow FloatDockedEditor(PianoRoll editor) {
            if (viewModel.PianoRollFullscreen) SetPianoRollFullscreen(false);
            SaveTracksPanelHeightFromGrid();
            PianoRollContainer.Content = null;
            viewModel.ShowPianoRoll = false;
            // The old root may still have children of the roll queued for measure/arrange.
            // Drain that queue while they have no root, before a different HWND owns them.
            UpdateLayout();
            return pianoRollWindow = CreateFloatingWindow(editor);
        }

        static void LoadEditor(PianoRoll editor, UVoicePart part, int tick) {
            DocManager.Inst.ExecuteCmd(new LoadPartNotification(part, DocManager.Inst.Project, tick, editor));
            editor.AttachExpressions();
        }

        internal PianoRoll? OpenPianoRoll(UVoicePart part, int tick, bool detached = false, bool maximize = false,
                PianoRoll? source = null, bool activate = true) {
            var project = DocManager.Inst.Project;
            if (!project.parts.Contains(part)) return null;
            var (editor, window) = FindPianoRoll(part);
            if (editor == null) {
                if (!detached && source == null && !Preferences.Default.DetachPianoRoll && pianoRollWindow != null) {
                    if (pianoRoll?.ViewModel.NotesViewModel.Part == null) {
                        pianoRollWindow.ForceClose();
                    } else {
                        floatingEditors.Add((pianoRoll, pianoRollWindow));
                        pianoRoll = null;
                    }
                    pianoRollWindow = null;
                }
                if (pianoRoll == null || (pianoRollWindow == null && !detached && !Preferences.Default.DetachPianoRoll
                        && (source == null || ReferenceEquals(source, pianoRoll)))) {
                    editor = pianoRoll ??= CreatePianoRoll();
                    if (detached || Preferences.Default.DetachPianoRoll) {
                        window = pianoRollWindow = CreateFloatingWindow(editor);
                    } else {
                        PianoRollContainer.Content = editor;
                    }
                } else if (pianoRollWindow != null && pianoRoll?.ViewModel.NotesViewModel.Part == null) {
                    editor = pianoRoll;
                    window = pianoRollWindow;
                } else {
                    var spare = floatingEditors.FirstOrDefault(entry => !entry.Window.IsVisible && !entry.Window.IsTracked);
                    if (spare.Editor != null) {
                        (editor, window) = spare;
                    } else {
                        (editor, window) = CreateAdditionalPianoRoll();
                    }
                }
                if (editor == null) return null;
                LoadEditor(editor, part, tick);
            } else if (detached && window == null) {
                // Move the existing view to a window without changing the saved docking preference.
                window = FloatDockedEditor(editor);
            }
            if (window != null) {
                if (maximize) window.WindowState = WindowState.Maximized;
                else if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                if (!window.IsVisible) window.Show();
                if (activate) window.Activate();
            } else {
                viewModel.ShowPianoRoll = true;
            }
            if (activate) {
                activeEditor = editor;
                editor.Focus();
            }
            return editor;
        }

        internal bool IsPrimaryPianoRoll(PianoRoll editor) => ReferenceEquals(pianoRoll, editor);

        internal void TogglePianoRollAttachment(PianoRoll editor) {
            if (IsPrimaryPianoRoll(editor)) {
                ApplyPianoRollAttachment(pianoRollWindow == null);
                return;
            }
            int index = floatingEditors.FindIndex(entry => ReferenceEquals(entry.Editor, editor));
            if (index < 0 || pianoRoll?.ViewModel.IsTikTokMode == true) return;
            if (viewModel.PianoRollFullscreen) SetPianoRollFullscreen(false);
            var incoming = floatingEditors[index];
            floatingEditors.RemoveAt(index);
            if (pianoRoll?.ViewModel.NotesViewModel.Part != null) {
                if (pianoRollWindow == null) {
                    PianoRollContainer.Content = null;
                    pianoRollWindow = CreateFloatingWindow(pianoRoll);
                    if (viewModel.ShowPianoRoll) pianoRollWindow.Show();
                }
                floatingEditors.Add((pianoRoll, pianoRollWindow));
            } else {
                pianoRollWindow?.ForceClose();
                if (pianoRollWindow == null) PianoRollContainer.Content = null;
                pianoRoll?.Dispose();
            }
            pianoRoll = incoming.Editor;
            pianoRollWindow = incoming.Window;
            ApplyPianoRollAttachment(false);
            Activate();
            activeEditor = pianoRoll;
            pianoRoll.Focus();
        }

        void HideUnloadedPianoRolls() {
            tracking?.RemoveUnloaded();
            // A hidden editor still owns its part and can be reopened with its selection intact.
            // Once the part is unloaded, release auxiliary windows instead of retaining the peak count.
            for (int i = floatingEditors.Count - 1; i >= 0; i--) {
                var (editor, window) = floatingEditors[i];
                if (editor.ViewModel.NotesViewModel.Part != null) continue;
                floatingEditors.RemoveAt(i);
                if (ReferenceEquals(activeEditor, editor)) activeEditor = null;
                window.ForceClose();
                editor.Dispose();
            }
            if (pianoRoll?.ViewModel.NotesViewModel.Part == null) {
                pianoRollWindow?.Hide();
                viewModel.PianoRollFullscreen = false;
                viewModel.ShowPianoRoll = false;
            }
        }

        void ClosePianoRollWindows() {
            foreach (var (editor, window) in floatingEditors) {
                window.ForceClose();
                editor.Dispose();
            }
            floatingEditors.Clear();
            pianoRollWindow?.ForceClose();
            pianoRollWindow = null;
            PianoRollContainer.Content = null;
            pianoRoll?.Dispose();
            pianoRoll = null;
            activeEditor = null;
        }
    }
}
