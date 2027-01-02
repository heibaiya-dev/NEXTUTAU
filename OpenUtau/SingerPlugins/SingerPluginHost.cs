using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;
using OpenUtauMobile.Plugin.Abstractions;
using Serilog;

namespace OpenUtau.App.SingerPlugins {
    internal sealed class SingerPluginHost : ISingerPluginHost, IInstalledSingerLookup {
        public static SingerPluginHost Instance { get; } = new();
        readonly List<PluginRegistration> plugins = new();
        readonly Dictionary<USingerType, SingerTypeDescriptor> types = new();
        readonly Dictionary<string, IRenderer> renderers = new(StringComparer.Ordinal);
        ImmutableArray<InstalledSingerLocation> locations = [];

        public IReadOnlyList<PluginRegistration> Plugins => plugins;
        public IEnumerable<PluginInstaller> Installers => plugins.SelectMany(plugin => plugin.Installers);

        // Read the attribute without loading the assembly, both before confirmation and at startup.
        internal static bool Inspect(Stream stream, bool installing) {
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            if (!pe.HasMetadata || pe.PEHeaders.CorHeader == null) throw new BadImageFormatException();
            var reader = pe.GetMetadataReader();
            if (!reader.IsAssembly) throw new BadImageFormatException();
            var name = reader.GetString(reader.GetAssemblyDefinition().Name);
            if (installing && IsHostAssembly(name)) throw new InvalidDataException(name);
            if (SingerPluginMetadata.ReadContractVersion(reader) is not int version) return false;
            if (SingerPluginContract.GetVersionError(version) is { } error) throw new NotSupportedException(error);
            return true;
        }

        internal static bool IsHostAssembly(string name) => name.Equals("OpenUtau.Core", StringComparison.OrdinalIgnoreCase)
            || name.Equals("OpenUtau.Plugin.Builtin", StringComparison.OrdinalIgnoreCase)
            || name.Equals(typeof(ISingerPlugin).Assembly.GetName().Name, StringComparison.OrdinalIgnoreCase)
            || name.Equals(typeof(SingerPluginHost).Assembly.GetName().Name, StringComparison.OrdinalIgnoreCase)
            || name.Equals("OpenUtau", StringComparison.OrdinalIgnoreCase)
            || name.Equals("OpenUtau-Lunai", StringComparison.OrdinalIgnoreCase);

        public bool IsSingerPlugin(string path) {
            using var source = File.OpenRead(path);
            return Inspect(source, installing: false);
        }

        // SearchAllPlugins runs before the first singer scan. Publish only complete registrations.
        public void Register(Assembly assembly) {
            if (plugins.Any(p => p.ModuleId == assembly.ManifestModule.ModuleVersionId)) return;
            var attribute = assembly.GetCustomAttribute<SingerPluginAttribute>()
                ?? throw new InvalidDataException("The plugin did not bind to the host singer SDK.");
            if (SingerPluginContract.GetVersionError(attribute.ContractVersion) is { } error) throw new NotSupportedException(error);
            var entry = attribute.EntryPoint;
            if (entry.Assembly != assembly || !entry.IsVisible || entry.IsAbstract || entry.ContainsGenericParameters ||
                    !typeof(ISingerPlugin).IsAssignableFrom(entry) || entry.GetConstructor(Type.EmptyTypes) == null) {
                throw new InvalidDataException($"Invalid singer plugin entry: {entry.FullName}");
            }
            var plugin = new PluginRegistration((ISingerPlugin)Activator.CreateInstance(entry)!, assembly);
            if (plugins.Any(p => p.Id == plugin.Id) || plugin.Types.Keys.Any(types.ContainsKey) ||
                    plugin.Renderers.Keys.Any(renderers.ContainsKey)) {
                throw new InvalidDataException($"Duplicate singer plugin, singer type or renderer: {plugin.Id}");
            }
            foreach (var pair in plugin.Types) types.Add(pair.Key, pair.Value);
            foreach (var pair in plugin.Renderers) renderers.Add(pair.Key, pair.Value);
            plugins.Add(plugin);
            Log.Information("Registered singer plugin {PluginId} (API {Version})", plugin.Id, attribute.ContractVersion);
        }

        public IRenderer? GetRenderer(string id) => renderers.GetValueOrDefault(id);
        public string[] GetRendererIds(USingerType type) => types.TryGetValue(type, out var descriptor)
            ? [.. descriptor.RendererIds] : [];

        internal string? TypeName(USingerType type) {
            if (!types.TryGetValue(type, out var descriptor)) return null;
            return descriptor.LocalizedNames?.GetValueOrDefault(CultureInfo.CurrentUICulture.Name) ?? descriptor.DisplayName;
        }

        internal static ImmutableArray<SingerRoot> Roots() => [.. PathManager.Inst.SingersPaths.Select((path, index) =>
            new SingerRoot($"root-{index}", Path.GetFullPath(path), string.Equals(Path.GetFullPath(path),
                Path.GetFullPath(PathManager.Inst.SingersInstallPath), InstallPaths.Comparison)))];

        public IEnumerable<USinger> DiscoverSingers() {
            if (plugins.Count == 0) return [];
            // Core refresh is synchronous and can run on the UI thread. Never capture its context in a provider.
            return Task.Run(DiscoverAsync).GetAwaiter().GetResult();
        }

        async Task<List<USinger>> DiscoverAsync() {
            var roots = Roots();
            var found = new List<USinger>();
            var installed = ImmutableArray.CreateBuilder<InstalledSingerLocation>();
            foreach (var plugin in plugins) {
                foreach (var provider in plugin.Providers) {
                    try {
                        var context = new SingerDiscoveryContext(roots, CultureInfo.CurrentUICulture, plugin.Storage, plugin);
                        var result = await provider.DiscoverAsync(context, new Progress<SingerDiscoveryProgress>(), CancellationToken.None);
                        if (result.Entries.IsDefault) continue;
                        foreach (var entry in result.Entries) {
                            if (entry.Singer is not { } singer || string.IsNullOrWhiteSpace(singer.Id) ||
                                    !plugin.Types.TryGetValue(singer.SingerType, out var type) || !provider.SingerTypeIds.Contains(type.Id)) continue;
                            if (entry.Availability == SingerAvailability.Ready) {
                                if (!singer.Found || !type.IsAvailable) continue;
                                found.Add(singer);
                            }
                            installed.Add(new(new(provider.Id, singer.Id), entry.Location, entry.Availability));
                        }
                    } catch (Exception e) {
                        Log.Warning(e, "Singer discovery failed for {PluginId}", plugin.Id);
                    }
                }
            }
            locations = installed.ToImmutable();
            return found;
        }

        public ValueTask<ImmutableArray<InstalledSingerLocation>> FindAsync(SingerReference singer, CancellationToken cancellationToken) {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(locations.Where(item => item.Singer == singer).ToImmutableArray());
        }
    }

    internal sealed record PluginInstaller(PluginRegistration Plugin, ISingerPackageInstaller Instance, SingerInstallerDescriptor Descriptor);

    internal sealed class PluginRegistration : ISingerPluginRegistrar, IPluginLog, IPluginNotifications {
        public ISingerPlugin Instance { get; }
        public SingerPluginDescriptor Descriptor { get; }
        public string Id => Descriptor.Id;
        public Guid ModuleId { get; }
        public PluginStorageContext Storage { get; }
        public Dictionary<USingerType, SingerTypeDescriptor> Types { get; } = new();
        public Dictionary<string, IRenderer> Renderers { get; } = new(StringComparer.Ordinal);
        public List<ISingerProvider> Providers { get; } = new();
        public List<PluginInstaller> Installers { get; } = new();
        readonly HashSet<string> ids = new(StringComparer.Ordinal);
        int registrationThread = Environment.CurrentManagedThreadId;

        public PluginRegistration(ISingerPlugin instance, Assembly assembly) {
            Instance = instance;
            Descriptor = instance.Descriptor;
            SingerPluginContract.ValidatePluginId(Id);
            ArgumentException.ThrowIfNullOrWhiteSpace(Descriptor.DisplayName);
            ModuleId = assembly.ManifestModule.ModuleVersionId;
            Storage = new(Path.Combine(PathManager.Inst.DataPath, "PluginData", Id));
            try {
                instance.Register(this);
            } finally {
                registrationThread = 0;
            }
            foreach (var references in Providers.Select(p => p.SingerTypeIds).Concat(Installers.Select(i => i.Descriptor.SingerTypeIds))) {
                if (references.IsDefaultOrEmpty || references.Any(id => !Types.Values.Any(type => type.Id == id))) {
                    throw new InvalidDataException($"Unknown singer type in {Id}");
                }
            }
            var factories = assembly.GetExportedTypes()
                .Where(t => !t.IsAbstract && !t.ContainsGenericParameters && typeof(IRenderer).IsAssignableFrom(t))
                .Select(t => (Type: t, Attribute: t.GetCustomAttribute<RendererAttribute>()))
                .Where(pair => pair.Attribute != null).ToDictionary(pair => pair.Attribute!.Name, StringComparer.Ordinal);
            foreach (var type in Types.Values.Where(t => t.IsAvailable)) {
                foreach (var id in type.RendererIds) {
                    if (string.IsNullOrWhiteSpace(id) || id.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ||
                            id.StartsWith("WORLDLINE", StringComparison.Ordinal) || Core.Render.Renderers.CreateRenderer(id) != null ||
                            !factories.TryGetValue(id, out var factory) || factory.Attribute!.SingerType != type.BridgeValue ||
                            Activator.CreateInstance(factory.Type) is not IRenderer renderer || renderer.SingerType != type.BridgeValue) {
                        throw new InvalidDataException($"Invalid or conflicting renderer: {id}");
                    }
                    Renderers.Add(id, renderer);
                }
            }
        }

        void CheckId(string id) {
            if (registrationThread != Environment.CurrentManagedThreadId || string.IsNullOrEmpty(id) ||
                    !id.StartsWith(Id + ":", StringComparison.Ordinal) || id.Length == Id.Length + 1 || !ids.Add(id)) {
                throw new InvalidDataException($"Invalid or duplicate plugin capability: {id}");
            }
        }

        public void RegisterSingerType(SingerTypeDescriptor descriptor) {
            CheckId(descriptor.Id);
            ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.DisplayName);
            if ((int)descriptor.BridgeValue < SingerPluginContract.ExternalTypeMinimum) throw new InvalidDataException(descriptor.Id);
            if (descriptor.IsAvailable) {
                if (descriptor.DefaultRendererId is not { } first || descriptor.RendererIds.IsDefaultOrEmpty ||
                        !descriptor.RendererIds.Contains(first) || descriptor.RendererIds.Distinct().Count() != descriptor.RendererIds.Length) {
                    throw new InvalidDataException(descriptor.Id);
                }
                descriptor = descriptor with { RendererIds = [first, .. descriptor.RendererIds.Where(id => id != first)] };
            } else {
                descriptor = descriptor with { RendererIds = [], DefaultRendererId = null };
            }
            Types.Add(descriptor.BridgeValue, descriptor);
        }

        public void RegisterProvider(ISingerProvider provider) {
            CheckId(provider.Id);
            Providers.Add(provider);
        }

        public void RegisterInstaller(ISingerPackageInstaller installer) {
            var descriptor = installer.Descriptor;
            CheckId(descriptor.Id);
            if (string.IsNullOrWhiteSpace(descriptor.DisplayName) || descriptor.Extensions.IsDefaultOrEmpty ||
                    descriptor.Extensions.Any(ext => string.IsNullOrEmpty(ext) || !ext.StartsWith('.') ||
                        ext[1..].Split('.').Any(part => part.Length == 0 || !part.All(char.IsAsciiLetterOrDigit)))) {
                throw new InvalidDataException(descriptor.Id);
            }
            Installers.Add(new(this, installer, descriptor));
        }

        public void Write(PluginDiagnostic diagnostic, Exception? exception = null) {
            var level = diagnostic.Severity switch {
                PluginDiagnosticSeverity.Error => Serilog.Events.LogEventLevel.Error,
                PluginDiagnosticSeverity.Warning => Serilog.Events.LogEventLevel.Warning,
                _ => Serilog.Events.LogEventLevel.Information,
            };
            Log.Write(level, exception, "{PluginId}: {Code} {Message} {Location}", Id, diagnostic.Code, diagnostic.Message, diagnostic.Location);
        }

        public void PublishWarning(PluginWarning warning) => Dispatcher.UIThread.Post(() =>
            DocManager.Inst.ExecuteCmd(new WarningNotification($"plugin:{Id}:{warning.Code}", "singerplugin.warning",
                string.IsNullOrWhiteSpace(warning.Details) ? null : "singerplugin.warning.detail",
                Descriptor.DisplayName, warning.Message, warning.Details ?? string.Empty)));

        public void ClearWarning(string code) => Dispatcher.UIThread.Post(() =>
            DocManager.Inst.ExecuteCmd(new ClearWarningsNotification($"plugin:{Id}:{code}")));
    }
}
