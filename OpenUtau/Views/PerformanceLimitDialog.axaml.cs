using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.Performance;

namespace OpenUtau.App.Views {
    public partial class PerformanceLimitDialog : Window {
        public PerformanceLimitDialog() => InitializeComponent();

        internal PerformanceLimitDialog(WindowsLimitProbe.Sample sample) : this() {
            bool zh = PerformanceUiText.IsChinese;
            bool windows = sample.Reason == WindowsLimitProbe.Cause.EcoQoS;
            Title = zh ? "性能限制" : "Performance limit";
            Heading.Text = windows
                ? zh ? "软件被操作系统限制性能" : "Windows is limiting performance"
                : zh ? "渲染时检测到显卡限频" : "GPU throttling during rendering";
            Explanation.Text = (zh ? "原因：" : "Reason: ") + sample.Explain(zh);
            Details.Text = zh
                ? "为了提高渲染速度，是否尝试绕过本应用的节能限制，并提高前台 GPU 调度优先级？切到后台或退出后恢复。不会关闭温控或绕过供电保护。"
                : "Opt out of power throttling for this app and request higher foreground GPU priority? Changes revert in the background or on exit. Thermal and power limits stay in effect.";
            Allow.Content = zh ? "好的" : "OK";
            Decline.Content = zh ? "不了（性能释放将受到一定限制）" : "No, keep current limits";
        }

        void OnAllow(object? sender, RoutedEventArgs e) => Close(true);
        void OnDecline(object? sender, RoutedEventArgs e) => Close(false);
    }
}
