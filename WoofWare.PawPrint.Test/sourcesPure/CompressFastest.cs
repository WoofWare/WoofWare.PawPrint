using System;
using System.IO;
using System.IO.Compression;
using System.Text;

// Compression through the streams of System.IO.Compression and through ZipArchive, at the two fastest levels that look for
// repeats. What is written is hashed and compared with what real .NET wrote, and read back.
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
        for (int i = 0; i < 60; i++)
        {
            text.Append("line ").Append(i).Append(" squared is ").Append(i * i).Append(" and cubed ").Append(i * i * i).Append('\n');
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static readonly byte[] Plain = MakePlain();

    // In three parts, the second of which is too short to be looked up until the third has come.
    private static byte[] Compress(Func<Stream, Stream> open, bool flush)
    {
        var output = new MemoryStream();
        using (Stream compressor = open(output))
        {
            compressor.Write(Plain, 0, 1000);
            if (flush) compressor.Flush();
            compressor.Write(Plain, 1000, 2);
            if (flush) compressor.Flush();
            compressor.Write(Plain, 1002, Plain.Length - 1002);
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
        var second = new ZLibCompressionOptions { CompressionLevel = 2 };
        var secondFixed = new ZLibCompressionOptions { CompressionLevel = 2, CompressionStrategy = ZLibCompressionStrategy.Fixed };

        int result = 0;

        byte[] deflate = Compress(s => new DeflateStream(s, CompressionLevel.Fastest, leaveOpen: true), flush: true);
        result = Math.Max(result, Check(1, deflate, 833, 6411989182336768602));
        if (!ReadsBack(new DeflateStream(new MemoryStream(deflate), CompressionMode.Decompress))) return 2;

        byte[] zlib = Compress(s => new ZLibStream(s, second, leaveOpen: true), flush: false);
        result = Math.Max(result, Check(3, zlib, 561, 13447327139173257522));
        if (!ReadsBack(new ZLibStream(new MemoryStream(zlib), CompressionMode.Decompress))) return 4;

        // The byte that says which operating system wrote it is the one part of a stream that depends on it.
        byte[] gzip = Compress(s => new GZipStream(s, secondFixed, leaveOpen: true), flush: true);
        gzip[9] = 0;
        result = Math.Max(result, Check(5, gzip, 845, 91940851680165587));
        if (!ReadsBack(new GZipStream(new MemoryStream(gzip), CompressionMode.Decompress))) return 6;

        var file = new MemoryStream();
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            using Stream entry = archive.CreateEntry("plain", CompressionLevel.Fastest).Open();
            entry.Write(Plain);
        }

        file.Position = 0;
        using (var archive = new ZipArchive(file, ZipArchiveMode.Read))
        {
            if (!ReadsBack(archive.GetEntry("plain").Open())) return 7;
        }

        return result;
    }
}
