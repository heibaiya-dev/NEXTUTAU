using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using OpenUtau.App.SingerPlugins;
using OpenUtau.Core;
using OpenUtauMobile.Plugin.Abstractions;
using Serilog;

namespace OpenUtau.App.Views {
    public partial class PluginSingerSetupDialog : Window {
        readonly Dictionary<string, Func<PluginValue>> inputs = new(StringComparer.Ordinal);
        readonly List<Bitmap> previews = new();
        readonly IProgress<InstallProgress> progress;
        readonly CancellationTokenSource lifetime = new();
        ISingerInstallSession? session;
        InstallView? view;
        bool busy;
        bool committing;
        bool finished;

        public PluginSingerSetupDialog() {
            InitializeComponent();
            progress = new Progress<InstallProgress>(item => {
                if (!busy || lifetime.IsCancellationRequested) return;
                Status.Text = item.Message;
                OperationProgress.IsIndeterminate = item.Total is not > 0;
                if (item.Total is > 0) OperationProgress.Value = Math.Clamp(100d * item.Completed / item.Total.Value, 0, 100);
            });
            CancelButton.Click += (_, _) => Close();
            Closing += (_, e) => {
                if (!busy) return;
                e.Cancel = true;
                lifetime.Cancel();
                CancelButton.IsEnabled = false;
            };
        }

        internal static async Task InstallAsync(Window owner, PluginInstaller installer, string path) {
            if (!installer.Descriptor.Extensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))) {
                throw new InvalidDataException(Path.GetFileName(path));
            }
            var dialog = new PluginSingerSetupDialog { Title = installer.Descriptor.DisplayName };
            dialog.StepTitle.Text = installer.Descriptor.DisplayName;
            dialog.SourceName.Text = Path.GetFileName(path);
            var id = Guid.NewGuid();
            var root = Path.GetFullPath(PathManager.Inst.SingersInstallPath);
            var target = new InstallTarget("configured", root, root);
            var workspace = new InstallWorkspace(PathManager.Inst.CachePath, id);
            var files = new InstallFileOperations(workspace, [target], id);
            try {
                var context = new SingerInstallContext(id, CultureInfo.CurrentUICulture, new InstallSource(path, workspace),
                    workspace, SingerPluginHost.Roots(), [target], target.Id, SingerPluginHost.Instance, files,
                    installer.Plugin.Storage, installer.Plugin);
                var token = dialog.lifetime.Token;
                dialog.Opened += async (_, _) => await dialog.RunAsync(async () => {
                    dialog.session = await Task.Run(async () => await installer.Instance.CreateSessionAsync(context, token), token);
                    dialog.ShowStep(await Task.Run(async () => await dialog.session.AnalyzeAsync(dialog.progress, token), token), workspace);
                });
                dialog.BackButton.Click += async (_, _) => await dialog.RunAsync(async () => {
                    long revision = dialog.view!.Revision;
                    dialog.ShowStep(await Task.Run(async () => await dialog.session!.BackAsync(revision, token), token), workspace);
                });
                dialog.NextButton.Click += async (_, _) => await dialog.RunAsync(async () => {
                    var submission = dialog.Submission();
                    dialog.ShowStep(await Task.Run(async () => await dialog.session!.NextAsync(submission, dialog.progress, token), token), workspace);
                });
                dialog.InstallButton.Click += async (_, _) => await dialog.RunAsync(() =>
                    dialog.CommitAsync(installer.Descriptor.Id, target, files, token));
                await dialog.ShowDialog(owner);
            } finally {
                try {
                    if (dialog.session != null) await dialog.session.DisposeAsync();
                } finally {
                    dialog.ClearStep();
                    dialog.lifetime.Dispose();
                    files.Cleanup();
                    // Even an installer that failed after the move has changed the catalog.
                    if (!files.Published.IsEmpty) DocManager.Inst.ExecuteCmd(new SingersChangedNotification());
                }
            }
        }

        async Task RunAsync(Func<Task> action) {
            if (busy || finished) return;
            busy = true;
            Form.IsEnabled = BackButton.IsEnabled = NextButton.IsEnabled = InstallButton.IsEnabled = false;
            Status.Text = string.Empty;
            OperationProgress.IsVisible = OperationProgress.IsIndeterminate = true;
            try {
                await action();
            } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) {
                finished = true;
            } catch (Exception e) {
                Log.Warning(e, "Singer installer failed: {Installer}", Title);
                finished = view == null || committing || e is SingerInstallException { IsTerminal: true };
                if (finished) await MessageBox.ShowError(this, e);
                else Status.Text = e.Message;
            } finally {
                busy = false;
                OperationProgress.IsVisible = false;
                Form.IsEnabled = BackButton.IsEnabled = NextButton.IsEnabled = InstallButton.IsEnabled = true;
                if (finished || lifetime.IsCancellationRequested) Close();
            }
        }

        async Task CommitAsync(string installerId, InstallTarget target, InstallFileOperations files, CancellationToken token) {
            var submission = Submission();
            var plan = await Task.Run(async () => await session!.PrepareAsync(new(target.Id), submission, progress, token), token);
            token.ThrowIfCancellationRequested();
            if (plan.PlanId == Guid.Empty || plan.Revision != submission.ExpectedRevision || plan.InstallerId != installerId ||
                    plan.TargetId != target.Id || plan.DestinationPaths.IsDefaultOrEmpty) throw new InvalidDataException(installerId);
            if (!plan.Diagnostics.IsDefault && plan.Diagnostics.Any(d => d.Severity == PluginDiagnosticSeverity.Error)) {
                throw new InvalidDataException(string.Join("\n", plan.Diagnostics.Select(d => d.Message)));
            }
            foreach (string destination in plan.DestinationPaths) {
                InstallPaths.RequireInside(target.Path, destination);
                InstallFileOperations.RequireAbsent(destination);
            }
            string summary = plan.Summary + "\n\n" + string.Join("\n", plan.DestinationPaths);
            if (await MessageBox.Show(this, summary, Title!, MessageBox.MessageBoxButtons.OkCancel) != MessageBox.MessageBoxResult.Ok) return;
            token.ThrowIfCancellationRequested();
            committing = true;
            files.PlannedPaths = plan.DestinationPaths;
            files.CanPublish = true;
            InstallResult result;
            try {
                result = await Task.Run(async () => await session!.InstallAsync(plan.PlanId, progress, token), token);
            } finally {
                files.CanPublish = false;
            }
            if (result.Status != InstallResultStatus.Committed || plan.DestinationPaths.Any(path => files.Published.All(item =>
                    !string.Equals(item.Path, Path.GetFullPath(path), InstallPaths.Comparison)))) {
                throw new IOException(result.Diagnostics.IsDefaultOrEmpty ? ThemeManager.GetString("errors.failed.installsinger")
                    : string.Join("\n", result.Diagnostics.Select(d => d.Message)));
            }
            finished = true;
        }

        void ClearStep() {
            inputs.Clear();
            Form.Children.Clear();
            foreach (var preview in previews) preview.Dispose();
            previews.Clear();
        }

        void ShowStep(InstallView next, InstallWorkspace workspace) {
            if (next.Steps.IsDefaultOrEmpty || (view != null && next.Revision <= view.Revision)) {
                throw new InvalidDataException(next.CurrentStepId);
            }
            var step = next.Steps.Single(item => item.Id == next.CurrentStepId);
            ClearStep();
            StepTitle.Text = step.Title;
            foreach (var content in step.Content.IsDefault ? [] : step.Content) {
                if (!string.IsNullOrWhiteSpace(content.Title) && content.Title != step.Title) {
                    Form.Children.Add(new TextBlock { Text = content.Title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
                }
                if (content.Kind == InstallContentKind.Image) {
                    try {
                        using var stream = File.OpenRead(workspace.GetPath(content.Value));
                        var bitmap = Bitmap.DecodeToHeight(stream, 160);
                        previews.Add(bitmap);
                        Form.Children.Add(new Image { Source = bitmap, Height = 160, Stretch = Stretch.Uniform });
                    } catch (Exception e) {
                        Log.Debug(e, "Unable to display the singer preview");
                    }
                } else {
                    Form.Children.Add(new SelectableTextBlock { Text = content.Value, TextWrapping = TextWrapping.Wrap });
                }
            }
            foreach (var field in step.Fields.IsDefault ? [] : step.Fields) {
                if (field.IsVisible) AddField(field);
            }
            var diagnostics = next.Diagnostics.IsDefault ? ImmutableArray<PluginDiagnostic>.Empty : next.Diagnostics;
            Status.Text = string.Join("\n", diagnostics.Select(d => d.Message));
            BackButton.IsVisible = next.CanGoBack;
            NextButton.IsVisible = next.CanGoNext;
            InstallButton.IsVisible = next.CanPrepare && !diagnostics.Any(d => d.Severity == PluginDiagnosticSeverity.Error);
            view = next;
        }

        void AddField(PluginFieldDescriptor field) {
            Form.Children.Add(new TextBlock { Text = field.Label + (field.IsRequired ? " *" : ""), TextWrapping = TextWrapping.Wrap });
            Control control;
            Func<PluginValue> read;
            switch (field.Kind) {
                case PluginFieldKind.Text:
                    var text = new TextBox { Text = (field.DefaultValue as PluginValue.Text)?.Value };
                    control = text;
                    read = () => new PluginValue.Text(text.Text ?? string.Empty);
                    break;
                case PluginFieldKind.Selection:
                    var options = field.Options;
                    var selection = new ComboBox {
                        ItemsSource = options.Select(item => item.Label).ToArray(),
                        SelectedIndex = Array.FindIndex(options.ToArray(), item => item.Id == (field.DefaultValue as PluginValue.Selection)?.Value),
                    };
                    control = selection;
                    read = () => new PluginValue.Selection(selection.SelectedIndex < 0 ? "" : options[selection.SelectedIndex].Id);
                    break;
                case PluginFieldKind.Boolean:
                    var check = new CheckBox { IsChecked = (field.DefaultValue as PluginValue.Boolean)?.Value ?? false };
                    control = check;
                    read = () => new PluginValue.Boolean(check.IsChecked == true);
                    break;
                case PluginFieldKind.Number:
                    var number = new NumericUpDown { Value = (field.DefaultValue as PluginValue.Number)?.Value,
                        Minimum = field.Minimum ?? decimal.MinValue, Maximum = field.Maximum ?? decimal.MaxValue };
                    control = number;
                    read = () => new PluginValue.Number(number.Value ?? throw new InvalidDataException(field.Label));
                    break;
                default:
                    throw new NotSupportedException($"{field.Label}: {field.Kind}");
            }
            control.HorizontalAlignment = HorizontalAlignment.Stretch;
            control.IsEnabled = field.IsEnabled;
            Form.Children.Add(control);
            if (!string.IsNullOrWhiteSpace(field.Description)) {
                Form.Children.Add(new TextBlock { Text = field.Description, Opacity = 0.75, TextWrapping = TextWrapping.Wrap });
            }
            if (field.IsEnabled) inputs.Add(field.Id, () => {
                var value = read();
                if (field.IsRequired && (value is PluginValue.Text t && string.IsNullOrWhiteSpace(t.Value) ||
                        value is PluginValue.Selection { Value.Length: 0 } || value is PluginValue.Boolean { Value: false })) {
                    control.Focus();
                    throw new InvalidDataException(field.Label);
                }
                return value;
            });
        }

        InstallSubmission Submission() => new(view!.CurrentStepId, view.Revision,
            inputs.ToImmutableDictionary(pair => pair.Key, pair => pair.Value(), StringComparer.Ordinal));
    }
}
