using System.Collections.Generic;
using System.Reflection;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core {
    /// <summary>Optional desktop bridge. The plugin SDK itself references Core, not the other way around.</summary>
    public interface ISingerPluginHost {
        bool IsSingerPlugin(string path);
        void Register(Assembly assembly);
        IEnumerable<USinger> DiscoverSingers();
        string[] GetRendererIds(USingerType type);
        IRenderer? GetRenderer(string id);
    }
}
