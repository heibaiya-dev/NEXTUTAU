using System.Linq;
using Avalonia.Interactivity;
using OpenUtau.App.Views;

namespace OpenUtau.App.Controls {
    public partial class PianoRoll {
        private async void OnMenuSmartPitch(object? sender, RoutedEventArgs e) {
            var notes = ViewModel.NotesViewModel;
            var part = notes.Part;
            if (part == null || part.notes.Count == 0) return;
            var target = notes.Selection.IsEmpty ? part.notes.ToArray() : notes.Selection.ToArray();
            if (await new SmartPitchDialog(notes.Project, part, target).ShowDialog<bool>(RootWindow)) {
                notes.ShowPitch = true;
                notes.ShowFinalPitch = true;
            }
        }
    }
}
