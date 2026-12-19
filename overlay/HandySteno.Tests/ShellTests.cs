using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using AppSupport;
using HandySteno.Client;
using HandySteno.Overlay;
using Xunit;

namespace HandySteno.Tests;

public sealed class ShellTests
{
    private static TrayState Tray(Phase phase, bool lost = false, bool recording = false, bool canStart = true, bool closing = false) =>
        TrayState.Describe(phase, lost, recording, canStart, closing);

    [Fact]
    public void MenuOpensPreparationEvenBeforeDevicesAreChosen()
    {
        Assert.Equal(TrayAction.Prepare, Tray(Phase.Idle, canStart: false).MenuRecord);
        Assert.Equal(TrayAction.None, Tray(Phase.Idle, lost: true).MenuRecord);
        Assert.Equal(TrayAction.Stop, Tray(Phase.Live, recording: true).MenuRecord);
        Assert.Equal(TrayAction.Stop, Tray(Phase.Idle, recording: true).MenuRecord);
    }

    [Fact]
    public void TrayOffersWhatThePresentStateAllows()
    {
        Assert.Equal((TrayAction.Start, "Начать запись"), Offer(Tray(Phase.Idle)));
        Assert.Equal((TrayAction.None, "Начать запись"), Offer(Tray(Phase.Idle, canStart: false)));
        Assert.Equal((TrayAction.Stop, "Остановить запись"), Offer(Tray(Phase.Loading, recording: true)));
        Assert.Equal((TrayAction.Stop, "Остановить запись"), Offer(Tray(Phase.Live, recording: true)));
        Assert.Equal((TrayAction.None, "Сохраняем запись…"), Offer(Tray(Phase.Saving)));
        Assert.Equal((TrayAction.None, "Ошибка сохранения"), Offer(Tray(Phase.SaveFailed)));
        Assert.Equal((TrayAction.Prepare, "Новая запись"), Offer(Tray(Phase.Done)));
        Assert.Equal((TrayAction.None, "Сохраняем запись…"), Offer(Tray(Phase.Live, recording: true, closing: true)));

        static (TrayAction, string) Offer(TrayState state) => (state.Action, state.Record);
    }

    [Fact]
    public void RecordingIsNeverHiddenByTheTray()
    {
        foreach (var lost in new[] { false, true })
        {
            var state = Tray(Phase.Live, lost, recording: true);
            Assert.True(state.Recording);
            Assert.Equal("Стенограф: идёт запись", state.Tip);
            Assert.Equal("Остановить запись и выйти", state.Exit);
            Assert.Equal(lost ? TrayAction.None : TrayAction.Stop, state.Action);
        }
        var dead = Tray(Phase.Live, lost: true);
        Assert.False(dead.Recording);
        Assert.Equal("Стенограф: обработка остановилась", dead.Tip);
        Assert.Equal(TrayAction.None, dead.Action);
    }

    [Fact]
    public void FirstFaultIsToldAndRepeatsAreNot()
    {
        var (guard, now) = (new FaultGuard(), DateTime.UnixEpoch);
        Assert.Equal((true, FaultNews.Note), guard.Add(new InvalidOperationException(), now));
        Assert.Equal((false, FaultNews.Nothing), guard.Add(new InvalidOperationException(), now));
        Assert.Equal((true, FaultNews.Nothing), guard.Add(new FormatException(), now.AddSeconds(1)));
        Assert.Equal((true, FaultNews.Note), guard.Add(new ArgumentException(), now.AddMinutes(5)));
    }

    [Fact]
    public void EndlessFaultIsToldSeriouslyOnce()
    {
        var (guard, now) = (new FaultGuard(), DateTime.UnixEpoch);
        var news = Enumerable.Range(0, 5000).Select(i => guard.Add(new InvalidOperationException(), now.AddMilliseconds(i * 20))).ToList();
        Assert.Single(news, item => item.New);
        Assert.Single(news, item => item.News == FaultNews.Note);
        Assert.Single(news, item => item.News == FaultNews.Serious);
    }

    [Fact]
    public void RareFaultsNeverBecomeSerious()
    {
        var (guard, now) = (new FaultGuard(), DateTime.UnixEpoch);
        for (var i = 0; i < 200; i++)
            Assert.NotEqual(FaultNews.Serious, guard.Add(new InvalidOperationException(), now.AddSeconds(i * 10)).News);
    }

    [Fact]
    public void FatalErrorsEndTheProgram()
    {
        Assert.True(FaultGuard.Fatal(new OutOfMemoryException()));
        Assert.True(FaultGuard.Fatal(new AccessViolationException()));
        Assert.True(FaultGuard.Fatal(new TargetInvocationException(new OutOfMemoryException())));
        Assert.True(FaultGuard.Fatal(new AggregateException(new FormatException(), new BadImageFormatException())));
        Assert.False(FaultGuard.Fatal(new InsufficientMemoryException()));
        Assert.False(FaultGuard.Fatal(new NullReferenceException()));
        Assert.False(FaultGuard.Fatal(new TargetInvocationException(new FormatException())));
    }

    [Fact]
    public void TrayRemembersOnlyWhatExplorerHasConfirmed()
    {
        var (answers, sent) = (true, new List<uint>());
        var shell = new TrayShell(message => { sent.Add(message); return answers; });
        var now = DateTime.UnixEpoch;
        Assert.Null(shell.Update((false, "a"), now));
        Assert.Equal([TrayShell.Add, TrayShell.SetVersion], sent);
        answers = false;
        Assert.Equal(TrayShell.Shortest, shell.Update((true, "b"), now));
        sent.Clear();
        Assert.NotNull(shell.Update((true, "b"), now.AddSeconds(1))); // The window is drawn many times a second.
        Assert.Empty(sent);
        answers = true;
        Assert.Null(shell.Update((true, "b"), now.AddSeconds(2)));
        Assert.Equal([TrayShell.Modify], sent);
        Assert.Null(shell.Update((true, "b"), now.AddSeconds(3)));
        Assert.Single(sent);
    }

    [Fact]
    public void TrayIsTriedMoreRarelyButANewStateAtOnce()
    {
        var sent = 0;
        var shell = new TrayShell(_ => { sent++; return false; });
        var now = DateTime.UnixEpoch;
        for (var i = 0; i < 6000; i++) shell.Update((false, "a"), now.AddMilliseconds(i * 100)); // Ten minutes.
        Assert.InRange(sent, 20, 60);
        var before = sent;
        shell.Update((true, "b"), now.AddMinutes(10));
        Assert.True(sent > before);
    }

    [Fact]
    public void TrayIconThatHasGoneIsAddedAgain()
    {
        var (present, versions) = (false, 0);
        var shell = new TrayShell(message => message switch
        {
            TrayShell.Add => !present && (present = true),
            TrayShell.Delete => !(present = false),
            TrayShell.SetVersion => present && ++versions > 0,
            _ => present,
        });
        Assert.Null(shell.Update((false, "a"), DateTime.UnixEpoch));
        present = false;
        Assert.Null(shell.Update((true, "b"), DateTime.UnixEpoch));
        Assert.True(present);
        shell.Forget();
        Assert.Null(shell.Update((true, "b"), DateTime.UnixEpoch));
        Assert.Equal((true, 3), (present, versions));
    }

    [Fact]
    public void SettingsAreReplacedWholeOrNotAtAll()
    {
        var folder = Directory.CreateTempSubdirectory("handy-steno-").FullName;
        try
        {
            var path = Path.Combine(folder, "sub", "overlay.json");
            Assert.Equal((new Preferences(), SettingsLoss.None), Preferences.Load(path));
            var options = new Preferences { Palette = "sea", Left = 5, HideFromCapture = true };
            Assert.True(options.Save(path));
            Assert.Equal((options, SettingsLoss.None), Preferences.Load(path));
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False((options with { Left = 6 }).Save(path));
                Assert.Equal(SettingsLoss.Locked, Preferences.Load(path).Loss);
            }
            Assert.Equal(options, Preferences.Load(path).Options);
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
            File.WriteAllText(path, "{\"Left\":");
            Assert.Equal(SettingsLoss.Broken, Preferences.Load(path).Loss);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void SettingsReadLateKeepWhatWasNotTouched()
    {
        var stored = new Preferences { Palette = "sea", Left = 5, HideFromCapture = true, Minutes = "gemini" };
        Assert.Equal(stored with { Left = 70 }, new Preferences { Left = 70 }.Over(stored));
    }

    [Theory]
    [InlineData("\"ok\":true")]
    [InlineData("\"ok\":false")]
    [InlineData("\"changed\":true")]
    public async Task BrokenReplyEndsTheCommand(string rest)
    {
        var channel = new Mute();
        var client = new CallClient(channel);
        var reading = client.RunAsync();
        var command = client.StartAsync("1", null);
        channel.Lines.Writer.TryWrite($$"""{"type":"reply","id":1,{{rest}}}""");
        await Assert.ThrowsAsync<CoreException>(() => command.WaitAsync(TimeSpan.FromSeconds(10)));
        channel.Lines.Writer.Complete();
        await reading;
        Assert.True(client.CoreLost);
        Assert.NotNull(client.Broken);
    }

    [Fact]
    public async Task FailedSaveStaysBusyAndCanBeRetried()
    {
        var channel = new Mute();
        var client = new CallClient(channel);
        var reading = client.RunAsync();
        var retry = client.RetrySaveAsync();
        channel.Lines.Writer.TryWrite("""{"type":"session","session":{"phase":"save_failed"}}""");
        channel.Lines.Writer.TryWrite("""{"type":"reply","id":1,"ok":true,"changed":true}""");
        Assert.True(await retry.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(Phase.SaveFailed, client.Phase);
        Assert.True(client.Busy);
        Assert.Equal("retry_save", JsonDocument.Parse(channel.Sent!).RootElement.GetProperty("command").GetString());
        channel.Lines.Writer.Complete();
        await reading;
    }

    private sealed class Mute : ICoreChannel
    {
        public Channel<string> Lines { get; } = Channel.CreateUnbounded<string>();
        public string? Sent { get; private set; }
        public IAsyncEnumerable<string> ReadAsync() => Lines.Reader.ReadAllAsync();
        public Task SendAsync(string line) { Sent = line; return Task.CompletedTask; }
        public Task<EventError?> FailureAsync() => Task.FromResult<EventError?>(null);
        public ValueTask DisposeAsync() => default;
    }

    /// <summary>The command line of Windows stands for the core: it reads lines and exits at the end of them.</summary>
    [Fact]
    public async Task ClosingWaitsForACommandBeingSentAndForTheCore()
    {
        var folder = Directory.CreateTempSubdirectory("handy-steno-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "settings.json"),
                JsonSerializer.Serialize(new { python = Path.Combine(Environment.SystemDirectory, "cmd.exe") }));
            var channel = ProcessChannel.Start(folder);
            var reading = Task.Run(async () => { await foreach (var _ in channel.ReadAsync()) { } });
            await channel.SendAsync("ping -n 3 127.0.0.1 >nul");
            // More than the pipe holds, so this is still being written while the first command works.
            var sending = channel.SendAsync(string.Concat(Enumerable.Repeat("rem " + new string('x', 100) + "\n", 1000)) + "echo saved>saved.txt");
            Assert.False(sending.IsCompleted);
            await channel.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60));
            await sending;
            await reading;
            Assert.True(File.Exists(Path.Combine(folder, "saved.txt")));
            await Assert.ThrowsAsync<IOException>(() => channel.SendAsync("echo late"));
            await channel.DisposeAsync();
        }
        finally { Directory.Delete(folder, true); }
    }
}
