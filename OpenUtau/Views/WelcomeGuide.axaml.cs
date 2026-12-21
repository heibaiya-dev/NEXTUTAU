using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.Core.Assistant.Agents;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Views {
    public partial class WelcomeGuide : Window {
        sealed record Choice(string Id, string Label) {
            public override string ToString() => Label;
        }
        const int SetupPage = 4;
        static readonly string[] Efforts = ["low", "high", "max"];
        readonly CancellationTokenSource lifetime = new();
        int page;
        int previous = 3;
        bool updating, authorizing, authorizationFailed;
        bool HasAuthorizedModel => !authorizationFailed && YegouApi.IsConnected &&
            AgentModelCatalog.Selected is { IsValid: true, HasYegouSession: true };
        internal int CurrentPage => page;
        bool NewService => ServiceBox.SelectedIndex == 0;

        public WelcomeGuide() : this(false) { }

        internal WelcomeGuide(bool resourcesOnly) {
            InitializeComponent();
            DialogCaption.Attach(this, closeOnly: true);
            Opened += FitWorkingArea;
            if (!resourcesOnly) Opened += StartAnimation;
            else Opened += (_, _) => ShowPage(DownloadPage);
            Closed += (_, _) => {
                lifetime.Cancel();
                YegouSetup.Clear();
                lifetime.Dispose();
            };
            foreach (var item in new Control[] { Registration, ModelLesson, PitchLesson, Setup, ResourcesPage, Actions }) {
                FluentMotion.RevealOnToggle(item, item, 0, 9, milliseconds: 210);
            }
            LessonSlider.ValueChanged += (_, _) => UpdateEffortLesson();
            ExpressionSlider.ValueChanged += (_, _) => Score.SetExpression((int)ExpressionSlider.Value);
            ServiceBox.SelectionChanged += (_, _) => { if (!updating) FillModels(); };
            ModelBox.SelectionChanged += (_, _) => { if (!updating) FillEfforts(); };
            EffortBox.SelectionChanged += (_, _) => ResetTest();
            RegistrationHelp.Text = $"已有账号可直接授权。新用户注册后请返回这里登录。注册链接包含邀请码 {YegouApi.Affiliate}。"
                + (OperatingSystem.IsWindows() ? "" : "本次登录仅在应用运行期间有效。");
            YegouSetup.Changed += ResetTest;
            YegouSetup.AutoUseRequested += () => {
                if (page == SetupPage && NewService && YegouSetup.Ready) Next(this, new RoutedEventArgs());
            };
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
            // 保留模型与音高线教程。无论顺序翻页还是跳过教程，账号模型可用时都直接进入资源页。
            if (next == SetupPage && HasAuthorizedModel) next = DownloadPage;
            if (next == SetupPage) previous = page;
            if (page == SetupPage) {
                YegouSetup.Cancel();
                NextButton.IsEnabled = true;
            }
            page = next;
            Problem.IsVisible = false;
            PageScroll.ScrollToHome();
            Intro.IsVisible = IntroText.IsVisible = page == 0;
            PageHeading.IsVisible = page != 0;
            ScoreFrame.IsVisible = page is 0 or 3;
            Score.Height = page == 0 ? 180 : 106;
            if (ScoreFrame.IsVisible) Score.SetExpression(page == 0 ? 64 : (int)ExpressionSlider.Value);
            Registration.IsVisible = page == 1;
            Recommendation.IsVisible = page == 1;
            if (page == 1) UpdateAccountActions();
            ModelLesson.IsVisible = page == 2;
            PitchLesson.IsVisible = page == 3;
            Setup.IsVisible = page == SetupPage;
            ResourcesPage.IsVisible = page == DownloadPage;
            if (page == DownloadPage) {
                YegouSetup.Clear();
                ShowResources();
                return;
            }
            Section.Text = page == SetupPage ? "开始设置" : $"新手教程    {page} / 3";
            Headline.Text = page switch {
                1 => "连接野狗 API",
                2 => "选择模型和思考强度",
                3 => "用智能音高线让旋律更自然",
                _ => "配置 AI 服务",
            };
            BackButton.IsVisible = page > 0;
            SkipButton.IsVisible = page != 3;
            SkipButton.Content = page == SetupPage ? "跳过 AI 设置" :
                HasAuthorizedModel ? "跳过教程" : "跳过教程，直接设置";
            NextButton.Content = page switch { 3 when !HasAuthorizedModel => "开始设置", SetupPage => "保存并继续", _ => "下一步" };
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
            else ShowPage(SetupPage);
        }
        void Back(object? sender, RoutedEventArgs e) => ShowPage(page == SetupPage ? previous : Math.Max(0, page - 1));
        void Next(object? sender, RoutedEventArgs e) {
            if (!Actions.IsVisible) return;
            if (page == DownloadPage) { DownloadSelected(); return; }
            if (page != SetupPage) { ShowPage(page + 1); return; }
            try {
                var draft = Selection(save: true);
                if (!NewService) AgentModelCatalog.SetEffort(draft.Id, draft.ReasoningEffort);
                if (AgentModelCatalog.Select(draft.Id) == null) throw new ArgumentException("模型不可用，请检查渠道和授权。");
                ShowPage(DownloadPage);
            } catch (ArgumentException error) { ShowError(error.Message); }
            catch (Exception) { ShowError("无法保存 AI 配置，请检查系统密钥保护和本地设置目录。你也可以稍后配置。"); }
        }

        void OpenPlatform(object? sender, RoutedEventArgs e) {
            if (authorizing || page != 1) return;
            YegouSetup.OpenRegistration();
            LoginStatus.Text = YegouSetup.StatusMessage;
            LoginStatus.IsVisible = true;
        }

        void UpdateAccountActions() {
            bool linked = HasAuthorizedModel;
            AccountActions.IsVisible = !linked && !authorizing;
            RegistrationHelp.IsVisible = !linked;
            ConnectHint.IsVisible = !linked;
            AuthorizeButton.Content = YegouApi.IsConnected ? "刷新并启用模型" : "授权登录";
            PlatformLink.IsVisible = !YegouApi.IsConnected;
            CancelLogin.IsVisible = authorizing;
            Actions.IsEnabled = !authorizing;
            LoginStatus.IsVisible = linked || authorizing;
            LoginStatus.Text = linked ? "已授权并启用对话模型，可以继续教程。" :
                YegouApi.IsConnected ? "正在获取对话模型…" : "请在浏览器中完成授权，然后返回 NEXTUTAU。";
        }

        void CancelAuthorization(object? sender, RoutedEventArgs e) => YegouSetup.Cancel();

        /// <summary>使用已有授权组件的登录、目录选择和保存流程。授权取消或账号没有可用模型时仍保留设置入口。</summary>
        async void Authorize(object? sender, RoutedEventArgs e) {
            if (page != 1 || authorizing || YegouSetup.Busy) return;
            var token = lifetime.Token;
            authorizing = authorizationFailed = true;
            Problem.IsVisible = false;
            UpdateAccountActions();
            try {
                bool ready = await YegouSetup.AuthorizeFromGuideAsync();
                if (token.IsCancellationRequested || page != 1) return;
                if (!ready) {
                    ShowError(YegouSetup.StatusMessage);
                    return;
                }
                var model = YegouSetup.Selection(save: true);
                if (AgentModelCatalog.Select(model.Id) is not { IsValid: true, HasYegouSession: true })
                    throw new ArgumentException("账号暂无可用的对话模型，请检查权限后重试。");
                authorizationFailed = false;
            } catch (ArgumentException error) {
                if (!token.IsCancellationRequested) ShowError(error.Message);
            } catch (Exception) {
                if (!token.IsCancellationRequested) ShowError("未能启用模型，请检查授权和本地设置。");
            } finally {
                authorizing = false;
                if (!token.IsCancellationRequested && page == 1) UpdateAccountActions();
            }
            if (!token.IsCancellationRequested && page == 1 && HasAuthorizedModel) ShowPage(2);
        }

        async void OpenProviders(object? sender, RoutedEventArgs e) {
            YegouSetup.Clear();
            await new AssistantModelDialog().ShowDialog(this);
            FillServices();
        }

        void FillServices() {
            updating = true;
            var options = new List<string> { "野狗 API · 官方 API 站推荐" };
            if (AgentModelCatalog.Models.Any(m => m.IsValid)) options.Add("使用已配置的模型");
            ServiceBox.ItemsSource = options;
            ServiceBox.SelectedIndex = options.Count - 1;
            updating = false;
            FillModels();
        }

        void FillModels() {
            updating = true;
            YegouSetup.IsVisible = NewService;
            ExistingSelection.IsVisible = !NewService;
            if (NewService) YegouSetup.RefreshSession();
            else YegouSetup.Cancel();
            var models = AgentModelCatalog.Models.Where(m => m.IsValid)
                .Select(m => new Choice(m.Id, $"{m.Provider} / {m.Name}")).ToArray();
            ModelBox.ItemsSource = models;
            string? current = AgentModelCatalog.Selected?.Id;
            ModelBox.SelectedItem = models.FirstOrDefault(m => m.Id == current) ?? models.FirstOrDefault();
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
            if (NewService) return YegouSetup.Selection(save);
            if (ModelBox.SelectedItem is not Choice model) throw new ArgumentException("请先选择可用模型。");
            string? effort = EffortBox.SelectedItem is Choice { Id.Length: > 0 } item ? item.Id : null;
            var existing = AgentModelCatalog.Find(model.Id);
            if (existing?.IsValid != true) throw new ArgumentException("所选模型已不可用，请重新配置。");
            return existing with { ReasoningEffort = effort };
        }

        void ResetTest() {
            if (page == SetupPage) {
                bool busy = NewService && YegouSetup.Busy;
                ServiceBox.IsEnabled = OtherProviders.IsEnabled = TestConnection.IsEnabled = NextButton.IsEnabled = !busy;
            }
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
                if (page == SetupPage) NextButton.IsEnabled = true;
            }
        }
    }
}
