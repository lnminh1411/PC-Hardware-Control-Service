using Microsoft.Win32;
using PcHwCtl.Core;

namespace PcHwCtl.Service.Sensors;

/// <summary>
/// Fan controls missing at startup: a Windows feature upgrade starts the service before it installs the GPU driver.
/// The service runs without them, and this watches the display adapter driver keys every <c>everyS</c> s. When they
/// change (a driver installed, updated or removed) it calls <c>ready</c>, which restarts the service so fans,
/// Overdrive8 and GPU tuning start against the new driver. A second LibreHardwareMonitor instance is no probe: closing
/// it tears down GPU library state the service's own instance shares (sensor updates then fail).
/// </summary>
public sealed class MissingControlWatch : IDisposable
{
    // GUID_DEVCLASS_DISPLAY: one numbered subkey per display adapter driver instance.
    private const string DisplayClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    private readonly string _controls;
    private readonly string _baseline;
    private readonly Action<string> _log;
    private readonly Action _ready;
    private readonly Timer _timer;
    private int _fired;

    public MissingControlWatch(IReadOnlyCollection<FanConfig> missing, Action<string> log, Action ready, int everyS = 60)
    {
        _controls = string.Join(", ", missing.Select(f => f.Control));
        _log = log;
        _ready = ready;
        _baseline = DisplayDrivers();
        var every = TimeSpan.FromSeconds(everyS);
        _timer = new Timer(_ => Check(), null, every, every);
    }

    /// <summary>"device=version@date" per display adapter instance, sorted: what a driver install changes.</summary>
    public static string DisplayDrivers()
    {
        using var root = Registry.LocalMachine.OpenSubKey(DisplayClassKey);
        if (root == null) return "";
        var entries = new List<string>();
        foreach (string name in root.GetSubKeyNames())
        {
            if (name.Length != 4 || !name.All(char.IsAsciiDigit)) continue;
            try
            {
                using var key = root.OpenSubKey(name);
                if (key == null) continue;
                entries.Add($"{name}:{key.GetValue("MatchingDeviceId")}={key.GetValue("DriverVersion")}@{key.GetValue("DriverDate")}");
            }
            catch (System.Security.SecurityException)
            {
                // A key mid-install can deny reads; the next check sees it.
            }
        }

        entries.Sort(StringComparer.OrdinalIgnoreCase);
        return string.Join(";", entries);
    }

    private void Check()
    {
        try
        {
            string now = DisplayDrivers();
            if (now == _baseline || Interlocked.Exchange(ref _fired, 1) == 1) return;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            _log($"Display drivers changed while fan control(s) {_controls} were missing; restarting the service to pick them up.");
            _ready();
        }
        catch (Exception ex)
        {
            _log($"Display driver check failed: {ex.Message}");
        }
    }

    public void Dispose() => _timer.Dispose();
}
