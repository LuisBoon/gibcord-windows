using GibCord.Core;

namespace GibCord.Core.Tests;

/// <summary>6.7: wyszukiwanie w pomocy, czyszczenie dziennika, kod z maila, nazwa pliku paczki, modele odpowiedzi.</summary>
public class PrivacyTextTests
{
    [Fact]
    public void WyszukiwanieBezPolskichZnakow()
    {
        Assert.True(PrivacyText.Matches("haslo", "Nie pamiętam hasła", "hasło zapomniałem logowanie"));
        Assert.True(PrivacyText.Matches("HASŁA", "nie pamietam hasla"));
        Assert.True(PrivacyText.Matches("zapomnialem", "hasło zapomniałem"));
        Assert.True(PrivacyText.Matches("slychac mikrofon", "Nie słychać mnie w rozmowie", "mikrofon cisza"));
        Assert.False(PrivacyText.Matches("haslo transmisja", "Nie pamiętam hasła", "hasło"));
        Assert.True(PrivacyText.Matches("  ", "cokolwiek"));
        Assert.Equal("zazolc gesla jazn", PrivacyText.Norm("Zażółć gęślą jaźń"));
    }

    [Fact]
    public void DziennikBezTokenowHaselIMaili()
    {
        var s = PrivacyText.Scrub("GET /api?token=abcdef123 Authorization: Bearer abc.def-ghi_jkl123 jan@example.com eyJhbGciOi.eyJzdWIi.c2lnbmF0dXJl password=tajne1 gcb_KLUCZbota C:\\Users\\Jan\\AppData");
        Assert.DoesNotContain("abcdef123", s);
        Assert.DoesNotContain("abc.def-ghi_jkl123", s);
        Assert.DoesNotContain("jan@example.com", s);
        Assert.DoesNotContain("eyJhbGciOi", s);
        Assert.DoesNotContain("tajne1", s);
        Assert.DoesNotContain("KLUCZbota", s);
        Assert.Contains(@"C:\Users\[ja]\AppData", s);
        Assert.Contains("[e-mail]", s);
        Assert.Equal("", PrivacyText.Scrub(null));
    }

    [Fact]
    public void KodZMaila()
    {
        Assert.Equal("123456", PrivacyText.CodeDigits(" 123 456 "));
        Assert.Equal("123456", PrivacyText.CodeDigits("123-4567"));
        Assert.Equal("123 456", PrivacyText.CodePretty("123456"));
        Assert.Equal("12", PrivacyText.CodePretty("12"));
        Assert.Equal("", PrivacyText.CodeDigits(null));
    }

    [Fact]
    public void NazwaPlikuPaczki()
    {
        Assert.Equal("gibcord-dane-jan-2026-11-29.zip", PrivacyText.FileNameFrom("attachment; filename=\"gibcord-dane-jan-2026-11-29.zip\""));
        Assert.Equal("dane ż.zip", PrivacyText.FileNameFrom("attachment; filename=\"x.zip\"; filename*=UTF-8''dane%20%C5%BC.zip"));
        Assert.Equal("zly.zip", PrivacyText.FileNameFrom("attachment; filename=\"..\\\\..\\\\Windows\\\\zly.zip\""));
        Assert.Null(PrivacyText.FileNameFrom(null));
        Assert.Null(PrivacyText.FileNameFrom("attachment"));
    }

    [Fact]
    public void RozmiarPoPolsku()
    {
        Assert.Equal("8 KB", PrivacyText.Size(8259));
        Assert.Equal("1 KB", PrivacyText.Size(10));
        Assert.Equal("1,5 MB", PrivacyText.Size(1572864));
    }

    [Fact]
    public void OdpowiedziSerwera()
    {
        var p = Json.Deserialize<PrivacyInfo>("""{"terms":1,"termsAt":1795900000000,"termsCurrent":1,"deleteAt":null,"email":"j***@example.com","emailVerified":true,"ownedServers":[{"id":5,"name":"Ekipa"}],"ownedBots":0,"export":{"id":3,"status":"ready","createdAt":1,"readyAt":2,"expiresAt":3,"size":8259,"error":null}}""")!;
        Assert.Equal(1, p.TermsCurrent);
        Assert.Single(p.OwnedServers);
        Assert.Equal("Ekipa", p.OwnedServers[0].Name);
        Assert.Equal("ready", p.Export!.Status);
        Assert.Equal(8259, p.Export.Size);
        var t = Json.Deserialize<List<SupportTicket>>("""[{"id":7,"text":"Transmisja Jana tnie","status":"odpowiedziane","createdAt":1,"updatedAt":2,"replies":[{"fromAdmin":true,"text":"Sprawdzamy","at":3}]}]""")!;
        Assert.True(t[0].Replies[0].FromAdmin);
        var l = Json.Deserialize<LoginResult>("""{"me":{"id":1,"username":"jan","terms":0,"termsCurrent":1,"deleteAt":null},"token":"x","deletionCancelled":true}""")!;
        Assert.True(l.DeletionCancelled);
        Assert.Equal(0, l.Me!.Terms);
        Assert.Equal(1, l.Me.TermsCurrent);
    }
}
