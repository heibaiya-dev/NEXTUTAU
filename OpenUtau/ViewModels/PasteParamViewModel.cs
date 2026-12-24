using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace OpenUtau.App.ViewModels {
    public partial class PasteParamViewModel {

        public PasteParamViewModel() {
            Params.Add(new PasteParameter("pitch points", ""));
            Params.Add(new PasteParameter("vibrato", ""));
            foreach(var exp in DocManager.Inst.Project.expressions) {
                if(exp.Value.type is Core.Ustx.UExpressionType.Numerical or Core.Ustx.UExpressionType.Options) {
                    Params.Add(new PasteParameter(exp.Value.name, exp.Key));
                }
            }
            Params[0].IsSelected = true;
        }

        public ObservableCollection<PasteParameter> Params { get; } = new ObservableCollection<PasteParameter>();

        internal void Apply(UVoicePart part, IReadOnlyList<UNote> targets) {
            var doc = DocManager.Inst;
            if (targets.Count == 0 || doc.NotesClipboard is not { Count: > 0 } sources ||
                !Params.Any(p => p.IsSelected) || !doc.Project.parts.Contains(part)) return;
            var keys = Params.Skip(2).Where(p => p.IsSelected).Select(p => p.Abbr).ToArray();
            // Another editor can remove notes while the parameter dialog is open.
            var command = new PasteNoteParametersCommand(doc.Project, part, targets.Where(part.notes.Contains), sources,
                Params[0].IsSelected, Params[1].IsSelected, keys);
            if (command.Notes.Length == 0) return;
            doc.StartUndoGroup("command.parameter.paste");
            try {
                doc.ExecuteCmd(command);
            } finally {
                doc.EndUndoGroup();
            }
        }
    }

    public partial class PasteParameter : ReactiveObject {
        public PasteParameter(string name, string abbr) {
            Name = name;
            Abbr = abbr;
        }
        public string Name { get; set; }
        public string Abbr { get; set; }
        [Reactive] public partial bool IsSelected { get; set; }

        public override string ToString() { return Name; }
    }
}
