using System;
using System.IO;

namespace OpenUtau.App.ViewModels {
    public class ExeSetupViewModel : ViewModelBase {
        public string FilePath { get; }
        public bool IsSharedLibrary { get; }
        public string Message { get; }

        public ExeSetupViewModel(string filePath) {
            FilePath = filePath;
            IsSharedLibrary = Path.GetExtension(filePath).Equals(".so", StringComparison.OrdinalIgnoreCase);
            Message = string.Format(ThemeManager.GetString("exesetup.installing"), filePath);
            if (IsSharedLibrary && OS.IsWindows()) {
                Message += "\n\n" + ThemeManager.GetString("exesetup.wsl");
            } else if (!IsSharedLibrary && OS.IsLinux()) {
                Message += "\n\n" + string.Format(ThemeManager.GetString("exesetup.linux"), "https://www.winehq.org/");
            }
        }
    }
}
