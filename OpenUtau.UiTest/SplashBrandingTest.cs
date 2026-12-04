using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using OpenUtau.App;
using OpenUtau.App.Views;
using Xunit;

namespace OpenUtau.UiTest {
    public class SplashBrandingTest {
        [Fact]
        public void SplashUsesTheBuildNameAndArtwork() => HeadlessUi.Run(() => {
            using var splash = new SplashWindow();
            var title = splash.FindControl<TextBlock>("BrandName");
            var image = splash.FindControl<Image>("Artwork");
            Assert.StartsWith("NEXTUTAU", splash.Title);
            Assert.Equal(splash.Title, title?.Text);
            Assert.Same(AppBuildAssets.WindowIcon, splash.Icon);
            Assert.Same(AppBuildAssets.Artwork, image?.Source);

            if (AppReleaseVersion.IsAuroraBuild) {
                Assert.Contains("Aurora", splash.Title);
                Assert.True(AppReleaseVersion.IsPrerelease);
                Assert.Equal(new PixelSize(512, 512), Assert.IsType<Bitmap>(image.Source).PixelSize);
            }
        });

        [Fact]
        public void NativeAndCustomCaptionsUseTheBuildIcon() => HeadlessUi.Run(() => {
            MainWindowTest.InitCore();
            foreach (var window in new Window[] {
                    new Window(), new CreateDoubleVocalDialog(), new MessageBox(), new AssistantChannelDialog(), new MainWindow(),
                }) {
                try {
                    window.Show();
                    HeadlessUi.Flush();
                    Assert.Same(AppBuildAssets.WindowIcon, window.Icon);
                    if (window is MainWindow && OperatingSystem.IsWindows()) {
                        var caption = window.FindControl<IntegratedWindowCaption>("IntegratedWindowTitleBar")!;
                        Assert.Same(AppBuildAssets.Artwork, caption.FindControl<Image>("IntegratedWindowIcon")!.Source);
                    }
                } finally { window.Close(); }
            }
        });
    }
}
