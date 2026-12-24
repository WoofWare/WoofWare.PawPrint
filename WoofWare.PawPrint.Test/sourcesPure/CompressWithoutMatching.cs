using System;
using System.IO;
using System.IO.Compression;
using System.Text;

// Compression through the streams of System.IO.Compression and through ZipArchive, at the level and with the strategies that
// look for no matches but runs. What is written is hashed and compared with what real .NET wrote, and read back.
public static class Program
{
    // FNV-1a, 64 bits.
    private static ulong Hash(ReadOnlySpan<byte> data)
    {
        ulong hash = 14695981039346656037;
        foreach (byte b in data)
        {
            hash = (hash ^ b) * 1099511628211;
        }

        return hash;
    }

    private static byte[] MakePlain()
    {
        var text = new StringBuilder();
        for (int i = 0; i < 40; i++)
        {
            text.Append("line ").Append(i).Append(':').Append('=', i).Append(" squared is ").Append(i * i).Append('\n');
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static readonly byte[] Plain = MakePlain();

    private static byte[] Compress(Func<Stream, Stream> open, bool flush)
    {
        var output = new MemoryStream();
        using (Stream compressor = open(output))
        {
            compressor.Write(Plain, 0, 1000);
            if (flush) compressor.Flush();
            compressor.Write(Plain, 1000, Plain.Length - 1000);
        }

        return output.ToArray();
    }

    private static bool ReadsBack(Stream decompressor)
    {
        var output = new MemoryStream();
        decompressor.CopyTo(output);
        return output.ToArray().AsSpan().SequenceEqual(Plain);
    }

    private static int Check(int failure, byte[] compressed, int length, ulong hash)
    {
        if (compressed.Length == length && Hash(compressed) == hash) return 0;
        Console.WriteLine($"{failure}: {compressed.Length}, {Hash(compressed)}");
        return failure;
    }

    public static int Main(string[] args)
    {
        var huffman = new ZLibCompressionOptions { CompressionLevel = 6, CompressionStrategy = ZLibCompressionStrategy.HuffmanOnly };
        var runs = new ZLibCompressionOptions { CompressionLevel = 9, CompressionStrategy = ZLibCompressionStrategy.RunLengthEncoding };

        int result = 0;

        byte[] stored = Compress(s => new DeflateStream(s, CompressionLevel.NoCompression, leaveOpen: true), flush: true);
        result = Math.Max(result, Check(1, stored, 1739, 380649815366313414));
        if (!ReadsBack(new DeflateStream(new MemoryStream(stored), CompressionMode.Decompress))) return 2;

        byte[] zlib = Compress(s => new ZLibStream(s, huffman, leaveOpen: true), flush: false);
        result = Math.Max(result, Check(3, zlib, 753, 12173136370306758254));
        if (!ReadsBack(new ZLibStream(new MemoryStream(zlib), CompressionMode.Decompress))) return 4;

        // The byte that says which operating system wrote it, which is the one part of a stream that depends on it.
        byte[] gzip = Compress(s => new GZipStream(s, runs, leaveOpen: true), flush: true);
        if (gzip[9] != (OperatingSystem.IsMacOS() ? 19 : 3)) return 5;
        gzip[9] = 0;
        result = Math.Max(result, Check(6, gzip, 674, 13817543748527762576));
        if (!ReadsBack(new GZipStream(new MemoryStream(gzip), CompressionMode.Decompress))) return 7;

        // Nothing written, and so no stream at all, until .NET 11 made it an empty one.
        var empty = new MemoryStream();
        new DeflateStream(empty, CompressionLevel.NoCompression, leaveOpen: true).Dispose();
        if (Convert.ToHexString(empty.ToArray()) != (Environment.Version.Major >= 11 ? "010000FFFF" : "")) return 8;

        var file = new MemoryStream();
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            using Stream entry = archive.CreateEntry("plain", CompressionLevel.NoCompression).Open();
            entry.Write(Plain);
        }

        file.Position = 0;
        using (var archive = new ZipArchive(file, ZipArchiveMode.Read))
        {
            if (!ReadsBack(archive.GetEntry("plain").Open())) return 9;
        }

        return result;
    }
}
