using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;

// Decompression through .NET 11's ZstandardStream and ZstandardDecoder, on frames that are whole, that end early, that are
// corrupt and that follow one another. Zstandard's own encoder made the data. This is compiled against .NET 10, which has
// neither class, so it finds them by reflection.
public static class Program
{
    // Level 19, with the size of the content and a checksum.
    private static readonly byte[] Small = Convert.FromBase64String(
        "KLUv/WS6EU0TAAbwXhmQKRkOALb9+qLAH56Z71ZKmWSSaSjftQIXYwBTAFQAbJRncKvFgqZqmahUnel83ksvlY/rqkTD1JZmuXld"
        + "+WK5QaSi4VzOSyuUl+l6MOyyLMltJKnKJyrPPH6pyGlXhFuSBhsQDgYBhQQBFCBAGDYASFhQSBgKBBKGAQeGDQUDBwUCYVNfdnhu"
        + "33eSS8oPEip3ZB68XLoQkbMsrlFIeFMpdwo3mUw4l8sLMtU6npP3patYHmW7TOHwpy7pNLfPMysVZZuC6jExrz4uLSUkhHQ4aIyI"
        + "6ALkcvlR4bsllcWNtFqxVVT2EFFdZl7xSyty2dhFFBTulMoLiZtHI7o1ZdppqFoz85nPpZeRjz2uRkyY2Ck94XCrzYafermnU5Hn"
        + "c4n/0srlNfuuVzwGPF0suhVEYtFjOLw4zlPaEApfVdOsT4NBW1qWbJQkN3YcScRazT9ptLI5mz3K75OOMtlJ87zaF4t5XtdxHcdt"
        + "40aOqrxTUc1Tc/Z16UpKHgGBZagRQHHN/d/RNwqtAREkEJMIGqgP+tvWCVXY2rZOqMJW23VCFbba1gmrsNW2TqiSrbZ1QhX2/jpK"
        + "+G/VLD/2VVKcwkCrBBIgQ9oV2mp0BTFKk0tsxW8Xt0rCIEZxXr9EauiDDpRDH3SgLkoBFK4oTsEgRnGyZQEbUIAMLHlTGMQoTmpZ"
        + "YAMKEAMbULqCGIpTGGiVgAJkYAMKoHBFcQoDsYKutmD5MOP2jvEoUGZBDOJotwKNWBCDWIFGLIhBD+K4hKYBILCQG3nII48cryh0"
        + "/xCtLhLujHujnXFfITo74xXxFfGKKLpmAKoKas+8Uw==");

    // Level 1, and a window of 1 KiB, so that Zstandard goes round its buffer. It does not say how large the content is.
    private static readonly byte[] Large = Convert.FromBase64String(
        "KLUv/QAA1AUAIskZGKAnbQBsNxNbzHffqWrIy6UtaTMHf7A+AmSOYxRZ0k67oG209fZvv1y2vN37VFdLQZsZMfffvPttl5mZ7j5V"
        + "96XkZaIR0/69u21mZI5jFEXIIYE5BBAGhIoAScIkZAgJDQpUZI5jBE2oMbR8/T8DsDNSHBAshUIz8y+ZWOKpKtuMVGJMUbYkxki2"
        + "aFHxF/RL+4C73CKuGtyo4rb8xZa8FkwLoLV2NMm7zQimrI7vMOnS0TExw1YBDAQA80cPiJVGxMJCq+++TnXLpZg5E11GzNt/r3fP"
        + "Ymvan/W6GXf/q25eKbmZaCMmmv1+WnZ357K73Lu9u9pabBcXB02oEKB3A9Ab6RAUaMJR9HKP8+SuemSWs6xILqKAz172LT39JknO"
        + "rWH2uctMlYEq1tWF/y71IEAPPwWpLEEaqgFYhAMAw8cPxYullIKlJJZSjqX4sBQ1LOWFpexLyfJM5zP1z8R7pp+59czcy7xepstl"
        + "5mXqDzHvEO9DPDvEQ7Q1YqkRq5gCTZgQsOMDABAmjUSywgMB82IA2nTfNDreP04Y+6TvHyeMfdL3jxPGPkHm+sEhBVwEAKMIEgJz"
        + "CCAMCF1Z2W2XlZVVWVlZ6e5W7m59d827W7t7qrtP3c3rrlp3TXe9RfWlqCYW1b2i6qKKVVRVU9UlVRNT9al6ZylaWQiQBEuoEKjk"
        + "A9A7ORAGUSDRkg+diazPYFIZAWaql6lbZlZmpNRTbdCTvlUbYicd7dvoUT/LID/KR/XRJvtXPqrJOiklBAAjBgyFpX33XtXVLAV/"
        + "mWgfYu7+m+XuR9tnM7Mqc1mZqe4+U3X/Us5mZWWGWKZ/WZYRcigwILAzkg6HoEsM+RAjXFnQLcZxiBF5MEgQI1/ECCcLdImRDzGF"
        + "O1pvs3zgjmUjH2KEIwu6xJRPIJa1yKd7YNN0LF2wcQhnaKSImzJzFrk/QbY=");

    private static byte[] Plain()
    {
        var text = new StringBuilder();
        for (int i = 0; i < 120; i++)
        {
            text.Append("line ").Append(i).Append(" of the text: ").Append(i).Append(" squared is ").Append(i * i).Append('\n');
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private delegate OperationStatus DecompressCall(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written);

    private delegate bool TryDecompressCall(ReadOnlySpan<byte> source, Span<byte> destination, out int written);

    private delegate bool TryGetLengthCall(ReadOnlySpan<byte> data, out long length);

    private static Type Find(string name) => typeof(DeflateStream).Assembly.GetType("System.IO.Compression." + name);

    private static Stream Open(byte[] data) =>
        (Stream)Find("ZstandardStream")
            .GetConstructor(new[] { typeof(Stream), typeof(CompressionMode) })
            .Invoke(new object[] { new MemoryStream(data), CompressionMode.Decompress });

    private static bool ReadsAs(Stream stream, byte[] expected, int repeats, int chunk)
    {
        byte[] buffer = new byte[chunk];
        int total = 0;
        while (true)
        {
            int read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0) return total == expected.Length * repeats;

            for (int i = 0; i < read; i++)
            {
                if (buffer[i] != expected[(total + i) % expected.Length]) return false;
            }

            total += read;
        }
    }

    // 0 if reading `data` raises InvalidDataException.
    private static int IsInvalid(byte[] data)
    {
        try
        {
            using Stream stream = Open(data);
            stream.CopyTo(Stream.Null);
            return 1;
        }
        catch (InvalidDataException)
        {
            return 0;
        }
    }

    public static int Main(string[] args)
    {
        Type decoderType = Find("ZstandardDecoder");
        if (decoderType == null) return 100;

        byte[] plain = Plain();

        using (Stream stream = Open(Small))
        {
            if (!ReadsAs(stream, plain, 1, 4096)) return 1;
        }

        // Three frames, one of which is to be skipped, and then what is not a frame.
        byte[] frames = new byte[Large.Length + 11 + Small.Length + 5];
        Large.CopyTo(frames, 0);
        new byte[] { 0x50, 0x2A, 0x4D, 0x18, 3, 0, 0, 0, 1, 2, 3 }.CopyTo(frames, Large.Length);
        Small.CopyTo(frames, Large.Length + 11);
        using (Stream stream = Open(frames))
        {
            if (!ReadsAs(stream, plain, 2, 700)) return 2;
        }

        var tryDecompress = decoderType
            .GetMethod("TryDecompress", new[] { typeof(ReadOnlySpan<byte>), typeof(Span<byte>), typeof(int).MakeByRefType() })
            .CreateDelegate<TryDecompressCall>();
        byte[] output = new byte[plain.Length];
        if (!tryDecompress(Small, output, out int written) || written != plain.Length) return 3;
        if (!output.AsSpan().SequenceEqual(plain)) return 4;
        if (tryDecompress(Small, output.AsSpan(1), out written) || written != 0) return 5;

        var tryGetLength = decoderType.GetMethod("TryGetMaxDecompressedLength").CreateDelegate<TryGetLengthCall>();
        if (!tryGetLength(Small, out long length) || length != plain.Length) return 6;
        if (tryGetLength(Small.AsSpan(0, 100), out length)) return 7;

        // The input a hundred bytes at a time, into one buffer.
        Array.Clear(output);
        object decoder = Activator.CreateInstance(decoderType);
        var decompress = decoderType.GetMethod("Decompress").CreateDelegate<DecompressCall>(decoder);
        int consumed = 0;
        int produced = 0;
        OperationStatus status = OperationStatus.NeedMoreData;
        while (status == OperationStatus.NeedMoreData && consumed < Large.Length)
        {
            ReadOnlySpan<byte> source = Large.AsSpan(consumed, Math.Min(100, Large.Length - consumed));
            status = decompress(source, output.AsSpan(produced), out int read, out written);
            consumed += read;
            produced += written;
        }

        if (status != OperationStatus.Done || consumed != Large.Length || produced != plain.Length) return 8;
        if (!output.AsSpan().SequenceEqual(plain)) return 9;
        ((IDisposable)decoder).Dispose();

        // A window of 1 KiB is as much as this decoder allows, and `Small` needs more unless it is decoded at once.
        decoder = Activator.CreateInstance(decoderType, 10);
        decompress = decoderType.GetMethod("Decompress").CreateDelegate<DecompressCall>(decoder);
        try
        {
            decompress(Small.AsSpan(0, 100), output, out _, out _);
            return 10;
        }
        catch (IOException)
        {
        }

        decoderType.GetMethod("Reset").Invoke(decoder, null);
        if (decompress(Small, output, out _, out written) != OperationStatus.Done || written != plain.Length) return 11;
        ((IDisposable)decoder).Dispose();

        byte[] corrupt = (byte[])Small.Clone();
        for (int i = 60; i < 80; i++) corrupt[i] ^= 0xFF;
        if (IsInvalid(corrupt) != 0) return 12;
        if (IsInvalid(Small.AsSpan(0, 300).ToArray()) != 0) return 13;

        return 0;
    }
}
