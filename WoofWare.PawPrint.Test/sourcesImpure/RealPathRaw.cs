using System;
using System.Runtime.InteropServices;

// `SystemNative_RealPath`, called directly, on paths relative to the current directory. glibc's
// `realpath` and Darwin's treat a path that goes on past a file differently: the first check
// decides which library this is, and the rest must agree with it. TestRealPath compares the two
// walks with the host's over many more paths.
//
// Exits with 0 if every check passed with glibc's answers, with 100 if every check passed with
// Darwin's, and otherwise with the index of the first that failed.
//
// Seed (see TestImpureCases): f, a file; d, a directory holding e, another; l, a link to d;
// dl, a link to nothing; loop, a link to itself; nx, a directory nobody may search, holding k.
unsafe class Program
{
    [DllImport("libSystem.Native", SetLastError = true)]
    static extern byte* SystemNative_RealPath(byte* path);

    [DllImport("libSystem.Native")]
    static extern void SystemNative_Free(void* block);

    [DllImport("libSystem.Native")]
    static extern uint SystemNative_GetEUid();

    const int ENOENT = 2;
    const int EACCES = 13;
    const int ENOTDIR = 20;
    const int EINVAL = 22;

    static bool linux;

    // What the last call left in errno, which was 0 before it.
    static int errno;

    // The path, or the errno in brackets.
    static string Resolve(string path)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(path + "\0");
        fixed (byte* p = bytes)
        {
            byte* resolved = SystemNative_RealPath(p);
            errno = Marshal.GetLastPInvokeError();
            if (resolved == null) return "[" + errno + "]";
            string text = new string((sbyte*)resolved);
            SystemNative_Free(resolved);
            return text;
        }
    }

    static int Main(string[] args)
    {
        int check = 1;
        string here = Resolve(".");
        if (here[0] != '/') return check;
        string under = here == "/" ? "" : here;
        string first = Resolve("f/");
        if (first != under + "/f" && first != "[" + ENOTDIR + "]") return check;
        linux = first[0] == '[';

        check = 2;
        foreach (string path in new[] { "d", "d/", "./d", "l", "l/", "d/e/..", "l/e/../../d/.", "d//.", "nx/../d" })
        {
            if (Resolve(path) != under + "/d") return check;
        }

        check = 3;
        if (Resolve("l/e") != under + "/d/e" || Resolve("l/..") != here) return check;

        check = 4;
        foreach (string path in new[] { "", "none", "none/..", "dl", "dl/", "none/../d" })
        {
            if (Resolve(path) != "[" + ENOENT + "]") return check;
        }

        check = 5;
        if (Resolve("f/x") != "[" + ENOTDIR + "]") return check;
        check = 6;
        string pastFile = linux ? "[" + ENOTDIR + "]" : under + "/d";
        if (Resolve("f/../d") != pastFile || Resolve("f") != under + "/f") return check;
        check = 7;
        if (Resolve("loop") != "[" + (linux ? 40 : 62) + "]") return check;
        check = 8;
        // Root may search any directory.
        string barred = SystemNative_GetEUid() == 0 ? under + "/nx/k" : "[" + EACCES + "]";
        if (Resolve("nx") != under + "/nx" || Resolve("nx/k") != barred) return check;

        check = 9;
        if (SystemNative_RealPath(null) != null || Marshal.GetLastPInvokeError() != EINVAL) return check;

        // errno after a success: glibc leaves there what the last component's `readlink` failed
        // with for not being a link.
        check = 10;
        if (Resolve("d") != under + "/d" || errno != (linux ? EINVAL : 0)) return check;
        check = 11;
        if (Resolve("/") != "/" || errno != 0) return check;

        return linux ? 0 : 100;
    }
}
