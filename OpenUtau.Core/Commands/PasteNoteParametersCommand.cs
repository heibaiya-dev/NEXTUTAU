using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core {
    /// <summary>Paste the checked parameters in selection order, cycling through the copied notes.</summary>
    public sealed class PasteNoteParametersCommand : NoteCommand {
        readonly record struct Values(UPitch? Pitch, UVibrato? Vibrato, List<UExpression>? Expressions);
        readonly Values[] before, after;
        public override ValidateOptions ValidateOptions { get; }

        public PasteNoteParametersCommand(UProject project, UVoicePart part, IEnumerable<UNote> targets,
                IReadOnlyList<UNote> sources, bool pitch, bool vibrato, string[] keys) : base(part, targets) {
            if (sources.Count == 0) throw new ArgumentException("No copied notes.", nameof(sources));
            ValidateOptions = new ValidateOptions {
                Part = part,
                SkipTiming = true,
                SkipPhoneme = keys.Length == 0,
                SkipPhonemizer = !keys.Any(SetNoteExpressionCommand.NeedsPhonemizer),
            };
            var track = project.tracks[part.trackNo];
            before = new Values[Notes.Length];
            after = new Values[Notes.Length];
            // Resolve each copied expression once. Apply it to a private list using the
            // destination's phoneme indexes, including gaps and shorter/longer notes.
            var values = keys.Length == 0 ? null : sources.Take(Notes.Length).Select(source =>
                keys.Select(key => source.GetExpressionNoteHas(project, track, key)).ToArray()).ToArray();
            var scratch = values == null ? null : new UNote();
            for (int i = 0; i < Notes.Length; i++) {
                var note = Notes[i];
                int index = i % sources.Count;
                var source = sources[index];
                before[i] = new Values(pitch ? note.pitch : null, vibrato ? note.vibrato : null,
                    scratch == null ? null : note.phonemeExpressions);
                if (scratch != null) {
                    scratch.phonemeIndexes = note.phonemeIndexes;
                    scratch.phonemeExpressions = new List<UExpression>(note.phonemeExpressions);
                    for (int j = 0; j < keys.Length; j++) {
                        scratch.SetExpression(project, track, keys[j], values![index][j]);
                    }
                }
                after[i] = new Values(pitch ? source.pitch.Clone() : null, vibrato ? source.vibrato.Clone() : null,
                    scratch?.phonemeExpressions);
            }
        }

        public override string ToString() => "Paste note parameters";
        public override void Execute() => Apply(after);
        public override void Unexecute() => Apply(before);

        void Apply(Values[] values) {
            lock (Part) {
                for (int i = 0; i < Notes.Length; i++) {
                    var note = Notes[i];
                    var value = values[i];
                    if (value.Pitch != null) note.pitch = value.Pitch;
                    if (value.Vibrato != null) note.vibrato = value.Vibrato;
                    if (value.Expressions != null) note.phonemeExpressions = value.Expressions;
                }
            }
        }
    }
}
