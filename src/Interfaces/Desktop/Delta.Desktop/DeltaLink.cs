using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Text.Json;

namespace Delta.Desktop;

internal enum LinkState
{
    /// <summary>Not paired, or not asked yet.</summary>
    Unknown,
    Online,
    Offline,

    /// <summary>Delta answered, and doesn't accept this computer's token.</summary>
    Refused,
}

/// <summary>
/// The app's own line to Delta: pairing, and knowing whether it can be reached (the chat itself is Delta's page). It asks
/// every half minute, sooner when it just lost it. A refused token is hardly asked about again: Delta locks an address out
/// after ten refusals, and that would be the whole house.
/// </summary>
internal sealed class DeltaLink : IDisposable
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(30), WhenLost = TimeSpan.FromSeconds(8), Recheck = TimeSpan.FromSeconds(3),
        WhenRefused = TimeSpan.FromMinutes(30);

    private readonly SettingsStore _settings;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _ending = new();
    private readonly SemaphoreSlim _now = new(0, 1);
    private int _misses;

    public DeltaLink(SettingsStore settings, HttpMessageHandler? handler = null)
    {
        _settings = settings;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(8) })
        {
            Timeout = TimeSpan.FromSeconds(12),
        };
        NetworkChange.NetworkAvailabilityChanged += OnNetwork;
    }

    public LinkState State { get; private set; }

    /// <summary>Latest published desktop version reported by Delta's <c>/api/me</c> (for instant update nudges).</summary>
    public string? LatestDesktopVersion { get; private set; }

    /// <summary>The client it talks to Delta with (the updater's too).</summary>
    public HttpClient Http => _http;

    /// <summary>Raised on the thread <see cref="Start"/> was called on.</summary>
    public event Action? Changed;

    /// <summary>Delta answered a check, whether or not that's news.</summary>
    public event Action? Reached;

    public async void Start()
    {
        try
        {
            while (!_ending.IsCancellationRequested)
            {
                await CheckAsync(_ending.Token);
                var wait = State switch
                {
                    LinkState.Refused => WhenRefused,
                    LinkState.Offline => WhenLost,
                    _ => _misses > 0 ? Recheck : Every,
                };
                await _now.WaitAsync(wait, _ending.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // The app is closing.
        }
    }

    /// <summary>Ask now: the network came back, the computer woke up, or you said "try again".</summary>
    public void CheckNow()
    {
        if (!_ending.IsCancellationRequested && _now.CurrentCount == 0)
        {
            _now.Release();
        }
    }

    internal async Task CheckAsync(CancellationToken ct)
    {
        if (_settings.Token is not { } token)
        {
            _misses = 0;
            Set(LinkState.Unknown);
            return;
        }
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _settings.Current.Address + "/api/me");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                _misses = 0;
                Set(LinkState.Refused);
                return;
            }
            if (response.IsSuccessStatusCode)
            {
                try
                {
                    using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                    LatestDesktopVersion = doc.RootElement.TryGetProperty("desktopVersion", out var v) && v.ValueKind == JsonValueKind.String
                        ? v.GetString()
                        : null;
                }
                catch (JsonException)
                {
                    LatestDesktopVersion = null;
                }
                _misses = 0;
                Set(LinkState.Online);
                Reached?.Invoke();
                return;
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            // counted below
        }
        // One miss is a hiccup (Wi-Fi, an update). Two in a row: it can't be reached.
        if (++_misses >= 2)
        {
            Set(LinkState.Offline);
        }
    }

    /// <summary>Pairs this computer with a code from Delta's website. Null when it worked, else why not.</summary>
    public async Task<string?> PairAsync(string typedAddress, string code, string name)
    {
        if (DeltaAddress.Parse(typedAddress, out var problem) is not { } address)
        {
            return problem;
        }
        if (code.Count(char.IsAsciiDigit) != 6)
        {
            return "The code has six digits.";
        }
        try
        {
            using var response = await _http.PostAsJsonAsync(address + "/api/pair", new { code, name, kind = "pc" });
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return "Too many tries from here. Wait 15 minutes, then try again.";
            }
            using var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (!response.IsSuccessStatusCode)
            {
                return answer.RootElement.TryGetProperty("error", out var e) && e.GetString() is { Length: > 0 } why ? why : $"Delta said no (HTTP {(int)response.StatusCode}).";
            }
            var device = answer.RootElement.GetProperty("device");
            var token = answer.RootElement.GetProperty("token").GetString()!;
            _settings.Change(s => s with
            {
                UpdateKey = "",  // this Delta's, remembered at its next check
                FailedUpdate = "",
                Address = address,
                ProtectedToken = SettingsStore.Protect(token),
                DeviceId = device.GetProperty("id").GetInt64(),
                DeviceName = device.GetProperty("name").GetString() ?? name,
            });
            _misses = 0;
            Set(LinkState.Online);
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return $"Can't reach Delta at {new Uri(address).Authority}. Check the address and your connection.";
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return $"There's something at {new Uri(address).Authority}, but it isn't Delta.";
        }
    }

    /// <summary>Forgets the token here, and tells Delta (if it can be reached) to stop accepting it.</summary>
    public async Task UnpairAsync()
    {
        var (token, id, address) = (_settings.Token, _settings.Current.DeviceId, _settings.Current.Address);
        _settings.Change(s => s with { ProtectedToken = "", DeviceId = 0 });
        Set(LinkState.Unknown);
        if (token is null)
        {
            return;
        }
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, $"{address}/api/devices/{id}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var _ = await _http.SendAsync(request);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            // Not told: it can still be removed on the website.
        }
    }

    public void Refused() => Set(LinkState.Refused);

    private void Set(LinkState state)
    {
        if (State != state)
        {
            State = state;
            Changed?.Invoke();
        }
    }

    private void OnNetwork(object? sender, NetworkAvailabilityEventArgs e) => CheckNow();

    public void Dispose()
    {
        NetworkChange.NetworkAvailabilityChanged -= OnNetwork;
        _ending.Cancel();
        _http.Dispose();
    }
}
