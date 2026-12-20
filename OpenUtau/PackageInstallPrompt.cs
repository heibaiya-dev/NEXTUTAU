using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using OpenUtau.App.Views;
using OpenUtau.Core;

namespace OpenUtau.App {
    static class PackageInstallPrompt {
        static readonly HashSet<string> declined = new();
        static bool busy;

        public static Task<bool> DownloadForTranscriptionAsync(Window parent, IEnumerable<string> ids, CancellationToken token = default) =>
            ModelResourcePrompt.EnsureAsync(parent, ids, token);

        public static async Task EnsureInstalledAsync(Window parent, IEnumerable<string> packageIds, bool afterFailure) {
            var missing = packageIds.Distinct().Where(id => ModelCatalog.Contains(id)
                ? !ModelAssets.IsReady(id) : PackageManager.Inst.GetInstalledPath(id) == null).ToArray();
            if (missing.Length == 0 || busy || afterFailure && missing.All(declined.Contains)) return;
            busy = true;
            try {
                if (!missing.All(ModelCatalog.Contains)) {
                    await MessageBox.ShowError(parent, new MissingPackageException(missing));
                    return;
                }
                if (await ModelResourcePrompt.EnsureAsync(parent, missing)) {
                    declined.ExceptWith(missing);
                    DocManager.Inst.ExecuteCmd(new PreRenderNotification());
                } else {
                    declined.UnionWith(missing);
                }
            } finally { busy = false; }
        }
    }
}
