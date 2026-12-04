using Avalonia.Controls;

namespace OpenUtau.App.Controls {
    public partial class LunaiBrandBanner : UserControl {
        public LunaiBrandBanner() {
            InitializeComponent();
            DefaultLogo.IsVisible = !AppReleaseVersion.IsAuroraBuild;
        }
    }
}
