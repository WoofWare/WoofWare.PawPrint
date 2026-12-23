using System;
using System.Collections.Generic;
using System.IO;

// `Directory.CreateTempSubdirectory` and `Path.GetTempFileName`, which make their entries in /tmp
// when TMPDIR is not set. On real .NET that is the host's own /tmp, so this deletes what it makes
// and says nothing about what else is there.
//
// Exits with 0, or with the index of the first check that failed.
//
// Seed (see TempFilesAndDirectories.fs): tmp, a directory.
class Program
{
    static int Main(string[] args)
    {
        var made = new List<FileSystemInfo>();
        try
        {
            return Check(made);
        }
        finally
        {
            foreach (FileSystemInfo entry in made)
            {
                if (entry is DirectoryInfo directory) directory.Delete(recursive: true);
                else entry.Delete();
            }
        }
    }

    static int Check(List<FileSystemInfo> made)
    {
        int check = 1;
        DirectoryInfo plain = Directory.CreateTempSubdirectory();
        made.Add(plain);
        DirectoryInfo prefixed = Directory.CreateTempSubdirectory("pre-");
        made.Add(prefixed);
        if (!plain.Exists || !prefixed.Exists || plain.Name == prefixed.Name) return check;
        check = 2;
        if (plain.Name.Length != 6 || prefixed.Name.Length != 10 || !prefixed.Name.StartsWith("pre-")) return check;
        check = 3;
        const UnixFileMode Owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if (plain.UnixFileMode != Owner || plain.Parent!.FullName != "/tmp") return check;
        check = 4;
        File.WriteAllText(Path.Combine(prefixed.FullName, "inside"), "x");
        if (Directory.GetFiles(prefixed.FullName).Length != 1) return check;

        check = 10;
        var names = new HashSet<string>();
        for (int i = 0; i < 4; i++)
        {
            var file = new FileInfo(Path.GetTempFileName());
            made.Add(file);
            if (!names.Add(file.FullName)) return check;
            if (file.Extension != ".tmp" || file.Name.Length != 13 || !file.Name.StartsWith("tmp")) return check;
            if (file.DirectoryName != "/tmp" || file.Length != 0) return check;
            if (file.UnixFileMode != (UnixFileMode.UserRead | UnixFileMode.UserWrite)) return check;
        }

        // A prefix that names a directory of its own is refused before any call.
        check = 20;
        try
        {
            Directory.CreateTempSubdirectory("a/b");
            return check;
        }
        catch (ArgumentException)
        {
        }

        return 0;
    }
}
