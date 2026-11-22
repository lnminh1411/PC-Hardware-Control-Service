using PcHwCtl.Core.Activity;
using PcHwCtl.Core.Ipc;
using PcHwCtl.Core.Rgb;
using Xunit;

namespace PcHwCtl.Core.Tests;

public sealed class FakeTuning : IGpuTuning
{
    public TuningStatus Status { get; private set; } = new("Max Overclock + Fan", "stock", false, "-", null, true);

    public IReadOnlyList<string> Profiles => ["stock", "Default", "Max Overclock + Fan"];

    public TuningStatus Select(string name)
    {
        if (!Profiles.Contains(name)) throw new InvalidOperationException($"Unknown profile '{name}'; `tune list` shows them.");
        return Status = Status with { Profile = name };
    }

    public TuningStatus MarkStable() => Status = Status with { Unstable = false, Why = "-", At = null };
}

public class TuningTests
{
    private static readonly string Dir = Path.Combine(FindRepo(), "profiles", "amd-tuning");

    private static string FindRepo()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "profiles", "amd-tuning"))) return d.FullName;
        throw new DirectoryNotFoundException("profiles/amd-tuning");
    }

    private static TuningProfile Shipped(string name) => TuningProfile.Parse(name, File.ReadAllText(Path.Combine(Dir, name + ".xml")));

    [Fact]
    public void Test01_ParsesShippedProfiles()
    {
        // Every shipped export parses.
        foreach (string f in Directory.GetFiles(Dir, "*.xml")) TuningProfile.Parse(TuningLogic.NameOf(f), File.ReadAllText(f));

        Assert.Equal(new TuningProfile("Max Overclock + Fan", 20, 2002, 2625, 1150, 1900), Shipped("Max Overclock + Fan"));
        Assert.Equal(new TuningProfile("Default", 20, null, null, null, null), Shipped("Default"));   // GPU and VRAM tuning off
        Assert.Equal(new TuningProfile("Fan Only", null, null, null, null, null), Shipped("Fan Only"));   // fan ignored: all stock
        Assert.Equal(new TuningProfile("Reduce Consumption", -6, 2002, 2554, 1139, null), Shipped("Reduce Consumption"));
        Assert.Equal(new TuningProfile("Stability", 10, 2400, 2500, 1130, 1900), Shipped("Stability"));
        Assert.Throws<FormatException>(() => TuningProfile.Parse("x", "<SYSTEM/>"));
        Assert.Throws<FormatException>(() => TuningProfile.Parse("x", "<SYSTEM><GPU><FEATURE ID=\"3\" Enabled=\"True\"/></GPU></SYSTEM>"));
    }

    [Fact]
    public void Test02_CrashWindow()
    {
        var now = new DateTime(2026, 11, 22, 12, 0, 0, DateTimeKind.Utc);
        var crashes = new List<DateTime> { now.AddMinutes(-6), now.AddMinutes(-4), now.AddMinutes(-1) };
        Assert.False(TuningLogic.CrashesTrip(crashes, now, 3, 300));   // the 6-minute-old one falls out: 2 left
        Assert.Equal(2, crashes.Count);
        crashes.Add(now);
        Assert.True(TuningLogic.CrashesTrip(crashes, now, 3, 300));    // "more than 2 in 5 minutes"
    }

    [Fact]
    public void Test03_Names()
    {
        Assert.Equal("Overclock VRAM + Fan + 0.15 Undervolting", TuningLogic.NameOf(@"C:\p\Overclock VRAM + Fan + 0.15 Undervolting .xml"));
        Assert.True(TuningLogic.IsName("Max Overclock + Fan"));
        Assert.False(TuningLogic.IsName(@"..\..\Windows\x"));
        Assert.False(TuningLogic.IsName(""));
        Assert.False(TuningLogic.IsName(new string('a', 65)));
    }

    [Fact]
    public void Test04_Ipc()
    {
        var tuning = new FakeTuning();
        var proc = new CommandProcessor(new IpcFakeFanControl(), new IpcFakeRgbControl(), () => new IpcConfig(), new IpcFakeClock(), tuning: tuning);
        Assert.Contains("\"waiting\":true", proc.Execute("tune"));
        Assert.Contains("\"profiles\":[\"stock\",\"Default\",\"Max Overclock \\u002B Fan\"]", proc.Execute("tune list"));   // JSON escapes +
        Assert.Contains("\"profile\":\"Default\"", proc.Execute("tune set Default"));
        Assert.Contains("\"profile\":\"Max Overclock \\u002B Fan\"", proc.Execute("tune set Max Overclock + Fan"));   // spaces kept
        Assert.Contains("Unknown profile", proc.Execute("tune set Nope"));
        Assert.Contains("\"unstable\":false", proc.Execute("tune stable"));
        Assert.Contains("Usage: tune", proc.Execute("tune stable now"));

        var off = new CommandProcessor(new IpcFakeFanControl(), new IpcFakeRgbControl(), () => new IpcConfig(), new IpcFakeClock());
        Assert.Contains("GPU tuning is off", off.Execute("tune"));
    }

    [Fact]
    public void Test05_PersistedAndValidated()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pchwctl-tune-{Guid.NewGuid():N}.json");
        try
        {
            var at = new DateTime(2026, 11, 22, 1, 2, 3, DateTimeKind.Utc);
            var a = new PersistedSettings(path, _ => { }) { TuneProfile = "Stability", TuneUnstable = ("bluescreen 0x116", at), TuneCrashSeen = at };
            var b = new PersistedSettings(path, _ => { });
            Assert.Equal("Stability", b.TuneProfile);
            Assert.Equal(("bluescreen 0x116", (DateTime?)at), b.TuneUnstable);
            Assert.Equal(at, b.TuneCrashSeen);
        }
        finally
        {
            File.Delete(path);
        }

        Assert.False(new Config().Tuning.Enabled);
        var ex = Assert.Throws<ConfigException>(() => ConfigLoader.Validate(new Config { Tuning = new TuningConfig { CrashCount = 0 } }));
        Assert.Contains("crashCount", ex.Message);
        ex = Assert.Throws<ConfigException>(() => ConfigLoader.Validate(new Config { Tuning = new TuningConfig { Default = "../x" } }));
        Assert.Contains("default", ex.Message);

        var values = new List<KeyValuePair<string, double?>>();
        var texts = new List<KeyValuePair<string, string>>();
        TuningLogic.AddTo(new TuningStatus("Stability", "stock", true, "display driver crashed 3 times in 5 min", null, false), values, texts);
        Assert.Contains(new KeyValuePair<string, double?>("tune_unstable", 1), values);
        Assert.Contains(new KeyValuePair<string, string>("tune_active", "stock"), texts);
    }
}
