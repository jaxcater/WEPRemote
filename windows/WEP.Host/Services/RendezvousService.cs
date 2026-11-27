using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WEP.Host.Services;

/// <summary>
/// Publishes an AES-256-GCM encrypted endpoint locator beacon so the hard-locked iPhone
/// can always re-discover the PC's latest Quick Tunnel / LAN / Tailscale URLs even if
/// the home PC reboots or cloudflared assigns a new trycloudflare.com URL while away.
/// </summary>
public sealed class RendezvousService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ConfigService _config;
    private readonly LogService _log;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _cts = new();

    private string? _lastSignature;
    private DateTimeOffset _lastPublishedAt = DateTimeOffset.MinValue;
    private System.Threading.Timer? _debounceTimer;
    private System.Threading.Timer? _keepWarmTimer;

    private Func<(string? TunnelUrl, string? LanUrl, string? TailscaleUrl, List<string> LanUrls)>? _endpointProvider;

    public RendezvousService(ConfigService config, LogService log)
    {
        _config = config;
        _log = log;

        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };

        _keepWarmTimer = new System.Threading.Timer(
            _ => _ = PublishIfNeededAsync(force: false),
            null,
            TimeSpan.FromHours(4),
            TimeSpan.FromHours(4));
    }

    public void BindEndpointProvider(
        Func<(string? TunnelUrl, string? LanUrl, string? TailscaleUrl, List<string> LanUrls)> provider)
    {
        _endpointProvider = provider;
    }

    public void SchedulePublish()
    {
        _debounceTimer?.Dispose();
        _debounceTimer = new System.Threading.Timer(_ => _ = PublishIfNeededAsync(force: false), null, 2000, Timeout.Infinite);
    }

    public async Task PublishIfNeededAsync(bool force = false)
    {
        if (_endpointProvider == null || _cts.IsCancellationRequested) return;

        var topic = _config.Current.RendezvousTopic;
        var secret = _config.Current.RendezvousSecret;
        if (string.IsNullOrWhiteSpace(topic) || string.IsNullOrWhiteSpace(secret)) return;

        var (tunnelUrl, lanUrl, tailscaleUrl, lanUrls) = _endpointProvider();
        if (string.IsNullOrWhiteSpace(tunnelUrl) &&
            string.IsNullOrWhiteSpace(lanUrl) &&
            string.IsNullOrWhiteSpace(tailscaleUrl))
        {
            return;
        }

        var sig = $"{tunnelUrl}|{lanUrl}|{tailscaleUrl}|{string.Join(",", lanUrls)}";
        var age = DateTimeOffset.UtcNow - _lastPublishedAt;
        if (!force && string.Equals(sig, _lastSignature, StringComparison.Ordinal) && age < TimeSpan.FromHours(4))
        {
            return;
        }

        try
        {
            var payload = new
            {
                hostId = _config.Current.HostId,
                name = _config.Current.DeviceName,
                tunnelUrl,
                lanUrl,
                tailscaleUrl,
                lanUrls,
                ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            };

            var plaintext = JsonSerializer.Serialize(payload, JsonOptions);
            var envelope = EncryptEnvelope(plaintext, secret);

            using var req = new HttpRequestMessage(HttpMethod.Post, $"https://ntfy.sh/{topic}");
            req.Headers.TryAddWithoutValidation("Title", "wep-beacon");
            req.Headers.TryAddWithoutValidation("Cache", "yes");
            req.Content = new StringContent(envelope, Encoding.UTF8, "text/plain");

            using var resp = await _http.SendAsync(req, _cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                _lastSignature = sig;
                _lastPublishedAt = DateTimeOffset.UtcNow;
                _log.Info("Rendezvous", "Published encrypted endpoint beacon (1:1 recovery ready).");
            }
        }
        catch (Exception ex) when (!_cts.IsCancellationRequested)
        {
            _log.Warn("Rendezvous", $"Beacon publish skipped: {ex.Message}");
        }
    }

    public static string EncryptEnvelope(string plaintext, string secret)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes("wep-rvz-key-v1:" + secret));
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plainBytes.Length];
        var tag = new byte[16];

        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, plainBytes, cipher, tag);
        }

        var combined = new byte[nonce.Length + cipher.Length + tag.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, nonce.Length);
        Buffer.BlockCopy(cipher, 0, combined, nonce.Length, cipher.Length);
        Buffer.BlockCopy(tag, 0, combined, nonce.Length + cipher.Length, tag.Length);
        return "WEP1:" + Convert.ToBase64String(combined);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _debounceTimer?.Dispose();
        _keepWarmTimer?.Dispose();
        _http.Dispose();
        _cts.Dispose();
    }
}
