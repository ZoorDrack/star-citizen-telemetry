using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
        if (!TryOrigin(origin, out var address)) throw new ArgumentException("Укажите HTTPS-адрес сервера без пути, параметров и данных входа.");
        Origin = address!;
        this.pause = pause;
        http = new HttpClient(handler ?? CreateHandler())
        {
            BaseAddress = Origin, Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 16384
        };
    }

    // Let .NET resolve the configured host and validate its certificate. Never
    // follow a redirect with a pairing secret, device token or telemetry body.
    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    public static bool TryOrigin(string? input, out Uri? uri) =>
        Uri.TryCreate(input, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.Port != 0 && uri.UserInfo == "" && uri.AbsolutePath == "/" && uri.Query == "" && uri.Fragment == "" &&
        uri.HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6;

    // Report safe categories only. Responses and exception messages may contain secrets.
    public static string DescribeFailure(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } code } => (int)code switch
        {
            >= 300 and < 400 => $"HTTP {(int)code}. Укажите конечный HTTPS-адрес без перенаправления.",
            401 or 403 => $"HTTP {(int)code}. Доступ запрещён. Проверьте правила обратного прокси.",
            502 or 503 or 504 => $"HTTP {(int)code}. Проверьте контейнеры и адрес назначения прокси.",
            _ => $"HTTP {(int)code}. Проверьте адрес Relay Server и маршрут /v1/pairings."
        },
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } =>
            "DNS не смог определить IP-адрес. Проверьте имя сервера.",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } =>
            "Ошибка TLS. Проверьте сертификат и соответствие имени сервера.",
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } =>
            "Не удалось подключиться. Проверьте доступность сервера и порт.",
        OperationCanceledException => "Сервер не ответил вовремя. Проверьте доступность HTTPS.",
        JsonException => "Ответ не соответствует протоколу Relay. Проверьте адрес сервера.",
        _ => "Не удалось получить ответ от Relay Server. Проверьте подключение."
    };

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
        if (response.StatusCode != HttpStatusCode.Created)
            throw new HttpRequestException(null, null, response.StatusCode);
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
            if (result.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException(null, null, result.StatusCode);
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
