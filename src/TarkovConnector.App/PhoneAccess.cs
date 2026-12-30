using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QRCoder;
using TarkovConnector.Core;

namespace TarkovConnector.App;

/// <summary>Kestrel watches configuration, so changing this opens or closes the network port without a restart.</summary>
public sealed class PhoneEndpointConfiguration : ConfigurationProvider, IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

    public void SetOpen(bool open)
    {
        Data = open ? new Dictionary<string, string?> { ["Kestrel:Endpoints:Phone:Url"] = $"http://0.0.0.0:{PhoneAccess.Port}" } : [];
        OnReload();
    }
}

public sealed record PhoneStatus(bool Enabled, IReadOnlyList<PhoneLink> Links);
public sealed record PhoneLink(string Network, string Url, string QrCode);

/// <summary>
/// Lets devices on the home network use the app, if the player turns it on. They connect to a separate port and need a
/// random key, which the QR code carries and a cookie remembers. The PC itself keeps using the loopback-only port.
/// </summary>
public sealed class PhoneAccess
{
    public const int Port = 5179;
    private const string Cookie = "companion-key";
    private sealed record Config(bool Enabled, string Key);

    private readonly string _file;
    private readonly PhoneEndpointConfiguration _endpoint;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile Config _config;

    public PhoneAccess(string dataDirectory, PhoneEndpointConfiguration endpoint)
    {
        _file = Path.Combine(dataDirectory, "phone.json");
        _endpoint = endpoint;
        _config = new Config(false, NewKey());
        try
        {
            if (File.Exists(_file) && JsonSerializer.Deserialize<Config>(File.ReadAllBytes(_file)) is { Key.Length: 32 } saved) _config = saved;
        }
        catch (JsonException) { /* Unreadable settings leave access off. */ }
        _endpoint.SetOpen(_config.Enabled);
    }

    private static string NewKey() => RandomNumberGenerator.GetHexString(32, lowercase: true);

    public async Task SetAsync(bool enabled, bool newKey)
    {
        await _lock.WaitAsync();
        try
        {
            var next = new Config(enabled, newKey ? NewKey() : _config.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            await AtomicFile.WriteAsync(_file, JsonSerializer.SerializeToUtf8Bytes(next));
            var toggled = next.Enabled != _config.Enabled;
            _config = next;
            if (toggled) _endpoint.SetOpen(enabled);
        }
        finally { _lock.Release(); }
    }

    public PhoneStatus Status()
    {
        var config = _config;
        return new PhoneStatus(config.Enabled, !config.Enabled ? [] : HomeAddresses().Select(a =>
        {
            var url = $"http://{a.Address}:{Port}/?key={config.Key}";
            using var qr = QRCodeGenerator.GenerateQrCode(url, QRCodeGenerator.ECCLevel.M);
            return new PhoneLink(a.Network, url, "data:image/png;base64," + Convert.ToBase64String(new PngByteQRCode(qr).GetGraphic(8)));
        }).ToList());
    }

    /// <summary>Addresses on networks that have a router, which leaves out most virtual adapters.</summary>
    private static IEnumerable<(string Network, IPAddress Address)> HomeAddresses() =>
        from n in NetworkInterface.GetAllNetworkInterfaces()
        where n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
        let ip = n.GetIPProperties()
        where ip.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))
        from a in ip.UnicastAddresses
        where a.Address.AddressFamily == AddressFamily.InterNetwork
        select (n.Name, a.Address);

    /// <summary>Decides whether a request may continue, for both the PC and the phone port.</summary>
    public async Task GuardAsync(HttpContext context, RequestDelegate next)
    {
        if (context.Connection.LocalPort != Port)
        {
            // Refuse other host names so a website can't reach this port by pointing its own domain at this PC.
            if (context.Request.Host.Host is "localhost" or "127.0.0.1") await next(context);
            else context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var config = _config;
        if (config.Enabled && context.Request.Path == "/" && Matches(context.Request.Query["key"], config.Key))
        {
            context.Response.Cookies.Append(Cookie, config.Key, new CookieOptions
            {
                HttpOnly = true, SameSite = SameSiteMode.Lax, MaxAge = TimeSpan.FromDays(365), IsEssential = true,
            });
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Redirect("/#Live"); // Also drops the key from the address bar.
            return;
        }
        if (!config.Enabled || !Matches(context.Request.Cookies[Cookie], config.Key))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Scan the QR code in the app's Settings on your PC to connect this device.");
            return;
        }
        // Settings that touch the PC itself can only be changed on the PC.
        if (context.Request.Path.StartsWithSegments("/api/phone") || context.Request.Path.StartsWithSegments("/api/logs/folder")
            || context.Request.Path.StartsWithSegments("/api/scan"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("Change this on your PC.");
            return;
        }
        await next(context);
    }

    private static bool Matches(string? given, string key) =>
        given is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(key));
}
