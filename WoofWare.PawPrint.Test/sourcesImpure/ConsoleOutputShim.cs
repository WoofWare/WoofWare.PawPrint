using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

// `SystemNative_Log` and `SystemNative_LogError`, from CoreLib's own `Internal.Console` and
// from hand-rolled P/Invokes, each writing into a pipe that this reads back; and
// `SystemNative_SNPrintF_1I` and `SystemNative_SNPrintF_1S`.
//
// The exit code is the index of the first check that failed; 0 means all passed.
unsafe class Program
{
    [DllImport("libSystem.Native")] static extern void SystemNative_Log(byte* buffer, int length);
    [DllImport("libSystem.Native")] static extern void SystemNative_LogError(byte* buffer, int length);
    [DllImport("libSystem.Native")] static extern int SystemNative_SNPrintF_1I(byte* str, int size, byte* format, int argument);
    [DllImport("libSystem.Native")] static extern int SystemNative_SNPrintF_1S(byte* str, int size, byte* format, byte* argument);
    [DllImport("libSystem.Native")] static extern int SystemNative_Pipe(int* fds, int flags);
    [DllImport("libSystem.Native")] static extern IntPtr SystemNative_Dup(IntPtr fd);
    [DllImport("libSystem.Native")] static extern int SystemNative_Close(IntPtr fd);
    [DllImport("libSystem.Native")] static extern int SystemNative_Read(IntPtr fd, byte* buffer, int count);

    // Whether the kernel is Darwin's, which the harness says by the presence of a
    // file: `OperatingSystem.IsMacOS()` answers for the CoreLib in use.
    static readonly bool Darwin = File.Exists("darwin");

    // Make `fd`, which is open, another descriptor for `source`: a dup takes the lowest
    // number free, and those below `fd` are open.
    static bool Redirect(int fd, IntPtr source) =>
        SystemNative_Close(fd) == 0 && SystemNative_Dup(source) == fd;

    static string Read(int fd)
    {
        byte* buffer = stackalloc byte[256];
        int count = SystemNative_Read(fd, buffer, 256);
        return count < 0 ? "failed" : Encoding.UTF8.GetString(buffer, count);
    }

    static void Log(string text)
    {
        fixed (byte* bytes = Encoding.UTF8.GetBytes(text)) SystemNative_Log(bytes, Encoding.UTF8.GetByteCount(text));
    }

    static void LogError(string text)
    {
        fixed (byte* bytes = Encoding.UTF8.GetBytes(text)) SystemNative_LogError(bytes, Encoding.UTF8.GetByteCount(text));
    }

    // 0, or the check that failed. Standard output and error are pipes while it runs, so it
    // prints nothing.
    static int Logs(int* output, int* error)
    {
        Log("héllo\n");
        if (Read(output[0]) != "héllo\n") return 1;
        LogError("wörld");
        if (Read(error[0]) != "wörld") return 2;

        // Nothing, from nowhere.
        SystemNative_Log(null, 0);
        SystemNative_LogError(null, 0);
        Log("after");
        if (Read(output[0]) != "after") return 3;

        // Each leaves errno alone.
        byte one = (byte)'1';
        Marshal.SetLastSystemError(7);
        SystemNative_Log(&one, 1);
        if (Marshal.GetLastSystemError() != 7 || Read(output[0]) != "1") return 4;

        // CoreLib's own.
        Type console = typeof(object).Assembly.GetType("Internal.Console")!;
        console.GetMethod("WriteLine", new[] { typeof(string) })!.Invoke(null, new object[] { "from CoreLib" });
        if (Read(output[0]) != "from CoreLib\n") return 5;
        Type errors = console.GetNestedType("Error")!;
        errors.GetMethod("Write", new[] { typeof(string) })!.Invoke(null, new object[] { "its error" });
        if (Read(error[0]) != "its error") return 6;

        // Darwin's C library keeps what it could not write, for the next call.
        if (Darwin) return 0;
        if (SystemNative_Close(2) != 0) return 7;
        Marshal.SetLastSystemError(7);
        SystemNative_LogError(&one, 1);
        if (Marshal.GetLastSystemError() != 9) return 8;
        if (SystemNative_Dup(error[1]) != 2) return 9;
        LogError("again");
        if (Read(error[0]) != "again") return 10;
        return 0;
    }

    static string Format(string format, int argument, int size, out int count)
    {
        byte* buffer = stackalloc byte[64];
        new Span<byte>(buffer, 64).Fill((byte)'~');
        fixed (byte* f = Encoding.UTF8.GetBytes(format + "\0")) count = SystemNative_SNPrintF_1I(buffer, size, f, argument);
        return Encoding.UTF8.GetString(buffer, 12);
    }

    static string Format(string format, string argument, int size, out int count)
    {
        byte* buffer = stackalloc byte[64];
        new Span<byte>(buffer, 64).Fill((byte)'~');
        fixed (byte* f = Encoding.UTF8.GetBytes(format + "\0"))
        fixed (byte* a = Encoding.UTF8.GetBytes(argument + "\0")) count = SystemNative_SNPrintF_1S(buffer, size, f, a);
        return Encoding.UTF8.GetString(buffer, 12);
    }

    static int Formats()
    {
        if (Format("[%3d]", 42, 64, out int count) != "[ 42]\0~~~~~~" || count != 5) return 20;
        if (Format("%02X;%%", -1, 64, out count) != "FFFFFFFF;%\0~" || count != 10) return 21;
        if (Format("%-4s|", "ab", 64, out count) != "ab  |\0~~~~~~" || count != 5) return 22;

        // Cut to the buffer, which the count is not.
        if (Format("%05d", 42, 4, out count) != "000\0~~~~~~~~" || count != 5) return 23;
        if (Format("%s", "hello", 1, out count) != "\0~~~~~~~~~~~" || count != 5) return 24;
        if (Format("%d", 42, 0, out count) != "~~~~~~~~~~~~" || count != 2) return 25;
        if (Format("%d", 42, -1, out count) != "~~~~~~~~~~~~" || count != -1) return 26;
        fixed (byte* f = "%d\0"u8) if (SystemNative_SNPrintF_1I(null, 0, f, 12345) != 5) return 27;

        // A string is read no further than the format asks, so it needs no terminator, or not to exist.
        byte* two = (byte*)NativeMemory.Alloc(2);
        two[0] = (byte)'a';
        two[1] = (byte)'b';
        byte* into = stackalloc byte[8];
        fixed (byte* f = "%.2s\0"u8) if (SystemNative_SNPrintF_1S(into, 8, f, two) != 2) return 29;
        if (Encoding.UTF8.GetString(into, 3) != "ab\0") return 30;
        fixed (byte* f = "plain\0"u8) if (SystemNative_SNPrintF_1S(into, 8, f, null) != 5) return 31;
        if (Encoding.UTF8.GetString(into, 6) != "plain\0") return 32;
        fixed (byte* f = "%5.0s\0"u8) if (SystemNative_SNPrintF_1S(into, 8, f, null) != 5) return 33;
        if (Encoding.UTF8.GetString(into, 6) != "     \0") return 34;
        NativeMemory.Free(two);

        // Where the two systems' C libraries differ.
        if (Format("%05s", "ab", 64, out count) != (Darwin ? "000ab\0~~~~~~" : "   ab\0~~~~~~") || count != 5) return 28;
        return 0;
    }

    static int Main()
    {
        int* output = stackalloc int[2];
        int* error = stackalloc int[2];
        if (SystemNative_Pipe(output, 0) != 0 || SystemNative_Pipe(error, 0) != 0) return 100;
        IntPtr oldOutput = SystemNative_Dup(1);
        IntPtr oldError = SystemNative_Dup(2);
        if (!Redirect(1, output[1]) || !Redirect(2, error[1])) return 101;

        int logs = Logs(output, error);

        if (!Redirect(1, oldOutput) || !Redirect(2, oldError)) return 102;
        return logs != 0 ? logs : Formats();
    }
}
