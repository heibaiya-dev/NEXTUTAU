using System.Runtime.InteropServices;
using OpenUtau.Classic;

namespace OpenUtau.App.ViewModels {
    public class ExeSetupViewModel : ViewModelBase {
        public string FilePath { get; }
        public bool IsSharedLibrary { get; }
        public string Message { get; }

        internal static string WindowsLibraryRequirement => string.Format(ThemeManager.GetString("exesetup.windows"),
            RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant());

        public ExeSetupViewModel(string filePath) {
            FilePath = filePath;
            IsSharedLibrary = NativeTool.IsSharedObject(filePath);
            Message = string.Format(ThemeManager.GetString("exesetup.installing"), filePath);
            if (IsSharedLibrary && OS.IsWindows()) {
                Message += "\n\n" + WindowsLibraryRequirement;
            } else if (!IsSharedLibrary && OS.IsLinux()) {
                Message += "\n\n" + string.Format(ThemeManager.GetString("exesetup.linux"), "https://www.winehq.org/");
            }
        }
    }
}
