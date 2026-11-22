using System.Globalization;
using System.Xml.Linq;

namespace PcHwCtl.Core.Activity;

/// <summary>
/// GPU tuning: Adrenalin tuning profiles (exported .xml) applied through Overdrive8, because Adrenalin can't save its
/// tuning on this Windows build. Only clocks, voltage, VRAM and power limit: the fan engine keeps the GPU fan, so a
/// profile's fan curve and Zero RPM are ignored. A stability guard drops back to stock on a crash.
/// </summary>
public sealed class TuningConfig
{
    public bool Enabled { get; set; }

    /// <summary>Folder of profile .xml files; empty = the ones shipped in profiles\amd-tuning next to the exe.</summary>
    public string ProfilesDir { get; set; } = "";

    /// <summary>Profile applied until `tune set` picks another (file name without .xml).</summary>
    public string Default { get; set; } = "Max Overclock + Fan";

    /// <summary>Seconds after the service starts during which the GPU stays at stock, so a bad profile can't take
    /// the boot down with it.</summary>
    public int StartDelayS { get; set; } = 20;

    /// <summary>Display driver crashes (event 4101) within CrashWindowS that trip the guard: "more than 2 in 5 minutes".</summary>
    public int CrashCount { get; set; } = 3;

    public int CrashWindowS { get; set; } = 300;

    /// <summary>Seconds between read-backs of the tuning entries; a change (sleep, Adrenalin, a display mode switch)
    /// gets the profile written again. 0 = off.</summary>
    public int DriftCheckS { get; set; } = 60;
}

/// <summary>One profile, reduced to what PcHwCtl writes. Null = the driver default for that entry.</summary>
public sealed record TuningProfile(string Name, int? PowerPct, int? GfxMinMhz, int? GfxMaxMhz, int? VoltageMaxMv, int? VramMaxMhz)
{
    public const string StockName = "stock";

    /// <summary>Every entry at the driver default: the startup window and the crash fallback.</summary>
    public static TuningProfile Stock { get; } = new(StockName, null, null, null, null, null);

    /// <summary>
    /// Reads an Adrenalin tuning export. Feature 3 = power tuning (state 0 = power limit %), 26 = GPU tuning (state 3 =
    /// min clock, state 4 = max clock) with 12 = its max voltage (mV), 5 = VRAM tuning (state 0 = max clock). A feature
    /// whose Enabled is False is left at the driver default, as Adrenalin does. Fan (18, 22) and the rest are ignored.
    /// </summary>
    public static TuningProfile Parse(string name, string xml)
    {
        var doc = XDocument.Parse(xml);
        var gpu = doc.Root?.Element("GPU") ?? throw new FormatException("no <GPU> element");
        var features = gpu.Elements("FEATURE").ToDictionary(f => (string?)f.Attribute("ID") ?? "", f => f);

        bool On(string id) => features.TryGetValue(id, out var f) && string.Equals((string?)f.Attribute("Enabled"), "True", StringComparison.OrdinalIgnoreCase);
        int State(string id, string state)
        {
            var s = features.TryGetValue(id, out var f) ? f.Descendants("STATE").FirstOrDefault(e => (string?)e.Attribute("ID") == state) : null;
            if (s == null || !int.TryParse((string?)s.Attribute("Value"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v))
                throw new FormatException($"feature {id} state {state} missing or not a number");
            return v;
        }

        bool gfx = On("26");
        return new TuningProfile(name,
            On("3") ? State("3", "0") : null,
            gfx ? State("26", "3") : null,
            gfx ? State("26", "4") : null,
            gfx ? State("12", "0") : null,
            On("5") ? State("5", "0") : null);
    }
}

/// <param name="Profile">Selected profile (what runs once the guard allows).</param>
/// <param name="Active">What the GPU runs now: the profile, "stock", or "-" when not written yet.</param>
/// <param name="Unstable">Guard tripped: stock until `tune stable`.</param>
/// <param name="Why">Why it tripped ("-" when stable).</param>
/// <param name="At">When it tripped, UTC; null when stable.</param>
/// <param name="Waiting">Inside the start delay.</param>
public sealed record TuningStatus(string Profile, string Active, bool Unstable, string Why, DateTime? At, bool Waiting);

public interface IGpuTuning
{
    TuningStatus Status { get; }

    IReadOnlyList<string> Profiles { get; }

    /// <summary>Selects a profile (saved) and applies it unless the guard holds stock. Throws on an unknown name.</summary>
    TuningStatus Select(string name);

    /// <summary>Resets the stability flag and applies the selected profile.</summary>
    TuningStatus MarkStable();
}

public static class TuningLogic
{
    /// <summary>True when at least count crashes fall in the window ending now. Drops the older ones from the list.</summary>
    public static bool CrashesTrip(List<DateTime> crashes, DateTime now, int count, int windowS)
    {
        crashes.RemoveAll(t => t < now.AddSeconds(-windowS));
        return crashes.Count >= count;
    }

    /// <summary>Profile name from a file name: no extension, trimmed (one export ends in a space).</summary>
    public static string NameOf(string file) => Path.GetFileNameWithoutExtension(file).Trim();

    /// <summary>A name `tune set` accepts: 1-64 printable characters, no path separators.</summary>
    public static bool IsName(string name) =>
        name.Length is > 0 and <= 64 && name.All(c => !char.IsControl(c) && c is not ('\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|'));

    /// <summary>State file keys: tune_profile, tune_active, tune_unstable (1/0), tune_why.</summary>
    public static void AddTo(TuningStatus s, List<KeyValuePair<string, double?>> values, List<KeyValuePair<string, string>> texts)
    {
        texts.Add(new("tune_profile", PowerReasons.Clean(s.Profile, 64)));
        texts.Add(new("tune_active", PowerReasons.Clean(s.Active, 64)));
        values.Add(new("tune_unstable", s.Unstable ? 1 : 0));
        texts.Add(new("tune_why", PowerReasons.Clean(s.Why, 80)));
    }
}
