using System;
using System.IO;
using System.IO.Compression;
using System.Text;

// Compression through the streams of System.IO.Compression, at the levels that look for a longer repeat before taking one.
// What is written is hashed and compared with what real .NET wrote, and read back.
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
        int result = 0;

        for (int level = 7; level <= 8; level++)
        {
            var options = new ZLibCompressionOptions { CompressionLevel = level };
            byte[] zlib = Compress(s => new ZLibStream(s, options, leaveOpen: true), flush: level == 7);
            (int length, ulong hash) = level switch { 7 => (570, 6809211510042179979UL), _ => (550, 16199114917964898210UL) };
            result = Math.Max(result, Check(10 * level, zlib, length, hash));
            if (!ReadsBack(new ZLibStream(new MemoryStream(zlib), CompressionMode.Decompress))) return 10 * level + 1;
        }

        // The strategy that takes no short repeat.
        var filtered = new ZLibCompressionOptions { CompressionLevel = 7, CompressionStrategy = ZLibCompressionStrategy.Filtered };
        byte[] deflate = Compress(s => new DeflateStream(s, filtered, leaveOpen: true), flush: false);
        result = Math.Max(result, Check(1, deflate, 545, 15729432794917037946));
        if (!ReadsBack(new DeflateStream(new MemoryStream(deflate), CompressionMode.Decompress))) return 2;

        return result;
    }
}
