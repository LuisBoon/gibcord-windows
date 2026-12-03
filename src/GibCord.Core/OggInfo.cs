using System.Buffers.Binary;

namespace GibCord.Core;

/// <summary>6.9.1: długość pliku OGG (Vorbis / Opus) bez dekodowania — Windows bez dodatku nie czyta OGG, a serwer chce znać długość dźwięku wejścia.</summary>
public static class OggInfo
{
    /// <summary>Sekundy albo 0, gdy to nie jest czytelny OGG z dźwiękiem.</summary>
    public static double Seconds(ReadOnlySpan<byte> d)
    {
        if (d.Length < 58 || !d[..4].SequenceEqual("OggS"u8) || 27 + d[26] >= d.Length) return 0;
        var first = d[(27 + d[26])..];
        double rate; long skip = 0;
        if (first.Length >= 16 && first[0] == 1 && first.Slice(1, 6).SequenceEqual("vorbis"u8)) rate = BinaryPrimitives.ReadUInt32LittleEndian(first[12..]);
        else if (first.Length >= 12 && first[..8].SequenceEqual("OpusHead"u8)) { rate = 48000; skip = BinaryPrimitives.ReadUInt16LittleEndian(first[10..]); }
        else return 0;
        if (rate is < 4000 or > 400_000) return 0;
        for (var i = d.Length - 27; i >= 0; i--)
        {
            if (d[i] != (byte)'O' || !d.Slice(i, 4).SequenceEqual("OggS"u8)) continue;
            var pos = BinaryPrimitives.ReadInt64LittleEndian(d[(i + 6)..]);
            if (pos < 0) continue; // strona bez końca pakietu
            return Math.Max(0, pos - skip) / rate;
        }
        return 0;
    }
}
