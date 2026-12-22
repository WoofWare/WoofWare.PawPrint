using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

// CompressionNative_Crc32, by a P/Invoke of the guest's own and through ZipArchive, whose
// NoCompression entries are stored rather than deflated and so need no other compression native.
public unsafe class Program
{
    [DllImport("libSystem.IO.Compression.Native", EntryPoint = "CompressionNative_Crc32")]
    static extern uint Crc32(uint crc, byte* buffer, int len);

    static int CheckNative()
    {
        byte[] data = Encoding.ASCII.GetBytes("123456789");
        fixed (byte* p = data)
        {
            if (Crc32(0, p, 9) != 0xCBF43926u) return 1;

            // A running value: the same bytes in two pieces.
            if (Crc32(Crc32(0, p, 4), p + 4, 5) != 0xCBF43926u) return 2;

            // No bytes leave the running value as it was.
            if (Crc32(0x12345678u, p, 0) != 0x12345678u) return 3;

            // Only the bytes asked for are read.
            if (Crc32(0, p, 1) != 0x83DCEFB7u) return 4;
        }

        // A null buffer answers 0, whatever the running value and the length.
        if (Crc32(0x12345678u, null, 0) != 0u) return 5;
        if (Crc32(0x12345678u, null, 9) != 0u) return 6;
        if (Crc32(0x12345678u, null, -1) != 0u) return 7;

        return 0;
    }

    static int CheckZip()
    {
        byte[] data = new byte[1000];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)(i * 31 + (i >> 5));

        using (MemoryStream storage = new MemoryStream())
        {
            using (ZipArchive writer = new ZipArchive(storage, ZipArchiveMode.Create, leaveOpen: true))
            {
                ZipArchiveEntry entry = writer.CreateEntry("data", CompressionLevel.NoCompression);
                entry.LastWriteTime = new DateTimeOffset(2020, 1, 2, 3, 4, 6, TimeSpan.Zero);
                using (Stream stream = entry.Open())
                {
                    stream.Write(data, 0, 400);
                    stream.Write(data, 400, 600);
                }
            }

            storage.Position = 0;
            using (ZipArchive reader = new ZipArchive(storage, ZipArchiveMode.Read, leaveOpen: true))
            {
                ZipArchiveEntry entry = reader.GetEntry("data");
                if (entry == null) return 11;
                if (entry.Length != data.Length) return 12;

                uint expected;
                fixed (byte* p = data) expected = Crc32(0, p, data.Length);
                if (entry.Crc32 != expected) return 13;

                byte[] back = new byte[data.Length];
                using (Stream stream = entry.Open()) stream.ReadExactly(back);
                if (!back.AsSpan().SequenceEqual(data)) return 14;
            }
        }

        return 0;
    }

    public static int Main(string[] args)
    {
        int native = CheckNative();
        if (native != 0) return native;
        return CheckZip();
    }
}
