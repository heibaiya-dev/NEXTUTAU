using System.Linq;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using Expr = OpenUtau.Core.Format.Ustx;

namespace OpenUtau.App.Controls {
    public partial class PianoRoll {
        private async void OnMenuSinging(object? sender, RoutedEventArgs e) => await EditSingingAsync();

        private async System.Threading.Tasks.Task EditSingingAsync() {
            var notes = ViewModel.NotesViewModel;
            var part = notes.Part;
            if (part == null || part.notes.Count == 0) return;
            bool whole = notes.Selection.IsEmpty;
            var target = whole ? part.notes.ToArray() : notes.Selection.ToArray();
            var captured = target.ToHashSet();
            bool Current() => notes.Part == part && (whole
                ? notes.Selection.IsEmpty && captured.SetEquals(part.notes)
                : captured.SetEquals(notes.Selection.ToArray()));
            var dialog = new SingingDialog(notes.Project, part, target, whole, Current);
            if (await dialog.ShowDialog<bool>(RootWindow) && notes.Part == part)
                notes.ShowPitch = notes.ShowFinalPitch = true;
        }

        private async void OnMenuRetake(object? sender, RoutedEventArgs e) {
            var notes = ViewModel.NotesViewModel;
            var part = notes.Part;
            if (part == null || part.notes.Count == 0) return;
            bool whole = notes.Selection.IsEmpty;
            var target = whole ? part.notes.ToArray() : notes.Selection.ToArray();
            var original = target.ToHashSet();
            bool Current() => notes.Part == part && (whole
                ? notes.Selection.IsEmpty && original.SetEquals(part.notes) : original.SetEquals(notes.Selection.ToArray()));
            var dialog = new RetakeDialog(notes.Project, part, target, whole, Current);
            await dialog.ShowDialog(RootWindow);
            if (notes.Part == part && dialog.ChangedPitch) notes.ShowPitch = notes.ShowFinalPitch = true;
        }

        private async void OnMenuSmartTension(object? sender, RoutedEventArgs e) {
            var notes = ViewModel.NotesViewModel;
            var part = notes.Part;
            if (part == null || part.notes.Count == 0) return;
            var target = notes.Selection.IsEmpty ? part.notes.ToArray() : notes.Selection.ToArray();
            if (!await new SmartPitchDialog(notes.Project, part, target, tension: true).ShowDialog<bool>(RootWindow)
                    || notes.Part != part) return;
            notes.ShowExpressions = true;
            var selectors = this.GetLogicalDescendants().OfType<ExpSelector>()
                .Select(c => c.DataContext).OfType<ExpSelectorViewModel>().ToArray();
            var slot = selectors.FirstOrDefault(s => s.Abbr == Expr.TENC)
                ?? selectors.FirstOrDefault(s => s.Index == notes.Project.expPrimary);
            if (slot != null && slot.Descriptors.Any(d => d.abbr == Expr.TENC)) {
                slot.SetExp(Expr.TENC);
                slot.OnSelected(false);
            }
        }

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
