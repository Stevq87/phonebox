using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

public class SlackMonitorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phonebox-slack-" + Guid.NewGuid().ToString("N"));
    public SlackMonitorTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private ConfigStore Config(object cfg)
    {
        var path = Path.Combine(_dir, $"config-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(cfg));
        return new ConfigStore(path, new MemorySecretStore());
    }

    [Fact]
    public void ParseMentionsTakesChannelTextAndTimestamp()
    {
        using var doc = JsonDocument.Parse("""
        { "ok": true, "messages": { "matches": [
          { "iid": "1", "ts": "1700000000.123", "text": "hello\nthere", "username": "sam",
            "permalink": "https://example.invalid/p1", "channel": { "name": "eng" } },
          { "iid": "", "text": "skip empty id" }
        ] } }
        """);
        var one = Assert.Single(SlackMonitor.ParseMentions(doc.RootElement));
        Assert.Equal("1", one.Id);
        Assert.Equal("eng", one.Channel);
        Assert.Equal("sam", one.User);
        Assert.Equal("hello there", one.Text);
        Assert.Equal(1700000000_000, one.Ts);
    }

    [Fact]
    public void ParseTodosSkipsCompletedReminders()
    {
        using var doc = JsonDocument.Parse("""
        { "ok": true, "reminders": [
          { "id": "Rm1", "text": "open", "time": 1700000000, "complete_ts": 0 },
          { "id": "Rm2", "text": "done", "complete_ts": 1700000100 }
        ] }
        """);
        var one = Assert.Single(SlackMonitor.ParseTodos(doc.RootElement));
        Assert.Equal("Rm1", one.Id);
        Assert.Equal("open", one.Text);
        Assert.Equal(1700000000_000, one.DueAt);
        Assert.False(one.Complete);
    }

    [Theory]
    [InlineData("Rm1", true)]
    [InlineData("a_b-9", true)]
    [InlineData("../etc", false)]
    [InlineData("x", false)]
    [InlineData("", false)]
    public void ReminderIdsMustBeSimple(string id, bool ok) => Assert.Equal(ok, SlackMonitor.IsSafeId(id));

    [Fact]
    public async Task ATokenWithoutAWidgetDoesNotCallSlack()
    {
        var handler = new CountingHandler();
        var cfg = Config(new { slack = new { token = "xoxp-test" } });
        using var http = new HttpClient(handler);
        var mon = new SlackMonitor(cfg, NullLogger<SlackMonitor>.Instance, http);
        var snap = await mon.RefreshAsync(CancellationToken.None);
        Assert.True(snap.Configured);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task NoTokenMeansNotConfiguredAndNoCall()
    {
        var handler = new CountingHandler();
        var cfg = Config(new { });
        using var http = new HttpClient(handler);
        var mon = new SlackMonitor(cfg, NullLogger<SlackMonitor>.Instance, http);
        var snap = await mon.RefreshAsync(CancellationToken.None);
        Assert.False(snap.Configured);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task AWidgetOnAnEnabledPageCallsSlack()
    {
        var handler = new CountingHandler();
        var cfg = Config(new
        {
            slack = new { token = "xoxp-test" },
            pages = new[]
            {
                new { id = "inbox", title = "Inbox", enabled = true, widgets = new[] { new { type = "slack-mentions", x = 0, y = 0, w = 6, h = 6 } } },
            },
        });
        using var http = new HttpClient(handler);
        var mon = new SlackMonitor(cfg, NullLogger<SlackMonitor>.Instance, http);
        await mon.RefreshAsync(CancellationToken.None);
        Assert.True(handler.Calls > 0);
    }

    sealed class CountingHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json"),
            });
        }
    }
}
