using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace GibCord.Core;

/// <summary>Błąd z serwera: kod HTTP + komunikat po polsku (nadaje się do pokazania).</summary>
public sealed class ApiException(int status, string message, string? code = null, long? until = null, int? retryAfter = null)
    : Exception(message)
{
    public int Status { get; } = status;
    public string? Code { get; } = code;
    public long? Until { get; } = until;
    public int? RetryAfter { get; } = retryAfter;
    public bool IsAuth => Status == 401;
}

/// <summary>REST /api/v1 z tokenem aplikacji (API.md, sekcja 2b).</summary>
public sealed class GibCordApi : IDisposable
{
    /// <summary>Nazwa programu w zapytaniach — z pełną wersją (panel admina pokazuje, kto ma którą); aplikacja ustawia ją przy starcie.</summary>
    public static string UserAgent { get; set; } = "GibCord-Windows/6.0";
    readonly HttpClient _http;

    public Uri BaseUri { get; }
    public string? Token { get; set; }

    public GibCordApi(Uri baseUri, HttpMessageHandler? handler = null)
    {
        BaseUri = baseUri.AbsoluteUri.EndsWith('/') ? baseUri : new Uri(baseUri.AbsoluteUri + "/");
        _http = handler is null
            ? new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            : new HttpClient(handler);
        _http.BaseAddress = BaseUri;
        _http.Timeout = System.Threading.Timeout.InfiniteTimeSpan; // limit czasu na każde zapytanie osobno (pliki do 100 MB potrzebują więcej niż 30 s)
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        _http.DefaultRequestHeaders.Add("X-DC-Client", "app");
    }

    /// <summary>Adresy plików w API są względne (/uploads/...). Zamienia je na pełne.</summary>
    public Uri? Abs(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        if (Uri.TryCreate(url, UriKind.Absolute, out var a) && (a.Scheme == "https" || a.Scheme == "http")) return a;
        // tylko http/https: „file://serwer/udział”, ms-… itp. nie mogą trafić do otwierania ani do wczytywania obrazków (wyciek skrótu hasła Windows przez UNC)
        return Uri.TryCreate(BaseUri, url, out var r) && (r.Scheme == "https" || r.Scheme == "http") ? r : null;
    }

    /// <summary>
    /// 6.8: obrazki GIF z GIPHY/Tenor wczytujemy przez nasz serwer (/api/gifs/m?u=…, serwer 6.8.2+), żeby te firmy nie widziały
    /// adresu IP ani pory oglądania. Inne adresy (nasze /uploads) — jak <see cref="Abs"/>.
    /// </summary>
    public Uri? GifSrc(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        if (System.Text.RegularExpressions.Regex.IsMatch(url, @"^https://(media\d*\.giphy\.com|i\.giphy\.com|media\.tenor\.com)/"))
            return Abs("/api/gifs/m?u=" + Uri.EscapeDataString(url));
        return Abs(url);
    }

    async Task<JsonElement> SendRaw(HttpMethod method, string path, HttpContent? content, CancellationToken ct, TimeSpan? timeout = null)
    {
        // „v2:ścieżka” → /api/v2/… (serwer C#: m.in. stan z numerem zdarzeń); reszta przez /api/v1
        var url = path.StartsWith("v2:", StringComparison.Ordinal) ? "api/v2/" + path[3..].TrimStart('/') : "api/v1/" + path.TrimStart('/');
        using var req = new HttpRequestMessage(method, url) { Content = content };
        if (Token is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
        ct = cts.Token;
        using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var bytes = await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        JsonElement body = default;
        if (bytes.Length > 0)
        {
            try { body = JsonDocument.Parse(bytes).RootElement.Clone(); }
            catch (JsonException) { if (res.IsSuccessStatusCode) throw new ApiException((int)res.StatusCode, "Serwer odpowiedział w złym formacie"); }
        }
        if (!res.IsSuccessStatusCode)
        {
            // v2: {"error":{"code","message","status",…}}; v1: {"error":"…", "code":…}
            var isV2 = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var ee) && ee.ValueKind == JsonValueKind.Object;
            var err = isV2 ? body.GetProperty("error") : body;
            var msg = (isV2 ? err.Str("message") : body.Str("error")) ?? res.StatusCode switch
            {
                HttpStatusCode.TooManyRequests => "Za dużo prób — poczekaj chwilę",
                HttpStatusCode.Unauthorized => "Sesja wygasła — zaloguj się ponownie",
                HttpStatusCode.NotFound => "Nie znaleziono",
                HttpStatusCode.RequestEntityTooLarge => "Plik jest za duży",
                >= HttpStatusCode.InternalServerError => "Serwer GibCorda chwilowo nie odpowiada",
                _ => $"Błąd {(int)res.StatusCode}",
            };
            int? retry = err.Long("retryAfter") is long r ? (int)r : null;
            throw new ApiException((int)res.StatusCode, msg, err.Str("code"), err.Long("until"), retry);
        }
        return body;
    }

    Task<JsonElement> Send(HttpMethod method, string path, object? body = null, CancellationToken ct = default)
    {
        HttpContent? content = body is null ? null : new StringContent(JsonSerializer.Serialize(body, Json.Options), Encoding.UTF8, "application/json");
        return SendRaw(method, path, content, ct);
    }

    /// <summary>Surowy JSON z GET (np. lista gier do wykrywania).</summary>
    public Task<JsonElement> GetJson(string path, CancellationToken ct = default) => Send(HttpMethod.Get, path, ct: ct);

    async Task<T> Send<T>(HttpMethod method, string path, object? body = null, CancellationToken ct = default)
    {
        var e = await Send(method, path, body, ct).ConfigureAwait(false);
        return e.To<T>() ?? throw new ApiException(500, "Pusta odpowiedź serwera");
    }

    // ── konto ──
    public Task<Info> GetInfo(CancellationToken ct = default) => Send<Info>(HttpMethod.Get, "info", ct: ct);
    /// <summary>6.1: podsumowanie roku zalogowanej osoby (403 wrapped_closed przed 1 grudnia; admin widzi „podgląd”).</summary>
    public Task<Wrapped> GetWrapped(int year, CancellationToken ct = default) => Send<Wrapped>(HttpMethod.Get, $"wrapped/{year}", ct: ct);
    /// <summary>6.2 Kalambury: zapisane własne hasła serwera (albo rozmowy) do okienka nowej gry.</summary>
    public Task<KalWordsInfo> KalamburyWords(long channelId, CancellationToken ct = default) => Send<KalWordsInfo>(HttpMethod.Get, $"channels/{channelId}/kalambury", ct: ct);
    // ── 6.4: boty, komendy, webhooki ──
    public Task<List<BotInfo>> GetBots(CancellationToken ct = default) => Send<List<BotInfo>>(HttpMethod.Get, "bots", ct: ct);
    public Task<BotInfo> CreateBot(string name, string description, CancellationToken ct = default) => Send<BotInfo>(HttpMethod.Post, "bots", new { name, description }, ct);
    public Task<BotInfo> PatchBot(long id, object changes, CancellationToken ct = default) => Send<BotInfo>(HttpMethod.Patch, $"bots/{id}", changes, ct);
    public async Task<string> NewBotToken(long id, CancellationToken ct = default) => (await Send(HttpMethod.Post, $"bots/{id}/token", ct: ct)).Str("token") ?? "";
    public Task DeleteBot(long id, CancellationToken ct = default) => Send(HttpMethod.Delete, $"bots/{id}", ct: ct);
    public Task AddBotToServer(long serverId, long botId, CancellationToken ct = default) => Send(HttpMethod.Post, $"servers/{serverId}/bots", new { botId }, ct);
    public Task<List<BotCommand>> GetCommands(long serverId, CancellationToken ct = default) => Send<List<BotCommand>>(HttpMethod.Get, $"servers/{serverId}/commands", ct: ct);
    public Task Interact(long channelId, long botId, string command, Dictionary<string, object?> options, CancellationToken ct = default) =>
        Send(HttpMethod.Post, $"channels/{channelId}/interactions", new { botId, command, options }, ct);
    public Task<List<WebhookInfo>> GetWebhooks(long channelId, CancellationToken ct = default) => Send<List<WebhookInfo>>(HttpMethod.Get, $"channels/{channelId}/webhooks", ct: ct);
    public Task<WebhookInfo> CreateWebhook(long channelId, string name, CancellationToken ct = default) => Send<WebhookInfo>(HttpMethod.Post, $"channels/{channelId}/webhooks", new { name }, ct);
    public Task DeleteWebhook(long id, CancellationToken ct = default) => Send(HttpMethod.Delete, $"webhooks/{id}", ct: ct);
    /// <summary>6.3 scena: hand / lower / speak / listen (userId — gdy moderator zmienia komuś).</summary>
    public Task Stage(long channelId, string action, long? userId = null) => Send(HttpMethod.Post, $"channels/{channelId}/stage", userId is null ? new { action } : new { action, userId }, default);
    /// <summary>6.1: wysyła kartę „Mój GibCord ROK” na kanał albo do rozmowy.</summary>
    public Task<Message> ShareWrapped(int year, long channelId, CancellationToken ct = default) => Send<Message>(HttpMethod.Post, $"wrapped/{year}/share", new { channelId }, ct);
    public Task<LoginResult> Login(string username, string password, CancellationToken ct = default) =>
        Send<LoginResult>(HttpMethod.Post, "login", new { username, password }, ct);
    public Task<LoginResult> LoginMfa(string ticket, string code, CancellationToken ct = default) =>
        Send<LoginResult>(HttpMethod.Post, "login/mfa", new { ticket, code = code.Replace(" ", "").Replace("-", "") }, ct);
    public Task Logout(CancellationToken ct = default) => Send(HttpMethod.Post, "logout", ct: ct);
    public Task<LoginResult> Register(string username, string password, string? displayName, string? email, bool acceptTerms = false, CancellationToken ct = default) =>
        Send<LoginResult>(HttpMethod.Post, "register", new { username = username.Trim().TrimStart('@'), password, displayName = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim(), email = string.IsNullOrWhiteSpace(email) ? null : email.Trim(), acceptTerms }, ct);
    // ── 6.7: logowanie kodem z maila (tylko potwierdzony e-mail; odpowiedź zawsze ta sama — nie zdradza, czy konto istnieje) ──
    public Task LoginEmail(string login, CancellationToken ct = default) => Send(HttpMethod.Post, "login/email", new { login = login.Trim() }, ct);
    public Task<LoginResult> LoginEmailCode(string login, string code, CancellationToken ct = default) =>
        Send<LoginResult>(HttpMethod.Post, "login/email/code", new { login = login.Trim(), code = PrivacyText.CodeDigits(code) }, ct);
    // ── 6.7: prywatność i dane, regulamin ──
    public Task<PrivacyInfo> GetPrivacy(CancellationToken ct = default) => Send<PrivacyInfo>(HttpMethod.Get, "me/privacy", ct: ct);
    public Task AcceptTerms(CancellationToken ct = default) => Send(HttpMethod.Post, "me/terms", new { }, ct);
    public Task StartExport(CancellationToken ct = default) => Send(HttpMethod.Post, "me/export", new { }, ct);
    /// <summary>Usunięcie konta za 14 dni (hasło + nazwa konta); zwraca termin (ms).</summary>
    public async Task<long> DeleteAccount(string password, string confirm, CancellationToken ct = default) =>
        (await Send(HttpMethod.Post, "me/delete", new { password, confirm }, ct).ConfigureAwait(false)).Long("deleteAt") ?? 0;
    /// <summary>Paczka danych (ZIP) z nazwą pliku z nagłówka.</summary>
    public async Task<(byte[] Data, string? Name)> DownloadExport(CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "api/v1/me/export/file");
        if (Token is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMinutes(10));
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            string? msg = null; try { msg = JsonDocument.Parse(body).RootElement.Str("error"); } catch { }
            throw new ApiException((int)res.StatusCode, msg ?? "Nie udało się pobrać paczki");
        }
        var name = PrivacyText.FileNameFrom(res.Content.Headers.ContentDisposition?.ToString());
        return (await res.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false), name);
    }
    // ── 6.7: pomoc — zgłoszenia problemów ──
    public async Task<long> SupportSend(string text, string log, object info, CancellationToken ct = default) =>
        (await Send(HttpMethod.Post, "support", new { text, log, info }, ct).ConfigureAwait(false)).Long("id") ?? 0;
    public async Task<List<SupportTicket>> SupportMine(CancellationToken ct = default) =>
        (await Send(HttpMethod.Get, "support/mine", ct: ct).ConfigureAwait(false)).Prop("tickets").To<List<SupportTicket>>() ?? [];
    public Task SupportReply(long id, string text, CancellationToken ct = default) => Send(HttpMethod.Post, $"support/{id}/reply", new { text }, ct);
    /// <summary>GET /api/me — działa też przy bramce e-mail (emailGate:true).</summary>
    public async Task<(User Me, bool EmailGate)> GetMe(CancellationToken ct = default)
    {
        var e = await Send(HttpMethod.Get, "me", ct: ct).ConfigureAwait(false);
        return (e.Prop("me").To<User>() ?? new User(), e.Bool("emailGate") == true);
    }
    public Task ResendEmail(CancellationToken ct = default) => Send(HttpMethod.Post, "email/resend", ct: ct);
    /// <summary>Przesiadka ze starej aplikacji: jednorazowy kod → sesja (bez wpisywania hasła).</summary>
    public Task<LoginResult> RedeemHandoff(string code, CancellationToken ct = default) =>
        Send<LoginResult>(HttpMethod.Post, "auth/handoff/redeem", new { code }, ct);
    /// <summary>Stan. <paramref name="v2"/>: /api/v2/state — z numerem ostatniego zdarzenia (Seq) i sesją bramki.</summary>
    public async Task<(StateResponse State, string Raw)> GetStateRaw(CancellationToken ct = default, bool v2 = false)
    {
        var e = await Send(HttpMethod.Get, v2 ? "v2:state" : "state", ct: ct).ConfigureAwait(false);
        return (e.To<StateResponse>() ?? throw new ApiException(500, "Pusty stan"), e.GetRawText());
    }
    public async Task<StateResponse> GetState(CancellationToken ct = default) => (await GetStateRaw(ct).ConfigureAwait(false)).State;
    public async Task<User> PatchMe(object changes, CancellationToken ct = default) =>
        (await Send(HttpMethod.Patch, "me", changes, ct).ConfigureAwait(false)).Prop("me").To<User>()!;
    public Task<User> GetUser(long id, CancellationToken ct = default) => Send<User>(HttpMethod.Get, $"users/{id}", ct: ct);

    // ── 6.4: profil (ramki, efekty, kolory, wizytówka) ──
    public Task<ProfileCatalog> GetProfileCatalog(CancellationToken ct = default) => Send<ProfileCatalog>(HttpMethod.Get, "profile/catalog", ct: ct);
    public Task<ShowcaseOptions> GetShowcaseOptions(CancellationToken ct = default) => Send<ShowcaseOptions>(HttpMethod.Get, "me/showcase-options", ct: ct);

    // ── 6.9.1: profil na serwerze ──
    public Task<Member> PatchServerProfile(long serverId, Dictionary<string, object?> changes, CancellationToken ct = default) =>
        Send<Member>(HttpMethod.Patch, $"servers/{serverId}/members/@me/profile", changes, ct);
    /// <summary>Moderator czyści cudzy opis, zaimki i baner na swoim serwerze (ramka, efekt, kolory i styl nicku zostają).</summary>
    public Task<Member> ClearMemberProfile(long serverId, long userId, CancellationToken ct = default) =>
        Send<Member>(HttpMethod.Delete, $"servers/{serverId}/members/{userId}/profile", ct: ct);

    // ── 6.9.1: dźwięk wejścia (scope: default, dm albo id serwera) ──
    public Task<EntranceInfo> GetEntrance(CancellationToken ct = default) => Send<EntranceInfo>(HttpMethod.Get, "me/entrance", ct: ct);
    /// <summary>Dokładnie jedno: <paramref name="builtin"/>, <paramref name="soundId"/> albo cisza (oba null).</summary>
    public Task<EntranceInfo> SetEntrance(string scope, string? builtin, long? soundId, CancellationToken ct = default) =>
        Send<EntranceInfo>(HttpMethod.Put, "me/entrance/" + Uri.EscapeDataString(scope), builtin is not null ? new { builtin } : soundId is not null ? (object)new { soundId } : new { off = true }, ct);
    public Task<EntranceInfo> DeleteEntrance(string scope, CancellationToken ct = default) => Send<EntranceInfo>(HttpMethod.Delete, "me/entrance/" + Uri.EscapeDataString(scope), ct: ct);
    public async Task<EntranceInfo> UploadEntrance(string scope, Stream data, string mime, string name, double seconds, CancellationToken ct = default)
    {
        var content = new StreamContent(data);
        content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        var q = $"me/entrance/{Uri.EscapeDataString(scope)}/upload?name={Uri.EscapeDataString(name)}&duration={seconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}";
        return (await SendRaw(HttpMethod.Post, q, content, ct, TimeSpan.FromMinutes(2)).ConfigureAwait(false)).To<EntranceInfo>() ?? throw new ApiException(500, "Pusta odpowiedź serwera");
    }

    // ── 6.4: szyfrowane rozmowy ──
    public Task PutE2eeDevice(string dev, string pub, CancellationToken ct = default) => Send(HttpMethod.Put, "e2ee/device", new { dev, pub }, ct);
    public async Task<Dictionary<long, List<E2ee.E2eeDeviceInfo>>> GetE2eeDevices(IEnumerable<long> userIds, CancellationToken ct = default) =>
        (await Send(HttpMethod.Get, "e2ee/devices?ids=" + string.Join(",", userIds.Distinct()), ct: ct).ConfigureAwait(false)).To<Dictionary<long, List<E2ee.E2eeDeviceInfo>>>() ?? [];

    // ── 6.4: most z Discordem ──
    public Task<BridgesInfo> GetBridges(long serverId, CancellationToken ct = default) => Send<BridgesInfo>(HttpMethod.Get, $"servers/{serverId}/bridges", ct: ct);
    public Task<BridgeCodeInfo> BridgeCode(long channelId, CancellationToken ct = default) => Send<BridgeCodeInfo>(HttpMethod.Post, $"channels/{channelId}/bridge-code", ct: ct);
    public Task<BridgeItem> PatchBridge(long id, bool paused, CancellationToken ct = default) => Send<BridgeItem>(HttpMethod.Patch, $"bridges/{id}", new { paused }, ct);
    public Task DeleteBridge(long id, CancellationToken ct = default) => Send(HttpMethod.Delete, $"bridges/{id}", ct: ct);

    // ── zaplanowane wiadomości i notatki (serwer C#: features.scheduled / features.notes) ──
    public async Task<List<ScheduledMessage>> GetScheduled(CancellationToken ct = default) =>
        (await Send(HttpMethod.Get, "scheduled", ct: ct).ConfigureAwait(false)).Prop("scheduled").To<List<ScheduledMessage>>() ?? [];
    public Task<ScheduledMessage> CreateScheduled(long channelId, string content, long sendAt, IEnumerable<long>? attachments, long? replyTo, long? threadId, CancellationToken ct = default) =>
        Send<ScheduledMessage>(HttpMethod.Post, $"channels/{channelId}/scheduled", new { content, sendAt, attachments = attachments?.ToArray() ?? [], replyTo, threadId }, ct);
    public Task<ScheduledMessage> PatchScheduled(long id, object changes, CancellationToken ct = default) => Send<ScheduledMessage>(HttpMethod.Patch, $"scheduled/{id}", changes, ct);
    public Task DeleteScheduled(long id, CancellationToken ct = default) => Send(HttpMethod.Delete, $"scheduled/{id}", ct: ct);
    public Task SendScheduledNow(long id, CancellationToken ct = default) => Send(HttpMethod.Post, $"scheduled/{id}/send", ct: ct);
    public async Task<Dictionary<long, string>> GetNotes(CancellationToken ct = default)
    {
        var e = await Send(HttpMethod.Get, "notes", ct: ct).ConfigureAwait(false);
        var d = new Dictionary<long, string>();
        if (e.Prop("notes") is { ValueKind: JsonValueKind.Object } o)
            foreach (var p in o.EnumerateObject()) if (long.TryParse(p.Name, out var id) && p.Value.Str("note") is { } n) d[id] = n;
        return d;
    }
    public Task PutNote(long userId, string note, CancellationToken ct = default) => Send(HttpMethod.Put, $"users/{userId}/note", new { note }, ct);

    // ── wiadomości ──
    public Task<List<Message>> GetMessages(long channelId, long? before = null, long? around = null, int limit = 50, long? thread = null, CancellationToken ct = default)
    {
        var q = $"channels/{channelId}/messages?limit={limit}";
        if (thread is long th) q += $"&thread={th}";
        if (before is long b) q += $"&before={b}";
        else if (around is long a) q += $"&around={a}";
        return Send<List<Message>>(HttpMethod.Get, q, ct: ct);
    }
    public Task<Message> SendMessage(long channelId, string content, long? replyTo = null, IReadOnlyList<long>? attachments = null, string? nonce = null,
        long? threadId = null, long? stickerId = null, CancellationToken ct = default) =>
        Send<Message>(HttpMethod.Post, $"channels/{channelId}/messages", new { content, replyTo, attachments = attachments is { Count: > 0 } ? attachments : null, nonce, threadId, stickerId }, ct);
    public Task<Message> EditMessage(long id, string content, CancellationToken ct = default) =>
        Send<Message>(HttpMethod.Patch, $"messages/{id}", new { content }, ct);
    public Task DeleteMessage(long id, CancellationToken ct = default) => Send(HttpMethod.Delete, $"messages/{id}", ct: ct);
    public Task AddReaction(long messageId, string emoji, CancellationToken ct = default, bool super = false) =>
        Send(HttpMethod.Put, $"messages/{messageId}/reactions/{Uri.EscapeDataString(emoji)}" + (super ? "?super=1" : ""), ct: ct); // 6.9.1: super reakcja
    public Task RemoveReaction(long messageId, string emoji, CancellationToken ct = default) =>
        Send(HttpMethod.Delete, $"messages/{messageId}/reactions/{Uri.EscapeDataString(emoji)}", ct: ct);
    public Task MarkRead(long channelId, long messageId, CancellationToken ct = default) =>
        Send(HttpMethod.Post, $"channels/{channelId}/read", new { messageId }, ct);
    public Task PinMessage(long id, CancellationToken ct = default) => Send(HttpMethod.Put, $"messages/{id}/pin", ct: ct);
    public Task UnpinMessage(long id, CancellationToken ct = default) => Send(HttpMethod.Delete, $"messages/{id}/pin", ct: ct);
    public Task VotePoll(long id, IReadOnlyList<long> optionIds, CancellationToken ct = default) => Send(HttpMethod.Put, $"messages/{id}/poll", new { optionIds }, ct);
    public Task ClosePoll(long id, CancellationToken ct = default) => Send(HttpMethod.Post, $"messages/{id}/poll/close", ct: ct);
    public Task<Message> SendPoll(long channelId, string question, IReadOnlyList<string> options, bool multi, int hours, CancellationToken ct = default) =>
        Send<Message>(HttpMethod.Post, $"channels/{channelId}/messages", new { content = "", poll = new { question, options, multi, hours } }, ct);
    /// <summary>Mini-gra: {kind:"dice", count, sides} | {kind:"coin"} | {kind:"pick", options} | {kind:"ttt"|"rps", opponentId}.</summary>
    public Task<Message> CreateGame(long channelId, object body, CancellationToken ct = default) => Send<Message>(HttpMethod.Post, $"channels/{channelId}/games", body, ct);
    /// <summary>Ruch: {cell} (kółko i krzyżyk) albo {choice: kamien|papier|nozyce}.</summary>
    public Task<Message> GameMove(long messageId, object body, CancellationToken ct = default) => Send<Message>(HttpMethod.Post, $"messages/{messageId}/game", body, ct);
    public Task<List<Message>> GetPins(long channelId, CancellationToken ct = default) => Send<List<Message>>(HttpMethod.Get, $"channels/{channelId}/pins", ct: ct);

    /// <summary>Wysyła plik (surowe bajty). Zwraca załącznik do dołączenia do wiadomości.</summary>
    public async Task<Attachment> Upload(Stream data, string name, string? contentType, CancellationToken ct = default)
    {
        var content = new StreamContent(data);
        content.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrEmpty(contentType) ? "application/octet-stream" : contentType);
        // duży plik na wolnym łączu: do 30 minut, powyżej 100 MB (właściciele GibCorda, bez limitu) do 6 godzin — anulowanie i tak działa
        var wait = data.CanSeek && data.Length > 100L * 1024 * 1024 ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(30);
        var e = await SendRaw(HttpMethod.Post, "uploads?name=" + Uri.EscapeDataString(name), content, ct, wait).ConfigureAwait(false);
        return e.To<Attachment>()!;
    }

    // ── „Co nowego” (wydania serwisu) ──
    public Task<System.Text.Json.JsonElement> WhatsNew(CancellationToken ct = default) => Send(HttpMethod.Get, "whatsnew", ct: ct);
    public Task WhatsNewSeen(CancellationToken ct = default) => Send(HttpMethod.Post, "whatsnew/seen", ct: ct);

    // ── blokady, zgłoszenia, moderacja ──
    public Task Block(long userId, CancellationToken ct = default) => Send(HttpMethod.Post, "blocks", new { userId }, ct);
    public Task Unblock(long userId, CancellationToken ct = default) => Send(HttpMethod.Delete, $"blocks/{userId}", ct: ct);
    public Task Report(long messageId, string reason, string? note, CancellationToken ct = default) =>
        Send(HttpMethod.Post, "reports", new { messageId, reason, note = string.IsNullOrWhiteSpace(note) ? null : note.Trim() }, ct);
    public Task Timeout(long serverId, long userId, int minutes, CancellationToken ct = default) => Send(HttpMethod.Post, $"servers/{serverId}/members/{userId}/timeout", new { minutes }, ct);
    public Task Kick(long serverId, long userId, CancellationToken ct = default) => Send(HttpMethod.Delete, $"servers/{serverId}/members/{userId}", ct: ct);
    public Task Ban(long serverId, long userId, string? reason, int deleteMessagesHours, CancellationToken ct = default) =>
        Send(HttpMethod.Post, $"servers/{serverId}/bans", new { userId, reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(), deleteMessagesHours }, ct);
    public Task VoiceModerate(long serverId, long userId, object action, CancellationToken ct = default) => Send(HttpMethod.Post, $"servers/{serverId}/voice-moderation/{userId}", action, ct);
    public Task SetNick(long serverId, long userId, string? nick, CancellationToken ct = default) =>
        Send(HttpMethod.Patch, $"servers/{serverId}/members/{(userId == 0 ? "@me" : userId.ToString())}", new Dictionary<string, object?> { ["nick"] = string.IsNullOrWhiteSpace(nick) ? null : nick.Trim() }, ct);
    public Task UnhideDm(long dmId, CancellationToken ct = default) => Send(HttpMethod.Delete, $"dms/{dmId}/hide", ct: ct);
    public Task<Dm> CreateGroup(IReadOnlyList<long> userIds, CancellationToken ct = default) => Send<Dm>(HttpMethod.Post, "dms", new { userIds }, ct);
    public Task<Dm> RenameGroup(long dmId, string? name, CancellationToken ct = default) =>
        Send<Dm>(HttpMethod.Patch, $"dms/{dmId}", new Dictionary<string, object?> { ["name"] = string.IsNullOrWhiteSpace(name) ? null : name.Trim() }, ct);
    public Task<Dm> AddToGroup(long dmId, long userId, CancellationToken ct = default) => Send<Dm>(HttpMethod.Post, $"dms/{dmId}/members", new { userId }, ct);
    public Task RemoveFromGroup(long dmId, long userId, CancellationToken ct = default) => Send(HttpMethod.Delete, $"dms/{dmId}/members/{(userId == 0 ? "@me" : userId.ToString())}", ct: ct);

    /// <summary>Obrazek wysyłany jako surowe bajty (ikona grupy / serwera, awatar, baner).</summary>
    public async Task<System.Text.Json.JsonElement> PostImage(string path, Stream data, string? contentType, CancellationToken ct = default)
    {
        var content = new StreamContent(data);
        content.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrEmpty(contentType) ? "application/octet-stream" : contentType);
        return await SendRaw(HttpMethod.Post, path, content, ct, TimeSpan.FromMinutes(5)).ConfigureAwait(false);
    }
    public Task<System.Text.Json.JsonElement> DeleteJson(string path, object? body = null, CancellationToken ct = default) => Send(HttpMethod.Delete, path, body, ct);
    public Task<System.Text.Json.JsonElement> PatchJson(string path, object body, CancellationToken ct = default) => Send(HttpMethod.Patch, path, body, ct);
    public Task<System.Text.Json.JsonElement> PostJson(string path, object? body = null, CancellationToken ct = default) => Send(HttpMethod.Post, path, body, ct);
    public Task<System.Text.Json.JsonElement> PutJson(string path, object? body = null, CancellationToken ct = default) => Send(HttpMethod.Put, path, body, ct);

    // ── wydarzenia ──
    public Task<List<ServerEvent>> GetEvents(long serverId, CancellationToken ct = default) => Send<List<ServerEvent>>(HttpMethod.Get, $"servers/{serverId}/events", ct: ct);
    public Task<ServerEvent> CreateEvent(long serverId, object body, CancellationToken ct = default) => Send<ServerEvent>(HttpMethod.Post, $"servers/{serverId}/events", body, ct);
    public Task<ServerEvent> PatchEvent(long id, object body, CancellationToken ct = default) => Send<ServerEvent>(HttpMethod.Patch, $"events/{id}", body, ct);
    public Task DeleteEvent(long id, CancellationToken ct = default) => Send(HttpMethod.Delete, $"events/{id}", ct: ct);
    public Task<ServerEvent> Rsvp(long id, bool on, CancellationToken ct = default) => Send<ServerEvent>(on ? HttpMethod.Put : HttpMethod.Delete, $"events/{id}/rsvp", ct: ct);

    /// <summary>Surowe bajty z API (np. podgląd transmisji — wymaga tokenu, więc nie przez zwykły adres obrazka).</summary>
    public async Task<byte[]> GetBytes(string path, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "api/v1/" + path.TrimStart('/'));
        if (Token is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        using var res = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode) throw new ApiException((int)res.StatusCode, "Brak podglądu");
        return await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    // ── wyszukiwarka ──
    public Task<SearchResult> Search(SearchQuery q, CancellationToken ct = default) => Send<SearchResult>(HttpMethod.Get, "search?" + q.ToQueryString(), ct: ct);

    // ── GIF-y ──
    public Task<GifPage> GifsTrending(string? pos = null, int limit = 24, CancellationToken ct = default) =>
        Send<GifPage>(HttpMethod.Get, $"gifs/trending?limit={limit}" + (pos is null ? "" : "&pos=" + Uri.EscapeDataString(pos)), ct: ct);
    public Task<GifPage> GifsSearch(string q, string? pos = null, int limit = 24, CancellationToken ct = default) =>
        Send<GifPage>(HttpMethod.Get, $"gifs/search?limit={limit}&q={Uri.EscapeDataString(q)}" + (pos is null ? "" : "&pos=" + Uri.EscapeDataString(pos)), ct: ct);
    public Task<List<GifItem>> GifFavorites(CancellationToken ct = default) => Send<List<GifItem>>(HttpMethod.Get, "gifs/favorites", ct: ct);
    public Task AddGifFavorite(GifItem g, CancellationToken ct = default) =>
        Send(HttpMethod.Put, "gifs/favorites", new { url = g.Url, preview = g.Preview ?? g.Url, width = g.Width ?? 0, height = g.Height ?? 0 }, ct);
    public Task RemoveGifFavorite(string url, CancellationToken ct = default) => Send(HttpMethod.Delete, "gifs/favorites", new { url }, ct);

    // ── wątki (serwer 5.10) ──
    public async Task<(ThreadInfo Thread, Message? Starter)> GetThread(long id, CancellationToken ct = default)
    {
        var e = await Send(HttpMethod.Get, $"threads/{id}", ct: ct).ConfigureAwait(false);
        return (e.Prop("thread").To<ThreadInfo>() ?? throw new ApiException(404, "Nie ma takiego wątku"), e.Prop("starter").To<Message>());
    }
    public Task<ThreadInfo> CreateThread(long messageId, string? name, CancellationToken ct = default) =>
        Send<ThreadInfo>(HttpMethod.Post, $"messages/{messageId}/thread", new { name = string.IsNullOrWhiteSpace(name) ? null : name.Trim() }, ct);
    public async Task<(List<ThreadInfo> Threads, int ArchivedCount)> GetThreads(long channelId, bool archived = false, CancellationToken ct = default)
    {
        var e = await Send(HttpMethod.Get, $"channels/{channelId}/threads" + (archived ? "?archived=1" : ""), ct: ct).ConfigureAwait(false);
        return (e.Prop("threads").To<List<ThreadInfo>>() ?? [], (int)(e.Long("archivedCount") ?? 0));
    }
    public Task<ThreadInfo> PatchThread(long id, object changes, CancellationToken ct = default) => Send<ThreadInfo>(HttpMethod.Patch, $"threads/{id}", changes, ct);
    public Task DeleteThread(long id, CancellationToken ct = default) => Send(HttpMethod.Delete, $"threads/{id}", ct: ct);
    public Task<ThreadInfo> FollowThread(long id, bool on, CancellationToken ct = default) => Send<ThreadInfo>(on ? HttpMethod.Put : HttpMethod.Delete, $"threads/{id}/follow", ct: ct);
    public Task MarkThreadRead(long id, long messageId, CancellationToken ct = default) => Send(HttpMethod.Post, $"threads/{id}/read", new { messageId }, ct);

    // ── rozmowy prywatne, znajomi ──
    public Task<Dm> OpenDm(long userId, CancellationToken ct = default) => Send<Dm>(HttpMethod.Post, "dms", new { userId }, ct);
    public Task AddFriend(string username, CancellationToken ct = default) => Send(HttpMethod.Post, "friends", new { username = username.Trim().TrimStart('@') }, ct);
    public Task AcceptFriend(long userId, CancellationToken ct = default) => Send(HttpMethod.Post, $"friends/{userId}/accept", ct: ct);
    public Task RemoveFriend(long userId, CancellationToken ct = default) => Send(HttpMethod.Delete, $"friends/{userId}", ct: ct);

    // ── serwery, zaproszenia, powiadomienia ──
    public async Task<string> CreateInvite(long serverId, CancellationToken ct = default) =>
        (await Send(HttpMethod.Post, $"servers/{serverId}/invites", ct: ct).ConfigureAwait(false)).Str("code") ?? "";
    /// <summary>6.9: zaproszenie razem z własnym linkiem serwera (vanity — null, gdy nie ustawiony).</summary>
    public async Task<(string Code, string? Vanity)> CreateInviteFull(long serverId, CancellationToken ct = default)
    {
        var e = await Send(HttpMethod.Post, $"servers/{serverId}/invites", ct: ct).ConfigureAwait(false);
        return (e.Str("code") ?? "", e.Str("vanity"));
    }
    public async Task<InviteInfo> GetInvite(string code, CancellationToken ct = default) =>
        (await Send(HttpMethod.Get, "invites/" + Uri.EscapeDataString(code), ct: ct).ConfigureAwait(false)).Prop("server").To<InviteInfo>() ?? throw new ApiException(404, "Zaproszenie nie działa");
    public Task<Server> JoinInvite(string code, CancellationToken ct = default) => Send<Server>(HttpMethod.Post, $"invites/{Uri.EscapeDataString(code)}/join", ct: ct);
    public Task<Server> CreateServer(string name, CancellationToken ct = default) => Send<Server>(HttpMethod.Post, "servers", new { name }, ct);
    public Task LeaveServer(long serverId, CancellationToken ct = default) => Send(HttpMethod.Post, $"servers/{serverId}/leave", ct: ct);
    /// <summary>scope: server | channel | dm. Null czyści wartość (dziedziczenie).</summary>
    public Task SetNotify(string scope, long id, string? level, long? mutedUntil, CancellationToken ct = default) =>
        Send(HttpMethod.Put, $"notify/{scope}/{id}", new Dictionary<string, object?> { ["level"] = level, ["mutedUntil"] = mutedUntil }, ct);
    public Task ForgotPassword(string login, CancellationToken ct = default) => Send(HttpMethod.Post, "password/forgot", new { login }, ct);
    public Task HideDm(long dmId, CancellationToken ct = default) => Send(HttpMethod.Post, $"dms/{dmId}/hide", ct: ct);

    // ── głos (LiveKit) ──
    /// <summary>Świeży token do serwera głosu — działa tylko, gdy jesteśmy na tym kanale (voice_state).</summary>
    public async Task<Voice.VoiceMedia?> VoiceToken(long channelId, CancellationToken ct = default) =>
        Voice.VoiceMediaJson.Parse(await Send(HttpMethod.Post, "voice/token", new { channelId }, ct).ConfigureAwait(false));

    public void Dispose() => _http.Dispose();
}
