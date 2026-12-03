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
            Assert.NotNull(splash.Icon);
            Assert.NotNull(image?.Source);

            if (AppReleaseVersion.IsAuroraBuild) {
                Assert.Contains("Aurora", splash.Title);
                Assert.True(AppReleaseVersion.IsPrerelease);
                Assert.Equal(new PixelSize(512, 512), Assert.IsType<Bitmap>(image.Source).PixelSize);
            }
        });
    }
}
