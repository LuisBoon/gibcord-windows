using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace GibCord.Core;

/// <summary>
/// 6.10.2: znacznik uruchomienia (plik uruchomienie.json w katalogu danych). Przy starcie „czysto: nie”, przy zwykłym zamknięciu „czysto: tak”.
/// Gdy następny start zastanie „nie”, poprzednie uruchomienie skończyło się nieczysto — wtedy szukamy jego awarii w Dzienniku zdarzeń Windows.
/// W trakcie pracy znacznik pamięta, co działo się z transmisją (czy szła, jakim koderem, karta i sterownik) — do raportu awarii.
/// </summary>
public sealed record RunMarker
{
    [JsonPropertyName("pid")] public int Pid { get; init; }
    /// <summary>Start procesu (ms od 1970, UTC).</summary>
    [JsonPropertyName("start")] public long Start { get; init; }
    [JsonPropertyName("wersja")] public string Version { get; init; } = "";
    [JsonPropertyName("czysto")] public bool Clean { get; init; }
    [JsonPropertyName("rozmowa")] public bool Voice { get; init; }
    [JsonPropertyName("transmisja")] public bool Sending { get; init; }
    /// <summary>„karta”, „procesor” albo „karta (start)” — koder karty dopiero rusza (awaria w trakcie tworzenia kodera).</summary>
    [JsonPropertyName("koder")] public string? Encoder { get; init; }
    [JsonPropertyName("koderNazwa")] public string? EncoderImpl { get; init; }
    [JsonPropertyName("koderPowod")] public string? EncoderReason { get; init; }
    [JsonPropertyName("karta")] public string? GpuVendor { get; init; }
    [JsonPropertyName("kartaNazwa")] public string? GpuName { get; init; }
    [JsonPropertyName("sterownik")] public string? Driver { get; init; }
    [JsonPropertyName("ogladane")] public int Watching { get; init; }
    /// <summary>Ostatnia zmiana stanu (ms od 1970).</summary>
    [JsonPropertyName("zmiana")] public long Updated { get; init; }

    static readonly JsonSerializerOptions Opts = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    public string ToJson() => JsonSerializer.Serialize(this, Opts);
    public static RunMarker? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { var m = JsonSerializer.Deserialize<RunMarker>(json, Opts); return m is { Pid: > 0, Start: > 0 } ? m : null; }
        catch { return null; }
    }
}

/// <summary>Jedno zdarzenie z Dziennika zdarzeń Windows (Application): „Application Error” 1000 albo „.NET Runtime” 1023 / 1025 / 1026.</summary>
public sealed record CrashEvent(int Id, DateTimeOffset Time, string App, int? Pid, string? AppVersion = null, string? Module = null, string? ModuleVersion = null,
    string? Code = null, string? Offset = null, string? ModulePath = null, string? Text = null)
{
    /// <summary>Identyfikator procesu odczytany dziesiętnie (gdy Windows podał same cyfry bez 0x — nie wiadomo, w jakim zapisie).</summary>
    public int? PidDec { get; init; }
}

/// <summary>Raport awarii gotowy do wysłania (POST /api/diag/error, rodzaj „awaria”).</summary>
public sealed record CrashReport(string Message, string Signature, string Detail, Dictionary<string, object?> Extra, DateTimeOffset Time);

/// <summary>
/// 6.10.2: awaria, której .NET nie widzi (sterownik karty, livekit_ffi, Media Foundation…) — Windows zapisuje ją w Dzienniku zdarzeń
/// (Application): „Application Error” 1000 (moduł, kod wyjątku, przesunięcie) i — gdy padło w kodzie .NET — „.NET Runtime” (stos):
/// 1026 nieobsłużony wyjątek albo naruszenie pamięci w kodzie wołanym z .NET, 1025 Environment.FailFast, 1023 błąd samego środowiska .NET.
/// Sprawdzone w CI na Windowsie: zapis pod zły adres w funkcji natywnej wołanej z .NET Windows przypisuje modułowi coreclr.dll
/// (wtedy liczy się ramka .NET z 1026), wątek bez .NET kończy się kodem c0000409 i modułem „unknown”, FailFast daje 1000 + 1025.
/// Tu: zapytanie do dziennika, odczyt zdarzeń (XML) i złożenie raportu z podpisem do grupowania. Bez Windowsa — testy na Linuksie.
/// </summary>
public static class CrashEvents
{
    public const string Exe = "GibCord.exe";
    static readonly XNamespace Ns = "http://schemas.microsoft.com/win/2004/08/events/event";
    /// <summary>Kolejność pól „Application Error” 1000, gdy Windows (10) podaje je bez nazw.</summary>
    static readonly string[] AppErrorFields = ["AppName", "AppVersion", "AppTimeStamp", "ModuleName", "ModuleVersion", "ModuleTimeStamp", "ExceptionCode", "FaultingOffset", "ProcessId", "ProcessCreationTime", "AppPath", "ModulePath", "IntegratorReportId", "PackageFullName", "PackageRelativeAppId"];

    /// <summary>Zapytanie XPath do kanału Application: oba rodzaje zdarzeń od chwili <paramref name="since"/>.</summary>
    public static string Query(DateTimeOffset since) =>
        "*[System[((Provider[@Name='Application Error'] and EventID=1000) or (Provider[@Name='.NET Runtime'] and (EventID=1023 or EventID=1025 or EventID=1026)))" +
        $" and TimeCreated[@SystemTime>='{since.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)}']]]";

    /// <summary>XML zdarzenia (EvtRender) → zdarzenie; null, gdy to nie 1000 / 1023 / 1025 / 1026 albo XML jest zły.</summary>
    public static CrashEvent? Parse(string xml)
    {
        XElement root;
        try { root = XElement.Parse(xml); } catch { return null; }
        XNamespace ns = root.Name.Namespace;
        var sys = root.Element(ns + "System");
        if (sys is null) return null;
        var provider = sys.Element(ns + "Provider")?.Attribute("Name")?.Value ?? "";
        if (!int.TryParse(sys.Element(ns + "EventID")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) return null;
        var timeText = sys.Element(ns + "TimeCreated")?.Attribute("SystemTime")?.Value;
        if (!DateTimeOffset.TryParse(timeText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)) time = default;
        int? execPid = int.TryParse(sys.Element(ns + "Execution")?.Attribute("ProcessID")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ep) ? ep : null;
        var data = root.Element(ns + "EventData")?.Elements(ns + "Data").ToList() ?? [];
        if (id == 1000 && provider == "Application Error")
        {
            var f = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < data.Count; i++)
            {
                var name = data[i].Attribute("Name")?.Value;
                if (string.IsNullOrEmpty(name)) name = i < AppErrorFields.Length ? AppErrorFields[i] : "Pole" + i;
                f[name] = data[i].Value.Trim();
            }
            string? F(string k) => f.TryGetValue(k, out var v) && v.Length > 0 ? v : null;
            var pidText = F("ProcessId");
            return new CrashEvent(1000, time, F("AppName") ?? "", HexPid(pidText), F("AppVersion"), F("ModuleName"), F("ModuleVersion"),
                Code(F("ExceptionCode")), Offset(F("FaultingOffset")), F("ModulePath"))
            { PidDec = pidText is not null && Regex.IsMatch(pidText, "^[0-9]+$") && int.TryParse(pidText, CultureInfo.InvariantCulture, out var pd) ? pd : null };
        }
        if (id is 1023 or 1025 or 1026 && provider == ".NET Runtime")
        {
            var text = string.Join("\n", data.Select(d => d.Value)).Replace("\r\n", "\n").Trim();
            var app = Regex.Match(text, @"^Application:\s*(.+)$", RegexOptions.Multiline).Groups[1].Value.Trim();
            return new CrashEvent(id, time, app, execPid, Text: text);
        }
        return null;
    }

    /// <summary>Identyfikator procesu z „Application Error” (szesnastkowo, z 0x albo bez).</summary>
    static int? HexPid(string? s)
    {
        if (s is null) return null;
        var h = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s;
        return int.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? v : null;
    }
    /// <summary>Kod wyjątku: 8 cyfr szesnastkowych małymi literami, bez 0x („c0000005”).</summary>
    public static string? Code(string? s)
    {
        if (s is null) return null;
        var h = (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s).Trim().ToLowerInvariant();
        return Regex.IsMatch(h, "^[0-9a-f]{1,8}$") ? h.PadLeft(8, '0') : null;
    }
    static string? Offset(string? s)
    {
        if (s is null) return null;
        var h = (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s).Trim().ToLowerInvariant();
        return Regex.IsMatch(h, "^[0-9a-f]{1,16}$") ? "0x" + h.PadLeft(16, '0') : null;
    }

    /// <summary>Moduły samego środowiska .NET i aplikacji — Windows wskazuje je, gdy awarię przechwyciło .NET (np. naruszenie pamięci w kodzie natywnym wołanym z .NET).</summary>
    static readonly HashSet<string> RuntimeModules = new(StringComparer.OrdinalIgnoreCase) { "coreclr.dll", "clrjit.dll", "System.Private.CoreLib.dll", "hostpolicy.dll", "hostfxr.dll", "GibCord.dll", "GibCord.exe", "GibCord.Core.dll" };
    public static bool IsRuntimeModule(string? module) => module is not null && RuntimeModules.Contains(module);

    /// <summary>Opis znanych kodów wyjątków po polsku.</summary>
    public static string? CodeText(string? code) => code switch
    {
        "c0000005" => "naruszenie dostępu do pamięci",
        "c0000409" => "zatrzymanie po wykryciu błędu (np. przepełnienie bufora)",
        "c0000374" => "uszkodzona pamięć sterty",
        "c00000fd" => "przepełnienie stosu",
        "c000001d" => "niedozwolona instrukcja procesora",
        "c0000094" => "dzielenie całkowite przez zero",
        "c0000602" => "natychmiastowe zakończenie (fail fast)",
        "c06d007e" => "brak modułu (opóźnione ładowanie)",
        "c06d007f" => "brak funkcji w module (opóźnione ładowanie)",
        "80000003" => "punkt przerwania",
        "e0434352" => "nieobsłużony wyjątek .NET",
        "80131623" => "zakończenie przez Environment.FailFast",
        _ => null,
    };

    /// <summary>Wersja sterownika karty z DXGI (CheckInterfaceSupport → UMD): cztery 16-bitowe części, np. „31.0.15.3623”.</summary>
    public static string DriverVersion(long umd) =>
        $"{(umd >> 48) & 0xFFFF}.{(umd >> 32) & 0xFFFF}.{(umd >> 16) & 0xFFFF}.{umd & 0xFFFF}";

    /// <summary>
    /// Zdarzenia tej jednej awarii: GibCord.exe, od startu poprzedniego uruchomienia (5 s zapasu) do teraz, z jego identyfikatorem procesu
    /// (zdarzenie bez identyfikatora — tylko po czasie).
    /// </summary>
    public static List<CrashEvent> Mine(IEnumerable<CrashEvent> all, int pid, DateTimeOffset since, DateTimeOffset until) =>
        all.Where(e => string.Equals(e.App, Exe, StringComparison.OrdinalIgnoreCase) && (e.Pid is null || e.Pid == pid || e.PidDec == pid)
            && (e.Time == default || (e.Time >= since.AddSeconds(-5) && e.Time <= until.AddSeconds(5))))
           .OrderBy(e => e.Time).ToList();

    /// <summary>
    /// Raport z zdarzeń jednej awarii. Awaria natywna (1000 z kodem innym niż wyjątek .NET): podpis „moduł · kod”, np. „nvwgf2umx.dll · c0000005”.
    /// Awaria w .NET (102x: FailFast, przepełnienie stosu, wyjątek poza zasięgiem obsługi, naruszenie pamięci w kodzie natywnym wołanym z .NET,
    /// gdy Windows wskazuje coreclr.dll): podpis „typ @ pierwsza ramka” albo „kod c0000005 @ pierwsza ramka”.
    /// Dopiski z <paramref name="run"/>: czy trwała transmisja i jakim koderem, karta, sterownik, oglądane transmisje.
    /// </summary>
    public static CrashReport? Describe(IReadOnlyList<CrashEvent> events, RunMarker run, IReadOnlyList<string>? gpus = null)
    {
        var app = events.LastOrDefault(e => e.Id == 1000);
        var net = events.LastOrDefault(e => e.Id is 1023 or 1025 or 1026);
        if (app is null && net is null) return null;
        var extra = new Dictionary<string, object?>();
        var time = (app ?? net)!.Time;
        string message, signature;
        // awaria „w .NET”: zgłosiło ją środowisko .NET (zdarzenie 102x), a Windows wskazuje wyjątek .NET albo moduł samego środowiska / aplikacji
        // (coreclr.dll przy naruszeniu pamięci w funkcji natywnej wołanej z .NET) — wtedy podpis z ramki .NET mówi więcej niż „coreclr.dll”
        var managed = net is not null && (app is null || app.Module is null || app.Code is "e0434352" or "80131623" or "c0000409" or "c00000fd" || IsRuntimeModule(app.Module));
        var (type, what, frame) = net is not null ? NetInfo(net.Text ?? "") : (null, null, null);
        if (app is not null)
        {
            extra["modul"] = app.Module; extra["modulWersja"] = app.ModuleVersion; extra["kod"] = app.Code is { } c ? "0x" + c.ToUpperInvariant() : null;
            extra["kodOpis"] = CodeText(app.Code); extra["przesuniecie"] = app.Offset; extra["modulSciezka"] = app.ModulePath;
        }
        if (net is not null) { extra["wyjatek"] = type; extra["ramka"] = frame; }
        if (managed && (type is not null || frame is not null))
        {
            var head = type ?? (app?.Code is { } ac ? "kod " + ac : "awaria .NET");
            what ??= type is null ? CodeText(app?.Code) : null;
            signature = head + (frame is not null ? " @ " + frame : "");
            message = (type is null && app is not null ? $"Awaria w kodzie wołanym z .NET: {head}" : $"Awaria .NET: {head}") + (what is { Length: > 0 } ? ": " + what : "") +
                (frame is not null && type is null ? $" w {frame}" : "") + (app?.Module is { } am ? $" (moduł {am}, kod 0x{app.Code?.ToUpperInvariant()})" : "");
        }
        else if (app is not null)
        {
            var mod = app.Module ?? "nieznany moduł";
            signature = $"{mod} · {app.Code ?? "?"}";
            message = $"Awaria natywna: {mod}{(app.ModuleVersion is { } mv ? " " + mv : "")}, kod 0x{(app.Code ?? "?").ToUpperInvariant()}" +
                (CodeText(app.Code) is { } ct ? $" ({ct})" : "") + (app.Offset is { } o ? $", przesunięcie {o}" : "");
        }
        else
        {
            signature = type ?? "nieznana awaria .NET";
            message = "Awaria .NET: " + (type ?? "nieznana") + (what is { Length: > 0 } ? ": " + what : "");
        }
        var runMs = time == default ? (long?)null : time.ToUnixTimeMilliseconds() - run.Start;
        extra["wersjaAwarii"] = run.Version;
        if (runMs is > 0) extra["dzialaloMin"] = Math.Round(runMs.Value / 60000.0, 1);
        extra["rozmowa"] = run.Voice;
        extra["transmisja"] = run.Sending;
        if (run.Sending || run.Encoder is not null)
        {
            extra["koder"] = run.Encoder; extra["koderNazwa"] = run.EncoderImpl; extra["koderPowod"] = run.EncoderReason;
            extra["karta"] = run.GpuVendor; extra["kartaNazwa"] = run.GpuName; extra["sterownik"] = run.Driver;
        }
        if (run.Watching > 0) extra["ogladane"] = run.Watching;
        if (gpus is { Count: > 0 }) extra["karty"] = string.Join("; ", gpus);
        foreach (var k in extra.Where(kv => kv.Value is null).Select(kv => kv.Key).ToList()) extra.Remove(k);

        var d = new StringBuilder();
        d.AppendLine("Poprzednie uruchomienie GibCorda zakończyło się awarią (Dziennik zdarzeń Windows, Application).");
        d.AppendLine($"Czas: {(time == default ? "?" : time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))}" + (runMs is > 0 ? $", działało {Math.Round(runMs.Value / 60000.0, 1).ToString(CultureInfo.InvariantCulture)} min" : ""));
        d.AppendLine($"Wersja w chwili awarii: {run.Version}");
        if (app is not null)
            d.AppendLine($"Application Error 1000: moduł {app.Module ?? "?"} {app.ModuleVersion}, kod 0x{(app.Code ?? "?").ToUpperInvariant()}{(CodeText(app.Code) is { } ct2 ? $" ({ct2})" : "")}, przesunięcie {app.Offset ?? "?"}" +
                (app.ModulePath is { } mp ? $"\nŚcieżka modułu: {mp}" : ""));
        d.AppendLine(run.Sending
            ? $"W chwili awarii: transmisja ekranu — koder {run.Encoder ?? "?"}{(run.EncoderImpl is { } ei ? $" ({ei})" : "")}{(run.GpuName is { } gn ? $", karta {gn}" : "")}{(run.Driver is { } dr ? $", sterownik {dr}" : "")}"
            : $"W chwili awarii: bez transmisji{(run.Encoder is not null ? $" (ostatnia: koder {run.Encoder})" : "")}");
        d.AppendLine($"Rozmowa: {(run.Voice ? "tak" : "nie")}, oglądane transmisje: {run.Watching}");
        if (gpus is { Count: > 0 }) d.AppendLine("Karty graficzne: " + string.Join("; ", gpus));
        if (net?.Text is { Length: > 0 } nt) { d.AppendLine(); d.AppendLine($".NET Runtime {net.Id}:"); d.AppendLine(nt.Length > 12_000 ? nt[..12_000] + "\n…" : nt); }
        return new CrashReport(message.Length > 1500 ? message[..1500] : message, signature.Length > 180 ? signature[..180] : signature, d.ToString().TrimEnd(), extra, time);
    }

    /// <summary>
    /// „.NET Runtime” 102x → (typ, opis, pierwsza ramka). Typ: „System.X” z „Exception Info: System.X: …”, „kod c0000005” z „Exception Info: exception code …”,
    /// „FailFast” z „…through System.Environment.FailFast”, „błąd środowiska .NET” z „internal error in the .NET Runtime”. Ramka bez ścieżek i numerów linii.
    /// </summary>
    public static (string? Type, string? What, string? Frame) NetInfo(string text)
    {
        string? type = null, what = null;
        var ex = Regex.Match(text, @"^Exception Info:\s*(.+)$", RegexOptions.Multiline);
        if (ex.Success)
        {
            var v = ex.Groups[1].Value.Trim();
            var code = Regex.Match(v, @"^exception code ([0-9a-fA-F]{8})", RegexOptions.IgnoreCase);
            var tm = Regex.Match(v, @"^([A-Za-z_][\w.`+]*)(?::\s*(.*))?$");
            if (code.Success) { type = "kod " + code.Groups[1].Value.ToLowerInvariant(); what = CodeText(code.Groups[1].Value.ToLowerInvariant()); }
            else if (tm.Success) { type = tm.Groups[1].Value; what = tm.Groups[2].Value.Trim(); }
        }
        if (type is null && Regex.IsMatch(text, @"System\.Environment\.FailFast", RegexOptions.IgnoreCase))
        {
            type = "FailFast";
            what = Regex.Match(text, @"^Message:\s*(.+)$", RegexOptions.Multiline).Groups[1].Value.Trim();
        }
        if (type is null && Regex.IsMatch(text, @"internal error in the \.NET Runtime", RegexOptions.IgnoreCase))
        {
            type = "błąd środowiska .NET";
            what = Regex.Match(text, @"exit code ([0-9a-fA-F]+)").Groups[1].Value is { Length: > 0 } ec ? "kod wyjścia " + ec : null;
        }
        if (type is null && Regex.IsMatch(text, @"stack overflow", RegexOptions.IgnoreCase)) type = "przepełnienie stosu";
        // pierwsza ramka z kodu GibCorda (albo bibliotek spoza .NET), a gdy takiej nie ma — po prostu pierwsza; bez ścieżek i numerów linii
        var frames = Regex.Matches(text, @"^\s*at ([^\r\n]+)", RegexOptions.Multiline)
            .Select(m => Regex.Replace(Regex.Replace(m.Groups[1].Value, @" in [^\r\n]*$", "").Trim(), @"\s*\+\s*0x[0-9a-fA-F]+$", "")).ToList();
        var frame = frames.FirstOrDefault(f => !Regex.IsMatch(f, @"^(System|Microsoft|WinRT|ABI|Internal)\.")) ?? frames.FirstOrDefault();
        if (frame is { Length: > 140 }) frame = frame[..140];
        if (what is { Length: > 300 }) what = what[..300];
        return (type, what is { Length: > 0 } ? what : null, frame);
    }
}
