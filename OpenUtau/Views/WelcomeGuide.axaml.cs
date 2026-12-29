using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using NextUtau.PerformanceUI;
using OpenUtau.App.Performance;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.DiffSinger;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Views {
    public partial class WelcomeGuide : Window {
        sealed record Choice(string Id, string Label) {
            public override string ToString() => Label;
        }
        const int PerformancePage = 3;
        const int SetupPage = PerformancePage + 1;
        static readonly string[] Efforts = ["low", "high", "max"];
        readonly CancellationTokenSource lifetime = new();
        int page;
        int previous = 2;
        bool updating;
        internal int CurrentPage => page;

        public WelcomeGuide() : this(false) { }

        internal WelcomeGuide(bool resourcesOnly) {
            InitializeComponent();
            DialogCaption.Attach(this, closeOnly: true);
            Opened += FitWorkingArea;
            if (!resourcesOnly) Opened += StartAnimation;
            else Opened += (_, _) => ShowPage(DownloadPage);
            Closed += (_, _) => {
                if (page == PerformancePage && PerformanceProfile.NeedsSetup) PerformanceProfile.Dismiss();
                lifetime.Cancel();
                lifetime.Dispose();
            };
            foreach (var item in new Control[] { ModelLesson, PitchLesson, PerformanceStep, Setup, ResourcesPage, Actions }) {
                FluentMotion.RevealOnToggle(item, item, 0, 9, milliseconds: 210);
            }
            LessonSlider.ValueChanged += (_, _) => UpdateEffortLesson();
            ExpressionSlider.ValueChanged += (_, _) => Score.SetExpression((int)ExpressionSlider.Value);
            ServiceBox.SelectionChanged += (_, _) => { if (!updating) FillModels(); };
            ModelBox.SelectionChanged += (_, _) => { if (!updating) FillEfforts(); };
            EffortBox.SelectionChanged += (_, _) => ResetTest();
            UpdateEffortLesson();
            if (resourcesOnly) {
                Title = "NEXTUTAU · 模型资源";
                Actions.IsVisible = true;
            }
        }

        void FitWorkingArea(object? sender, EventArgs args) {
            var screen = Screens.ScreenFromWindow(Owner ?? this) ?? Screens.Primary;
            if (screen != null) {
                MaxWidth = Math.Max(MinWidth, screen.WorkingArea.Width / screen.Scaling - 32);
                MaxHeight = Math.Max(MinHeight, screen.WorkingArea.Height / screen.Scaling - 32);
            }
        }

        async void StartAnimation(object? sender, EventArgs args) {
            var token = lifetime.Token;
            if (!FluentMotion.ReducedMotion) {
                var clock = Stopwatch.StartNew();
                try {
                    while (clock.ElapsedMilliseconds < 1080) {
                        double t = clock.Elapsed.TotalMilliseconds / 1080;
                        Score.Progress = t * t * (3 - 2 * t);
                        await Task.Delay(16, token);
                    }
                } catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            }
            if (token.IsCancellationRequested) return;
            Score.Progress = 1;
            Actions.IsVisible = true;
            NextButton.Focus();
        }

        void UpdateEffortLesson() {
            int index = (int)Math.Round(LessonSlider.Value);
            EffortReadout.Text = AgentModelCatalog.EffortLabel(Efforts[index]);
            EffortHelp.Text = index switch {
                0 => "适合查找操作、查看选区等简短任务，响应更快。",
                1 => "建议从这里开始，例如检查副歌的音符衔接，再给出修改方案。",
                _ => "适合需要多步推理的任务，例如比较多轨的节奏与换气位置。",
            };
        }

        void ShowPage(int next) {
            if (next == PerformancePage && page < PerformancePage) previous = page;
            if (page == SetupPage) NextButton.IsEnabled = true;
            page = next;
            Problem.IsVisible = false;
            PageScroll.ScrollToHome();
            Intro.IsVisible = IntroText.IsVisible = page == 0;
            PageHeading.IsVisible = page != 0;
            ScoreFrame.IsVisible = page is 0 or 2;
            Score.Height = page == 0 ? 180 : 106;
            if (ScoreFrame.IsVisible) Score.SetExpression(page == 0 ? 64 : (int)ExpressionSlider.Value);
            ModelLesson.IsVisible = page == 1;
            PitchLesson.IsVisible = page == 2;
            PerformanceStep.IsVisible = page == PerformancePage;
            if (page == PerformancePage) {
                PerformanceHost.Child ??= new PerformancePicker { Level = PerformanceProfile.Level };
                PerformanceHint.Text = PerformanceUiText.DialogHint;
            } else if (page == SetupPage) {
                PerformanceHost.Child = null;
            }
            Setup.IsVisible = page == SetupPage;
            ResourcesPage.IsVisible = page == DownloadPage;
            if (page == DownloadPage) {
                ShowResources();
                return;
            }
            Section.Text = page >= PerformancePage ? "开始设置" : $"新手教程    {page} / 2";
            Headline.Text = page switch {
                1 => "选择模型和思考强度",
                2 => "用智能音高线让旋律更自然",
                PerformancePage => PerformanceUiText.DialogTitle,
                _ => "配置 AI 服务",
            };
            BackButton.IsVisible = page > 0;
            SkipButton.IsVisible = page != 2;
            SkipButton.Content = page switch {
                PerformancePage => PerformanceUiText.Skip,
                SetupPage => "跳过 AI 设置",
                _ => "跳过教程，直接设置",
            };
            NextButton.Content = page switch {
                2 => "开始设置",
                PerformancePage => PerformanceUiText.Apply,
                SetupPage => "保存并继续",
                _ => "下一步",
            };
            if (page == SetupPage) {
                FillServices();
                ServiceBox.Focus();
            } else {
                NextButton.Focus();
            }
        }

        void Skip(object? sender, RoutedEventArgs e) {
            if (page == DownloadPage) Close();
            else if (page == SetupPage) ShowPage(DownloadPage);
            else if (page == PerformancePage) {
                if (PerformanceProfile.NeedsSetup) PerformanceProfile.Dismiss();
                ShowPage(SetupPage);
            } else ShowPage(PerformancePage);
        }
        void Back(object? sender, RoutedEventArgs e) => ShowPage(page == PerformancePage ? previous : Math.Max(0, page - 1));
        void Next(object? sender, RoutedEventArgs e) {
            if (!Actions.IsVisible) return;
            if (page == DownloadPage) { DownloadSelected(); return; }
            if (page == PerformancePage && PerformanceHost.Child is PerformancePicker picker) {
                PerformancePickerCoordinator.Apply(picker);
            }
            if (page != SetupPage) { ShowPage(page + 1); return; }
            try {
                var draft = Selection(save: true);
                AgentModelCatalog.SetEffort(draft.Id, draft.ReasoningEffort);
                if (AgentModelCatalog.Select(draft.Id) == null) throw new ArgumentException("模型不可用，请检查渠道和授权。");
                ShowPage(DownloadPage);
            } catch (ArgumentException error) { ShowError(error.Message); }
            catch (Exception) { ShowError("无法保存 AI 配置，请检查系统密钥保护和本地设置目录。你也可以稍后配置。"); }
        }

        async void OpenProviders(object? sender, RoutedEventArgs e) {
            await new AssistantModelDialog().ShowDialog(this);
            FillServices();
        }

        void FillServices() {
            updating = true;
            bool hasModels = AgentModelCatalog.Models.Any(m => m.IsValid);
            var options = new List<string>();
            if (hasModels) options.Add("使用已配置的模型");
            ServiceBox.ItemsSource = options;
            ServiceBox.SelectedIndex = options.Count - 1;
            updating = false;
            FillModels();
        }

        void FillModels() {
            updating = true;
            var models = AgentModelCatalog.Models.Where(m => m.IsValid)
                .Select(m => new Choice(m.Id, $"{m.Provider} / {m.Name}")).ToArray();
            ModelBox.ItemsSource = models;
            string? current = AgentModelCatalog.Selected?.Id;
            ModelBox.SelectedItem = models.FirstOrDefault(m => m.Id == current) ?? models.FirstOrDefault();
            ExistingSelection.IsVisible = models.Length > 0;
            NoServiceHint.IsVisible = models.Length == 0;
            TestConnection.IsEnabled = models.Length > 0;
            NextButton.IsEnabled = models.Length > 0;
            updating = false;
            FillEfforts();
        }

        void FillEfforts() {
            ResetTest();
            var selected = ModelBox.SelectedItem as Choice;
            var existing = AgentModelCatalog.Find(selected?.Id ?? "");
            var levels = existing?.ReasoningEfforts ?? [];
            var choices = levels.Select(id => new Choice(id, AgentModelCatalog.EffortLabel(id))).Prepend(new Choice("", "模型默认")).ToArray();
            string? active = existing?.ReasoningEffort;
            EffortBox.ItemsSource = choices;
            EffortBox.SelectedItem = choices.FirstOrDefault(c => c.Id == active) ?? choices[0];
            EffortBox.IsEnabled = levels.Count > 0;
        }

        AgentModelConfiguration Selection(bool save = false) {
            if (ModelBox.SelectedItem is not Choice model) throw new ArgumentException("请先选择可用模型。");
            string? effort = EffortBox.SelectedItem is Choice { Id.Length: > 0 } item ? item.Id : null;
            var existing = AgentModelCatalog.Find(model.Id);
            if (existing?.IsValid != true) throw new ArgumentException("所选模型已不可用，请重新配置。");
            return existing with { ReasoningEffort = effort };
        }

        void ResetTest() {
            Problem.IsVisible = false;
            TestResult.Text = "仅发送简短的测试消息，可能产生少量费用。";
        }
        void ShowError(string message) {
            Problem.Text = message;
            Problem.IsVisible = true;
            Problem.BringIntoView();
        }
        async void TestService(object? sender, RoutedEventArgs e) {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            Setup.IsEnabled = NextButton.IsEnabled = BackButton.IsEnabled = false;
            Problem.IsVisible = false;
            TestResult.Text = "正在测试连接…";
            try {
                using var client = new AgentModelClient(Selection());
                await client.CompleteAsync([AgentMessage.User("Reply OK.")], [], deadline.Token);
                TestResult.Text = "模型已响应。点击“保存并继续”启用。";
            } catch (ArgumentException error) { TestResult.Text = error.Message; }
            catch (OperationCanceledException) { TestResult.Text = "测试已取消或超时。"; }
            catch (Exception) { TestResult.Text = "未能连接，请检查网络、授权、模型权限和账户余额。"; }
            finally {
                Setup.IsEnabled = BackButton.IsEnabled = true;
                if (page == SetupPage) NextButton.IsEnabled = ModelBox.SelectedItem != null;
            }
        }
    }
}
