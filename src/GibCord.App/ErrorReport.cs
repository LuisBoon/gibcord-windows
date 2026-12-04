using System.Text.Json;
using System.Text.RegularExpressions;

namespace GibCord.App;

/// <summary>
/// Automatyczne raporty błędów (6.0.8): nieobsłużony wyjątek, zawieszenie okna (strażnik), błąd aktualizacji albo animacji
/// idzie sam na serwer (POST /api/diag/error) z końcówką dziennika — bez tokenów i adresów e-mail, bez treści wiadomości
/// (dziennik ich nie zawiera). Ten sam błąd najwyżej raz na uruchomienie, najwyżej 10 raportów na uruchomienie.
/// Awaria, po której aplikacja się zamyka, albo zawieszenie, po którym ktoś zabił proces, trafia do pliku i wysyła się przy następnym starcie.
/// Wyłącznik: Ustawienia → Aplikacja → „Wysyłaj automatycznie raporty błędów”.
/// 6.10.2: raport „awaria” z Dziennika zdarzeń Windows (<see cref="CrashWatch"/>) — z podpisem do grupowania („moduł · kod”) i dodatkowymi polami.
/// </summary>
public static class ErrorReport
{
    static readonly HashSet<string> _sent = [];
    static int _count;
    static string PendingPath => Path.Combine(App.DataDir, "raport-do-wyslania.json");

    sealed record Report(string Kind, string Message, string Detail, string Log, string Version, string Os, string? Signature = null, Dictionary<string, object?>? Extra = null);

    /// <summary>CI (--awaria-test sprawdz): raport awarii tylko do dziennika aplikacji, bez serwera.</summary>
    internal static bool DryRun;
    static readonly JsonSerializerOptions LogJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static bool Enabled => App.Prefs.SendErrorReports && !Options.Demo && !Options.OtherServer;

    /// <summary>Tokeny (JWT, ?token=…) i adresy e-mail nigdy nie wychodzą z komputera.</summary>
    public static string Scrub(string s)
    {
        s = Regex.Replace(s, @"eyJ[\w-]+\.[\w-]+\.[\w-]+", "[token]");
        s = Regex.Replace(s, @"((?:access_)?token=)[^&\s""]+", "$1[ukryty]", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"gcb_[\w-]+", "[klucz]");
        s = Regex.Replace(s, @"[\w.+-]+@[\w-]+\.[\w.-]+", "[e-mail]");
        return Regex.Replace(s, @"C:\\Users\\[^\\]+", @"C:\Users\[ja]", RegexOptions.IgnoreCase);
    }

    static Report Make(string kind, string message, string detail) => new(kind, Scrub(message), Scrub(detail), Scrub(App.LogTail(80)), Updater.Version,
        $"Windows {Environment.OSVersion.Version} · {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}");

    /// <summary>Wyślij raport teraz (w tle). <paramref name="kind"/>: wyjątek, zawieszenie, aktualizacja, animacja, zadanie.</summary>
    public static void Send(string kind, string message, string detail = "")
    {
        try
        {
            if (!Enabled) return;
            lock (_sent) { if (!_sent.Add(kind + "|" + message) || ++_count > 10) return; }
            var r = Make(kind, message, detail);
            _ = Task.Run(() => Post(r));
        }
        catch { }
    }

    /// <summary>Aplikacja zaraz się zamknie (albo może zostać zabita) — raport na dysk, wyśle się przy następnym starcie.</summary>
    public static void SaveForLater(string kind, string message, string detail = "")
    {
        try { if (Enabled) File.WriteAllText(PendingPath, JsonSerializer.Serialize(Make(kind, message, detail))); } catch { }
    }

    /// <summary>
    /// 6.10.2: awaria poprzedniego uruchomienia z Dziennika zdarzeń Windows. Wersja = ta, która uległa awarii (mogła się potem zaktualizować).
    /// Te same zasady co zawsze: wyłącznik w ustawieniach, Scrub (także dodatkowych pól), końcówka dziennika (koniec tamtego uruchomienia i początek tego).
    /// </summary>
    public static void SendCrash(GibCord.Core.CrashReport c, string version)
    {
        try
        {
            if (!Enabled && !DryRun) return;
            lock (_sent) { if (!_sent.Add("awaria|" + c.Signature) || ++_count > 10) return; }
            var extra = c.Extra.ToDictionary(kv => kv.Key, kv => kv.Value is string s ? Scrub(s) : kv.Value);
            var r = Make("awaria", c.Message, c.Detail) with { Version = version.Length > 0 ? version : Updater.Version, Signature = Scrub(c.Signature), Extra = extra };
            if (DryRun) { App.Log("Raport awarii (próba, bez wysyłania): " + JsonSerializer.Serialize(new { r.Kind, r.Version, r.Message, r.Signature, r.Extra, r.Os, detail = r.Detail }, LogJson)); return; }
            _ = Task.Run(() => Post(r));
        }
        catch { }
    }

    /// <summary>Rodzaj raportu zapisanego na później (awaria .NET, zawieszenie) — bez wysyłania i usuwania.</summary>
    public static string? PendingKind()
    {
        try { return File.Exists(PendingPath) ? JsonSerializer.Deserialize<Report>(File.ReadAllText(PendingPath))?.Kind : null; } catch { return null; }
    }

    /// <summary>Raport zapisany na później już niepotrzebny (np. okno się odwiesiło i raport poszedł normalnie).</summary>
    public static void DropSaved() { try { File.Delete(PendingPath); } catch { } }

    /// <summary>Po zalogowaniu: wyślij raport z poprzedniego uruchomienia, jeśli jest.</summary>
    public static void SendSaved()
    {
        try
        {
            if (!Enabled || !File.Exists(PendingPath)) return;
            var r = JsonSerializer.Deserialize<Report>(File.ReadAllText(PendingPath));
            File.Delete(PendingPath);
            if (r is not null) _ = Task.Run(() => Post(r with { Message = "[poprzednie uruchomienie] " + r.Message }));
        }
        catch { }
    }

    static async Task Post(Report r)
    {
        try
        {
            var c = App.Window?.Client;
            if (c is null || !c.HasToken) return;
            object body = r.Signature is null && r.Extra is null
                ? new { app = "windows", version = r.Version, kind = r.Kind, message = r.Message, detail = r.Detail, log = r.Log, os = r.Os }
                : new { app = "windows", version = r.Version, kind = r.Kind, message = r.Message, detail = r.Detail, log = r.Log, os = r.Os, signature = r.Signature, extra = r.Extra };
            await c.Api.PostJson("diag/error", body);
            App.Log($"Raport błędu wysłany ({r.Kind})");
        }
        catch (Exception ex) { App.Log("Raport błędu: nie udało się wysłać — " + ex.Message); }
    }
}
