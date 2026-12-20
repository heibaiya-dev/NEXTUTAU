using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.UiTest {
    // Run in its own test process (-explicit only -class OpenUtau.UiTest.NativeTrackingWindowTest).
    // No desktop input or visible windows are needed to check actual Win32 window handles.
    public class NativeTrackingWindowTest {
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetStyle(IntPtr hwnd, int index);

        static IntPtr NativeRoot(Window window) {
            var handle = window.TryGetPlatformHandle();
            Assert.NotNull(handle);
            Assert.Equal("HWND", handle.HandleDescriptor);
            Assert.True(IsWindow(handle.Handle));
            Assert.Equal(handle.Handle, GetAncestor(handle.Handle, 2)); // GA_ROOT
            Assert.Equal(0, GetStyle(handle.Handle, -16) & 0x40000000); // WS_CHILD
            return handle.Handle;
        }

        [Fact(Explicit = true)]
        public async Task AgentAndPianoRollsHaveDistinctTopLevelHwnds() {
            if (!OperatingSystem.IsWindows()) { Assert.Skip("Win32 backend only"); return; }
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() => {
                try {
                    Preferences.Default = new Preferences.SerializablePreferences { ThemeHubCatalogUrl = "about:blank" };
                    App.Program.BuildAvaloniaApp().SetupWithoutStarting();
                    MainWindowTest.InitCore();
                    var agent = new AgentTrackingWindow();
                    var handles = new HashSet<IntPtr> { NativeRoot(agent) };
                    Assert.True(agent.Topmost);
                    Assert.NotEqual(0, GetStyle(NativeRoot(agent), -20) & 0x8); // WS_EX_TOPMOST
                    var playback = new PlaybackViewModel();
                    var rolls = new List<(PianoRoll, PianoRollDetachedWindow)>();
                    try {
                        for (int i = 0; i < 3; i++) {
                            var editor = new PianoRoll(new PianoRollViewModel { PlaybackViewModel = playback });
                            var roll = new PianoRollDetachedWindow(editor);
                            rolls.Add((editor, roll));
                            Assert.True(handles.Add(NativeRoot(roll)));
                            Assert.Equal(0, GetStyle(NativeRoot(roll), -20) & 0x8);
                        }
                    } finally {
                        foreach (var (editor, roll) in rolls) { roll.ForceClose(); editor.Dispose(); }
                        agent.Close();
                    }
                    done.SetResult();
                } catch (Exception error) { done.SetException(error); }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            await done.Task.WaitAsync(TimeSpan.FromSeconds(40), TestContext.Current.CancellationToken);
        }
    }
}
