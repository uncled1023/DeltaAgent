using System.Drawing;
using System.Net;
using System.Text;
using Keys = System.Windows.Forms.Keys;
using Delta.Desktop;
using Xunit;

public class AddressTests
{
    [Theory]
    [InlineData("delta.example.com", "https://delta.example.com")]
    [InlineData(" https://Delta.Example.com/panel.html ", "https://delta.example.com")]
    [InlineData("http://192.168.1.20:8094/", "http://192.168.1.20:8094")]
    [InlineData("http://localhost:5000", "http://localhost:5000")]
    [InlineData("http://server:8094", "http://server:8094")]
    public void What_is_typed_becomes_an_address(string typed, string address) => Assert.Equal(address, DeltaAddress.Parse(typed, out _));

    [Theory]
    [InlineData("http://delta.example.com")]  // the token would cross the internet in the open
    [InlineData("http://172.32.0.1")]
    [InlineData("ftp://delta.example.com")]
    [InlineData("https://me:secret@delta.example.com")]
    [InlineData("")]
    public void What_is_no_address_says_why(string typed)
    {
        Assert.Null(DeltaAddress.Parse(typed, out var problem));
        Assert.NotNull(problem);
    }

    [Theory]
    [InlineData("https://delta.example.com/api/me", true)]
    [InlineData("https://DELTA.example.com:443/api/ask/stream", true)]
    [InlineData("https://delta.example.com/panel.html", false)]
    [InlineData("https://delta.example.com/apix", false)]
    [InlineData("http://delta.example.com/api/me", false)]
    [InlineData("https://delta.example.com:8443/api/me", false)]
    [InlineData("https://delta.example.com.evil.net/api/me", false)]
    [InlineData("https://delta.example.com@evil.net/api/me", false)]
    [InlineData("https://evil.net/https://delta.example.com/api/me", false)]
    public void Only_deltas_own_api_gets_the_token(string url, bool may) => Assert.Equal(may, DeltaAddress.MayHaveToken(url, "https://delta.example.com"));
}

public class PlacementTests
{
    private static readonly Rectangle Work = new(0, 0, 1920, 1040);

    [Fact]
    public void Starts_in_the_bottom_right_corner() => Assert.Equal(new Rectangle(1776, 896, 132, 132), Placement.Corner(null, 132, Work, 12));

    [Fact]
    public void Dragged_half_off_the_screen_it_comes_back_whole() => Assert.Equal(new Rectangle(1788, 0, 132, 132), Placement.Corner(new Point(1915, 3), 132, Work, 12));

    [Theory]
    [InlineData(1776, 896)]  // bottom right
    [InlineData(0, 896)]
    [InlineData(0, 0)]
    [InlineData(1788, 0)]
    [InlineData(900, 450)]   // the middle: no room above or below
    public void The_panel_is_on_the_screen_and_not_over_delta(int x, int y)
    {
        var delta = new Rectangle(x, y, 132, 132);
        var panel = Placement.Beside(delta, new Size(420, 620), Work, 4);
        Assert.True(Work.Contains(panel));
        Assert.False(panel.IntersectsWith(delta));
    }

    [Fact]
    public void On_a_screen_smaller_than_the_panel_it_still_fits() =>
        Assert.True(new Rectangle(-800, 0, 800, 560).Contains(Placement.Beside(new Rectangle(-140, 420, 132, 132), new Size(420, 620), new Rectangle(-800, 0, 800, 560), 4)));
}

public class ShortcutTests
{
    [Fact]
    public void Reads_what_the_settings_page_writes()
    {
        Assert.Equal(new Shortcut(Keys.Space, true, true, false, false), Shortcut.Parse("Ctrl+Alt+Space"));
        Assert.Equal(new Shortcut(Keys.D, false, false, true, true), Shortcut.Parse("Shift+Win+D"));
        Assert.Equal(new Shortcut(Keys.D5, true, false, false, false), Shortcut.Parse("Ctrl+5"));
        Assert.Equal(new Shortcut(Keys.F9, false, false, false, false), Shortcut.Parse("F9"));
    }

    [Theory]
    [InlineData("Shift+D")]  // that's typing
    [InlineData("D")]
    [InlineData("Ctrl+Alt")]
    [InlineData("Ctrl+D+E")]
    [InlineData("")]
    public void Refuses_what_would_get_in_the_way(string text) => Assert.Null(Shortcut.Parse(text));
}

public sealed class LinkTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("delta-desktop-").FullName;
    private readonly Answers _answers = new();
    private readonly SettingsStore _settings;
    private readonly DeltaLink _link;

    public LinkTests()
    {
        _settings = new SettingsStore(_folder);
        _link = new DeltaLink(_settings, _answers);
    }

    [Fact]
    public async Task Pairing_keeps_the_token_encrypted_and_survives_a_restart()
    {
        _answers.Next = _ => Json(HttpStatusCode.OK, """{"device":{"id":7,"name":"DESK"},"token":"a-secret-token"}""");
        Assert.Null(await _link.PairAsync("delta.example.com", "123 456", "DESK"));
        Assert.Equal(LinkState.Online, _link.State);
        Assert.Contains("\"pc\"", _answers.LastBody);
        Assert.DoesNotContain("a-secret-token", File.ReadAllText(Path.Combine(_folder, "settings.json")));
        var again = new SettingsStore(_folder);
        Assert.Equal("a-secret-token", again.Token);
        Assert.Equal("https://delta.example.com", again.Current.Address);
    }

    [Fact]
    public async Task A_wrong_code_gives_deltas_own_reason()
    {
        _answers.Next = _ => Json(HttpStatusCode.BadRequest, """{"error":"That code has run out."}""");
        Assert.Equal("That code has run out.", await _link.PairAsync("delta.example.com", "123456", "DESK"));
        Assert.Null(_settings.Token);
    }

    [Fact]
    public async Task Something_else_at_that_address_is_not_delta()
    {
        _answers.Next = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>") };
        Assert.Contains("isn't Delta", await _link.PairAsync("example.com", "123456", "DESK"));
    }

    [Fact]
    public async Task One_miss_is_a_hiccup_and_two_is_offline()
    {
        Paired();
        _answers.Next = _ => throw new HttpRequestException();
        await _link.CheckAsync(default);
        Assert.NotEqual(LinkState.Offline, _link.State);
        await _link.CheckAsync(default);
        Assert.Equal(LinkState.Offline, _link.State);
        _answers.Next = _ => Json(HttpStatusCode.OK, "{}");
        await _link.CheckAsync(default);
        Assert.Equal(LinkState.Online, _link.State);
    }

    [Fact]
    public async Task A_refused_token_is_not_the_same_as_offline()
    {
        Paired();
        _answers.Next = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        await _link.CheckAsync(default);
        Assert.Equal(LinkState.Refused, _link.State);
    }

    [Fact]
    public async Task Unpairing_forgets_the_token_even_when_delta_cannot_be_told()
    {
        Paired();
        _answers.Next = _ => throw new HttpRequestException();
        await _link.UnpairAsync();
        Assert.Null(_settings.Token);
    }

    [Fact]
    public void A_damaged_settings_file_starts_over()
    {
        File.WriteAllText(Path.Combine(_folder, "settings.json"), "{ not json");
        Assert.Equal("", new SettingsStore(_folder).Current.Address);  // as new: no address of its own
    }

    private void Paired() => _settings.Change(s => s with { Address = "https://delta.example.com", ProtectedToken = SettingsStore.Protect("t"), DeviceId = 7 });

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public void Dispose()
    {
        _link.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private sealed class Answers : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Next { get; set; } = _ => new(HttpStatusCode.NotFound);
        public string LastBody { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastBody = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            return Next(request);
        }
    }
}
