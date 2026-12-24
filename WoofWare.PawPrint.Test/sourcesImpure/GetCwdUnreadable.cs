using System;
using System.Runtime.InteropServices;

// `SystemNative_GetCwd` from a directory its process may search but not read.
//
// Linux's getcwd is a system call, which asks for no permission. Darwin's is a library function,
// which cannot open such a directory to ask where it is, and so finds it by reading each directory
// above; it then leaves 0 in errno, although it succeeded. A CoreLib caller zeroes errno first, so
// only a P/Invoke that does not ask for SetLastError can see that.
//
// The current directory is /g/p/c, of mode 0311, below two of mode 0755, all the caller's.
// Exits with 0 for Linux's answers and 100 for Darwin's, or with the index of the first check that
// failed. Which of the two it is held to is decided by the first answer.
unsafe class Program
{
    [DllImport("libSystem.Native")]
    static extern byte* SystemNative_GetCwd(byte* buffer, int bufferSize);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_GetErrNo();

    [DllImport("libSystem.Native")]
    static extern void SystemNative_SetErrNo(int errorCode);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_ChDir(byte* path);

    [DllImport("libSystem.Native")]
    static extern int SystemNative_ChMod(byte* path, int mode);

    const int Before = 77;
    const int EACCES = 13;
    const int ERANGE = 34;

    static bool Answers(string path, int errno)
    {
        byte* buffer = stackalloc byte[256];
        SystemNative_SetErrNo(Before);
        byte* answer = SystemNative_GetCwd(buffer, 256);
        int after = SystemNative_GetErrNo();
        return answer == buffer && Marshal.PtrToStringUTF8((IntPtr)buffer) == path && after == errno;
    }

    static bool Fails(int size, int errno)
    {
        byte* buffer = stackalloc byte[256];
        SystemNative_SetErrNo(Before);
        byte* answer = SystemNative_GetCwd(buffer, size);
        return answer == null && SystemNative_GetErrNo() == errno;
    }

    static int Main(string[] args)
    {
        bool darwin = Answers("/g/p/c", 0);
        if (!darwin && !Answers("/g/p/c", Before)) return 1;
        if (!Fails(6, ERANGE)) return 2;

        fixed (byte* parent = "..\0"u8, back = "c\0"u8)
        {
            // The library reads this one, and so may not without permission.
            if (SystemNative_ChMod(parent, 0x49 /* 0111 */) != 0) return 3;
            if (darwin ? !Fails(256, EACCES) : !Answers("/g/p/c", Before)) return 4;
            if (SystemNative_ChMod(parent, 0x1ED /* 0755 */) != 0) return 5;

            if (SystemNative_ChDir(parent) != 0) return 6;
            if (!Answers("/g/p", Before)) return 7;
            if (SystemNative_ChDir(back) != 0) return 8;
        }

        if (!Answers("/g/p/c", darwin ? 0 : Before)) return 9;
        return darwin ? 100 : 0;
    }
}
