using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;

// .NET 11's DeflateEncoder, ZLibEncoder and GZipEncoder, each making a second stream after Reset. What is written is hashed
// and compared with what real .NET wrote. This is compiled against .NET 10, which has none of them, so it finds them by
// reflection.
public static class Program
{
    private delegate OperationStatus CompressCall(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool isFinalBlock);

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

    // Four words of two letters, in some order.
    private static byte[] MakePlain(uint seed)
    {
        uint Next()
        {
            seed = unchecked(seed * 1103515245 + 12345);
            return (seed >> 16) & 0x7fff;
        }

        byte[][] words = new byte[4][];
        for (int i = 0; i < words.Length; i++)
        {
            words[i] = new byte[1 + Next() % 8];
            for (int j = 0; j < words[i].Length; j++) words[i][j] = (byte)('a' + Next() % 2);
        }

        byte[] plain = new byte[200];
        int at = 0;
        while (at < plain.Length)
        {
            foreach (byte b in words[Next() % 4])
            {
                if (at < plain.Length) plain[at++] = b;
            }
        }

        return plain;
    }

    private sealed class Encoder : IDisposable
    {
        private readonly object encoder;
        private readonly CompressCall compress;
        private readonly Action reset;

        public Encoder(Type type, int quality)
        {
            encoder = Activator.CreateInstance(type, quality);
            compress = type.GetMethod("Compress").CreateDelegate<CompressCall>(encoder);
            reset = type.GetMethod("Reset").CreateDelegate<Action>(encoder);
        }

        public byte[] Compress(ReadOnlySpan<byte> data, bool last)
        {
            byte[] output = new byte[512];
            OperationStatus status = compress(data, output, out int consumed, out int written, last);
            if (status != OperationStatus.Done || consumed != data.Length) throw new Exception($"{status}, {consumed}");
            return output.AsSpan(0, written).ToArray();
        }

        public void Reset() => reset();

        public void Dispose() => ((IDisposable)encoder).Dispose();
    }

    private static int failures;

    private static void Check(string what, byte[] compressed, string expected)
    {
        string actual = compressed.Length + " " + Hash(compressed).ToString("x16", CultureInfo.InvariantCulture);
        if (actual == expected) return;
        failures++;
        Console.WriteLine($"{what}: {actual}");
    }

    public static int Main(string[] args)
    {
        Type deflate = typeof(DeflateStream).Assembly.GetType("System.IO.Compression.DeflateEncoder");
        if (deflate == null) return 100;

        // At each of these levels but the first, the second stream is not the one that a new encoder makes of the same data,
        // because of what the first left in the window.
        foreach ((int quality, uint seed, int length, string afresh, string after) in new[]
        {
            (0, 21u, 41, "46 51ea6caceb229ffa", "46 51ea6caceb229ffa"),
            (2, 54u, 74, "30 c97327a3a5fba1c2", "30 c99befa3a61e47ae"),
            (4, 21u, 41, "13 bb612706bb4a25f1", "13 bc3aa706bc02f031"),
            (6, 21u, 41, "13 bb612706bb4a25f1", "13 bc3aa706bc02f031"),
            (8, 21u, 41, "13 bb612706bb4a25f1", "13 bc3aa706bc02f031"),
        })
        {
            byte[] plain = MakePlain(seed);
            using var used = new Encoder(deflate, quality);
            used.Compress(plain, last: true);
            used.Reset();
            Check($"level {quality} after a stream", used.Compress(plain.AsSpan(0, length), last: true), after);

            using var fresh = new Encoder(deflate, quality);
            Check($"level {quality} afresh", fresh.Compress(plain.AsSpan(0, length), last: true), afresh);
        }

        // At level 1, a stream made after one that was left in the middle of a block has no header for its first block.
        foreach ((int quality, string after) in new[] { (1, "13 e145cd3e5698ab00"), (6, "13 bc3aa706bc02f031") })
        {
            byte[] plain = MakePlain(21);
            using var used = new Encoder(deflate, quality);
            byte[] large = new byte[400];
            plain.CopyTo(large, 0);
            plain.CopyTo(large, 200);
            used.Compress(large, last: false);
            used.Reset();
            Check($"level {quality} after part of a stream", used.Compress(plain.AsSpan(0, 41), last: true), after);
        }

        // Each header and checksum is of the second stream alone.
        foreach ((string name, Func<Stream, Stream> open) in new (string, Func<Stream, Stream>)[]
        {
            ("ZLibEncoder", s => new ZLibStream(s, CompressionMode.Decompress)),
            ("GZipEncoder", s => new GZipStream(s, CompressionMode.Decompress)),
        })
        {
            byte[] plain = MakePlain(21);
            using var encoder = new Encoder(deflate.Assembly.GetType("System.IO.Compression." + name), 6);
            encoder.Compress(plain, last: true);
            encoder.Reset();
            byte[] compressed = encoder.Compress(plain.AsSpan(0, 41), last: true);

            var back = new MemoryStream();
            using (Stream decompressor = open(new MemoryStream(compressed))) decompressor.CopyTo(back);
            if (!back.ToArray().AsSpan().SequenceEqual(plain.AsSpan(0, 41)))
            {
                failures++;
                Console.WriteLine($"{name} does not read back");
            }
        }

        return failures;
    }
}
