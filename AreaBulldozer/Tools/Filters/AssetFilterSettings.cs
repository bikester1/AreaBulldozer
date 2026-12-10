using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AreaBulldozer.Tools
{
    // Store full PrefabIDs, including custom-asset hashes, rather than world-specific entities.
    internal static class AssetFilterSettings
    {
        internal const int MaximumAssets = 128;

        internal static List<string> Read(string stored)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in (stored ?? "").Split('\n'))
            {
                string[] parts = id.Split('/');
                if (result.Count >= MaximumAssets) break;
                if ((parts.Length != 2 && parts.Length != 3) || id.Length > 4096 ||
                    string.IsNullOrEmpty(parts[0]) || string.IsNullOrEmpty(parts[1])) continue;
                bool valid = true;
                foreach (char c in id) valid &= !char.IsControl(c);
                if (valid && seen.Add(id)) result.Add(id);
            }
            return result;
        }

        // Header digit: bit 0 = filter on, bit 1 = protect mode. "0"/"1" stay readable by older versions.
        internal static string Capture(Setting setting) => Convert.ToBase64String(Encoding.UTF8.GetBytes(
            ((setting.AssetFilterEnabled ? 1 : 0) | (setting.AssetFilterExclude ? 2 : 0)).ToString(CultureInfo.InvariantCulture) +
            "\n" + string.Join("\n", Read(setting.AssetFilterPrefabs))));

        internal static bool TryApply(string encoded, Setting setting)
        {
            if (string.IsNullOrEmpty(encoded))
            {
                setting.AssetFilterEnabled = false;
                setting.AssetFilterExclude = false;
                setting.AssetFilterPrefabs = "";
                return true;
            }
            if (encoded.Length > 750000) return false;
            try
            {
                string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                if (decoded.Length < 2 || decoded[0] < '0' || decoded[0] > '3' || decoded[1] != '\n') return false;
                int flags = decoded[0] - '0';
                setting.AssetFilterEnabled = (flags & 1) != 0;
                setting.AssetFilterExclude = (flags & 2) != 0;
                setting.AssetFilterPrefabs = string.Join("\n", Read(decoded.Substring(2)));
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }
    }
}
