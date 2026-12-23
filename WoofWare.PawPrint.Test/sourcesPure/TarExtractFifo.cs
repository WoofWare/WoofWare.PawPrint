using System;
using System.Formats.Tar;
using System.IO;

// A FIFO extracted from a tar archive, which is how managed code comes to call
// `mkfifo`.
//
// The exit code is the index of the first check that failed; 0 means all
// passed.
class Program
{
    static int Main(string[] args)
    {
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

        using var archive = new MemoryStream();
        using (var writer = new TarWriter(archive, TarEntryFormat.Ustar, leaveOpen: true))
        {
            writer.WriteEntry(new UstarTarEntry(TarEntryType.Fifo, "entry") { Mode = mode });
        }
        archive.Position = 0;

        using var reader = new TarReader(archive);
        TarEntry entry = reader.GetNextEntry();
        if (entry is null || entry.EntryType != TarEntryType.Fifo) return 1;

        entry.ExtractToFile("extracted", overwrite: false);
        if (File.GetUnixFileMode("extracted") != mode) return 2;
        if (new FileInfo("extracted").Length != 0) return 3;

        try
        {
            entry.ExtractToFile("extracted", overwrite: false);
            return 4;
        }
        catch (IOException)
        {
        }

        return reader.GetNextEntry() is null ? 0 : 5;
    }
}
