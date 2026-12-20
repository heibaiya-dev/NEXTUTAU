using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Controls {
    public partial class SearchBar : UserControl {
        SearchNoteViewModel? viewModel;
        private IDisposable? focusTimer;
        private bool noteMode = true;

        public SearchBar() {
            // The search view model only exists while searching. Never inherit the parent
            // piano roll's data context while creating or reparenting a hidden search bar.
            DataContext = null;
            InitializeComponent();
            IsVisible = false;
        }

        public void Show(NotesViewModel notesViewModel) {
            Unsubscribe();
            viewModel = new SearchNoteViewModel(notesViewModel);
            DataContext = viewModel;
            viewModel.NoteMode = noteMode;
            //If there is a note selected, use its lyric as the search word
            if (notesViewModel.Part != null && notesViewModel.Part.notes.Count > 0) {
                if (notesViewModel.Selection.Count > 0) {
                    if (notesViewModel.Selection.FirstOrDefault() is UNote note) {
                        if (!string.IsNullOrEmpty(note.lyric)) {
                            viewModel.SearchWord = note.lyric;
                        }
                    }
                }
            }
            IsVisible = true;
            box.SelectAll();
            focusTimer = DispatcherTimer.RunOnce(() => box.Focus(), TimeSpan.FromMilliseconds(15), DispatcherPriority.Normal);
        }

        public void OnClose(object sender, RoutedEventArgs args) {
            Hide();
        }

        internal void Hide() {
            IsVisible = false;
            if (viewModel != null) {
                noteMode = viewModel.NoteMode;
            }
            Unsubscribe();
        }

        // Each Show() creates a new view model that subscribes to DocManager;
        // a hidden one must stop reacting to part loads.
        void Unsubscribe() {
            focusTimer?.Dispose();
            focusTimer = null;
            if (viewModel != null) {
                DocManager.Inst.RemoveSubscriber(viewModel);
                viewModel = null;
                DataContext = null;
            }
        }

        private void Box_GotFocus(object? sender, FocusChangedEventArgs e) {
            box.SelectAll();
        }

        private void Box_KeyDown(object? sender, KeyEventArgs e){
            if(!IsVisible){
                return;
            }
            bool isShift = e.KeyModifiers == KeyModifiers.Shift;
            switch (e.Key){
                case Key.Enter:
                    if (DataContext is SearchNoteViewModel viewModel){
                        if(isShift){
                            viewModel.Prev();
                        }else{
                            viewModel.Next();
                        }
                    }
                    e.Handled = true;
                    break;
                case Key.Escape:
                    Hide();
                    e.Handled = true;
                    break;
                default:
                    break;
            }
        }
    }
}
