using PcHwCtl.Core.Activity;
using PcHwCtl.Core.Display;
using PcHwCtl.Core.Lasso;
using PcHwCtl.Core.Rgb;
using PcHwCtl.Core.Sensors;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PcHwCtl.Core;

public sealed class Config
{
    public int TickMs { get; set; } = 1000;
    public int StaleSensorS { get; set; } = 5;
    public Dictionary<string, SensorConfig> Sensors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, CurveConfig> Curves { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, FanConfig> Fans { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public RgbConfig Rgb { get; set; } = new();
    public DevicesConfig Devices { get; set; } = new();
    public IpcConfig Ipc { get; set; } = new();
    public DisplaysConfig Displays { get; set; } = new();
    public LassoConfig Lasso { get; set; } = new();
    public FeedConfig Feed { get; set; } = new();
    public PowerConfig Power { get; set; } = new();
    public VpnConfig Vpn { get; set; } = new();
    public PresenceConfig Presence { get; set; } = new();
    public ScreenshotConfig Screenshot { get; set; } = new();
    public TuningConfig Tuning { get; set; } = new();
}

public sealed class SensorConfig
{
    public string Type { get; set; } = "mix";
    public string Fn { get; set; } = "max";
    public List<string> Sources { get; set; } = [];
    public bool AllowMissing { get; set; }
}

public sealed class CurveConfig
{
    public string Type { get; set; } = "";
    public string? Source { get; set; }

    // Graph
    public List<List<float>>? Points { get; set; }
    public float HysteresisUp { get; set; }
    public float HysteresisDown { get; set; }
    public float ResponseUpS { get; set; }
    public float ResponseDownS { get; set; }
    public bool IgnoreHysteresisAtLimits { get; set; }

    // Auto
    public float IdleTemp { get; set; }
    public float LoadTemp { get; set; }
    public float MinPct { get; set; }
    public float MaxPct { get; set; }
    public float Step { get; set; } = 1;
    public float Deadband { get; set; }
    public float ResponseS { get; set; }

    // Flat
    public float Pct { get; set; }
}

public sealed class FanConfig
{
    public string Control { get; set; } = "";
    public string? Tach { get; set; }
    public string Curve { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public float StepUp { get; set; } = 8;
    public float StepDown { get; set; } = 8;
    public float StartPct { get; set; } = 0;
    public float MinPct { get; set; } = 0;
    public float FloorPct { get; set; } = 0;
    public float Offset { get; set; } = 0;

    /// <summary>
    /// Null = software curve written as a % each tick. "amd-od8" = the 5-point graph curve and Zero RPM go into the
    /// GPU firmware (docs/protocols/amd-od8.md); the firmware then stops the fan below its own 52 °C, so
    /// zeroRpm stopBelowC, startAtC and park do not apply.
    /// </summary>
    public string? Driver { get; set; }

    /// <summary>Optional: stop the fan below a temperature (GPU style). Null = fan never parks.</summary>
    public ZeroRpmConfig? ZeroRpm { get; set; }
}

public sealed class ZeroRpmConfig
{
    public bool Enabled { get; set; } = true;

    /// <summary>Park the fan when the curve temperature drops below this.</summary>
    public float StopBelowC { get; set; } = 50;

    /// <summary>Spin up again once the curve temperature reaches this. Must be above StopBelowC.</summary>
    public float StartAtC { get; set; } = 60;

    /// <summary>"zero" writes 0 %; "release" hands the fan back to the driver, whose own auto mode stops it at idle
    /// (needed where manual 0 % is clamped, e.g. NVIDIA).</summary>
    public string Park { get; set; } = "zero";
}

public sealed class ConfigException : Exception
{
    public IReadOnlyList<string> Errors { get; }

    public ConfigException(string message) : base(message)
    {
        Errors = [message];
    }

    public ConfigException(string message, IReadOnlyList<string> errors) : base(message)
    {
        Errors = errors;
    }
}

public static class ConfigLoader
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true
    };

    public static Config Load(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Config file not found: {path}", path);
        }

        string json = File.ReadAllText(path);
        return LoadText(json);
    }

    public static Config LoadText(string json)
    {
        Config? config;
        try
        {
            config = JsonSerializer.Deserialize<Config>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new ConfigException($"Invalid JSON in config: {ex.Message}");
        }

        if (config == null)
        {
            throw new ConfigException("Config content deserialized to null.");
        }

        Validate(config);
        return config;
    }

    public static void Validate(Config config)
    {
        var errors = new List<string>();

        // 1. Validate sensors
        foreach (var (name, sensor) in config.Sensors)
        {
            if (!string.Equals(sensor.Type, "mix", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Sensor '{name}' has unknown type '{sensor.Type}'.");
            }

            if (!string.Equals(sensor.Fn, "max", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(sensor.Fn, "min", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(sensor.Fn, "avg", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Sensor '{name}' has unknown function '{sensor.Fn}'.");
            }

            foreach (var src in sensor.Sources)
            {
                if (!src.StartsWith('/') && !src.StartsWith("sel:", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"Sensor '{name}' source '{src}' cannot reference virtual sensors.");
                }
            }
        }

        // 2. Validate curves
        foreach (var (name, curve) in config.Curves)
        {
            bool isGraph = string.Equals(curve.Type, "graph", StringComparison.OrdinalIgnoreCase);
            bool isAuto = string.Equals(curve.Type, "auto", StringComparison.OrdinalIgnoreCase);
            bool isFlat = string.Equals(curve.Type, "flat", StringComparison.OrdinalIgnoreCase);

            if (!isGraph && !isAuto && !isFlat)
            {
                errors.Add($"Curve '{name}' has unknown type '{curve.Type}'.");
                continue;
            }

            if (isGraph || isAuto)
            {
                if (string.IsNullOrWhiteSpace(curve.Source))
                {
                    errors.Add($"Curve '{name}' source is missing.");
                }
                else if (!curve.Source.StartsWith('/') && !curve.Source.StartsWith("sel:", StringComparison.OrdinalIgnoreCase))
                {
                    if (!config.Sensors.ContainsKey(curve.Source))
                    {
                        errors.Add($"Curve '{name}' references unknown sensor key '{curve.Source}'.");
                    }
                }
            }

            if (isGraph)
            {
                if (curve.Points == null || curve.Points.Count == 0)
                {
                    errors.Add($"Curve '{name}' has empty points.");
                }
                else
                {
                    bool sorted = true;
                    for (int i = 0; i < curve.Points.Count; i++)
                    {
                        var pt = curve.Points[i];
                        if (pt.Count != 2)
                        {
                            errors.Add($"Curve '{name}' point {i} does not have 2 values.");
                            continue;
                        }

                        float temp = pt[0];
                        float pct = pt[1];

                        if (pct < 0f || pct > 100f)
                        {
                            errors.Add($"Curve '{name}' point {i} pct {pct} outside 0-100.");
                        }

                        if (i > 0 && temp < curve.Points[i - 1][0])
                        {
                            sorted = false;
                        }
                    }

                    if (!sorted)
                    {
                        errors.Add($"Curve '{name}' points not sorted by temp.");
                    }
                }
            }
            else if (isAuto)
            {
                if (curve.MinPct < 0f || curve.MinPct > 100f)
                {
                    errors.Add($"Curve '{name}' minPct {curve.MinPct} outside 0-100.");
                }
                if (curve.MaxPct < 0f || curve.MaxPct > 100f)
                {
                    errors.Add($"Curve '{name}' maxPct {curve.MaxPct} outside 0-100.");
                }
            }
            else if (isFlat)
            {
                if (curve.Pct < 0f || curve.Pct > 100f)
                {
                    errors.Add($"Curve '{name}' pct {curve.Pct} outside 0-100.");
                }
            }
        }

        // 3. Validate fans
        var controlGroups = config.Fans
            .GroupBy(f => f.Value.Control, StringComparer.OrdinalIgnoreCase)
            .Where(g => !string.IsNullOrWhiteSpace(g.Key) && g.Count() > 1);

        foreach (var group in controlGroups)
        {
            errors.Add($"Duplicate control id '{group.Key}'.");
        }

        foreach (var (name, fan) in config.Fans)
        {
            if (string.IsNullOrWhiteSpace(fan.Curve))
            {
                errors.Add($"Fan '{name}' curve is missing.");
            }
            else if (!config.Curves.ContainsKey(fan.Curve))
            {
                errors.Add($"Fan '{name}' references unknown curve key '{fan.Curve}'.");
            }

            if (fan.StartPct < 0f || fan.StartPct > 100f)
            {
                errors.Add($"Fan '{name}' startPct {fan.StartPct} outside 0-100.");
            }
            if (fan.MinPct < 0f || fan.MinPct > 100f)
            {
                errors.Add($"Fan '{name}' minPct {fan.MinPct} outside 0-100.");
            }
            if (fan.FloorPct < 0f || fan.FloorPct > 100f)
            {
                errors.Add($"Fan '{name}' floorPct {fan.FloorPct} outside 0-100.");
            }

            if (fan.Driver != null)
            {
                if (!string.Equals(fan.Driver, "amd-od8", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"Fan '{name}' driver '{fan.Driver}' unknown; only 'amd-od8' exists.");
                }
                else if (!config.Curves.TryGetValue(fan.Curve, out var nativeCurve) ||
                    !string.Equals(nativeCurve.Type, "graph", StringComparison.OrdinalIgnoreCase) ||
                    nativeCurve.Points is not { Count: 5 } pts ||
                    pts.Any(pt => pt.Count != 2 || pt[0] < 25f || pt[0] > 100f || pt[1] < 30f || pt[1] > 100f) ||
                    pts.Zip(pts.Skip(1)).Any(pair => pair.Second[0] <= pair.First[0]))
                {
                    errors.Add($"Fan '{name}' driver amd-od8 needs a graph curve of exactly 5 points, temperatures 25-100 rising, speeds 30-100.");
                }
            }

            if (fan.ZeroRpm is { } zr)
            {
                if (zr.StartAtC <= zr.StopBelowC)
                {
                    errors.Add($"Fan '{name}' zeroRpm startAtC {zr.StartAtC} must be above stopBelowC {zr.StopBelowC}.");
                }
                if (!string.Equals(zr.Park, "zero", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(zr.Park, "release", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"Fan '{name}' zeroRpm park '{zr.Park}' must be 'zero' or 'release'.");
                }
                if (fan.FloorPct > 0f)
                {
                    errors.Add($"Fan '{name}' has floorPct {fan.FloorPct}; zeroRpm would park below the floor.");
                }
            }
        }

        // 4. RGB groups and rules
        errors.AddRange(RgbConfigValidator.Validate(config.Rgb, config));

        // 5. Process Lasso
        if (config.Lasso.Enabled && string.IsNullOrWhiteSpace(config.Lasso.Ini))
        {
            errors.Add("Lasso ini path is empty.");
        }

        // 6. Sensor feed
        if (config.Vpn.SettleS is < 1 or > 60)
        {
            errors.Add($"Vpn settleS {config.Vpn.SettleS} must be 1-60.");
        }

        // ENE sticks sit at 0x70-0x77. Anything else could be an SPD hub: on DDR4/DDR5 a quick write to 0x30-0x37 sets
        // SPD write protection, which can be permanent.
        foreach (string a in config.Devices.Ene?.Addresses ?? [])
        {
            string t = a.Trim();
            bool hex = t.StartsWith("0x", StringComparison.OrdinalIgnoreCase);   // as EneDramDevice.ParseAddress: else decimal
            if (!int.TryParse(hex ? t[2..] : t, hex ? System.Globalization.NumberStyles.HexNumber : System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int addr) || addr is < 0x70 or > 0x77)
                errors.Add($"Devices ene address '{a}' must be 0x70-0x77.");
        }

        var presence = config.Presence;
        if (presence.MinConf is <= 0 or > 1) errors.Add($"Presence minConf {presence.MinConf} must be above 0 and at most 1.");
        if (presence.DarkLuma is < 0 or > 255) errors.Add($"Presence darkLuma {presence.DarkLuma} must be 0-255.");
        if (presence.SettleFrames is < 0 or > 150) errors.Add($"Presence settleFrames {presence.SettleFrames} must be 0-150.");
        if (presence.Camera is < 0 or > 9) errors.Add($"Presence camera {presence.Camera} must be 0-9.");
        if (string.IsNullOrWhiteSpace(presence.Device)) errors.Add("Presence device is empty.");
        if (config.Screenshot.DeleteMin is < 0 or > 10_080) errors.Add($"Screenshot deleteMin {config.Screenshot.DeleteMin} must be 0-10080 (a week).");
        if (presence.MinIntervalS is < 0 or > 3600) errors.Add($"Presence minIntervalS {presence.MinIntervalS} must be 0-3600.");
        if (presence.DepthFrames is < 1 or > 15) errors.Add($"Presence depthFrames {presence.DepthFrames} must be 1-15.");
        if (!(presence.DeskBelow > 0 && presence.DeskBelow < presence.RoomFrom && presence.RoomFrom < 100))
            errors.Add($"Presence deskBelow {presence.DeskBelow} and roomFrom {presence.RoomFrom} must satisfy 0 < deskBelow < roomFrom < 100.");
        if (presence.DepthMinLuma is < 0 or > 255) errors.Add($"Presence depthMinLuma {presence.DepthMinLuma} must be 0-255.");
        var tuning = config.Tuning;
        if (tuning.StartDelayS is < 0 or > 600) errors.Add($"Tuning startDelayS {tuning.StartDelayS} must be 0-600.");
        if (tuning.CrashCount is < 1 or > 20) errors.Add($"Tuning crashCount {tuning.CrashCount} must be 1-20.");
        if (tuning.DriftCheckS is < 0 or > 3600) errors.Add($"Tuning driftCheckS {tuning.DriftCheckS} must be 0-3600.");
        if (tuning.CrashWindowS is < 10 or > 86_400) errors.Add($"Tuning crashWindowS {tuning.CrashWindowS} must be 10-86400.");
        if (!TuningLogic.IsName(tuning.Default.Trim())) errors.Add($"Tuning default '{tuning.Default}' is not a profile name.");
        if (config.Screenshot.BorderS is < 1 or > 60) errors.Add($"Screenshot borderS {config.Screenshot.BorderS} must be 1-60.");
        if (config.Screenshot.MinIntervalS is < 0 or > 3600) errors.Add($"Screenshot minIntervalS {config.Screenshot.MinIntervalS} must be 0-3600.");

        if (config.Feed.IntervalMs is < 100 or > 10_000)
        {
            errors.Add($"Feed intervalMs {config.Feed.IntervalMs} must be 100-10000.");
        }
        foreach (var (key, spec) in config.Feed.Keys)
        {
            if (key.Length is 0 or > 23 || key.Any(c => !(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '.')))
            {
                errors.Add($"Sensor key '{key}' must be 1-23 of a-z 0-9 _ . (the board's key rule).");
            }
            try
            {
                SensorRule.Parse(key, spec);
            }
            catch (FormatException ex)
            {
                errors.Add(ex.Message);
            }
        }

        // 7. Displays
        if (config.Displays.PollS < 1)
        {
            errors.Add($"Displays pollS {config.Displays.PollS} must be at least 1.");
        }
        foreach (var (model, d) in config.Displays.Models)
        {
            bool known = d.Power.ToLowerInvariant() is "none" or "ddc-power" or "ddc-input";
            if (!known)
            {
                errors.Add($"Display '{model}' power '{d.Power}' must be none, ddc-power or ddc-input.");
            }
            if (string.Equals(d.Power, "ddc-power", StringComparison.OrdinalIgnoreCase) && (d.PowerOff < 2 || d.PowerOff > 5))
            {
                errors.Add($"Display '{model}' powerOff {d.PowerOff} must be a VCP 0xD6 off value, 2-5.");
            }
            if (string.Equals(d.Power, "ddc-input", StringComparison.OrdinalIgnoreCase) && !DisplayController.TryParseCode(d.StandbyInput, out _))
            {
                errors.Add($"Display '{model}' power ddc-input needs standbyInput, e.g. \"0x01\".");
            }
            if (d.ActiveInput != null && !DisplayController.TryParseCode(d.ActiveInput, out _))
            {
                errors.Add($"Display '{model}' activeInput '{d.ActiveInput}' is not a number.");
            }
        }

        if (errors.Count > 0)
        {
            throw new ConfigException(string.Join(Environment.NewLine, errors), errors);
        }
    }
}
