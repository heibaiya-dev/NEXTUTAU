using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace OpenUtau.App.Updates {
    internal sealed record HotfixEnvironment(string DeviceCode, string System, string Language, HotfixLocation? Location = null) {
        internal string Target => HotfixAudience.Target(DeviceCode);
    }

    // One observation of the public egress. Never combine an address from one route with the
    // country or subdivision of another, or substitute an interface address when offline.
    internal sealed record HotfixLocation(IPAddress Address, string? Country, string? Region) {
        static readonly IPNetwork[] NonPublic = new[] {
            "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
            "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15",
            "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/3", "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20",
        }.Select(s => IPNetwork.Parse(s)).ToArray();
        static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");

        internal static bool IsPublic(IPAddress address) =>
            (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ||
                (GlobalV6.Contains(address) && address.ScopeId == 0)) && !NonPublic.Any(n => n.Contains(address));

        internal static bool CountryCode(string? code) => code is { Length: 2 } && code.All(char.IsAsciiLetter) &&
            !code.Equals("XX", StringComparison.OrdinalIgnoreCase) && !code.Equals("ZZ", StringComparison.OrdinalIgnoreCase);

        internal static bool RegionCode(string? code) => code is { Length: >= 4 and <= 6 } && code[2] == '-' &&
            CountryCode(code[..2]) && code[3..].All(char.IsAsciiLetterOrDigit);
    }

    internal sealed record HotfixRollout(string[]? Systems = null, string[]? Languages = null,
            string[]? Networks = null, decimal Percent = 100, string? Group = null,
            string[]? Countries = null, string[]? Regions = null) {
        internal bool UsesLocation => Networks != null || Countries != null || Regions != null;

        internal void Validate() {
            static bool Invalid(string s) => string.IsNullOrWhiteSpace(s) || s.Length > 64 ||
                !s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
            if (Percent is < 0 or > 100 || decimal.Round(Percent, 2) != Percent || (Group != null && Invalid(Group)) ||
                    Systems?.Any(s => s is not ("windows" or "macos" or "linux" or "android" or "ios")) == true ||
                    Languages?.Any(Invalid) == true || Countries?.Any(s => !HotfixLocation.CountryCode(s)) == true ||
                    Regions?.Any(s => !HotfixLocation.RegionCode(s)) == true ||
                    Networks?.Any(n => !IPNetwork.TryParse(n, out var net) || !HotfixLocation.IsPublic(net.BaseAddress)) == true) {
                throw new InvalidDataException("Invalid rollout: expected public CIDR, ISO country/subdivision codes and 0–100 percent.");
            }
        }

        internal bool Matches(HotfixEnvironment device, string patchId, bool ignoreLocation = false) {
            if (Systems?.Contains(device.System) == false || Languages?.Any(lang =>
                    device.Language.Equals(lang, StringComparison.OrdinalIgnoreCase) ||
                    device.Language.StartsWith(lang + "-", StringComparison.OrdinalIgnoreCase)) == false ||
                    Networks is [] || Countries is [] || Regions is []) return false;
            if (!ignoreLocation && UsesLocation) {
                if (device.Location is not { } exit || !HotfixLocation.IsPublic(exit.Address) ||
                        Networks?.Any(n => IPNetwork.Parse(n).Contains(exit.Address)) == false ||
                        Countries?.Contains(exit.Country, StringComparer.OrdinalIgnoreCase) == false ||
                        Regions?.Contains(exit.Region, StringComparer.OrdinalIgnoreCase) == false) return false;
            }
            // A changing public IP affects eligibility, never the device's percentage bucket.
            var key = Encoding.UTF8.GetBytes($"NEXTUTAU/rollout/v1/{Group ?? patchId}/{device.Target}");
            uint bucket = BinaryPrimitives.ReadUInt32BigEndian(SHA256.HashData(key)) % 10000;
            return bucket < Percent * 100;
        }
    }
}
