using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using PcHwCtl.Core.Activity;
using PcHwCtl.Core.Ipc;

namespace PcHwCtl.Service.Devices;

/// <summary>ADL Overdrive8 calls shared by the fan output and the tuner (docs/protocols/amd-od8.md).</summary>
internal static class AdlOd8
{
    public const int TableCount = 72;

    public delegate IntPtr AdlMalloc(int size);

    // Kept in a static so the GC never collects the callback ADL holds.
    public static readonly AdlMalloc Malloc = size => Marshal.AllocCoTaskMem(size);

    /// <summary>Held around every read-modify-write of the table: the fan tick and the tuner write different entries
    /// of the same table from different threads.</summary>
    public static readonly object Gate = new();

    [DllImport("atiadlxx.dll")] public static extern int ADL2_Main_Control_Create(AdlMalloc callback, int enumConnectedAdapters, out IntPtr context);
    [DllImport("atiadlxx.dll")] public static extern int ADL2_Main_Control_Destroy(IntPtr context);
    [DllImport("atiadlxx.dll")] public static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr context, out int count);
    [DllImport("atiadlxx.dll")] public static extern int ADL2_Overdrive_Caps(IntPtr context, int adapter, out int supported, out int enabled, out int version);
    [DllImport("atiadlxx.dll")] public static extern int ADL2_Overdrive8_Init_Setting_Get(IntPtr context, int adapter, int[] initSetting);
    [DllImport("atiadlxx.dll")] public static extern int ADL2_Overdrive8_Current_Setting_Get(IntPtr context, int adapter, int[] currentSetting);
    [DllImport("atiadlxx.dll")] public static extern int ADL2_Overdrive8_Setting_Set(IntPtr context, int adapter, int[] setSetting, int[] currentSetting);
}

/// <summary>
/// Applies Adrenalin tuning profiles (clocks, voltage, VRAM, power limit; never the fan) through Overdrive8, with a
/// stability guard. At start the GPU is put at stock and stays there for StartDelayS; then the selected profile goes
/// on. More than CrashCount - 1 display driver crashes (System event 4101) within CrashWindowS, or a bluescreen since
/// the last start (event 1001 BugCheck, or Kernel-Power 41 with a bugcheck code; a plain power loss doesn't count),
/// trips the guard: stock until `tune stable`. The state file carries hw.tune_* so the board hears about it.
/// </summary>
public sealed class GpuTuner : IGpuTuning, IDisposable
{
    // Overdrive8 table entries (ADLOD8SettingId), checked live on the RX 6600: ranges in docs/protocols/amd-od8.md.
    private const int GfxMax = 0, GfxMin = 1, VramMax = 8, PowerPct = 9, VoltageMax = 37;
    private static readonly string ShippedDir = Path.Combine(AppContext.BaseDirectory, "profiles", "amd-tuning");

    private readonly Func<TuningConfig> _config;
    private readonly PersistedSettings _persisted;
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private readonly List<DateTime> _crashes = [];
    private IntPtr _context;
    private int _adapter;
    private readonly int[] _min = new int[AdlOd8.TableCount], _max = new int[AdlOd8.TableCount];
    private string _active = "-";
    private bool _waiting = true;
    private Timer? _startTimer, _reapplyTimer, _driftTimer;
    private TuningProfile? _applied;   // last profile written, and what the driver read back for it
    private int[]? _readBack;
    private EventLogWatcher? _watcher;

    public GpuTuner(Func<TuningConfig> config, PersistedSettings persisted, Action<string> log)
    {
        _config = config;
        _persisted = persisted;
        _log = log;
    }

    private string Selected => _persisted.TuneProfile ?? _config().Default.Trim();

    public TuningStatus Status
    {
        get
        {
            lock (_lock)
            {
                var (why, at) = _persisted.TuneUnstable;
                return new TuningStatus(Selected, _active, why != null, why ?? "-", at, _waiting);
            }
        }
    }

    public IReadOnlyList<string> Profiles => [TuningProfile.StockName, .. Files().Keys.Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Opens Overdrive8, writes stock, checks for a bluescreen, starts the crash watch and the start delay.
    /// False (logged) when there is no Overdrive8 GPU.</summary>
    public bool Start()
    {
        if (!Open()) return false;
        lock (_lock) Apply(TuningProfile.Stock);
        CheckBluescreen();
        WatchDriverCrashes();
        int delay = _config().StartDelayS;
        _log($"GPU tuning: stock for {delay} s, then '{Selected}'.");
        _startTimer = new Timer(_ =>
        {
            lock (_lock)
            {
                _waiting = false;
                ApplySelected();
            }
        }, null, delay * 1000, Timeout.Infinite);
        int every = _config().DriftCheckS;
        if (every > 0) _driftTimer = new Timer(_ => CheckDrift(), null, (delay + every) * 1000L, every * 1000L);
        return true;
    }

    public TuningStatus Select(string name)
    {
        name = name.Trim();
        string canonical = string.Equals(name, TuningProfile.StockName, StringComparison.OrdinalIgnoreCase)
            ? TuningProfile.StockName
            : Files().Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase))
              ?? throw new InvalidOperationException($"Unknown profile '{name}'; `tune list` shows them.");
        lock (_lock)
        {
            if (canonical != TuningProfile.StockName) Load(canonical);   // refuse a broken file before saving it
            _persisted.TuneProfile = canonical;
            _log($"GPU tuning: '{canonical}' selected over IPC.");
            ApplySelected();
        }
        return Status;
    }

    public TuningStatus MarkStable()
    {
        lock (_lock)
        {
            _persisted.TuneUnstable = (null, null);
            _crashes.Clear();
            _log("GPU tuning: stability flag reset over IPC.");
            ApplySelected();
        }
        return Status;
    }

    /// <summary>Under _lock. Stock while waiting or unstable; otherwise the selected profile, stock if it won't load.</summary>
    private void ApplySelected()
    {
        if (_waiting || _persisted.TuneUnstable.Why != null)
        {
            if (_active != TuningProfile.StockName) Apply(TuningProfile.Stock);
            return;
        }
        string name = Selected;
        TuningProfile profile;
        try
        {
            profile = name == TuningProfile.StockName ? TuningProfile.Stock : Load(name);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or FormatException or System.Xml.XmlException)
        {
            _log($"GPU tuning: profile '{name}' unusable, staying at stock: {ex.Message}");
            profile = TuningProfile.Stock;
        }
        Apply(profile);
    }

    private void Trip(string why)
    {
        lock (_lock)
        {
            if (_persisted.TuneUnstable.Why != null) return;
            _persisted.TuneUnstable = (why, DateTime.UtcNow);
            _log($"GPU tuning: stability check tripped ({why}); stock until `tune stable`.");
            Apply(TuningProfile.Stock);
        }
    }

    private Dictionary<string, string> Files()
    {
        string dir = string.IsNullOrWhiteSpace(_config().ProfilesDir) ? ShippedDir : _config().ProfilesDir;
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(dir)) return files;
        foreach (string f in Directory.EnumerateFiles(dir, "*.xml"))
        {
            string name = TuningLogic.NameOf(f);
            if (TuningLogic.IsName(name) && !string.Equals(name, TuningProfile.StockName, StringComparison.OrdinalIgnoreCase)) files.TryAdd(name, f);
        }
        return files;
    }

    private TuningProfile Load(string name)
    {
        if (!Files().TryGetValue(name, out string? path)) throw new InvalidOperationException($"no file for profile '{name}'");
        if (new FileInfo(path).Length > 256 * 1024) throw new InvalidOperationException($"{Path.GetFileName(path)} is too big for a tuning profile");
        return TuningProfile.Parse(name, File.ReadAllText(path));
    }

    /// <summary>Under _lock. Writes the five tuning entries (null = reset to the driver default), clamped to the driver's ranges.</summary>
    private void Apply(TuningProfile p)
    {
        var values = new (int Index, int? Value)[] { (GfxMax, p.GfxMaxMhz), (GfxMin, p.GfxMinMhz), (VramMax, p.VramMaxMhz), (PowerPct, p.PowerPct), (VoltageMax, p.VoltageMaxMv) };
        try
        {
            lock (AdlOd8.Gate)
            {
                int[] current = Table(1 + AdlOd8.TableCount);
                Check(AdlOd8.ADL2_Overdrive8_Current_Setting_Get(_context, _adapter, current), "read");
                int[] set = Table(1 + AdlOd8.TableCount * 3);
                for (int i = 0; i < AdlOd8.TableCount; i++) set[1 + i * 3] = current[1 + i];
                foreach (var (i, v) in values)
                {
                    int value = v is int x ? Math.Clamp(x, _min[i], _max[i]) : current[1 + i];
                    if (v is int y && y != value) _log($"GPU tuning: '{p.Name}' entry {i} = {y} is outside {_min[i]}..{_max[i]}, using {value}.");
                    set[1 + i * 3] = value;
                    set[2 + i * 3] = 1;
                    set[3 + i * 3] = v == null ? 1 : 0;
                }
                Check(AdlOd8.ADL2_Overdrive8_Setting_Set(_context, _adapter, set, Table(1 + AdlOd8.TableCount)), "write");
                Check(AdlOd8.ADL2_Overdrive8_Current_Setting_Get(_context, _adapter, current), "read back");
                _active = p.Name;
                _applied = p;
                _readBack = [.. values.Select(e => current[1 + e.Index])];
                _log($"GPU tuning: '{p.Name}' on: GPU {current[1 + GfxMin]}-{current[1 + GfxMax]} MHz, {current[1 + VoltageMax]} mV, " +
                     $"VRAM {current[1 + VramMax]} MHz, power {current[1 + PowerPct]:+0;-0;0} %.");
            }
        }
        catch (InvalidOperationException ex)
        {
            _log($"GPU tuning: applying '{p.Name}' failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Reads the five entries back; if any differs from what the driver reported right after the last write (sleep,
    /// Adrenalin, a display mode change can put it back to defaults), writes that profile again.
    /// </summary>
    private void CheckDrift()
    {
        lock (_lock)
        {
            if (_waiting || _applied == null || _readBack == null || _context == IntPtr.Zero) return;
            int[] current = Table(1 + AdlOd8.TableCount);
            lock (AdlOd8.Gate)
                if (AdlOd8.ADL2_Overdrive8_Current_Setting_Get(_context, _adapter, current) != 0) return;
            int[] entries = [GfxMax, GfxMin, VramMax, PowerPct, VoltageMax];
            var drifted = entries.Select((e, k) => (e, k)).Where(x => current[1 + x.e] != _readBack[x.k])
                .Select(x => $"{x.e}: {_readBack[x.k]} -> {current[1 + x.e]}").ToList();
            if (drifted.Count == 0) return;
            _log($"GPU tuning: '{_applied.Name}' drifted ({string.Join(", ", drifted)}); writing it again.");
            Apply(_applied);
        }
    }

    private bool Open()
    {
        try
        {
            if (AdlOd8.ADL2_Main_Control_Create(AdlOd8.Malloc, 1, out _context) != 0)
            {
                _log("GPU tuning: ADL init failed; tuning off.");
                return false;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _log($"GPU tuning: atiadlxx.dll unusable; tuning off: {ex.Message}");
            return false;
        }
        AdlOd8.ADL2_Adapter_NumberOfAdapters_Get(_context, out int count);
        for (int adapter = 0; adapter < count; adapter++)
        {
            if (AdlOd8.ADL2_Overdrive_Caps(_context, adapter, out _, out _, out int version) != 0 || version != 8) continue;
            int[] init = Table(2 + AdlOd8.TableCount * 4);
            if (AdlOd8.ADL2_Overdrive8_Init_Setting_Get(_context, adapter, init) != 0) continue;
            for (int i = 0; i < AdlOd8.TableCount; i++)
            {
                _min[i] = init[2 + i * 4 + 1];
                _max[i] = init[2 + i * 4 + 2];
            }
            _adapter = adapter;
            return true;
        }
        AdlOd8.ADL2_Main_Control_Destroy(_context);
        _context = IntPtr.Zero;
        _log("GPU tuning: no adapter with Overdrive8; tuning off.");
        return false;
    }

    /// <summary>A bluescreen newer than the last one acted on trips the guard. The first start only records "now".</summary>
    private void CheckBluescreen()
    {
        DateTime? seen = _persisted.TuneCrashSeen;
        if (seen == null)
        {
            _persisted.TuneCrashSeen = DateTime.UtcNow;
            return;
        }
        try
        {
            var query = new EventLogQuery("System", PathType.LogName,
                "*[System[(EventID=1001 and Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting']) or (EventID=41 and Provider[@Name='Microsoft-Windows-Kernel-Power'])]]")
            { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            for (var rec = reader.ReadEvent(); rec != null; rec = reader.ReadEvent())
            {
                using (rec)
                {
                    if (rec.TimeCreated is not { } created) continue;
                    DateTime t = created.ToUniversalTime();
                    if (t <= seen) break;
                    string? code = rec.Id == 1001 ? rec.Properties.Count > 0 ? rec.Properties[0].Value?.ToString() : null : BugcheckOf41(rec);
                    if (rec.Id == 41 && code == null) continue;   // power loss or hang: not a crash for the guard
                    _persisted.TuneCrashSeen = t;
                    Trip($"bluescreen {code ?? "?"} at {t.ToLocalTime():yyyy-MM-dd HH:mm}");
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            _log($"GPU tuning: can't read the crash log: {ex.Message}");
        }
    }

    private static string? BugcheckOf41(EventRecord rec)
    {
        // Kernel-Power 41 data: BugcheckCode is the first property.
        if (rec.Properties.Count == 0 || rec.Properties[0].Value is not { } v) return null;
        ulong code = Convert.ToUInt64(v, System.Globalization.CultureInfo.InvariantCulture);
        return code == 0 ? null : $"0x{code:x}";
    }

    /// <summary>Display event 4101 ("driver stopped responding and has recovered"). Crashes since boot within the window
    /// count too, so a service restart doesn't forget them.</summary>
    private void WatchDriverCrashes()
    {
        const string xpath = "*[System[Provider[@Name='Display'] and EventID=4101]]";
        try
        {
            var cfg = _config();
            DateTime from = DateTime.UtcNow.AddSeconds(-cfg.CrashWindowS);
            using (var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, xpath) { ReverseDirection = true }))
            {
                for (var rec = reader.ReadEvent(); rec != null; rec = reader.ReadEvent())
                    using (rec)
                    {
                        if (rec.TimeCreated is not { } t || t.ToUniversalTime() < from) break;
                        lock (_lock) _crashes.Add(t.ToUniversalTime());
                    }
            }
            lock (_lock)
                if (_crashes.Count > 0 && TuningLogic.CrashesTrip(_crashes, DateTime.UtcNow, cfg.CrashCount, cfg.CrashWindowS))
                    Trip($"display driver crashed {_crashes.Count} times in {cfg.CrashWindowS / 60} min");

            _watcher = new EventLogWatcher(new EventLogQuery("System", PathType.LogName, xpath));
            _watcher.EventRecordWritten += (_, e) =>
            {
                using (e.EventRecord) OnDriverCrash();
            };
            _watcher.Enabled = true;
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            _log($"GPU tuning: can't watch for driver crashes: {ex.Message}");
        }
    }

    private void OnDriverCrash()
    {
        var cfg = _config();
        lock (_lock)
        {
            _crashes.Add(DateTime.UtcNow);
            if (TuningLogic.CrashesTrip(_crashes, DateTime.UtcNow, cfg.CrashCount, cfg.CrashWindowS))
            {
                Trip($"display driver crashed {_crashes.Count} times in {cfg.CrashWindowS / 60} min");
                return;
            }
            _log($"GPU tuning: display driver crashed ({_crashes.Count} in the last {cfg.CrashWindowS / 60} min); reapplying in 5 s.");
        }
        // The driver comes back at its defaults; once it has settled, put the profile back.
        _reapplyTimer?.Dispose();
        _reapplyTimer = new Timer(_ =>
        {
            lock (_lock)
            {
                _active = "-";
                ApplySelected();
            }
        }, null, 5000, Timeout.Infinite);
    }

    private static int[] Table(int length)
    {
        var t = new int[length];
        t[0] = AdlOd8.TableCount;
        return t;
    }

    private static void Check(int rc, string what)
    {
        if (rc != 0) throw new InvalidOperationException($"Overdrive8 {what} failed ({rc})");
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _startTimer?.Dispose();
        _driftTimer?.Dispose();
        _reapplyTimer?.Dispose();
        lock (_lock)
        {
            if (_context != IntPtr.Zero) AdlOd8.ADL2_Main_Control_Destroy(_context);
            _context = IntPtr.Zero;
        }
    }
}
