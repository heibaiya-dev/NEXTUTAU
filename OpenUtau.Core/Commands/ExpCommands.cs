using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.Core {
    public abstract class ExpCommand : UCommand {
        public UVoicePart Part;
        public UNote Note;
        public string Key;
        public virtual int? EditStartTick => null;
        public override Pipeline.ImpactSet Impact => Pipeline.ImpactSet.CurvesOf(Part, Key);
        public override ValidateOptions ValidateOptions
            => new ValidateOptions {
                SkipTiming = true,
                Part = Part,
                SkipPhonemizer = true,
            };
        public ExpCommand(UVoicePart part) {
            Part = part;
        }
    }

    public class SetNoteExpressionCommand : ExpCommand {
        static readonly HashSet<string> needsPhonemizer = new HashSet<string> {
            Format.Ustx.ALT, Format.Ustx.CLR, Format.Ustx.SHFT, Format.Ustx.VEL
        };
        internal static bool NeedsPhonemizer(string key) => needsPhonemizer.Contains(key);

        public readonly UProject project;
        public readonly UTrack track;
        public readonly float?[] newValue;
        public readonly float?[] oldValue;
        public override ValidateOptions ValidateOptions
            => new ValidateOptions {
                SkipTiming = true,
                Part = Part,
                SkipPhonemizer = !NeedsPhonemizer(Key),
            };
        public SetNoteExpressionCommand(UProject project, UTrack track, UVoicePart part, UNote note, string abbr, float?[] values) : base(part) {
            this.project = project;
            this.track = track;
            this.Note = note;
            Key = abbr;
            newValue = values;
            oldValue = note.GetExpressionNoteHas(project, track, abbr);
        }
        public override string ToString() => $"Set note expression {Key}";
        public override void Execute() => Note.SetExpression(project, track, Key, newValue);
        public override void Unexecute() => Note.SetExpression(project, track, Key, oldValue);
    }

    public class SetNotesSameExpressionCommand : ExpCommand {
        static readonly HashSet<string> needsPhonemizer = new HashSet<string> {
            Format.Ustx.ALT, Format.Ustx.CLR, Format.Ustx.SHFT, Format.Ustx.VEL
        };

        public readonly UProject project;
        public readonly UTrack track;
        public readonly UNote[] notes;
        public readonly float? newValue;
        public readonly float?[][] oldValue;
        public override ValidateOptions ValidateOptions
            => new ValidateOptions {
                SkipTiming = true,
                Part = Part,
                SkipPhonemizer = !needsPhonemizer.Contains(Key),
            };
        public SetNotesSameExpressionCommand(UProject project, UTrack track, UVoicePart part, IEnumerable<UNote> notes, string abbr, float? value) : base(part) {
            this.project = project;
            this.track = track;
            Key = abbr;
            this.notes = notes.ToArray();
            newValue = value;
            oldValue = notes.Select(note => note.GetExpressionNoteHas(project, track, abbr)).ToArray();
        }
        public override string ToString() => $"Set note expression {Key}";
        public override void Execute() {
            for (var i = 0; i < notes.Length; i++) {
                notes[i].SetExpression(project, track, Key, new float?[] { newValue });
            }
        }
        public override void Unexecute() {
            for (var i = 0; i < notes.Length; i++) {
                notes[i].SetExpression(project, track, Key, oldValue[i]);
            }
        }
    }

    public class SetPhonemeExpressionCommand : ExpCommand {
        static readonly HashSet<string> needsPhonemizer = new HashSet<string> {
            Format.Ustx.ALT, Format.Ustx.CLR, Format.Ustx.SHFT, Format.Ustx.VEL
        };

        public readonly UProject project;
        public readonly UTrack track;
        public readonly UPhoneme phoneme;
        public readonly float? newValue;
        public readonly float? oldValue;
        public override ValidateOptions ValidateOptions
            => new ValidateOptions {
                SkipTiming = true,
                Part = Part,
                SkipPhonemizer = !needsPhonemizer.Contains(Key),
            };
        public SetPhonemeExpressionCommand(UProject project, UTrack track, UVoicePart part, UPhoneme phoneme, string abbr, float? value) : base(part) {
            this.project = project;
            this.track = track;
            this.phoneme = phoneme;
            Key = abbr;
            newValue = value;
            var oldExp = phoneme.GetExpression(project, track, abbr);
            if (oldExp.Item2) {
                oldValue = oldExp.Item1;
            } else {
                oldValue = null;
            }
        }
        public override string ToString() => $"Set phoneme expression {Key}";
        public override void Execute() {
            phoneme.SetExpression(project, track, Key, newValue);
        }
        public override void Unexecute() {
            phoneme.SetExpression(project, track, Key, oldValue);
        }
    }

    public class ResetExpressionsCommand : ExpCommand {
        List<UExpression> phonemeExpressions;
        public ResetExpressionsCommand(UVoicePart part, UNote note) : base(part) {
            Note = note;
            phonemeExpressions = note.phonemeExpressions;
        }
        public override string ToString() => "Reset expressions.";
        public override void Execute() {
            Note.phonemeExpressions = new List<UExpression>();
        }
        public override void Unexecute() {
            Note.phonemeExpressions = phonemeExpressions;
        }
    }

    public abstract class PitchExpCommand : ExpCommand {
        public PitchExpCommand(UVoicePart part) : base(part) { }
        public override ValidateOptions ValidateOptions => new ValidateOptions {
            SkipTiming = true,
            Part = Part,
            SkipPhonemizer = true,
            SkipPhoneme = true,
        };
    }

    public class DeletePitchPointCommand : PitchExpCommand {
        public int Index;
        public PitchPoint Point;
        public DeletePitchPointCommand(UVoicePart part, UNote note, int index) : base(part) {
            this.Note = note;
            this.Index = index;
            this.Point = Note.pitch.data[Index];
        }
        public override string ToString() { return "Delete pitch point"; }
        public override void Execute() { Note.pitch.data.RemoveAt(Index); }
        public override void Unexecute() { Note.pitch.data.Insert(Index, Point); }
    }

    public class ChangePitchPointShapeCommand : PitchExpCommand {
        public PitchPoint Point;
        public PitchPointShape NewShape;
        public PitchPointShape OldShape;
        public ChangePitchPointShapeCommand(UVoicePart part, PitchPoint point, PitchPointShape shape) : base(part) {
            this.Point = point;
            this.NewShape = shape;
            this.OldShape = point.shape;
        }
        public override string ToString() { return "Change pitch point shape"; }
        public override void Execute() { Point.shape = NewShape; }
        public override void Unexecute() { Point.shape = OldShape; }
    }

    public class SetPitchPointShapeCommand : PitchExpCommand {
        public UNote[] Notes;
        public PitchPointShape NewShape;
        public PitchPointShape[][] OldShapes;
        public SetPitchPointShapeCommand(UVoicePart part, IEnumerable<UNote> notes, PitchPointShape shape) : base(part) {
            this.Notes = notes.ToArray();
            this.NewShape = shape;
            this.OldShapes = notes
                .Select(note => note.pitch.data
                    .Select(point => point.shape)
                    .ToArray())
                .ToArray();
        }
        public override string ToString() { return "Change pitch point shape"; }
        public override void Execute() {
            foreach (var note in Notes) {
                foreach (var point in note.pitch.data) {
                    point.shape = NewShape;
                }
            }
        }
        public override void Unexecute() {
            for (var i = 0; i < Notes.Length; i++) {
                var note = Notes[i];
                var shapes = OldShapes[i];
                for (var p = 0; p < shapes.Length; p++) {
                    note.pitch.data[p].shape = shapes[p];
                }
            }
        }
    }

    public class SnapPitchPointCommand : PitchExpCommand {
        readonly float X, Y;
        public SnapPitchPointCommand(UVoicePart part, UNote note) : base(part) {
            Note = note;
            X = Note.pitch.data.First().X;
            Y = Note.pitch.data.First().Y;
        }
        public override string ToString() { return "Toggle pitch snap"; }
        public override void Execute() {
            Note.pitch.snapFirst = !Note.pitch.snapFirst;
            if (!Note.pitch.snapFirst) {
                Note.pitch.data.First().X = X;
                Note.pitch.data.First().Y = Y;
            }
        }
        public override void Unexecute() {
            Note.pitch.snapFirst = !Note.pitch.snapFirst;
            if (!Note.pitch.snapFirst) {
                Note.pitch.data.First().X = X;
                Note.pitch.data.First().Y = Y;
            }
        }
    }

    public class AddPitchPointCommand : PitchExpCommand {
        public int Index;
        public PitchPoint Point;
        public AddPitchPointCommand(UVoicePart part, UNote note, PitchPoint point, int index) : base(part) {
            this.Note = note;
            this.Index = index;
            this.Point = point;
        }
        public override string ToString() { return "Add pitch point"; }
        public override void Execute() { Note.pitch.data.Insert(Index, Point); }
        public override void Unexecute() { Note.pitch.data.RemoveAt(Index); }
    }

    public class MovePitchPointCommand : PitchExpCommand {
        readonly PitchPoint point;
        readonly float deltaX;
        readonly float deltaY;
        public MovePitchPointCommand(UVoicePart part, PitchPoint point, float deltaX, float deltaY) : base(part) {
            this.point = point;
            this.deltaX = deltaX;
            this.deltaY = deltaY;
        }
        public override string ToString() { return "Move pitch point"; }
        public override void Execute() { point.X += deltaX; point.Y += deltaY; }
        public override void Unexecute() { point.X -= deltaX; point.Y -= deltaY; }
    }

    public class ResetPitchPointsCommand : PitchExpCommand {
        UPitch oldPitch;
        UPitch newPitch;
        public ResetPitchPointsCommand(UVoicePart part, UNote note) : base(part) {
            Note = note;
            oldPitch = note.pitch;
            newPitch = new UPitch();
            int start = NotePresets.Default.DefaultPortamento.PortamentoStart;
            int length = NotePresets.Default.DefaultPortamento.PortamentoLength;
            var shape = NotePresets.Default.DefaultPitchShape;
            newPitch.AddPoint(new PitchPoint(start, 0, shape));
            newPitch.AddPoint(new PitchPoint(start + length, 0, shape));
        }
        public override string ToString() => "Reset pitch points";
        public override void Execute() => Note.pitch = newPitch;
        public override void Unexecute() => Note.pitch = oldPitch;
    }

    public class SetPitchPointsCommand : PitchExpCommand {
        UPitch[] oldPitch;
        UNote[] Notes;
        UPitch newPitch;
        public SetPitchPointsCommand(UVoicePart part, UNote note, UPitch pitch) : base(part) {
            Notes = new UNote[] { note };
            oldPitch = Notes.Select(note => note.pitch).ToArray();
            newPitch = pitch;
        }

        public SetPitchPointsCommand(UVoicePart part, IEnumerable<UNote> notes, UPitch pitch) : base(part) {
            Notes = notes.ToArray();
            oldPitch = Notes.Select(note => note.pitch).ToArray();
            newPitch = pitch;
        }
        public override string ToString() => "Set pitch points";
        public override void Execute(){
            lock (Part) {
                for (var i=0; i<Notes.Length; i++) {
                    Notes[i].pitch = newPitch.Clone();
                }
            }
        }
        public override void Unexecute() {
            lock (Part) {
                for (var i = 0; i < Notes.Length; i++) {
                    Notes[i].pitch = oldPitch[i];
                }
            }
        }
    }

    public class SetCurveCommand : ExpCommand {
        readonly UProject project;
        readonly string abbr;
        readonly int x;
        readonly int y;
        readonly int lastX;
        readonly int lastY;
        readonly (int x, int y)[]? points;
        int[] oldXs;
        int[] oldYs;
        int[] oldBreaks;
        // The line lies outside the part, where values would have no effect.
        readonly bool outside;
        public override int? EditStartTick { get; }
        public override bool Silent => true;
        public override ValidateOptions ValidateOptions
            => new ValidateOptions {
                SkipTiming = true,
                Part = Part,
                SkipPhonemizer = true,
                SkipPhoneme = true,
            };
        private SetCurveCommand(UProject project, UVoicePart part, string abbr) : base(part) {
            this.project = project;
            this.abbr = abbr;
            Key = abbr;
            var curve = part.curves.FirstOrDefault(c => c.abbr == abbr);
            oldXs = curve?.xs.ToArray();
            oldYs = curve?.ys.ToArray();
            oldBreaks = curve?.breaks?.ToArray();
        }
        /// <param name="withinPart">
        /// Cut the line to the part's ticks, as for drawing in the piano roll, which shows the track around the part.
        /// </param>
        public SetCurveCommand(UProject project, UVoicePart part, string abbr, int x, int y, int lastX, int lastY, bool withinPart = false)
            : this(project, part, abbr) {
            double y0 = y;
            double y1 = lastY;
            outside = withinPart && !part.ClipToPart(ref x, ref y0, ref lastX, ref y1);
            this.x = x;
            this.y = (int)Math.Round(y0);
            this.lastX = lastX;
            this.lastY = (int)Math.Round(y1);
            EditStartTick = Math.Max(0, Math.Min(x, lastX));
        }
        /// <summary>Write independent points in order, with one undo snapshot and one validation per brush update.</summary>
        public SetCurveCommand(UProject project, UVoicePart part, string abbr,
                IEnumerable<(int x, int y)> points, bool withinPart = false) : this(project, part, abbr) {
            this.points = points.Where(p => !withinPart || part.ContainsTick(p.x)).ToArray();
            outside = this.points.Length == 0;
            EditStartTick = outside ? null : Math.Max(0, this.points.Min(p => p.x));
        }
        public override string ToString() => "Edit Curve";
        public override void Execute() {
            if (outside) {
                return;
            }
            var curve = Part.curves.FirstOrDefault(c => c.abbr == abbr);
            if (project.expressions.TryGetValue(abbr, out var descriptor)) {
                if (curve == null) {
                    curve = new UCurve(descriptor);
                    Part.curves.Add(curve);
                }
                int Clamp(int value) => (int)Math.Clamp(value, descriptor.min, descriptor.max);
                int empty = Util.ExpressionDefaultResolver.GetEffectiveDefaultInt(project, project.tracks[Part.trackNo], abbr);
                if (points == null) {
                    curve.Set(x, Clamp(y), lastX, Clamp(lastY), empty);
                } else {
                    foreach (var (tick, value) in points) {
                        int clamped = Clamp(value);
                        curve.Set(tick, clamped, tick, clamped, empty);
                    }
                }
            }
        }
        public override void Unexecute() {
            CurveCommandUtil.RestoreCurvePoints(Part.curves.FirstOrDefault(c => c.abbr == abbr), oldXs, oldYs, oldBreaks);
        }
        public override bool CanMerge(IList<UCommand> commands) {
            return commands.All(c => c is SetCurveCommand edit && edit.Part == Part && edit.abbr == abbr);
        }
        public override UCommand Merge(IList<UCommand> commands) {
            var first = commands.First() as SetCurveCommand;
            var last = commands.Last() as SetCurveCommand;
            var curve = Part.curves.FirstOrDefault(c => c.abbr == abbr);
            if (curve == null) {
                // Nothing was written: every sample of the stroke fell outside the part, or the
                // expression is unknown to the project. Merging must not simplify a curve that
                // doesn't exist (that used to throw and leave the undo group open forever).
                return new MergedSetCurveCommand(
                    last.project, last.Part, last.abbr,
                    first.oldXs, first.oldYs, first.oldBreaks, null, null, null);
            }
            curve.Simplify();
            int[] newXs = curve?.xs.ToArray();
            int[] newYs = curve?.ys.ToArray();
            int[] newBreaks = curve?.breaks?.ToArray();
            return new MergedSetCurveCommand(
                last.project, last.Part, last.abbr,
                first.oldXs, first.oldYs, first.oldBreaks, newXs, newYs, newBreaks);
        }

        // Only the first segment of an uninterrupted stroke owns its before-image.
        // Later segments use the normal Execute and Merge paths without copying the curve.
        private SetCurveCommand(SetCurveCommand previous, int x, int y, int lastX, int lastY) : base(previous.Part) {
            project = previous.project;
            Key = abbr = previous.abbr;
            (oldXs, oldYs, oldBreaks) = (previous.oldXs, previous.oldYs, previous.oldBreaks);
            (this.x, this.y, this.lastX, this.lastY) = (x, y, lastX, lastY);
        }

        internal sealed class PitchStroke : SetCurveCommand {
            readonly bool continuation;
            public override int? EditStartTick { get; }

            internal PitchStroke(UProject project, UVoicePart part, int x, int y, int lastX, int lastY)
                : base(project, part, Format.Ustx.PITD, x, y, lastX, lastY) {
                EditStartTick = base.EditStartTick;
            }

            internal PitchStroke(PitchStroke previous, int x, int y, int lastX, int lastY)
                : base(previous, x, y, lastX, lastY) {
                continuation = true;
                EditStartTick = Math.Max(0, Math.Min(x, lastX));
            }

            // Rollback walks backwards to the first segment, which restores the whole stroke.
            public override void Unexecute() {
                if (!continuation) base.Unexecute();
            }
        }
    }

    /// <summary>
    /// RMB-erase: remove authored curve points so the range samples as CustomDefaultValue
    /// (empty / never edited), without writing default values into the curve.
    /// </summary>
    public class EraseCurveCommand : ExpCommand {
        readonly UProject project;
        readonly string abbr;
        readonly int x;
        readonly int lastX;
        int[] oldXs;
        int[] oldYs;
        int[] oldBreaks;
        public override ValidateOptions ValidateOptions
            => new ValidateOptions {
                SkipTiming = true,
                Part = Part,
                SkipPhonemizer = true,
                SkipPhoneme = true,
            };
        public EraseCurveCommand(UProject project, UVoicePart part, string abbr, int x, int lastX) : base(part) {
            this.project = project;
            this.abbr = abbr;
            Key = abbr;
            this.x = x;
            this.lastX = lastX;
            var curve = part.curves.FirstOrDefault(c => c.abbr == abbr);
            oldXs = curve?.xs.ToArray();
            oldYs = curve?.ys.ToArray();
            oldBreaks = curve?.breaks?.ToArray();
        }
        public override string ToString() => "Erase Curve";
        public override void Execute() {
            var curve = Part.curves.FirstOrDefault(c => c.abbr == abbr);
            if (curve == null) {
                return;
            }
            int empty = Util.ExpressionDefaultResolver.GetEffectiveDefaultInt(
                project, project.tracks[Part.trackNo], abbr);
            curve.Erase(x, lastX, empty);
        }
        public override void Unexecute() {
            CurveCommandUtil.RestoreCurvePoints(Part.curves.FirstOrDefault(c => c.abbr == abbr), oldXs, oldYs, oldBreaks);
        }
        public override bool CanMerge(IList<UCommand> commands) {
            return commands.All(c => c is EraseCurveCommand);
        }
        public override UCommand Merge(IList<UCommand> commands) {
            var first = commands.First() as EraseCurveCommand;
            var last = commands.Last() as EraseCurveCommand;
            var curve = Part.curves.FirstOrDefault(c => c.abbr == abbr);
            return new MergedSetCurveCommand(
                last.project, last.Part, last.abbr,
                first.oldXs, first.oldYs, first.oldBreaks,
                curve?.xs.ToArray(), curve?.ys.ToArray(), curve?.breaks?.ToArray());
        }
    }

    public class MergedSetCurveCommand : ExpCommand {
        readonly UProject project;
        readonly string abbr;
        readonly int[] oldXs;
        readonly int[] oldYs;
        readonly int[] oldBreaks;
        readonly int[] newXs;
        readonly int[] newYs;
        readonly int[] newBreaks;
        readonly bool setReal;
        // Curve-only edit: same options as the SetCurveCommand it replaces in batch writes.
        public override ValidateOptions ValidateOptions
            => new ValidateOptions {
                SkipTiming = true,
                Part = Part,
                SkipPhonemizer = true,
                SkipPhoneme = true,
            };
        public MergedSetCurveCommand(UProject project, UVoicePart part,
            string abbr, int[] oldXs, int[] oldYs, int[] newXs, int[] newYs, bool setReal = false)
            : this(project, part, abbr, oldXs, oldYs, null, newXs, newYs, null, setReal) { }
        public MergedSetCurveCommand(UProject project, UVoicePart part,
            string abbr, int[] oldXs, int[] oldYs, int[] oldBreaks, int[] newXs, int[] newYs, int[] newBreaks, bool setReal = false) : base(part) {
            this.project = project;
            this.abbr = abbr;
            Key = setReal ? string.Empty : abbr;
            this.oldXs = oldXs;
            this.oldYs = oldYs;
            this.oldBreaks = oldBreaks;
            this.newXs = newXs;
            this.newYs = newYs;
            this.newBreaks = newBreaks;
            this.setReal = setReal;
        }
        public override string ToString() => "Edit Curve";
        public override void Execute() {
            Apply(newXs, newYs, newBreaks);
        }
        public override void Unexecute() {
            Apply(oldXs, oldYs, oldBreaks);
        }
        private void Apply(int[] xs, int[] ys, int[] breaks) {
            var curve = Part.curves.FirstOrDefault(c => c.abbr == abbr);
            if (xs == null && ys == null && breaks == null) {
                // "No curve" on this side of the command: e.g. a stroke that only ran outside the
                // part, or the undo of the stroke that created the curve. Don't create an empty
                // curve, but do take the points back out of one that exists.
                curve?.xs.Clear();
                curve?.ys.Clear();
                curve?.breaks?.Clear();
                return;
            }
            if (curve == null && project.expressions.TryGetValue(abbr, out var descriptor)) {
                curve = new UCurve(descriptor);
                Part.curves.Add(curve);
            }
            GetCurveXs(curve)?.Clear();
            GetCurveYs(curve)?.Clear();
            if (xs != null && ys != null) {
                GetCurveXs(curve)?.AddRange(xs);
                GetCurveYs(curve)?.AddRange(ys);
            }
            if (!setReal && curve != null) {
                if (curve.breaks == null) {
                    curve.breaks = new List<int>();
                } else {
                    curve.breaks.Clear();
                }
                if (breaks != null) {
                    curve.breaks.AddRange(breaks);
                }
            }
        }
        private List<int>? GetCurveXs(UCurve? curve) {
            return setReal ? curve?.realXs : curve?.xs;
        }
        private List<int>? GetCurveYs(UCurve? curve) {
            return setReal ? curve?.realYs : curve?.ys;
        }
    }

    public class PasteCurveCommand : ExpCommand {
        readonly UProject project;
        readonly string abbr;
        readonly int[] xs;
        readonly int[] ys;
        int[]? oldXs;
        int[]? oldYs;
        int[]? oldBreaks;
        public PasteCurveCommand(UProject project, UVoicePart part, string abbr, IEnumerable<int> xs, IEnumerable<int> ys) : base(part) {
            this.project = project;
            this.abbr = abbr;
            Key = abbr;
            this.xs = xs.ToArray();
            this.ys = ys.ToArray();
            var curve = part.curves.FirstOrDefault(c => c.abbr == abbr);
            oldXs = curve?.xs.ToArray();
            oldYs = curve?.ys.ToArray();
            oldBreaks = curve?.breaks?.ToArray();
        }
        public PasteCurveCommand(UProject project, UVoicePart part, string abbr, int startX, int startY, int endX, int endY) : base(part) {
            this.project = project;
            this.abbr = abbr;
            Key = abbr;
            this.xs = new int[] { startX, endX };
            this.ys = new int[] { startY, endY };
            var curve = part.curves.FirstOrDefault(c => c.abbr == abbr);
            oldXs = curve?.xs.ToArray();
            oldYs = curve?.ys.ToArray();
            oldBreaks = curve?.breaks?.ToArray();
        }
        public override string ToString() => "Edit Curve";
        public override void Execute() {
            var curve = Part.curves.FirstOrDefault(c => c.abbr == abbr);
            var track = project.tracks[Part.trackNo];
            if (track.TryGetExpDescriptor(project, abbr, out var descriptor)) {
                if (curve == null) {
                    curve = new UCurve(descriptor);
                    Part.curves.Add(curve);
                }

                var xs = this.xs.ToList();
                var ys = this.ys.ToList();
                int empty = Util.ExpressionDefaultResolver.GetEffectiveDefaultInt(project, track, abbr);
                xs.Insert(0, xs[0] - UCurve.interval);
                ys.Insert(0, curve.Sample(xs[0], empty));
                xs.Add(xs.Last() + UCurve.interval);
                ys.Add(curve.Sample(xs.Last(), empty));
                ys = ys.Select(y => (int)Math.Clamp(y, descriptor.min, descriptor.max)).ToList();

                curve.Set(xs.First(), ys.First(), xs.First(), ys.First(), empty);
                curve.Set(xs.Last(), ys.Last(), xs.Last(), ys.Last(), empty);
                for (int i = 0; i < xs.Count - 1; i++) {
                    curve.Set(xs[i + 1], ys[i + 1], xs[i], ys[i], empty);
                }
            }
        }
        public override void Unexecute() {
            CurveCommandUtil.RestoreCurvePoints(Part.curves.FirstOrDefault(c => c.abbr == abbr), oldXs, oldYs, oldBreaks);
        }
    }

    public class ClearCurveCommand : ExpCommand {
        readonly string abbr;
        readonly int[] oldXs;
        readonly int[] oldYs;
        readonly int[] oldBreaks;
        public ClearCurveCommand(UVoicePart part, string abbr) : base(part) {
            this.abbr = abbr;
            Key = abbr;
            var curve = Part.curves.FirstOrDefault(curve => curve.abbr == abbr);
            if (curve != null) {
                oldXs = curve.xs.ToArray();
                oldYs = curve.ys.ToArray();
                oldBreaks = curve.breaks?.ToArray();
            }
        }
        public override string ToString() => "Clear Curve";
        public override void Execute() {
            var curve = Part.curves.FirstOrDefault(curve => curve.abbr == abbr);
            if (curve != null) {
                curve.xs.Clear();
                curve.ys.Clear();
                curve.breaks?.Clear();
            }
        }
        public override void Unexecute() {
            CurveCommandUtil.RestoreCurvePoints(Part.curves.FirstOrDefault(curve => curve.abbr == abbr), oldXs, oldYs, oldBreaks);
        }
    }

    static class CurveCommandUtil {
        public static void RestoreCurvePoints(UCurve? curve, int[]? xs, int[]? ys, int[]? breaks) {
            if (curve == null) {
                return;
            }
            curve.xs.Clear();
            curve.ys.Clear();
            if (xs != null && ys != null) {
                curve.xs.AddRange(xs);
                curve.ys.AddRange(ys);
            }
            if (curve.breaks == null) {
                curve.breaks = new List<int>();
            } else {
                curve.breaks.Clear();
            }
            if (breaks != null) {
                curve.breaks.AddRange(breaks);
            }
        }
    }
}
