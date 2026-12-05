using System.Reflection;
using System.Text.Json;

namespace BaileysCSharp.Core.WAM
{
    /// <summary>A prop or global type: a plain type name ("integer", "string", ...) or an enum map (name to number).</summary>
    public sealed class WamType
    {
        public string? Name { get; init; }
        public IReadOnlyDictionary<string, long>? Enum { get; init; }
    }

    public sealed class WamEventDefinition
    {
        public string Name { get; init; } = "";
        public int Id { get; init; }
        public int Weight { get; init; }
        public string WamChannel { get; init; } = "";
        public int? PrivateStatsIdInt { get; init; }
        public IReadOnlyDictionary<string, (int Id, WamType Type)> Props { get; init; } = new Dictionary<string, (int, WamType)>();
    }

    public sealed class WamGlobalDefinition
    {
        public string Name { get; init; } = "";
        public int Id { get; init; }
        public WamType Type { get; init; } = new();
        public IReadOnlyList<string> Channels { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// Baileys WAM/constants.ts (WEB_EVENTS, WEB_GLOBALS, FLAG_*), loaded lazily from the embedded <c>wam-constants.json</c>
    /// (generated from the upstream file; see the generator notes in the M7 part D change).
    /// </summary>
    public static class WamConstants
    {
        public const int FLAG_BYTE = 8, FLAG_GLOBAL = 0, FLAG_EVENT = 1, FLAG_FIELD = 2, FLAG_EXTENDED = 4;

        private sealed record Data(IReadOnlyList<WamEventDefinition> Events, IReadOnlyList<WamGlobalDefinition> Globals,
            Dictionary<string, WamEventDefinition> EventsByName, Dictionary<string, WamGlobalDefinition> GlobalsByName);

        private static readonly Lazy<Data> data = new(Load);

        public static IReadOnlyList<WamEventDefinition> Events => data.Value.Events;
        public static IReadOnlyList<WamGlobalDefinition> Globals => data.Value.Globals;

        /// <summary>Throws <see cref="ArgumentException"/> for an unknown event name (upstream would crash on <c>undefined</c>).</summary>
        public static WamEventDefinition GetEvent(string name)
            => data.Value.EventsByName.TryGetValue(name, out var e) ? e : throw new ArgumentException($"Unknown WAM event '{name}'", nameof(name));

        /// <summary>Throws <see cref="ArgumentException"/> for an unknown global name.</summary>
        public static WamGlobalDefinition GetGlobal(string name)
            => data.Value.GlobalsByName.TryGetValue(name, out var g) ? g : throw new ArgumentException($"Unknown WAM global '{name}'", nameof(name));

        private static WamType ParseType(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.String) return new WamType { Name = el.GetString() };
            var map = new Dictionary<string, long>();
            foreach (var p in el.EnumerateObject()) map[p.Name] = p.Value.GetInt64();
            return new WamType { Enum = map };
        }

        private static Data Load()
        {
            var asm = typeof(WamConstants).Assembly;
            using var stream = asm.GetManifestResourceStream("BaileysCSharp.Core.WAM.wam-constants.json")
                ?? throw new InvalidOperationException("Embedded resource wam-constants.json not found");
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;

            var events = new List<WamEventDefinition>();
            foreach (var e in root.GetProperty("events").EnumerateArray())
            {
                var props = new Dictionary<string, (int, WamType)>();
                foreach (var p in e.GetProperty("props").EnumerateObject())
                    props[p.Name] = (p.Value[0].GetInt32(), ParseType(p.Value[1]));
                events.Add(new WamEventDefinition
                {
                    Name = e.GetProperty("name").GetString()!,
                    Id = e.GetProperty("id").GetInt32(),
                    Weight = e.GetProperty("weight").GetInt32(),
                    WamChannel = e.GetProperty("wamChannel").GetString()!,
                    PrivateStatsIdInt = e.TryGetProperty("privateStatsIdInt", out var ps) ? ps.GetInt32() : null,
                    Props = props,
                });
            }

            var globals = new List<WamGlobalDefinition>();
            foreach (var g in root.GetProperty("globals").EnumerateArray())
            {
                globals.Add(new WamGlobalDefinition
                {
                    Name = g.GetProperty("name").GetString()!,
                    Id = g.GetProperty("id").GetInt32(),
                    Type = ParseType(g.GetProperty("type")),
                    Channels = g.GetProperty("channels").EnumerateArray().Select(c => c.GetString()!).ToList(),
                });
            }

            return new Data(events, globals, events.ToDictionary(e => e.Name), globals.ToDictionary(g => g.Name));
        }
    }
}
