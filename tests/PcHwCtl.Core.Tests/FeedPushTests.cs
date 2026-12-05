using System.Text;
using PcHwCtl.Core;
using PcHwCtl.Core.Ipc;
using PcHwCtl.Core.Rgb;
using PcHwCtl.Core.Sensors;
using Xunit;

namespace PcHwCtl.Core.Tests;

public class FeedPushTests
{
    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    private static SensorSnapshot Snap(long seq) => new(seq, 1000 + seq, [new("cpu_temp", 40.5)]);

    [Fact]
    public void Test01_TrimAtCharacterBoundary()
    {
        Assert.Equal("abc", FeedPush.TrimUtf8("abc", 95));
        Assert.Equal("ab", FeedPush.TrimUtf8("abc", 2));
        Assert.Equal("a", FeedPush.TrimUtf8("aệ", 3));        // ệ is 3 bytes: 1 + 3 > 3
        Assert.Equal("a", FeedPush.TrimUtf8("a😀", 4));       // 4-byte emoji, never half of it
        Assert.Equal("a😀", FeedPush.TrimUtf8("a😀", 5));

        string title = FeedPush.TrimUtf8(new string('ệ', 100), FeedPush.MaxTitleBytes);
        Assert.Equal(31, title.Length);                         // 93 bytes
        Assert.True(Encoding.UTF8.GetByteCount(FeedPush.TrimUtf8(new string('x', 600), FeedPush.MaxContentBytes)) == 479);
    }

    [Fact]
    public void Test02_RequestAndParse()
    {
        string req = FeedPush.Request("Tiêu đề", "line 1\nline 2 with  spaces")!;
        string[] t = req.Split(' ');
        Assert.Equal(3, t.Length);
        Assert.Equal("push", t[0]);
        Assert.Equal(("Tiêu đề", "line 1\nline 2 with  spaces", 0), FeedPush.Parse(t[1..], out string? err)!.Value);
        Assert.Null(err);

        // priority: optional third field, -2..2, left off for 0
        string emerg = FeedPush.Request("T", "C", 2)!;
        Assert.EndsWith(" 2", emerg);
        Assert.Equal(("T", "C", 2), FeedPush.Parse(emerg.Split(' ')[1..], out err)!.Value);
        Assert.Equal(("T", "C", -1), FeedPush.Parse([B64("T"), B64("C"), "-1"], out _)!.Value);
        Assert.Null(FeedPush.Request("T", "C", 3));
        Assert.Null(FeedPush.Parse([B64("T"), B64("C"), "3"], out _));
        Assert.Null(FeedPush.Parse([B64("T"), B64("C"), "x"], out _));
        Assert.Equal("!push " + B64("T") + " " + B64("C") + " 2", FeedPush.EventLine("T", "C", 2));
        Assert.Equal("!push " + B64("T") + " " + B64("C"), FeedPush.EventLine("T", "C", 0));

        Assert.Null(FeedPush.Request("", "x"));
        Assert.Null(FeedPush.Request("t", "   "));

        var big = FeedPush.Parse([B64(new string('t', 200)), B64(new string('c', 900))], out _)!.Value;
        Assert.Equal(95, big.Title.Length);
        Assert.Equal(479, big.Content.Length);

        Assert.Null(FeedPush.Parse(["only-one"], out err));
        Assert.Contains("Usage", err);
        Assert.Null(FeedPush.Parse(["!!!", B64("c")], out err));
        Assert.Contains("Usage", err);
        Assert.Null(FeedPush.Parse([Convert.ToBase64String([0xC3, 0x28]), B64("c")], out _));   // not UTF-8
        Assert.Null(FeedPush.Parse([B64(" "), B64("c")], out err));
        Assert.Contains("empty", err);

        Assert.Equal("!push " + B64("T") + " " + B64("C ệ"), FeedPush.EventLine("T", "C ệ"));
    }

    [Fact]
    public async Task Test03_EventBetweenBlocks()
    {
        var hub = new SensorFeedHub();
        using var sub = hub.Subscribe();
        var written = new StringBuilder();

        hub.Publish(Snap(1));
        written.Append(await sub.NextAsync(CancellationToken.None));
        Assert.Equal(1, hub.Broadcast(FeedPush.EventLine("T", "C")));
        written.Append(await sub.NextAsync(CancellationToken.None));

        // A waiting subscriber wakes for an event alone.
        var pending = sub.NextAsync(CancellationToken.None);
        hub.Broadcast(FeedPush.EventLine("T2", "C2"));
        written.Append(await pending.WaitAsync(TimeSpan.FromSeconds(5)));

        // Event and snapshot together: the event goes first, the block stays whole.
        hub.Broadcast(FeedPush.EventLine("T3", "C3"));
        hub.Publish(Snap(2));
        written.Append(await sub.NextAsync(CancellationToken.None));

        string expected = Snap(1).ToText()
            + FeedPush.EventLine("T", "C") + "\n"
            + FeedPush.EventLine("T2", "C2") + "\n"
            + FeedPush.EventLine("T3", "C3") + "\n"
            + Snap(2).ToText();
        Assert.Equal(expected, written.ToString());

        // Every "!push" line starts right after a block's empty line (or another event line).
        string[] lines = written.ToString().Split('\n');
        for (int i = 1; i < lines.Length; i++)
        {
            if (lines[i].StartsWith('!')) Assert.True(lines[i - 1].Length == 0 || lines[i - 1].StartsWith('!'));
        }

        sub.Dispose();
        Assert.Equal(0, hub.Broadcast("!push a b"));
    }

    [Fact]
    public void Test04_Ipc()
    {
        var hub = new SensorFeedHub();
        var proc = new CommandProcessor(new IpcFakeFanControl(), new IpcFakeRgbControl(), () => new IpcConfig(), new IpcFakeClock(),
            null, null, null, hub);
        string req = FeedPush.Request("T", "C")!;
        Assert.Contains("ESP32 helper not connected", proc.Execute(req));

        using var a = hub.Subscribe();
        using var b = hub.Subscribe();
        Assert.Contains("\"subscribers\":2", proc.Execute(req));
        Assert.Contains("Usage: push", proc.Execute("push"));

        var off = new CommandProcessor(new IpcFakeFanControl(), new IpcFakeRgbControl(), () => new IpcConfig(), new IpcFakeClock());
        Assert.Contains("Sensor feed is off", off.Execute(req));
    }
}
