using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GibCord.Core;

// 6.7: prywatność i dane, logowanie kodem z maila, pomoc i zgłoszenia — modele odpowiedzi serwera i proste funkcje (testowane na Linuksie).

/// <summary>GET /api/me/privacy.</summary>
public sealed class PrivacyInfo
{
    public int Terms { get; set; }
    public long? TermsAt { get; set; }
    public int TermsCurrent { get; set; }
    public long? DeleteAt { get; set; }
    public string? Email { get; set; }
    public bool EmailVerified { get; set; }
    public List<PrivacyServer> OwnedServers { get; set; } = [];
    public int OwnedBots { get; set; }
    public ExportInfo? Export { get; set; }
}

public sealed class PrivacyServer
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>Paczka danych: status working | ready | expired | error.</summary>
public sealed class ExportInfo
{
    public long Id { get; set; }
    public string Status { get; set; } = "";
    public long CreatedAt { get; set; }
    public long? ReadyAt { get; set; }
    public long? ExpiresAt { get; set; }
    public long? Size { get; set; }
    public string? Error { get; set; }
}

/// <summary>Zgłoszenie z „Pomocy” (GET /api/support/mine).</summary>
public sealed class SupportTicket
{
    public long Id { get; set; }
    public string Text { get; set; } = "";
    public string Status { get; set; } = "";
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }
    public List<SupportReply> Replies { get; set; } = [];
}

public sealed class SupportReply
{
    public bool FromAdmin { get; set; }
    public string Text { get; set; } = "";
    public long At { get; set; }
}

public static class PrivacyText
{
    /// <summary>Do wyszukiwania w pomocy: małe litery, bez polskich znaków („Hasło” → „haslo”).</summary>
    public static string Norm(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var d = s.ToLowerInvariant().Replace('ł', 'l').Normalize(NormalizationForm.FormD);
        var b = new StringBuilder(d.Length);
        foreach (var c in d) if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) b.Append(c);
        return b.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>Czy tekst pasuje do zapytania: każde słowo zapytania musi wystąpić (bez wielkości liter i polskich znaków).</summary>
    public static bool Matches(string query, params string?[] fields)
    {
        var words = Norm(query).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return true;
        var hay = Norm(string.Join(' ', fields));
        return words.All(hay.Contains);
    }

    /// <summary>Wycina z dziennika to, co nie może trafić do zgłoszenia (jak pomocScrub na stronie i SupportScrub na serwerze).</summary>
    public static string Scrub(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = Regex.Replace(s, @"(?i)\bBearer\s+[A-Za-z0-9._~+/=-]{8,}", "Bearer [ukryty]");
        s = Regex.Replace(s, @"eyJ[\w-]+\.[\w-]+\.[\w-]+", "[token]");
        s = Regex.Replace(s, @"(?i)\b((?:access_|refresh_)?token|ticket|secret|password|haslo|hasło|code)(\s*[=:]\s*)[^&\s""',;]{3,}", "$1$2[ukryty]");
        s = Regex.Replace(s, @"gcb_[\w-]+", "[klucz]");
        s = Regex.Replace(s, @"\b[0-9a-f]{40,}\b", "[ukryty]");
        s = Regex.Replace(s, @"[\w.+-]+@[\w-]+\.[\w.-]+", "[e-mail]");
        return Regex.Replace(s, @"(?i)C:\\Users\\[^\\\s]+", @"C:\Users\[ja]");
    }

    /// <summary>Same cyfry kodu z maila (najwyżej 6).</summary>
    public static string CodeDigits(string? s) => new string((s ?? "").Where(char.IsAsciiDigit).Take(6).ToArray());

    /// <summary>Kod jak w mailu: „123 456”.</summary>
    public static string CodePretty(string? s) { var d = CodeDigits(s); return d.Length > 3 ? d[..3] + " " + d[3..] : d; }

    /// <summary>Nazwa pliku z nagłówka Content-Disposition (attachment; filename="…"), bez ścieżek.</summary>
    public static string? FileNameFrom(string? contentDisposition)
    {
        if (string.IsNullOrEmpty(contentDisposition)) return null;
        var m = Regex.Match(contentDisposition, "filename\\*=UTF-8''([^;]+)", RegexOptions.IgnoreCase);
        var name = m.Success ? Uri.UnescapeDataString(m.Groups[1].Value.Trim()) : Regex.Match(contentDisposition, "filename=\"?([^\";]+)\"?", RegexOptions.IgnoreCase) is { Success: true } m2 ? m2.Groups[1].Value.Trim() : null;
        if (string.IsNullOrEmpty(name)) return null;
        name = name.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        foreach (var c in Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '|', '?', '*'])) name = name.Replace(c, '_');
        return name.Trim('.', ' ').Length == 0 ? null : name;
    }

    /// <summary>Rozmiar paczki po polsku: „8 KB”, „1,5 MB”.</summary>
    public static string Size(long bytes) => bytes < 1024 * 1024
        ? Math.Max(1, (long)Math.Round(bytes / 1024.0)) + " KB"
        : (bytes / 1048576.0).ToString("0.0", CultureInfo.GetCultureInfo("pl-PL")) + " MB";
}
