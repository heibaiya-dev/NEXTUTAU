using System;
using System.Runtime.InteropServices;
using OpenUtau.App.ViewModels;
using OpenUtau.Classic;
using Xunit;

namespace OpenUtau.UiTest {
    public class ExeSetupDialogTest {
        [Fact]
        public void WindowsSoUsesNativeToolSetup() {
            if (!OperatingSystem.IsWindows()) return;
            HeadlessUi.Run(() => {
                var tool = new ExeSetupViewModel(@"C:\工具\重 采样.So");
                Assert.True(tool.IsSharedLibrary);
                Assert.Contains(tool.FilePath, tool.Message);
                Assert.Contains("Windows", tool.Message);
                Assert.Contains(RuntimeInformation.ProcessArchitecture.ToString(), tool.Message, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("WSL", tool.Message);
                Assert.DoesNotContain("Linux", tool.Message);
                Assert.DoesNotContain("Python", tool.Message);
                Assert.False(new ExeSetupViewModel("resampler.exe").IsSharedLibrary);
            });
        }
    }
}
