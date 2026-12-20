using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using OpenUtau.Core;
using OpenUtau.Core.Assistant.Transcribe;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.App.Views {
    public partial class MainWindow {
        bool separatingAudio;
        internal Func<Window, IEnumerable<string>, CancellationToken, Task<bool>> EnsureSeparationModel { get; set; }
            = ModelResourcePrompt.EnsureAsync;
        internal WavePartSeparation.SeparateFile SeparateAudioFile { get; set; } = VocalSeparationService.SeparateAsync;

        Task SeparatePartAsync(UPart part, bool vocalsOnly) =>
            part is UWavePart wave && DocManager.Inst.Project.tracks.ElementAtOrDefault(part.trackNo) is UTrack track
                ? SeparateAudioAsync(track, vocalsOnly, wave) : Task.CompletedTask;

        internal async Task SeparateAudioAsync(UTrack track, bool vocalsOnly, UWavePart? selected = null) {
            if (separatingAudio || !IsVisible) return;
            separatingAudio = true;
            try {
                using var request = WavePartSeparation.Capture(track, selected);
                if (request == null) return;
                string action = vocalsOnly ? "context.part.removeaccompaniment" : "context.part.removevocals";
                string label = ThemeManager.GetString(vocalsOnly ? "context.part.separation.vocals" : "context.part.separation.instrumental");
                void Cancel(object? sender, EventArgs e) => request.Cancel();
                Closed += Cancel;
                try {
                    if (!await EnsureSeparationModel(this, [ModelCatalog.Separation], request.Token)) return;
                    request.Token.ThrowIfCancellationRequested();
                    var dialog = new AudioSeparationDialog {
                        Title = ThemeManager.GetString(action),
                    };
                    dialog.TrackMessage.Text = ThemeManager.GetString(request.MuteSource
                        ? "context.part.separation.mute" : "context.part.separation.keep");
                    dialog.Closed += Cancel;
                    UTrack result;
                    try {
                        _ = dialog.ShowDialog(this);
                        result = await request.ApplyAsync(vocalsOnly, label, action, SeparateAudioFile,
                            new Progress<(string File, double Fraction)>(dialog.Report));
                    } finally {
                        dialog.Closed -= Cancel;
                        if (dialog.IsVisible) dialog.Close();
                    }
                    DocManager.Inst.ExecuteCmd(new ToastNotification("MainWindow", result.TrackName,
                        request.MuteSource ? "context.part.separation.muted" : "context.part.separation.kept") {
                        title = result.TrackName, type = "Success", durationSec = 6,
                    });
                } catch (OperationCanceledException) when (request.Token.IsCancellationRequested) {
                    // Cancelling the dialog or changing documents discards every pending file.
                } finally {
                    Closed -= Cancel;
                    if (request.ProjectChanged && IsVisible) {
                        DocManager.Inst.ExecuteCmd(new ToastNotification("MainWindow", "Project changed",
                            "context.part.separation.changed") { title = ThemeManager.GetString(action) });
                    }
                }
            } catch (Exception ex) {
                Log.Error(ex, "Failed to separate audio track");
                if (IsVisible) await MessageBox.ShowError(this, ex);
            } finally {
                separatingAudio = false;
            }
        }
    }
}
