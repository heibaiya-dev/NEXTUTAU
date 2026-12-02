using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using OpenUtau.App.Views;
using Xunit;

namespace OpenUtau.UiTest {
    public class ModelDiscoveryUiTest {
        static int FreePort() {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        static void Click(Window window, Control target) {
            var center = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window);
            Assert.NotNull(center);
            window.MouseDown(center.Value, MouseButton.Left);
            window.MouseUp(center.Value, MouseButton.Left);
            HeadlessUi.Flush();
        }

        static Window? WaitForDiscovery(AssistantChannelDialog owner, int attempts = 200) {
            for (int i = 0; i < attempts; i++) {
                HeadlessUi.Flush();
                var window = owner.OwnedWindows.FirstOrDefault(candidate => candidate.Title == "从供应商获取模型" && candidate.IsVisible);
                if (window != null) return window;
                Thread.Sleep(25);
            }
            return null;
        }

        static string LabelOf(CheckBox box) {
            var row = Assert.IsType<Grid>(box.Parent);
            return Assert.IsType<TextBlock>(row.Children.OfType<TextBlock>().Single()).Text!;
        }

        [Fact]
        public void FetchModelsListsAllProviderModelsAndMarksTheOnesAlreadyAdded() {
            int port = FreePort();
            var server = new HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();
            var paths = new List<string>();
            var serving = Task.Run(async () => {
                for (int i = 0; i < 2; i++) {
                    var context = await server.GetContextAsync();
                    paths.Add(context.Request.Url?.AbsolutePath ?? "");
                    byte[] body = Encoding.UTF8.GetBytes("{\"object\":\"list\",\"data\":[{\"id\":\"alpha\"},{\"id\":\"beta\"}]}");
                    context.Response.ContentType = "application/json";
                    context.Response.ContentLength64 = body.Length;
                    await context.Response.OutputStream.WriteAsync(body);
                    context.Response.Close();
                }
            });
            try {
                HeadlessUi.Run(() => {
                    MainWindowTest.InitCore();
                    var dialog = new AssistantChannelDialog();
                    dialog.Show();
                    HeadlessUi.Flush();
                    dialog.FindControl<TextBox>("ChannelNameBox")!.Text = "probe";
                    dialog.FindControl<TextBox>("ChannelEndpointBox")!.Text = $"http://127.0.0.1:{port}";
                    dialog.FindControl<ComboBox>("KeyMode")!.SelectedIndex = 2;
                    HeadlessUi.Flush();

                    Click(dialog, dialog.FindControl<Button>("FetchModelsButton")!);
                    var discovery = WaitForDiscovery(dialog);
                    Assert.NotNull(discovery);
                    HeadlessUi.Flush();
                    var first = discovery!.GetVisualDescendants().OfType<CheckBox>().ToArray();
                    Assert.Equal(new[] { "alpha", "beta" }, first.Select(LabelOf).ToArray());
                    Assert.All(first, box => Assert.True(box.IsEnabled));
                    foreach (var box in first) {
                        var row = Assert.IsType<Grid>(box.Parent);
                        var label = row.Children.OfType<TextBlock>().Single();
                        Assert.True(label.Bounds.Width > 10, $"模型名被裁掉了: {label.Text} width={label.Bounds.Width}");
                    }

                    foreach (var box in first) box.IsChecked = true;
                    var add = discovery.GetVisualDescendants().OfType<Button>()
                        .Single(button => button.Content is string text && text.StartsWith("添加所选", StringComparison.Ordinal));
                    Click(discovery, add);
                    HeadlessUi.Flush();
                    Assert.Null(WaitForDiscovery(dialog, 40));

                    Click(dialog, dialog.FindControl<Button>("FetchModelsButton")!);
                    var again = WaitForDiscovery(dialog);
                    Assert.NotNull(again);
                    HeadlessUi.Flush();
                    var second = again!.GetVisualDescendants().OfType<CheckBox>().ToArray();
                    Assert.Equal(2, second.Length);
                    Assert.All(second, box => {
                        Assert.False(box.IsEnabled);
                        Assert.EndsWith("（已添加）", LabelOf(box), StringComparison.Ordinal);
                    });

                    again.Close();
                    dialog.Close();
                });
                Assert.True(serving.Wait(TimeSpan.FromSeconds(5)));
                Assert.Equal(new[] { "/models", "/models" }, paths);
            } finally {
                server.Stop();
            }
        }
    }
}
