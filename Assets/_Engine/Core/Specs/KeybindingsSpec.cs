using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace Cnc.Core
{
    public sealed class KeybindingsSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = "keybindings";
        [JsonProperty("extends")] public string Extends { get; init; }

        /// <summary>
        /// "CursorToggle" (classic RA3: Z/X/C toggles cursor tool, LMB clicks own buildings continuously, RMB/Esc exits)
        /// or "InstantOnSelected" (immediately applies to selected buildings, falls back to cursor tool if none selected).
        /// </summary>
        [JsonProperty("toolModeBehavior")] public string ToolModeBehavior { get; init; } = "CursorToggle";

        [JsonProperty("bindings")] public Dictionary<string, string> Bindings { get; init; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public string GetBinding(string action, string defaultKey)
        {
            if (Bindings != null && Bindings.TryGetValue(action, out string key) && !string.IsNullOrWhiteSpace(key))
            {
                return key.Trim();
            }
            return defaultKey;
        }
    }
}
