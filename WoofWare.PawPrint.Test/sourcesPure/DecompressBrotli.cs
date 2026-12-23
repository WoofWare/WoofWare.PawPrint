using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Text;

// Decompression through System.IO.Compression.Brotli: BrotliStream and BrotliDecoder, on streams that are whole, that end
// early and that are corrupt. Brotli's own encoder made the data.
public static class Program
{
    // Quality 11, a window of 22 bits, and the mode for text.
    private static readonly byte[] Small = Convert.FromBase64String(
        "G7kSaIyUqsN7KK0bzv6WAJFJjG8QHbK5IOiiCfPy5q5z98q3bpPyg8EDjpCQIBTCIXGAODia4G+BFxaCR3qFX9KjeO5p+vv8h68KijeG"
        + "pJtjNLeG5RdGrPbQRpRjEk/vcON0RxxVj+M/hD+EdwKK5hBL1rBrPCMt26Op1SJtxRmben7jWqdj5Kp7hBthETBQNIdZssa5RsOqZXu8"
        + "1GqJtuKMl3p6PLXON85V9TxzM1gGFCiaIyxJX4SsJmZcyzbc1HqRthIZTT0/Jq3zYbvqnitujNUgQDE4jiWLF9d4OLds00mt9hK0FQcy"
        + "9fwQWudj4Kp7Gtws1gULFE0CliweXOPh0LJNmVrtNdBWHDip54fcOh8TV93Tx02wBgQomjyxZHF2jYemZfkymlov0lYcZlPPD1/rfESu"
        + "uucLNw/rAwWK4rUwSxY813gYtWzjl1ov0VYc3ks9P6rW6a7gXHVPmZvDesBA0WTDksWTazzctSxfD5taL9JWHKap58emdT6eXXXPipti"
        + "Ka4jUDTRsWThuMZD3LLNTWq1V6GtOIip54fROh+Bq+pHD9fvZz96A+pkcApMhabhnJgZNB2ex+R674Q2E5ma5Is37ebFzcTZKHfcEStx"
        + "F4FkcI6YCs21c2LmS9Ph2SbXex9pM5HpTb54M9e8uFk5+0tXzifDDw==");

    // Quality 2, and a window of 10 bits, so that the text goes round the ring buffer.
    private static readonly byte[] Large = Convert.FromBase64String(
        "ociVAABUVVVV//e4nOxwFF6ERSRvtwRIT8gASMiEzIgESKqqqqr/w8XB4hKqfhK73YnOh7iZ6iVc7OZwj8vN7BQut/Cj3a9BVVVV9Q8k"
        + "Bgx+EDDwm4HA/h8/33+9nnp+f38+f7yez9f/zy9PPR9//n39+/r2vH889faZALhBCN4sgm4nhr8RSaM/2RJkUywZzOacZLFbSpPDbduh"
        + "Co1+hRL1O9WJBiMayWabqJYzn3R+u5ZVeAvoSxX0CiU7og1nbH62xymkWK3d8f9QelfRycVGstlGsnmNZGsaydZjJJcYyZmINkfm5Gd7"
        + "ZE61dkfG9q4S1HImatxcK0Elak0qOZWoravkVAJLXMmpiZswUQmeWKVxUAldbCWnnrBrtuM9mj2sPBE6EZnpJ7IxjSfeJmZxW5vF7WSm"
        + "O8tMBwEzHWSZ6aDKTAdd1uzOtmbvDEZyTI5VGzu5NVcNO3k9rBr2h6zZKcy4atgp7kzVsFPawaphp7zTVWCmbsTCpObmqhiT2huuAhO6"
        + "WJhwnYXppoUJqy1M2GthwqGFCU9sON1nw4ku23CisTacaNGGE+2x4fSODWfviWnDmZej7dH2VM12RzLsYbVwe2zLzfSMq4WbmZ2pFm5m"
        + "d7BauDm109XCnXMjttwc3Vy1xs3pG64WbszYlhtztOP1hR0vlmvHi3XseLGxHS92ZcfrV3a8OMKOF+ey48Wl7HhxW+9Q+ovSE1W6ROFz"
        + "wS9GVgqHk71EyUQj9V+ijHhsSy9RDXtiSpeoINmpyDoyu52vLjeR9bxE3SM3duPfAhMT3AmFYKWoEKxsKwQrJwrByjuF4C4qBKvcCsGq"
        + "rEKw6qgQ/BjBGw==");

    private static byte[] Plain()
    {
        var text = new StringBuilder();
        for (int i = 0; i < 120; i++)
        {
            text.Append("line ").Append(i).Append(" of the text: ").Append(i).Append(" squared is ").Append(i * i).Append('\n');
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static bool ReadsAs(Stream stream, byte[] expected, int chunk)
    {
        byte[] buffer = new byte[chunk];
        int total = 0;
        while (true)
        {
            int read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0) return total == expected.Length;
            if (total + read > expected.Length) return false;
            if (!buffer.AsSpan(0, read).SequenceEqual(expected.AsSpan(total, read))) return false;
            total += read;
        }
    }

    public static int Main(string[] args)
    {
        byte[] plain = Plain();

        using (var stream = new BrotliStream(new MemoryStream(Small), CompressionMode.Decompress))
        {
            if (!ReadsAs(stream, plain, 4096)) return 1;
        }

        using (var stream = new BrotliStream(new MemoryStream(Large), CompressionMode.Decompress))
        {
            if (!ReadsAs(stream, plain, 700)) return 2;
        }

        byte[] output = new byte[plain.Length];
        if (!BrotliDecoder.TryDecompress(Small, output, out int written) || written != plain.Length) return 3;
        if (!output.AsSpan().SequenceEqual(plain)) return 4;
        if (BrotliDecoder.TryDecompress(Small, output.AsSpan(1), out written)) return 5;

        // The input a hundred bytes at a time, into one buffer.
        Array.Clear(output);
        var decoder = new BrotliDecoder();
        int consumed = 0;
        int produced = 0;
        OperationStatus status = OperationStatus.NeedMoreData;
        while (status == OperationStatus.NeedMoreData && consumed < Large.Length)
        {
            ReadOnlySpan<byte> source = Large.AsSpan(consumed, Math.Min(100, Large.Length - consumed));
            status = decoder.Decompress(source, output.AsSpan(produced), out int read, out written);
            consumed += read;
            produced += written;
        }

        if (status != OperationStatus.Done || consumed != Large.Length || produced != plain.Length) return 6;
        if (!output.AsSpan().SequenceEqual(plain)) return 7;
        decoder.Dispose();

        byte[] corrupt = (byte[])Small.Clone();
        for (int i = 20; i < 40; i++) corrupt[i] = 0xFF;
        try
        {
            using var stream = new BrotliStream(new MemoryStream(corrupt), CompressionMode.Decompress);
            ReadsAs(stream, plain, 4096);
            return 8;
        }
        catch (InvalidOperationException)
        {
        }
        catch (InvalidDataException)
        {
        }

        using (var stream = new BrotliStream(new MemoryStream(Small, 0, 200), CompressionMode.Decompress))
        {
            if (ReadsAs(stream, plain, 4096)) return 9;
        }

        return 0;
    }
}
