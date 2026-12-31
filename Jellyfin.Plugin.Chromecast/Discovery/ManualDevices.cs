using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sharpcaster.Models;

namespace Jellyfin.Plugin.Chromecast.Discovery;

/// <summary>
/// Looks up Chromecasts by the addresses entered in the settings, for networks the mDNS search
/// doesn't reach (a VPN, another subnet). The Chromecast's own information page gives the name,
/// model and the same id it announces over mDNS, so one found both ways is a single device.
/// </summary>
public sealed class ManualDevices : IDisposable
{
    private const int CastPort = 8009;

    /// <summary>Lookups without an answer from the information page before going on without it.</summary>
    internal const int AttemptsForInfo = 3;

    private readonly ConcurrentDictionary<string, KnownDevice> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _withoutInfo = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<IPAddress, CancellationToken, Task<bool>> _isListening;
    private readonly Func<IPAddress, CancellationToken, Task<IEnumerable<string>>> _getInfo;
    private readonly HttpClient? _http;

    /// <summary>
    /// Initializes a new instance of the <see cref="ManualDevices"/> class.
    /// </summary>
    public ManualDevices()
    {
        // A Chromecast's certificate is signed by itself. Nothing secret is sent or trusted here.
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(4),
            MaxResponseContentBufferSize = 256 * 1024
        };
        _isListening = IsListeningAsync;
        _getInfo = GetInfoAsync;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ManualDevices"/> class for tests.
    /// </summary>
    internal ManualDevices(Func<IPAddress, bool> isListening, Func<IPAddress, IEnumerable<string>> getInfo)
    {
        _isListening = (ip, _) => Task.FromResult(isListening(ip));
        _getInfo = (ip, _) => Task.FromResult(getInfo(ip));
    }

    /// <summary>The addresses from the settings, without blanks and duplicates.</summary>
    internal static IReadOnlyList<string> Clean(IEnumerable<string?>? addresses)
        => (addresses ?? [])
            .Select(a => a?.Trim() ?? string.Empty)
            .Where(a => a.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Whether the text is an IPv4 address or a host name. Numbers and dots must be a full address:
    /// .NET reads "192.168.1" as 192.168.0.1.
    /// </summary>
    internal static bool IsValid(string address)
        => address.All(c => char.IsAsciiDigit(c) || c == '.')
            ? address.Split('.').Length == 4 && IPAddress.TryParse(address, out _)
            : Uri.CheckHostName(address) == UriHostNameType.Dns;

    /// <summary>Looks up several addresses at the same time.</summary>
    /// <param name="addresses">The addresses.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A result for each address, in the same order.</returns>
    public async Task<IReadOnlyList<ManualDevice>> LookUpAsync(IEnumerable<string> addresses, CancellationToken cancellationToken)
        => await Task.WhenAll(addresses.Select(a => LookUpAsync(a, cancellationToken))).ConfigureAwait(false);

    private async Task<ManualDevice> LookUpAsync(string address, CancellationToken cancellationToken)
    {
        if (!IsValid(address))
        {
            return new ManualDevice(address, ManualDeviceState.Invalid, null);
        }

        var ip = await ResolveAsync(address, cancellationToken).ConfigureAwait(false);
        if (ip is null || !await _isListening(ip, cancellationToken).ConfigureAwait(false))
        {
            return new ManualDevice(address, ManualDeviceState.Unreachable, null);
        }

        // Asked every time: another Chromecast can have got this address since.
        var device = (await _getInfo(ip, cancellationToken).ConfigureAwait(false)).Select(Parse).FirstOrDefault(d => d is not null);
        if (device is not null && !(_known.TryGetValue(address, out var known) && known.WithoutInfo))
        {
            _known[address] = device;
        }
        else if (!_known.ContainsKey(address))
        {
            // It may just be starting up. After a few tries, go by the address. That stays so until
            // the server restarts, or the same Chromecast would be listed under two ids.
            if (_withoutInfo.AddOrUpdate(address, 1, (_, count) => count + 1) < AttemptsForInfo)
            {
                return new ManualDevice(address, ManualDeviceState.Unidentified, null);
            }

            _known[address] = new KnownDevice(
                Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(address.ToLowerInvariant()))).ToLowerInvariant(),
                address,
                "Chromecast",
                WithoutInfo: true);
        }

        var found = _known[address];
        return new ManualDevice(address, ManualDeviceState.Found, new ChromecastReceiver
        {
            DeviceUri = new Uri($"https://{ip}/"),
            Port = CastPort,
            Name = found.Name,
            Model = found.Model,
            Version = string.Empty,
            Status = string.Empty,
            ExtraInformation = new Dictionary<string, string> { ["id"] = found.Id }
        });
    }

    /// <summary>
    /// Reads the id, name and model from the information page; null if it has no usable id or name.
    /// </summary>
    internal static KnownDevice? Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var info = root.TryGetProperty("device_info", out var i) && i.ValueKind == JsonValueKind.Object ? i : root;

            // mDNS announces the same id without dashes.
            var id = (Text(info, "ssdp_udn") ?? Text(root, "ssdp_udn"))?.Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
            var name = Text(root, "name");
            return id is { Length: 32 } && id.All(char.IsAsciiHexDigit) && name is not null
                ? new KnownDevice(id, name, Text(info, "model_name") ?? "Chromecast", WithoutInfo: false)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    private static async Task<IPAddress?> ResolveAsync(string address, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(address, out var ip))
        {
            return ip;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            return (await Dns.GetHostAddressesAsync(address, AddressFamily.InterNetwork, timeout.Token).ConfigureAwait(false)).FirstOrDefault();
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    private static async Task<bool> IsListeningAsync(IPAddress ip, CancellationToken cancellationToken)
    {
        try
        {
            using var tcp = new TcpClient(AddressFamily.InterNetwork);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await tcp.ConnectAsync(ip, CastPort, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is SocketException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }

    /// <summary>The encrypted page has everything; the other one, for devices without it, no model.</summary>
    private async Task<IEnumerable<string>> GetInfoAsync(IPAddress ip, CancellationToken cancellationToken)
    {
        foreach (var url in new[] { $"https://{ip}:8443/setup/eureka_info?params=name,device_info", $"http://{ip}:8008/setup/eureka_info" })
        {
            try
            {
                var json = await _http!.GetStringAsync(new Uri(url), cancellationToken).ConfigureAwait(false);
                if (Parse(json) is not null)
                {
                    return [json];
                }
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // Try the next one.
            }
        }

        return [];
    }

    /// <inheritdoc />
    public void Dispose() => _http?.Dispose();

    /// <summary>What a Chromecast said about itself.</summary>
    internal sealed record KnownDevice(string Id, string Name, string Model, bool WithoutInfo);
}

/// <summary>The result of looking up an address.</summary>
/// <param name="Address">The address as entered.</param>
/// <param name="State">What was found.</param>
/// <param name="Receiver">The Chromecast, if found.</param>
public sealed record ManualDevice(string Address, ManualDeviceState State, ChromecastReceiver? Receiver);

/// <summary>What was found at an address.</summary>
public enum ManualDeviceState
{
    /// <summary>A Chromecast.</summary>
    Found,

    /// <summary>Something that accepts casts, but has not told what it is yet.</summary>
    Unidentified,

    /// <summary>Nothing that accepts casts.</summary>
    Unreachable,

    /// <summary>The text is not an address.</summary>
    Invalid
}
