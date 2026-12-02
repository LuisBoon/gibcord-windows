using GibCord.Core;

namespace GibCord.Core.Tests;

/// <summary>6.8: obrazki GIF z GIPHY/Tenor przez nasz serwer (/api/gifs/m?u=…), nasze pliki bez zmian.</summary>
public class GifSrcTests
{
    static readonly GibCordApi Api = new(new Uri("https://gibcord.pl"));

    [Theory]
    [InlineData("https://media.giphy.com/media/abc/giphy.gif")]
    [InlineData("https://media3.giphy.com/media/v1.Y2lk/abc/200w.webp")]
    [InlineData("https://i.giphy.com/abc.gif")]
    [InlineData("https://media.tenor.com/abc/tenor.gif")]
    public void GiphyITenorPrzezSerwer(string url)
    {
        var u = Api.GifSrc(url);
        Assert.NotNull(u);
        Assert.Equal("gibcord.pl", u!.Host);
        Assert.Equal("/api/gifs/m", u.AbsolutePath);
        Assert.Equal(url, Uri.UnescapeDataString(u.Query["?u=".Length..]));
    }

    [Theory]
    [InlineData("/uploads/0123456789abcdef0123456789abcdef/a.gif", "https://gibcord.pl/uploads/0123456789abcdef0123456789abcdef/a.gif")]
    [InlineData("http://media.giphy.com/x.gif", "http://media.giphy.com/x.gif")] // nie https — nie jest adresem z wyszukiwarki, zostaje jak Abs
    [InlineData("https://media.giphy.com.zly.pl/x.gif", "https://media.giphy.com.zly.pl/x.gif")]
    public void InneAdresyJakAbs(string url, string oczekiwany) => Assert.Equal(oczekiwany, Api.GifSrc(url)?.AbsoluteUri);

    [Fact]
    public void PustyAdres() { Assert.Null(Api.GifSrc(null)); Assert.Null(Api.GifSrc("")); Assert.Null(Api.GifSrc("file://serwer/udzial/x.gif")); }
}
