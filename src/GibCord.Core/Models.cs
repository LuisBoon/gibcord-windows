using System.Text.Json;
using System.Text.Json.Serialization;

namespace GibCord.Core;

// Obiekty API GibCorda (opis: /opt/dc/API.md, sekcja 5). Nazwy pól jak w JSON (camelCase).
// Nieznane pola są pomijane, więc nowsze wersje serwera nie psują aplikacji.

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new SafeElementConverter(), new LooseBoolConverter() },
    };

    /// <summary>
    /// Pola tak/nie odporne na inny kształt z serwera: liczba (0 = nie), napis („now”, „bg” = tak; „”, „0”, „false” = nie), null = nie.
    /// Panel admina dostaje np. online: "now" | "bg" | null — wcześniej cała lista kont kończyła się błędem „could not be converted to System.Boolean”.
    /// </summary>
    sealed class LooseBoolConverter : JsonConverter<bool>
    {
        public override bool HandleNull => true;
        public override bool Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => r.TokenType switch
        {
            JsonTokenType.True => true,
            JsonTokenType.False or JsonTokenType.Null => false,
            JsonTokenType.Number => r.TryGetDouble(out var d) && d != 0,
            JsonTokenType.String => r.GetString() is { Length: > 0 } s && s != "0" && !s.Equals("false", StringComparison.OrdinalIgnoreCase),
            _ => SkipFalse(ref r),
        };
        static bool SkipFalse(ref Utf8JsonReader r) { r.Skip(); return false; }
        public override void Write(Utf8JsonWriter w, bool v, JsonSerializerOptions o) => w.WriteBooleanValue(v);
    }

    /// <summary>Puste pole JsonElement (np. brak ankiety) zapisujemy jako null zamiast wyjątku.</summary>
    sealed class SafeElementConverter : JsonConverter<JsonElement>
    {
        public override JsonElement Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => JsonElement.ParseValue(ref reader);
        public override void Write(Utf8JsonWriter writer, JsonElement value, JsonSerializerOptions options)
        {
            if (value.ValueKind == JsonValueKind.Undefined) writer.WriteNullValue(); else value.WriteTo(writer);
        }
    }

    public static T? To<T>(this JsonElement e) => e.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? default : e.Deserialize<T>(Options);
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);

    public static long? Long(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : null;
    public static string? Str(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    public static bool? Bool(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
    public static JsonElement Prop(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;
}

public sealed class User
{
    public long Id { get; set; }
    public string Username { get; set; } = "";
    public string? DisplayName { get; set; }
    public string? Avatar { get; set; }
    public string? Color { get; set; }
    public string Status { get; set; } = "offline";
    public string? CustomStatus { get; set; }
    public bool Online { get; set; }
    public long CreatedAt { get; set; }
    public string? Pronouns { get; set; }
    public string? Bio { get; set; }
    public string? Banner { get; set; }
    public string? BannerImage { get; set; }
    public List<string> Badges { get; set; } = [];
    public bool Staff { get; set; }
    /// <summary>6.4: "bot" albo "webhook" (null = człowiek).</summary>
    public string? Bot { get; set; }
    public string? Birthday { get; set; }
    public bool BirthdayToday { get; set; }
    public Activity? Activity { get; set; }
    public JsonElement Game { get; set; }
    /// <summary>6.4: ramka wokół awatara (id z katalogu, SVG z /dekor/&lt;id&gt;.svg) albo null.</summary>
    public string? Decor { get; set; }
    /// <summary>6.4: efekt przy otwarciu karty profilu (konfetti, snieg, iskry, serca, babelki) albo null.</summary>
    public string? ProfileFx { get; set; }
    /// <summary>6.4: kolory karty profilu [góra, dół] (#rrggbb) albo null.</summary>
    public List<string>? ProfileTheme { get; set; }
    /// <summary>6.4: wizytówka (do 3 kafelków) — tylko w GET /api/users/:id i „me”.</summary>
    public List<ShowcaseTile>? Showcase { get; set; }
    /// <summary>6.9.1: styl nicku (czcionka, kolory, efekt) albo null = zwykły.</summary>
    public NameStyle? NameStyle { get; set; }

    // tylko w „me”
    public bool IsAdmin { get; set; }
    public string? Email { get; set; }
    public bool EmailVerified { get; set; }
    public bool Mfa { get; set; }
    public int MfaBackupLeft { get; set; }
    public string? PendingEmail { get; set; }
    public bool BirthdayShowAge { get; set; }
    public bool ShowActivity { get; set; }
    public bool ShowGames { get; set; }
    public bool SpotifyConnected { get; set; }
    public string? PasswordIssue { get; set; }
    public JsonElement Settings { get; set; }
    /// <summary>6.7: wersja zaakceptowanego regulaminu i obecna (okno „Regulamin GibCorda”, gdy Terms &lt; TermsCurrent).</summary>
    public int Terms { get; set; }
    public int TermsCurrent { get; set; }
    /// <summary>6.7: konto zaplanowane do usunięcia (ms) — zalogowanie w ciągu 14 dni to anuluje.</summary>
    public long? DeleteAt { get; set; }

    [JsonIgnore] public string Name => string.IsNullOrWhiteSpace(DisplayName) ? Username : DisplayName!;
    [JsonIgnore] public string? GameName => Game.Str("name");
    /// <summary>Płytka kopia (np. profil widziany na serwerze) — oryginału nie ruszamy.</summary>
    public User Copy() => (User)MemberwiseClone();
}

public sealed class Activity
{
    public string? Type { get; set; }
    public string? Title { get; set; }
    public JsonElement Artists { get; set; }
    public string? Album { get; set; }
    public string? Image { get; set; }
    public string? Url { get; set; }
    public long DurationMs { get; set; }
    public long ProgressMs { get; set; }
    public bool IsPlaying { get; set; }
    public long At { get; set; }

    [JsonIgnore]
    public string ArtistText => Artists.ValueKind switch
    {
        JsonValueKind.Array => string.Join(", ", Artists.EnumerateArray().Select(a => a.ValueKind == JsonValueKind.String ? a.GetString() : a.Str("name")).Where(s => !string.IsNullOrEmpty(s))),
        JsonValueKind.String => Artists.GetString() ?? "",
        _ => "",
    };
}

public sealed class Role
{
    public long Id { get; set; }
    public long ServerId { get; set; }
    public string Name { get; set; } = "";
    public string? Color { get; set; }
    public long Permissions { get; set; }
    public int Position { get; set; }
    public bool Hoist { get; set; }
    public bool Mentionable { get; set; }
    public string? Icon { get; set; }
    public bool SelfAssignable { get; set; }
    public string? Group { get; set; }
    public string? Description { get; set; }
}

public sealed class Member
{
    public long UserId { get; set; }
    public long JoinedAt { get; set; }
    public List<long> RoleIds { get; set; } = [];
    public long? TimeoutUntil { get; set; }
    public string? Nick { get; set; }
    public string? Avatar { get; set; }
    public int Level { get; set; }

    // 6.9.1: profil na tym serwerze — pola są tylko, gdy ustawione (null = jak w profilu ogólnym). Uwaga: tu Banner = obrazek, BannerColor = kolor.
    public string? Banner { get; set; }
    public string? BannerColor { get; set; }
    public string? Bio { get; set; }
    public string? Pronouns { get; set; }
    /// <summary>Ramka; „none” = na tym serwerze bez ramki.</summary>
    public string? Decor { get; set; }
    /// <summary>Efekt karty; „none” = na tym serwerze bez efektu.</summary>
    public string? ProfileFx { get; set; }
    public List<string>? ProfileTheme { get; set; }
    /// <summary>Styl nicku na tym serwerze; same wartości domyślne = tutaj zwykły nick.</summary>
    public NameStyle? NameStyle { get; set; }
    public Member Copy() => (Member)MemberwiseClone();
}

public sealed class Category
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public int Position { get; set; }
    public List<PermOverride> Overrides { get; set; } = [];
}

/// <summary>Nadpisanie uprawnień kanału / kategorii: type everyone (id 0) | role | member.</summary>
public sealed class PermOverride
{
    public string Type { get; set; } = "everyone";
    public long Id { get; set; }
    public long Allow { get; set; }
    public long Deny { get; set; }
}

public sealed class Channel
{
    public long Id { get; set; }
    public long ServerId { get; set; }
    public string Type { get; set; } = "text";
    public string Name { get; set; } = "";
    public string? Topic { get; set; }
    public int Position { get; set; }
    public long? LastMessageId { get; set; }
    public long? CategoryId { get; set; }
    public int Slowmode { get; set; }
    public bool Readonly { get; set; }
    public string? Kind { get; set; }
    public int Bitrate { get; set; }
    public int UserLimit { get; set; }
    public string? MaxStream { get; set; }
    /// <summary>6.9: najwyższa jakość kamery na kanale — „720p” (zwykle) albo „360p” (serwer ma zajęte łącze). null = serwer sprzed 6.9.</summary>
    public string? MaxCamera { get; set; }
    /// <summary>6.2: moderator wyłączył efekty głosu na tym kanale.</summary>
    public bool FxOff { get; set; }
    public List<PermOverride> Overrides { get; set; } = [];
    /// <summary>6.4: kanał połączony z kanałem na Discordzie (most).</summary>
    public ChannelBridge? Bridge { get; set; }
    /// <summary>
    /// 6.8: kanał głosowy szyfrowany od końca do końca (głos, kamera, transmisje). null — serwer jeszcze tego nie zna (sprzed 6.8).
    /// Zmiana działa od następnej rozmowy: czy trwająca rozmowa jest szyfrowana, mówi voice_state (<see cref="Store.VoiceE2ee"/>).
    /// </summary>
    public bool? E2ee { get; set; }

    [JsonIgnore] public bool IsVoice => Type == "voice";
    /// <summary>6.8: szyfrowany kanał głosowy (kłódka przy nazwie).</summary>
    [JsonIgnore] public bool IsE2ee => IsVoice && E2ee == true;
    /// <summary>6.3: scena — kanał głosowy, gdzie mówią tylko osoby na scenie.</summary>
    [JsonIgnore] public bool IsStage => Type == "voice" && Kind == "stage";
    [JsonIgnore] public bool IsCardChannel => Kind is "announce" or "changelog";
}

public sealed class Emoji
{
    public long Id { get; set; }
    public long ServerId { get; set; }
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public bool Animated { get; set; }
}

/// <summary>
/// 6.9: emoji znane z wiadomości i reakcji (pole „emojis” od serwera 6.9) — także z serwerów, na których mnie nie ma, i z rozmów prywatnych.
/// Id emoji jest jedno na cały GibCord, więc pamięć jest wspólna dla aplikacji; <see cref="Store.EmojiById"/> zagląda tu, gdy emoji nie ma
/// na żadnym moim serwerze. Uzupełnia się sama przy odczycie wiadomości (setter <see cref="Message.Emojis"/>).
/// </summary>
public static class EmojiCache
{
    static readonly System.Collections.Concurrent.ConcurrentDictionary<long, Emoji> Map = new();
    public static void Learn(IEnumerable<Emoji>? list)
    {
        if (list is null) return;
        foreach (var e in list) if (e is { Id: > 0 } && !string.IsNullOrEmpty(e.Url)) Map[e.Id] = e;
    }
    public static Emoji? Get(long id) => Map.TryGetValue(id, out var e) ? e : null;
}

public sealed class MyPerms
{
    public long Server { get; set; }
    public Dictionary<long, long> Channels { get; set; } = [];
}

public sealed class Server
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string? Icon { get; set; }
    public long OwnerId { get; set; }
    public bool Official { get; set; }
    public string? Description { get; set; }
    public long BasePermissions { get; set; }
    public List<Role> Roles { get; set; } = [];
    public List<Category> Categories { get; set; } = [];
    public List<Channel> Channels { get; set; } = [];
    public List<Member> Members { get; set; } = [];
    public List<Emoji> Emojis { get; set; } = [];
    public List<Sticker> Stickers { get; set; } = [];
    public List<Sound> Sounds { get; set; } = [];
    public List<ServerEvent> Events { get; set; } = [];
    public MyPerms? MyPerms { get; set; }
    public long CreatedAt { get; set; }
    public bool Levels { get; set; }
    public bool LevelMessages { get; set; }
    public List<long> AutoRoleIds { get; set; } = [];
    public long? LevelChannelId { get; set; }
    public string? Banner { get; set; }
    /// <summary>6.9.1: style nicków na tym serwerze (wyłączone = nick jak dotąd, w kolorze roli). Starszy serwer nie zna pola = włączone.</summary>
    public bool NameStyles { get; set; } = true;
    /// <summary>6.9.1: dźwięki wejścia na tym serwerze.</summary>
    public bool EntranceSounds { get; set; } = true;
}

/// <summary>Wydarzenie serwera (v3): zaplanowane → trwa → zakończone / odwołane.</summary>
public sealed class ServerEvent
{
    public long Id { get; set; }
    public long ServerId { get; set; }
    public long? ChannelId { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public long StartAt { get; set; }
    public long? EndAt { get; set; }
    public string? Location { get; set; }
    public long CreatorId { get; set; }
    public List<long> Rsvp { get; set; } = [];
    public string Status { get; set; } = "scheduled";

    [JsonIgnore] public bool Active => Status == "active";
    [JsonIgnore] public bool Open => Status is "scheduled" or "active";
}

public sealed class Sound
{
    public long Id { get; set; }
    public long ServerId { get; set; }
    public string Name { get; set; } = "";
    public string? Emoji { get; set; }
    public string Url { get; set; } = "";
    public double Volume { get; set; } = 1;
}

/// <summary>Serwer z zaproszenia (GET /api/invites/:code) — do karty „Dołącz”.</summary>
public sealed class InviteInfo
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string? Icon { get; set; }
    public string? Banner { get; set; }
    public string? Description { get; set; }
    public long CreatedAt { get; set; }
    public int MemberCount { get; set; }
    public int OnlineCount { get; set; }
}

/// <summary>Wynik wyszukiwania wiadomości (GET /api/search).</summary>
public sealed class SearchResult
{
    public int Total { get; set; }
    public List<Message> Messages { get; set; } = [];
    public Dictionary<long, SearchChannel> Channels { get; set; } = [];
    public Dictionary<long, User> Users { get; set; } = [];
}

public sealed class SearchChannel
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public long? ServerId { get; set; }
    public string? Type { get; set; }
}

/// <summary>Zapytanie: tekst + filtry (od:@ktoś, ma:zdjęcie) + zakres (kanał / serwer / rozmowy prywatne / wszędzie).</summary>
public sealed record SearchQuery(string Text, long? AuthorId = null, string? Has = null, long? ChannelId = null, long? ServerId = null, bool Dms = false, int Offset = 0)
{
    public string ToQueryString()
    {
        var q = new List<string> { "limit=25", "offset=" + Offset };
        if (!string.IsNullOrWhiteSpace(Text)) q.Add("q=" + Uri.EscapeDataString(Text.Trim()));
        if (AuthorId is long a) q.Add("authorId=" + a);
        if (!string.IsNullOrEmpty(Has)) q.Add("has=" + Has);
        if (ChannelId is long c) q.Add("channelId=" + c);
        else if (ServerId is long s) q.Add("serverId=" + s);
        else if (Dms) q.Add("scope=dms");
        return string.Join("&", q);
    }

    public bool IsEmpty => string.IsNullOrWhiteSpace(Text) && AuthorId is null && Has is null;
}

/// <summary>Wspólne oglądanie w pokoju (YouTube albo film MP4/WebM z czatu), z kolejką.</summary>
public sealed class WatchItem
{
    public string Kind { get; set; } = "yt";      // yt | file
    public string? VideoId { get; set; }
    public string? Url { get; set; }
    public long? UploadId { get; set; }
    public string? Title { get; set; }
    public string? Qid { get; set; }
    public long By { get; set; }
    /// <summary>6.2 radio: plik muzyczny z czatu (bez obrazu).</summary>
    public bool Audio { get; set; }
}

public sealed class WatchState
{
    public string Kind { get; set; } = "yt";
    public string? VideoId { get; set; }
    public string? Url { get; set; }
    public long? UploadId { get; set; }
    public string? Title { get; set; }
    public string State { get; set; } = "paused"; // playing | paused
    public double Position { get; set; }
    public long UpdatedAt { get; set; }
    public long By { get; set; }
    public long AddedBy { get; set; }
    public string? Key { get; set; }
    public List<long> Skip { get; set; } = [];
    public bool Ended { get; set; }
    public List<WatchItem> Queue { get; set; } = [];
    /// <summary>6.2: "radio" (sama muzyka, słuchają wszyscy w rozmowie) albo "video" / null (wspólne oglądanie).</summary>
    public string? Mode { get; set; }
    public bool Audio { get; set; }
    public string? Session { get; set; }

    [JsonIgnore] public bool Radio => Mode == "radio";
    [JsonIgnore] public bool Playing => State == "playing" && !Ended;
    /// <summary>Gdzie teraz jesteśmy w filmie (pozycja + czas od ostatniej zmiany, gdy gra).</summary>
    public double Now(long nowMs) => Playing ? Position + Math.Max(0, nowMs - UpdatedAt) / 1000.0 : Position;
    [JsonIgnore] public string Ident => Kind == "file" ? "f:" + (Url ?? "") : "y:" + (VideoId ?? "");
}

public sealed record SoundPlay(long ChannelId, long UserId, string Url, double Volume, string Label);

/// <summary>GIF z wyszukiwarki (GIPHY przez serwer) albo z ulubionych.</summary>
public sealed class GifItem
{
    public string? Id { get; set; }
    public string? Title { get; set; }
    public string Url { get; set; } = "";
    public string? Mp4 { get; set; }
    public string? Preview { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public long CreatedAt { get; set; }

    /// <summary>Treść wiadomości z GIF-em: adres + rozmiar (#SZERxWYS), żeby czat od razu zostawił miejsce.</summary>
    [JsonIgnore] public string MessageText => Url + (Width > 0 && Height > 0 ? $"#{Width}x{Height}" : "");
}

public sealed class GifPage
{
    public bool Enabled { get; set; } = true;
    public string? Provider { get; set; }
    public string? Next { get; set; }
    public List<GifItem> Results { get; set; } = [];
}

public sealed class Dm
{
    public long Id { get; set; }
    public string Type { get; set; } = "dm";
    public List<long> UserIds { get; set; } = [];
    public long? LastMessageId { get; set; }
    public string? Name { get; set; }
    public string? Icon { get; set; }
    public long? OwnerId { get; set; }
    public long? HiddenAt { get; set; }

    [JsonIgnore] public bool IsGroup => Type == "group";
}

public sealed class ReplyRef
{
    public long Id { get; set; }
    public long AuthorId { get; set; }
    public string? Content { get; set; }
}

/// <summary>Wiadomość zaplanowana („Wyślij później”) — wysyła serwer o czasie (serwer C#, funkcja „scheduled”).</summary>
public sealed class ScheduledMessage
{
    public long Id { get; set; }
    public long ChannelId { get; set; }
    public long? ThreadId { get; set; }
    public long? ReplyTo { get; set; }
    public string Content { get; set; } = "";
    public List<Attachment> Attachments { get; set; } = [];
    public long SendAt { get; set; }
    public long CreatedAt { get; set; }
    public string Status { get; set; } = "pending";
    public string? Error { get; set; }
    public bool Failed => Status == "failed";
    /// <summary>Klucz okna czatu: kanał albo -wątek (jak ChatView.Key).</summary>
    public long Key => ThreadId is long t and > 0 ? -t : ChannelId;
}

public sealed class Attachment
{
    public long Id { get; set; }
    public string Url { get; set; } = "";
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public string Mime { get; set; } = "";
    public int? Width { get; set; }
    public int? Height { get; set; }
    /// <summary>BlurHash: rozmyta wersja zdjęcia do pokazania, zanim się wczyta (liczy serwer 6.0).</summary>
    public string? Preview { get; set; }

    /// <summary>6.6: film — klatka podglądu z serwera, „w trakcie przerabiania”, długość, oryginał do pobrania.</summary>
    public string? Poster { get; set; }
    public bool Processing { get; set; }
    public double? Duration { get; set; }
    public AttachmentOriginal? Original { get; set; }

    [JsonIgnore] public bool IsImage => Mime is "image/png" or "image/jpeg" or "image/jpg" or "image/gif" or "image/webp" or "image/bmp" or "image/avif";
}

/// <summary>6.6: oryginał przerobionego filmu (np. .mov z iPhone'a), do pobrania.</summary>
public sealed class AttachmentOriginal
{
    public string Url { get; set; } = "";
    public string? Name { get; set; }
    public long? Size { get; set; }
}

public sealed class Reaction
{
    public string Emoji { get; set; } = "";
    public List<long> UserIds { get; set; } = [];
    /// <summary>6.9.1: kto dał super reakcję (pole tylko, gdy ktoś dał).</summary>
    public List<long>? SuperIds { get; set; }
    [JsonIgnore] public bool IsSuper => SuperIds is { Count: > 0 };
}

public sealed class Sticker
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
}

public sealed class Message
{
    public long Id { get; set; }
    public long ChannelId { get; set; }
    public long AuthorId { get; set; }
    public string Content { get; set; } = "";
    public long? ThreadId { get; set; }
    public JsonElement Thread { get; set; }
    public long CreatedAt { get; set; }
    public long? EditedAt { get; set; }
    public ReplyRef? ReplyTo { get; set; }
    public List<Attachment> Attachments { get; set; } = [];
    public List<Reaction> Reactions { get; set; } = [];
    public List<long> Mentions { get; set; } = [];
    public bool MentionEveryone { get; set; }
    public List<long> MentionRoles { get; set; } = [];
    public long? PinnedAt { get; set; }
    public JsonElement RefId { get; set; }
    public JsonElement Poll { get; set; }
    public JsonElement Game { get; set; }
    public Sticker? Sticker { get; set; }
    public JsonElement Card { get; set; }
    /// <summary>6.4: odpowiedź bota na komendę — {userId, command}.</summary>
    public JsonElement Interaction { get; set; }
    /// <summary>Karta automoderacji (wiadomość typu „automod” na kanale powiadomień).</summary>
    public JsonElement Automod { get; set; }
    /// <summary>6.4: wiadomość z mostu — nazwa i awatar osoby z Discorda (autor to konto systemowe „Discord”).</summary>
    public MessageExt? Ext { get; set; }
    /// <summary>6.9: dane własnych emoji z treści i reakcji (id, nazwa, animowane, adres) — dzięki nim widać emoji z cudzych serwerów.</summary>
    public List<Emoji>? Emojis { get => _emojis; set { _emojis = value; EmojiCache.Learn(value); } }
    List<Emoji>? _emojis;
    public string? Nonce { get; set; }
    public string Type { get; set; } = "default";

    // tylko po stronie aplikacji: wiadomość wysyłana / nieudana
    [JsonIgnore] public SendState Send { get; set; }

    /// <summary>Linijka systemowa (dołączenie, przypięcie…). Mini-gra (typ „game” z danymi gry) to zwykła wiadomość z kartą, w którą da się grać.</summary>
    [JsonIgnore] public bool IsSystem => Type != "default" && !IsGame;
    [JsonIgnore] public bool IsGame => Type == "game" && Game.ValueKind == JsonValueKind.Object;
    /// <summary>Gdzie leży na liście: kanał / rozmowa albo wątek (klucz ujemny).</summary>
    [JsonIgnore] public long Key => ThreadId is long t ? -t : ChannelId;
    [JsonIgnore] public long? RefIdLong => RefId.ValueKind == JsonValueKind.Number && RefId.TryGetInt64(out var l) ? l : RefId.ValueKind == JsonValueKind.String && long.TryParse(RefId.GetString(), out var p) ? p : null;
    [JsonIgnore] public bool HasCard => Card.ValueKind == JsonValueKind.Object && Card.Str("title") is { Length: > 0 };
    /// <summary>6.4: wiadomość przyszła z Discorda przez most.</summary>
    [JsonIgnore] public bool FromDiscord => Ext?.Discord == true;
    /// <summary>Ta sama osoba co w <paramref name="o"/> (do sklejania kolejnych wiadomości) — przy moście także ta sama nazwa z Discorda.</summary>
    public bool SameSender(Message o) => AuthorId == o.AuthorId && FromDiscord == o.FromDiscord && (!FromDiscord || Ext!.Name == o.Ext!.Name);
}

public enum SendState { Sent, Pending, Failed, Queued }

/// <summary>Wątek: boczna rozmowa przy jednej wiadomości kanału (serwer 5.10). Wiadomości leżą na kanale-rodzicu z threadId.</summary>
public sealed class ThreadInfo
{
    public long Id { get; set; }
    public long ChannelId { get; set; }
    public long ServerId { get; set; }
    public long MessageId { get; set; }
    public string Name { get; set; } = "Wątek";
    public long CreatorId { get; set; }
    public bool Locked { get; set; }
    public long CreatedAt { get; set; }
    public long LastAt { get; set; }
    public int Count { get; set; }
    public long? LastMessageId { get; set; }
    public List<long> LastAuthors { get; set; } = [];
    public bool Archived { get; set; }
    // tylko dla mnie (threadView); w thread_update ich nie ma — wtedy zostają stare
    public bool? Following { get; set; }
    public long? LastRead { get; set; }

    /// <summary>Klucz okna wiadomości wątku w <see cref="Store.Windows"/> (ujemny, żeby nie zderzył się z id kanału).</summary>
    [JsonIgnore] public long Key => -Id;
    [JsonIgnore] public bool Unread => Following == true && (LastMessageId ?? 0) > (LastRead ?? 0);
}

public sealed class VoiceMember
{
    public long UserId { get; set; }
    public bool Muted { get; set; }
    public bool Deafened { get; set; }
    public bool Streaming { get; set; }
    public bool Video { get; set; }
    public bool ServerMuted { get; set; }
    public bool ServerDeafened { get; set; }
    public bool Suppressed { get; set; }
    /// <summary>6.3 scena: null = zwykły kanał głosowy; true = na scenie, false = na widowni.</summary>
    public bool? Speaker { get; set; }
    /// <summary>6.3 scena: kiedy podniesiona ręka (null = opuszczona).</summary>
    public long? HandAt { get; set; }
    /// <summary>6.2 zmieniacz głosu: efekt osoby (robot, gibek, olbrzym, jaskinia, radio) albo null.</summary>
    public string? Fx { get; set; }
}

public sealed class Friend
{
    public long UserId { get; set; }
    public string Status { get; set; } = "friends"; // friends | incoming | outgoing
    public long Since { get; set; }
}

public sealed class NotifySetting
{
    public string? Level { get; set; }       // all | mentions | none
    public long? MutedUntil { get; set; }
}

public sealed class NotifyState
{
    public Dictionary<long, NotifySetting> Servers { get; set; } = [];
    public Dictionary<long, NotifySetting> Channels { get; set; } = [];
    public Dictionary<long, NotifySetting> Dms { get; set; } = [];
}

public sealed class Announcement
{
    public string? Text { get; set; }
    public string? Level { get; set; }
    public long? By { get; set; }
    public long? At { get; set; }
}

public sealed class StateResponse
{
    public User Me { get; set; } = new();
    public List<Server> Servers { get; set; } = [];
    public Dictionary<long, User> Users { get; set; } = [];
    public List<Dm> Dms { get; set; } = [];
    public Dictionary<long, long> Reads { get; set; } = [];
    public Dictionary<long, List<VoiceMember>> Voice { get; set; } = [];
    public List<Friend> Friends { get; set; } = [];
    public NotifyState? Notify { get; set; }
    public List<long> Blocked { get; set; } = [];
    public Announcement? Announcement { get; set; }
    public Dictionary<long, WatchState?> Watch { get; set; } = [];
    /// <summary>6.4: trwające rozmowy prywatne, które są szyfrowane (kłódka).</summary>
    public List<long> VoiceE2ee { get; set; } = [];
    /// <summary>API v2: numer ostatniego zdarzenia zawartego w stanie (zdarzenia z s ≤ Seq są już w nim).</summary>
    public long? Seq { get; set; }
    public string? Session { get; set; }
}

public sealed class Limits
{
    public int MessageLength { get; set; } = 4000;
    public long UploadBytes { get; set; } = 25 * 1024 * 1024;
    public int AttachmentsPerMessage { get; set; } = 10;
}

public sealed class Info
{
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string? Release { get; set; }
    public int ApiVersion { get; set; }
    public string? Registration { get; set; }
    public Limits Limits { get; set; } = new();
    public Dictionary<string, JsonElement> Features { get; set; } = [];
    public string? GifProvider { get; set; }
    public List<BuiltinSound> BuiltinSounds { get; set; } = [];
    public int[]? PollHours { get; set; }
    /// <summary>6.1: "winter" od 1 grudnia do 6 stycznia (albo wymuszone przez admina), inaczej null.</summary>
    public string? Season { get; set; }
    /// <summary>6.1: podsumowanie roku — który rok i czy już otwarte (1.12–31.01).</summary>
    public WrappedInfo? Wrapped { get; set; }

    public bool Has(string feature) => Features.TryGetValue(feature, out var v) && v.ValueKind == JsonValueKind.True;
    /// <summary>
    /// 6.10.2: zdalny wyłącznik — funkcja wyłączona tylko wtedy, gdy serwer WPROST podaje false. Brak flagi (serwer sprzed 6.9.3)
    /// znaczy „włączone”, inaczej stary serwer wyłączyłby wszystkim np. kodowanie transmisji kartą.
    /// </summary>
    public bool Off(string feature) => Features.TryGetValue(feature, out var v) && v.ValueKind == JsonValueKind.False;
    /// <summary>Nazwy funkcji, które serwer wprost wyłączył (posortowane, do porównań i dziennika).</summary>
    public string OffList => string.Join(",", Features.Where(kv => kv.Value.ValueKind == JsonValueKind.False).Select(kv => kv.Key).Order(StringComparer.Ordinal));
}

public sealed class BuiltinSound
{
    public string Key { get; set; } = "";
    public string Url { get; set; } = "";
}

public sealed class LoginResult
{
    public User? Me { get; set; }
    public string? Token { get; set; }
    public bool Mfa { get; set; }
    public string? Ticket { get; set; }
    public int? BackupCodesLeft { get; set; }
    /// <summary>6.7: to logowanie zatrzymało usuwanie konta (14 dni na zmianę zdania).</summary>
    public bool DeletionCancelled { get; set; }
}

/// <summary>Uprawnienia (bity jak w /api/info → permissions).</summary>
public static class Perm
{
    public const long Admin = 1, ManageServer = 2, ManageChannels = 4, ManageRoles = 8, Kick = 16, Ban = 32, ManageMessages = 64,
        Timeout = 128, VoiceModerate = 256, CreateInvite = 512, MentionEveryone = 1024, Stream = 2048;
    public const long ManageNicknames = 4096, ManageEvents = 8192, ManageExpressions = 16384;
    public const long ViewChannel = 32768, SendMessages = 65536, AddReactions = 131072, AttachFiles = 262144,
        Connect = 524288, Speak = 1048576, UseSoundboard = 2097152, ViewAuditLog = 4194304;
    public const long All = 8388607;
}
