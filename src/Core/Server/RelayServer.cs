using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Relay;

// The address and the key are stored together inside the Windows DPAPI envelope.
// Avoid record.ToString() on objects that hold secrets.
public sealed class ServerDevice
{
    public required string Origin { get; init; }
    public required string Name { get; init; }
    public required Guid Id { get; init; }
    public required string Token { get; init; }

    // Stored inside the same DPAPI envelope as the destination and key.
    // Older bindings and freshly paired devices opt in to neither setting.
    public bool AutoUpload { get; init; }
    public bool IncludeHardware { get; init; }

    public ServerDevice WithOptions(bool autoUpload, bool includeHardware) => new()
    {
        Origin = Origin, Name = Name, Id = Id, Token = Token,
        AutoUpload = autoUpload, IncludeHardware = includeHardware
    };

    public bool Valid => RelayServer.TryOrigin(Origin, out _) && Id != Guid.Empty &&
        !string.IsNullOrWhiteSpace(Name) && Token != null && Regex.IsMatch(Token, @"\Arld_[a-f0-9]{64}\z");
}

public sealed record PairCode(string Code, int Seconds);

public sealed class RelayServer : IDisposable
{
    private readonly HttpClient http;
    private readonly Func<TimeSpan, CancellationToken, Task> pause;
    public Uri Origin { get; }

    public RelayServer(string origin) : this(origin, null, Task.Delay) { }

    internal RelayServer(string origin, HttpMessageHandler? handler, Func<TimeSpan, CancellationToken, Task> pause)
    {
        if (!TryOrigin(origin, out var address)) throw new ArgumentException("Укажите HTTPS-адрес сервера в локальной сети.");
        Origin = address!;
        this.pause = pause;
        http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectCallback = ConnectLocal,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            BaseAddress = Origin, Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 16384
        };
    }

    public static bool TryOrigin(string? input, out Uri? uri)
    {
        if (!Uri.TryCreate(input, UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Port == 0 || uri.UserInfo != "" || uri.AbsolutePath != "/" || uri.Query != "" || uri.Fragment != "" ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            return false;
        return !IPAddress.TryParse(uri.IdnHost, out var ip) || Local(ip);
    }

    internal static bool Local(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6) return ip.IsIPv6UniqueLocal || ip.IsIPv6LinkLocal;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168;
    }

    // Connect to the exact IP we checked. The handler still validates TLS for the original host name.
    private static async ValueTask<Stream> ConnectLocal(SocketsHttpConnectionContext context, CancellationToken stop)
    {
        var end = context.DnsEndPoint;
        var addresses = await Dns.GetHostAddressesAsync(end.Host, stop).ConfigureAwait(false);
        foreach (var ip in addresses.Where(Local))
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(ip, end.Port, stop).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException("Сервер недоступен в локальной сети.");
    }

    private sealed class Challenge
    {
        public string Code { get; set; } = "";
        public string PollToken { get; set; } = "";
        public int ExpiresIn { get; set; }
        public int Interval { get; set; }
    }

    private sealed class Grant
    {
        public Guid Id { get; set; }
        public string Token { get; set; } = "";
        public string Scope { get; set; } = "";
    }

    public async Task<ServerDevice> PairAsync(string name, IProgress<PairCode> progress, CancellationToken stop)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 64 || name.Any(char.IsControl))
            throw new ArgumentException("Введите имя устройства длиной от 1 до 64 символов.");
        using var response = await http.PostAsJsonAsync("v1/pairings", new { name }, stop).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new InvalidOperationException("Слишком много запросов. Повторите через минуту.");
        if (response.StatusCode != HttpStatusCode.Created) throw new HttpRequestException();
        var start = await response.Content.ReadFromJsonAsync<Challenge>(stop).ConfigureAwait(false);
        if (start == null || start.ExpiresIn is < 1 or > 600 || start.Interval is < 1 or > 60 ||
            !Regex.IsMatch(start.Code ?? "", @"\A[A-HJ-NP-Z2-9]{5}-[A-HJ-NP-Z2-9]{5}\z") ||
            !Regex.IsMatch(start.PollToken ?? "", @"\Arlp_[a-f0-9]{64}\z"))
            throw new JsonException();

        using var expires = CancellationTokenSource.CreateLinkedTokenSource(stop);
        expires.CancelAfter(TimeSpan.FromSeconds(start.ExpiresIn));
        progress.Report(new(start.Code!, start.ExpiresIn));
        while (true)
        {
            await pause(TimeSpan.FromSeconds(start.Interval), expires.Token).ConfigureAwait(false);
            using var poll = new HttpRequestMessage(HttpMethod.Post, "v1/pairings/poll");
            poll.Headers.Authorization = new("Bearer", start.PollToken);
            using var result = await http.SendAsync(poll, expires.Token).ConfigureAwait(false);
            if (result.StatusCode == HttpStatusCode.Accepted) continue;
            if (result.StatusCode == HttpStatusCode.Gone)
                throw new InvalidOperationException("Код истёк или был использован. Запросите новый.");
            if (result.StatusCode != HttpStatusCode.OK) throw new HttpRequestException();
            var grant = await result.Content.ReadFromJsonAsync<Grant>(expires.Token).ConfigureAwait(false);
            if (grant?.Scope != "telemetry:write") throw new JsonException();
            var device = new ServerDevice { Origin = Origin.GetLeftPart(UriPartial.Authority), Name = name,
                Id = grant.Id, Token = grant.Token };
            if (!device.Valid) throw new JsonException();
            return device;
        }
    }

    internal async Task<Delivery> SendAsync(string token, RelayPacket packet, CancellationToken stop)
    {
        var no = packet.Number.ToString(CultureInfo.InvariantCulture);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"v1/streams/{packet.Stream}/batches/{no}");
        request.Headers.Authorization = new("Bearer", token);
        request.Content = new ByteArrayContent(packet.Bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.relay.batch.v1+zstd");
        using var result = await http.SendAsync(request, stop).ConfigureAwait(false);
        int status = (int)result.StatusCode;
        if (status is 200 or 201)
        {
            using var json = JsonDocument.Parse(await result.Content.ReadAsByteArrayAsync(stop).ConfigureAwait(false));
            var ack = json.RootElement;
            bool Match(string field, string expected) => ack.ValueKind == JsonValueKind.Object &&
                ack.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String &&
                value.GetString() == expected;
            return Match("stream_id", packet.Stream) && Match("batch_no", no) && Match("sha256", packet.Sha256)
                ? new(DeliveryKind.Acknowledged) : new(DeliveryKind.Rejected, "Неверное подтверждение сервера.");
        }
        if (status is 408 or 429 || status >= 500)
        {
            var header = result.Headers.RetryAfter;
            var wait = header?.Delta ?? (header?.Date - DateTimeOffset.UtcNow);
            return new(DeliveryKind.Retry, status == 507 ? "Хранилище сервера заполнено." :
                $"Сервер недоступен (HTTP {status}).", wait);
        }
        return new(DeliveryKind.Rejected, status is 401 or 403 ? "Ключ отклонён. Привяжите устройство заново." :
            $"Сервер отклонил пакет №{no} (HTTP {status}).");
    }

    public void Dispose() => http.Dispose();
}

internal enum DeliveryKind { Acknowledged, Retry, Rejected }
internal readonly record struct Delivery(DeliveryKind Kind, string? Message = null, TimeSpan? RetryAfter = null);
