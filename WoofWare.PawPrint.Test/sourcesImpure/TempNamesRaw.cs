using System;
using System.IO;
using System.Runtime.InteropServices;

// `SystemNative_MkdTemp` and `SystemNative_MksTemps`, called directly, for the templates CoreLib
// never passes, which the two C libraries treat differently: glibc fills exactly the six `X`s
// before the suffix and refuses a template with fewer, and Darwin's fills every `X` before the
// suffix, of which there may be none.
//
// The first check decides which library this is, and the rest must agree with it.
//
// Exits with 0 if every check passed with glibc's answers, with 100 if every check passed with
// Darwin's, and otherwise with the index of the first that failed.
//
// Seed (see TempNamesRaw.fs): f, a file; d, a directory; l, a link to d; dl, a link to nothing.
unsafe class Program
{
    [DllImport("libSystem.Native", SetLastError = true)]
    static extern byte* SystemNative_MkdTemp(byte* pathTemplate);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern IntPtr SystemNative_MksTemps(byte* pathTemplate, int suffixLength);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Write(IntPtr fd, byte* buffer, int count);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern long SystemNative_LSeek(IntPtr fd, long offset, int whence);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Read(IntPtr fd, byte* buffer, int count);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_FcntlGetFD(IntPtr fd);

    [DllImport("libSystem.Native", SetLastError = true)]
    static extern int SystemNative_Close(IntPtr fd);

    const int ENOENT = 2;
    const int EEXIST = 17;
    const int ENOTDIR = 20;
    const int EINVAL = 22;

    static readonly byte[] buffer = new byte[8192];

    // The name the last call left in the buffer.
    static string name = "";

    // The descriptor the last successful `Make` answered.
    static IntPtr opened;

    static void Fill(string template)
    {
        for (int i = 0; i < template.Length; i++) buffer[i] = (byte)template[i];
        buffer[template.Length] = 0;
    }

    // Whether the buffer is `template` with `filled` characters before the suffix replaced by
    // letters and digits, and nothing else changed.
    static bool Filled(string template, int suffix, int filled)
    {
        name = new string((sbyte*)Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0));
        if (name.Length != template.Length) return false;
        int past = template.Length - (filled == 0 ? 0 : suffix);
        int changed = 0;
        for (int i = 0; i < name.Length; i++)
        {
            if (i >= past - filled && i < past)
            {
                if (!char.IsAsciiLetterOrDigit(name[i])) return false;
                if (name[i] != 'X') changed++;
            }
            else if (name[i] != template[i]) return false;
        }
        // Six letters are all `X` once in 57 billion calls.
        return filled < 6 || changed > 0;
    }

    // 0 if `mkdtemp` made a directory, and otherwise the errno.
    static int Dir(string template)
    {
        Fill(template);
        fixed (byte* p = buffer)
        {
            byte* made = SystemNative_MkdTemp(p);
            int errno = Marshal.GetLastPInvokeError();
            if (made == p) return 0;
            return made == null && errno != 0 ? errno : -1;
        }
    }

    // 0 if `mkstemps` made a file, and otherwise the errno.
    static int Make(string template, int suffix)
    {
        Fill(template);
        fixed (byte* p = buffer)
        {
            opened = SystemNative_MksTemps(p, suffix);
            int errno = Marshal.GetLastPInvokeError();
            if ((long)opened >= 0) return SystemNative_FcntlGetFD(opened) == 0 ? 0 : -1;
            return (long)opened == -1 && errno != 0 ? errno : -1;
        }
    }

    static bool linux;

    // Each expectation is an errno, or 0 for success, and then how many characters are filled.
    static bool DirIs(string template, (int, int) glibc, (int, int) darwin)
    {
        (int outcome, int filled) = linux ? glibc : darwin;
        if (Dir(template) != outcome || !Filled(template, 0, filled)) return false;
        return outcome != 0 || (Directory.Exists(name) && File.GetUnixFileMode(name) == (UnixFileMode)0b111_000_000);
    }

    static bool FileIs(string template, int suffix, (int, int) glibc, (int, int) darwin)
    {
        (int outcome, int filled) = linux ? glibc : darwin;
        if (Make(template, suffix) != outcome || !Filled(template, suffix, filled)) return false;
        if (outcome != 0) return true;
        if (File.GetUnixFileMode(name) != (UnixFileMode)0b110_000_000) return false;

        byte* data = stackalloc byte[2] { (byte)'h', (byte)'i' };
        if (SystemNative_Write(opened, data, 2) != 2) return false;
        data[0] = data[1] = 0;
        if (SystemNative_LSeek(opened, 0, 0) != 0) return false;
        if (SystemNative_Read(opened, data, 2) != 2 || data[0] != 'h' || data[1] != 'i') return false;
        return SystemNative_Close(opened) == 0 && File.ReadAllText(name) == "hi";
    }

    static bool Both(string template, int glibc, int glibcFilled, int darwin, int darwinFilled) =>
        DirIs(template, (glibc, glibcFilled), (darwin, darwinFilled))
        && FileIs(template, 0, (glibc, glibcFilled), (darwin, darwinFilled));

    static int Main(string[] args)
    {
        // Pinned for good, because `Filled` reads it by address.
        GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);

        int check = 1;
        int first = Dir("firstX");
        if (first != 0 && first != EINVAL) return check;
        linux = first == EINVAL;

        // Where every library agrees.
        check = 2;
        if (!Both("XXXXXX", 0, 6, 0, 6)) return check;
        check = 3;
        if (!Both("aXXXXXX", 0, 6, 0, 6) || !Both("d/XXXXXX", 0, 6, 0, 6)) return check;
        check = 4;
        if (!Both("d//bXXXXXX", 0, 6, 0, 6) || !Both("l/XXXXXX", 0, 6, 0, 6)) return check;
        check = 5;
        if (!name.StartsWith("l/") || !File.Exists("d/" + name.Substring(2))) return check;
        check = 6;
        if (!Both("", EINVAL, 0, EINVAL, 0)) return check;
        check = 7;
        if (!Both("dl/XXXXXX", ENOENT, 6, ENOENT, 6) || !Both("none/x/XXXXXX", ENOENT, 6, ENOENT, 6)) return check;
        check = 8;
        if (!Both("f/XXXXXX", ENOTDIR, 6, ENOTDIR, 6)) return check;

        // How many `X`s are filled.
        check = 10;
        if (!Both("bXXXXX", EINVAL, 0, 0, 5)) return check;
        check = 11;
        if (!Both("cXXXXXXXX", 0, 6, 0, 8)) return check;
        check = 12;
        if (!DirIs("newdir", (EINVAL, 0), (0, 0)) || !FileIs("newfile", 0, (EINVAL, 0), (0, 0))) return check;
        check = 13;
        if (!Both("f", EINVAL, 0, EEXIST, 0) || !Both("d", EINVAL, 0, EEXIST, 0)) return check;
        check = 14;
        if (!Both("none/new", EINVAL, 0, ENOENT, 0) || !Both("f/new", EINVAL, 0, ENOTDIR, 0)) return check;
        check = 15;
        if (!Both("XXXXXX/", EINVAL, 0, ENOENT, 0)) return check;
        // The `X`s here are not at the end, so Darwin takes the name as it is.
        check = 16;
        if (!DirIs("XXXXXX.d", (EINVAL, 0), (0, 0)) || !FileIs("XXXXXX.f", 0, (EINVAL, 0), (0, 0))) return check;

        // The suffix.
        check = 20;
        if (!FileIs("tmpXXXXXX.tmp", 4, (0, 6), (0, 6)) || !name.EndsWith(".tmp")) return check;
        check = 21;
        if (!FileIs("d/tmpXXXXXX.tmp", 4, (0, 6), (0, 6))) return check;
        check = 22;
        if (!FileIs("eXXXXXX", 2, (EINVAL, 0), (0, 4))) return check;
        check = 23;
        if (!FileIs("XXXXXX/tmp", 4, (ENOENT, 6), (EINVAL, 0))) return check;
        check = 24;
        if (!FileIs("XXXXXX", -1, (EINVAL, 0), (EINVAL, 0))) return check;
        check = 25;
        if (!FileIs("XXXXXX", 6, (EINVAL, 0), (EINVAL, 0))) return check;
        check = 26;
        if (!FileIs("XXXXXX", int.MaxValue, (EINVAL, 0), (EINVAL, 0))) return check;
        // A negative suffix is refused before the template is read.
        check = 27;
        if ((long)SystemNative_MksTemps(null, -1) != -1 || Marshal.GetLastPInvokeError() != EINVAL) return check;

        // Lengths. PATH_MAX counts the terminator, and a name holds 255 bytes.
        int tooLong = linux ? 36 : 63;
        int pathMax = linux ? 4096 : 1024;
        check = 30;
        if (!Both(new string('g', 249) + "XXXXXX", 0, 6, 0, 6)) return check;
        check = 31;
        if (!Both(new string('g', 250) + "XXXXXX", tooLong, 6, tooLong, 6)) return check;
        check = 32;
        string dots = "./" + new string('/', pathMax - 1 - 8);
        if (!Both(dots + "XXXXXX", 0, 6, 0, 6)) return check;
        // Darwin measures the path before it fills anything, and glibc leaves that to the kernel.
        check = 33;
        if (!Both(dots + "/XXXXXX", tooLong, 6, tooLong, 0)) return check;

        pin.Free();
        return linux ? 0 : 100;
    }
}
