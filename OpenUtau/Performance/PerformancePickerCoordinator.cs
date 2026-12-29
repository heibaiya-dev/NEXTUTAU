using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using NextUtau.PerformanceUI;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.DiffSinger;
using Serilog;

namespace OpenUtau.App.Performance {
    /// <summary>
    /// Serialises all entry points to the picker. Startup, the welcome flow and Preferences
    /// can therefore never create two modal pickers at the same time.
    /// </summary>
    internal static class PerformancePickerCoordinator {
        static PerformancePickerDialog? activeDialog;

        internal static void Apply(PerformancePicker picker) {
            bool saved = PerformanceProfile.Apply(picker.Level);
            if (picker.RequestRoot) PerformanceProfile.RequestRootBoost();
            if (!saved) {
                string message = PerformanceUiText.IsChinese ? "无法保存档位，仅本次运行有效。"
                    : "Could not save the profile. It will apply only for this session.";
                DocManager.Inst.ExecuteCmd(new ToastNotification("MainWindow", message, message));
            }
        }

        public static async Task<bool> ShowIfNeededAsync(Window owner) {
            if (!PerformanceProfile.NeedsSetup) {
                return false;
            }
            return await ShowAsync(owner, onboarding: true);
        }

        public static async Task<bool> ShowFromSettingsAsync(Window owner) {
            return await ShowAsync(owner, onboarding: false);
        }

        static async Task<bool> ShowAsync(Window owner, bool onboarding) {
            if (activeDialog != null) {
                if (activeDialog.IsVisible) {
                    activeDialog.Activate();
                }
                return false;
            }
            if (!owner.IsVisible) {
                return false;
            }

            var dialog = new PerformancePickerDialog(onboarding);
            activeDialog = dialog;
            try {
                await dialog.ShowDialog(owner);
                return dialog.Applied;
            } catch (Exception error) {
                Log.Error(error, "Could not show the performance picker.");
                return false;
            } finally {
                if (ReferenceEquals(activeDialog, dialog)) {
                    activeDialog = null;
                }
            }
        }
    }
}
