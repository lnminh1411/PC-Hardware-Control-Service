using System.Globalization;
using System.Text;

namespace PcHwCtl.Core.Sensors;

/// <summary>
/// The sensor feed for ESP32-Helper: PcHwCtl is the only LibreHardwareMonitor reader on the PC and publishes the
/// hardware keys the board shows (same names as the helper's stats.ini). Refreshing follows the helper's split
/// loop: every IntervalMs only the hardware something reads, in parallel; hardware matched by Every refreshes in
/// the background at most that often (the CPU update costs ~320 ms); a full update and sensor lookup runs at start,
/// on hardware change, and every ResolveS while some key or fan source still matches nothing.
/// </summary>
public sealed class FeedConfig
{
    public bool Enabled { get; set; } = true;
    public int IntervalMs { get; set; } = 500;
    public int ResolveS { get; set; } = 30;

    /// <summary>How often `powercfg /requests` is read for the disp_req / sys_req / exec_req keys.</summary>
    public int RequestsPollS { get; set; } = 5;

    /// <summary>Hardware type or name pattern -> minimum ms between its updates, refreshed in the background.</summary>
    public Dictionary<string, int> Every { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Cpu"] = 1000,
        ["Memory"] = 1000
    };

    /// <summary>Key -> "hardware | sensor type | sensor name [| first|avg|sum|max|min]", as in the helper's stats.ini; hardware and sensor name take comma-separated patterns.</summary>
    public Dictionary<string, string> Keys { get; set; } = new()
    {
        ["cpu_temp"] = "Cpu | Temperature | Core Average",
        ["cpu_power"] = "Cpu | Power | CPU Package",
        ["cpu_fan"] = "ITE* | Fan | Fan #1",
        ["sys_fan"] = "ITE* | Fan | Fan #3",
        ["vrm_temp"] = "ITE* | Temperature | Temperature #5",
        ["ram_temp"] = "Memory | Temperature | DIMM #* | max",
        ["gpu1_temp"] = "GpuAmd | Temperature | GPU Core",
        ["gpu1_fan"] = "GpuAmd | Fan | GPU Fan",
        ["gpu1_clock"] = "GpuAmd | Clock | GPU Core",
        ["gpu1_load"] = "GpuAmd | Load | GPU Core",
        ["gpu1_vram"] = "GpuAmd | SmallData | GPU Memory Used",
        ["gpu1_vramt"] = "GpuAmd | SmallData | GPU Memory Total",
        ["gpu1_power"] = "GpuAmd | Power | GPU Package",
        ["gpu2_temp"] = "GpuNvidia | Temperature | GPU Core",
        ["gpu2_fan"] = "GpuNvidia | Fan | GPU Fan",
        ["gpu2_clock"] = "GpuNvidia | Clock | GPU Core",
        // The higher of two sources, since each misses some compute. "GPU Core" (NVML) misses bursts (2 % at 45 W,
        // 2026-12-24). The D3D engines (Task Manager) count a long CUDA kernel only when it ends: 0 % for 10 s, then
        // one huge sample (2026-12-26).
        ["gpu2_load"] = "GpuNvidia | Load | GPU Core, D3D* | max",
        ["gpu2_vram"] = "GpuNvidia | SmallData | GPU Memory Used",
        ["gpu2_vramt"] = "GpuNvidia | SmallData | GPU Memory Total",
        ["gpu2_power"] = "GpuNvidia | Power | GPU Package",
        ["igpu_load"] = "GpuIntel | Load | D3D* | max"
    };
}

/// <summary>One key's sensor selector. Hardware patterns match a hardware's type or name, or an ancestor's.</summary>
public sealed record SensorRule(string Key, IReadOnlyList<string> Hardware, string SensorType, IReadOnlyList<string> SensorNames, string Reduce)
{
    private static readonly string[] Reducers = ["first", "avg", "sum", "max", "min"];

    /// <exception cref="FormatException">Not "hardware | type | name [| reduce]".</exception>
    public static SensorRule Parse(string key, string spec)
    {
        string[] p = spec.Split('|', StringSplitOptions.TrimEntries);
        if (p.Length is < 3 or > 4 || p[0].Length == 0 || p[1].Length == 0 || p[2].Length == 0)
        {
            throw new FormatException($"Sensor key '{key}': '{spec}' is not \"hardware | sensor type | sensor name [| reduce]\".");
        }
        string reduce = p.Length == 4 ? p[3].ToLowerInvariant() : "first";
        if (!Reducers.Contains(reduce))
        {
            throw new FormatException($"Sensor key '{key}': reduce '{p[3]}' is not first, avg, sum, max or min.");
        }
        var hardware = p[0].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var names = p[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new SensorRule(key, hardware, p[1], names, reduce);
    }

    /// <param name="hardwareChain">The sensor's hardware (type, name), then its parent, and so on.</param>
    public bool Matches(IReadOnlyList<(string Type, string Name)> hardwareChain, string sensorType, string sensorName) =>
        Wildcard.Match(SensorType, sensorType)
        && SensorNames.Any(n => Wildcard.Match(n, sensorName))
        && hardwareChain.Any(h => Hardware.Any(p => Wildcard.Match(p, h.Type) || Wildcard.Match(p, h.Name)));

    /// <summary>Values of the matched sensors that have one -> the key's value; null when none has.</summary>
    public double? Apply(IEnumerable<double> values)
    {
        var v = values.Where(x => !double.IsNaN(x)).ToList();
        if (v.Count == 0) return null;
        double value = Reduce switch
        {
            "avg" => v.Average(),
            "sum" => v.Sum(),
            "max" => v.Max(),
            "min" => v.Min(),
            _ => v[0]
        };
        // A D3D engine's busy time is added when a packet ends, so one sample can hold more than its interval (131 % seen).
        return SensorType.Equals("Load", StringComparison.OrdinalIgnoreCase) ? Math.Clamp(value, 0, 100) : value;
    }
}

public static class Wildcard
{
    /// <summary>Case-insensitive, '*' = any run of characters.</summary>
    public static bool Match(string pattern, string text)
    {
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] != '*' && char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t]))
            {
                p++;
                t++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = t;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++mark;
            }
            else
            {
                return false;
            }
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}

/// <param name="Values">Every configured key in order; null = missing (no sensor or no reading).</param>
/// <param name="Texts">Text keys (proc_top_by, disp_req_by, ...); "" = none.</param>
public sealed record SensorSnapshot(long Seq, long UnixMs, IReadOnlyList<KeyValuePair<string, double?>> Values,
    IReadOnlyList<KeyValuePair<string, string>>? Texts = null)
{
    public static string Format(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>"seq=", "ts=" (Unix ms), one "key=value" line per key ("key=" when missing), the text keys, then an empty line.</summary>
    public string ToText()
    {
        var sb = new StringBuilder(64 + Values.Count * 20);
        sb.Append("seq=").Append(Seq.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("ts=").Append(UnixMs.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var (key, value) in Values)
        {
            sb.Append(key).Append('=');
            if (value is double v) sb.Append(Format(v));
            sb.Append('\n');
        }
        foreach (var (key, text) in Texts ?? [])
        {
            sb.Append(key).Append('=').Append(text.Replace('\n', ' ').Replace('\r', ' ')).Append('\n');
        }
        sb.Append('\n');
        return sb.ToString();
    }
}

/// <summary>Latest snapshot plus a wait for the next one, for any number of pipe subscribers.</summary>
public sealed class SensorFeedHub
{
    private readonly object _gate = new();
    private SensorSnapshot? _latest;
    private TaskCompletionSource<SensorSnapshot> _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SensorSnapshot? Latest
    {
        get
        {
            lock (_gate) return _latest;
        }
    }

    public void Publish(SensorSnapshot snapshot)
    {
        TaskCompletionSource<SensorSnapshot> waiting;
        lock (_gate)
        {
            _latest = snapshot;
            waiting = _next;
            _next = new TaskCompletionSource<SensorSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        waiting.TrySetResult(snapshot);
    }

    /// <summary>The latest snapshot newer than afterSeq, waiting for one if needed.</summary>
    public async Task<SensorSnapshot> NextAsync(long afterSeq, CancellationToken ct)
    {
        while (true)
        {
            Task<SensorSnapshot> wait;
            lock (_gate)
            {
                if (_latest != null && _latest.Seq > afterSeq) return _latest;
                wait = _next.Task;
            }
            await wait.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private readonly List<Subscriber> _subscribers = [];

    /// <summary>A `subscribe sensors` client; dispose it when the client goes.</summary>
    public Subscriber Subscribe()
    {
        var s = new Subscriber(this);
        lock (_gate) _subscribers.Add(s);
        return s;
    }

    /// <summary>
    /// Queues one event line ("!push ...", no '\n') for every current subscriber; each writes it between two blocks,
    /// never inside one. Returns how many subscribers got it.
    /// </summary>
    public int Broadcast(string line)
    {
        if (line.Contains('\n') || line.Contains('\r')) throw new ArgumentException("An event is one line.", nameof(line));
        lock (_gate)
        {
            foreach (var s in _subscribers) s.Enqueue(line);
            return _subscribers.Count;
        }
    }

    /// <summary>One subscriber's stream: whole blocks and whole event lines, so one writer never interleaves them.</summary>
    public sealed class Subscriber : IDisposable
    {
        private readonly SensorFeedHub _hub;
        private readonly Queue<string> _events = new();
        private TaskCompletionSource _eventSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _seq;

        internal Subscriber(SensorFeedHub hub) => _hub = hub;

        /// <summary>Called under the hub's gate.</summary>
        internal void Enqueue(string line)
        {
            _events.Enqueue(line);
            _eventSignal.TrySetResult();
        }

        /// <summary>The next text to write: queued event lines, then the latest snapshot block if newer; waits for either.</summary>
        public async Task<string> NextAsync(CancellationToken ct)
        {
            while (true)
            {
                Task snapWait, eventWait;
                lock (_hub._gate)
                {
                    var sb = new StringBuilder();
                    while (_events.TryDequeue(out string? line)) sb.Append(line).Append('\n');
                    if (_hub._latest is { } latest && latest.Seq > _seq)
                    {
                        _seq = latest.Seq;
                        sb.Append(latest.ToText());
                    }
                    if (sb.Length > 0) return sb.ToString();
                    if (_eventSignal.Task.IsCompleted) _eventSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    snapWait = _hub._next.Task;
                    eventWait = _eventSignal.Task;
                }
                await Task.WhenAny(snapWait, eventWait).WaitAsync(ct).ConfigureAwait(false);
            }
        }

        public void Dispose()
        {
            lock (_hub._gate) _hub._subscribers.Remove(this);
        }
    }
}

/// <summary>
/// `push` (`pchwctl push "title" "content"`): a notification relayed to ESP32-Helper as a "!push &lt;b64 title&gt;
/// &lt;b64 content&gt;" line in the sensor feed; the helper hands it to the board, which sends it to Pushover. No
/// delivery confirmation comes back.
/// </summary>
public static class FeedPush
{
    /// <summary>The board's limits, in UTF-8 bytes.</summary>
    public const int MaxTitleBytes = 95;
    public const int MaxContentBytes = 479;

    /// <summary>Pushover priorities: -2 lowest .. 2 emergency (repeats until acknowledged; retry/expire set by the board).</summary>
    public const int MinPriority = -2, MaxPriority = 2;

    /// <summary>" p" after the two base64 fields, or nothing for the default 0 (older helpers see the same line).</summary>
    private static string PrioritySuffix(int priority) => priority == 0 ? "" : " " + priority.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The first maxBytes of UTF-8 at a character boundary (a bad surrogate becomes U+FFFD).</summary>
    public static string TrimUtf8(string text, int maxBytes)
    {
        int bytes = 0;
        var sb = new StringBuilder();
        foreach (Rune r in text.EnumerateRunes())
        {
            if (bytes + r.Utf8SequenceLength > maxBytes) break;
            bytes += r.Utf8SequenceLength;
            sb.Append(r.ToString());
        }
        return sb.ToString();
    }

    /// <summary>"push &lt;b64&gt; &lt;b64&gt; [priority]", both trimmed; null when either is empty or blank or the priority is out of range.</summary>
    public static string? Request(string title, string content, int priority = 0)
    {
        title = TrimUtf8(title, MaxTitleBytes);
        content = TrimUtf8(content, MaxContentBytes);
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(content)) return null;
        if (priority < MinPriority || priority > MaxPriority) return null;
        return "push " + B64(title) + " " + B64(content) + PrioritySuffix(priority);
    }

    /// <summary>The tokens after "push" -> (title, content, priority) trimmed, or why not.</summary>
    public static (string Title, string Content, int Priority)? Parse(IReadOnlyList<string> args, out string? error)
    {
        error = "Usage: push <base64 title> <base64 content> [priority -2..2] (UTF-8; pchwctl push [-p N] \"title\" \"content\" builds it)";
        if (args.Count is < 2 or > 3) return null;
        int priority = 0;
        if (args.Count == 3 && (!int.TryParse(args[2], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out priority)
            || priority < MinPriority || priority > MaxPriority)) return null;
        string? title = Decode(args[0]), content = Decode(args[1]);
        if (title == null || content == null) return null;
        title = TrimUtf8(title, MaxTitleBytes);
        content = TrimUtf8(content, MaxContentBytes);
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(content))
        {
            error = "Title and content must not be empty.";
            return null;
        }
        error = null;
        return (title, content, priority);
    }

    /// <summary>The feed's event line: "!push &lt;b64 title&gt; &lt;b64 content&gt; [priority]" (standard base64, padded; no priority = 0).</summary>
    public static string EventLine(string title, string content, int priority = 0) => "!push " + B64(title) + " " + B64(content) + PrioritySuffix(priority);

    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    private static string? Decode(string b64)
    {
        try
        {
            return StrictUtf8.GetString(Convert.FromBase64String(b64));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return null;
        }
    }
}
