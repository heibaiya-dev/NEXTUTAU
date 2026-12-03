using Avalonia.Controls;
using OpenUtau.Core;

namespace OpenUtau.App.Views {
    public partial class MainWindow {
        private void InitializeIntegratedChrome() {
            // Use the toolbar's actual width, not the window width (the assistant may be docked).
            IntegratedToolbar.SizeChanged += (_, e) => UpdateToolbarLayout(e.NewSize.Width);
            IntegratedWindowTitleBar.Attach(this, CaptionText);
        }

        private void UpdateToolbarLayout(double width) {
            bool compact = width < 740;
            Grid.SetColumnSpan(IntegratedMenuScroll, compact ? 2 : 1);
            Grid.SetColumn(IntegratedTransport, compact ? 0 : 1);
            Grid.SetColumnSpan(IntegratedTransport, compact ? 2 : 1);
            Grid.SetRow(IntegratedTransport, compact ? 1 : 0);
        }

        private string CaptionText() {
            var fileName = System.IO.Path.GetFileName(DocManager.Inst.Project?.FilePath);
            return string.IsNullOrEmpty(fileName)
                ? viewModel.AppVersion : $"{(DocManager.Inst.ChangesSaved ? "" : "*")}{fileName}  —  {viewModel.AppVersion}";
        }
    }
}
