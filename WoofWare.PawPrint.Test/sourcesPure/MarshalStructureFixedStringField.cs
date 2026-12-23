using System;
using System.Runtime.InteropServices;

public class Program
{
    // A `[MarshalAs(UnmanagedType.ByValTStr, SizeConst = N)] string` field is N characters inline in
    // the native struct: UTF-8 bytes off Windows under an Ansi or Auto `CharSet`, UTF-16 code units
    // under Unicode. It is always null-terminated on the way out, and what does not fit is dropped.
    struct Ansi { public byte A; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 4)] public string S; public byte B; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    struct Auto { public byte A; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 4)] public string S; public byte B; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Unicode { public byte A; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 4)] public string S; public byte B; }

    struct AnsiOne { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 1)] public string S; public byte B; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct UnicodeOne { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 1)] public string S; public byte B; }

    [BestFitMapping(false, ThrowOnUnmappableChar = true)]
    struct NoBestFit { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 4)] public string S; }

    // Several conversions in one struct, each of which must reach its own field.
    struct Mixed
    {
        public char First;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 5)] public string S;
        public DateTime When;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 3)] public string T;
        public bool Flag;
        public char Last;
    }

    [StructLayout(LayoutKind.Explicit)]
    struct Explicit
    {
        [FieldOffset(8)] [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 6)] public string S;
        [FieldOffset(0)] public int I;
    }

    const int BufferSize = 48;
    const byte Dirty = 0xAB;

    static void Soil(IntPtr ptr)
    {
        for (int i = 0; i < BufferSize; i++) Marshal.WriteByte(ptr, i, Dirty);
    }

    static bool BytesAre(IntPtr ptr, params byte[] expected)
    {
        for (int i = 0; i < expected.Length; i++)
        {
            if (Marshal.ReadByte(ptr, i) != expected[i]) return false;
        }
        return true;
    }

    static bool AnsiWrites(IntPtr ptr, string s, byte b0, byte b1, byte b2, byte b3)
    {
        Soil(ptr);
        Marshal.StructureToPtr(new Ansi { A = 7, S = s, B = 9 }, ptr, false);
        if (!BytesAre(ptr, 7, b0, b1, b2, b3, 9, Dirty)) return false;

        Soil(ptr);
        Marshal.StructureToPtr(new Auto { A = 7, S = s, B = 9 }, ptr, false);
        return BytesAre(ptr, 7, b0, b1, b2, b3, 9, Dirty);
    }

    static bool UnicodeWrites(IntPtr ptr, string s, char c0, char c1, char c2, char c3)
    {
        Soil(ptr);
        Marshal.StructureToPtr(new Unicode { A = 7, S = s, B = 9 }, ptr, false);
        return BytesAre(
            ptr, 7, 0,
            (byte)c0, (byte)(c0 >> 8), (byte)c1, (byte)(c1 >> 8),
            (byte)c2, (byte)(c2 >> 8), (byte)c3, (byte)(c3 >> 8),
            9, 0, Dirty);
    }

    static string AnsiReads(IntPtr ptr, params byte[] bytes)
    {
        Soil(ptr);
        for (int i = 0; i < bytes.Length; i++) Marshal.WriteByte(ptr, 1 + i, bytes[i]);
        Marshal.WriteByte(ptr, 5, 9);
        Ansi read = Marshal.PtrToStructure<Ansi>(ptr);
        return read.A == Dirty && read.B == 9 ? read.S : "wrong neighbour";
    }

    static string UnicodeReads(IntPtr ptr, params char[] chars)
    {
        Soil(ptr);
        for (int i = 0; i < chars.Length; i++) Marshal.WriteInt16(ptr, 2 + 2 * i, chars[i]);
        Marshal.WriteByte(ptr, 10, 9);
        Unicode read = Marshal.PtrToStructure<Unicode>(ptr);
        return read.A == Dirty && read.B == 9 ? read.S : "wrong neighbour";
    }

    static int Run(IntPtr ptr)
    {
        if (Marshal.SizeOf<Ansi>() != 6) return 1;
        if (Marshal.SizeOf<Auto>() != 6) return 2;
        if (Marshal.SizeOf<Unicode>() != 12) return 3;

        // The bytes after the terminator are zero, though the buffer was dirty.
        if (!AnsiWrites(ptr, "a", 0x61, 0, 0, 0)) return 10;
        if (!AnsiWrites(ptr, "abc", 0x61, 0x62, 0x63, 0)) return 11;
        if (!AnsiWrites(ptr, "abcdef", 0x61, 0x62, 0x63, 0)) return 12;
        if (!AnsiWrites(ptr, "", 0, 0, 0, 0)) return 13;
        if (!AnsiWrites(ptr, null, 0, 0, 0, 0)) return 14;
        // What follows an embedded null is still copied.
        if (!AnsiWrites(ptr, "a\0b", 0x61, 0, 0x62, 0)) return 15;
        if (!AnsiWrites(ptr, "\u20AC", 0xE2, 0x82, 0xAC, 0)) return 16;
        // Exactly filling the field: the terminator replaces the last byte of an encoded character.
        if (!AnsiWrites(ptr, "\u00E9\u00E9", 0xC3, 0xA9, 0xC3, 0)) return 17;
        // A lone surrogate encodes as U+FFFD.
        if (!AnsiWrites(ptr, "\uD800", 0xEF, 0xBF, 0xBD, 0)) return 18;

        if (!UnicodeWrites(ptr, "a", 'a', '\0', '\0', '\0')) return 20;
        if (!UnicodeWrites(ptr, "\u1234bcdef", '\u1234', 'b', 'c', '\0')) return 21;
        if (!UnicodeWrites(ptr, "", '\0', '\0', '\0', '\0')) return 22;
        if (!UnicodeWrites(ptr, null, '\0', '\0', '\0', '\0')) return 23;
        if (!UnicodeWrites(ptr, "a\0b", 'a', '\0', 'b', '\0')) return 24;
        // Cut in the middle of a surrogate pair.
        if (!UnicodeWrites(ptr, "ab\U0001F600", 'a', 'b', '\uD83D', '\0')) return 25;

        Soil(ptr);
        Marshal.StructureToPtr(new AnsiOne { S = "xyz", B = 9 }, ptr, false);
        if (!BytesAre(ptr, 0, 9, Dirty)) return 30;
        Soil(ptr);
        Marshal.StructureToPtr(new UnicodeOne { S = "xyz", B = 9 }, ptr, false);
        if (!BytesAre(ptr, 0, 0, 9, 0, Dirty)) return 31;
        Soil(ptr);
        Marshal.StructureToPtr(new NoBestFit { S = "\u00E9" }, ptr, false);
        if (!BytesAre(ptr, 0xC3, 0xA9, 0, 0, Dirty)) return 32;

        // The truncation counts characters, so three of them are encoded here, and their six bytes do
        // not fit in four: the conversion throws, and the whole image is zeroed, `A` included.
        Soil(ptr);
        try
        {
            Marshal.StructureToPtr(new Ansi { A = 7, S = "\u00E9\u00E9\u00E9", B = 9 }, ptr, false);
            return 40;
        }
        catch (ArgumentException)
        {
        }
        if (!BytesAre(ptr, 0, 0, 0, 0, 0, 0, Dirty)) return 41;

        // The same, with a string that converts before the one that does not.
        Soil(ptr);
        try
        {
            Marshal.StructureToPtr(new Mixed { First = 'x', S = "ok", T = "\u20AC\u20AC", Flag = true }, ptr, false);
            return 42;
        }
        catch (ArgumentException)
        {
        }
        for (int i = 0; i < Marshal.SizeOf<Mixed>(); i++)
        {
            if (Marshal.ReadByte(ptr, i) != 0) return 43;
        }
        if (Marshal.ReadByte(ptr, Marshal.SizeOf<Mixed>()) != Dirty) return 44;

        if (AnsiReads(ptr, 0x61, 0, 0x62, 0x63) != "a") return 50;
        if (AnsiReads(ptr, 0, 0x61, 0x62, 0x63) != "") return 51;
        // No terminator: the field's whole width is the string.
        if (AnsiReads(ptr, 0x61, 0x62, 0x63, 0x64) != "abcd") return 52;
        if (AnsiReads(ptr, 0xC3, 0xA9, 0xC3, 0) != "\u00E9\uFFFD") return 53;
        if (UnicodeReads(ptr, 'a', '\0', 'b', 'c') != "a") return 54;
        if (UnicodeReads(ptr, '\0', 'a', 'b', 'c') != "") return 55;
        if (UnicodeReads(ptr, '\u1234', 'b', 'c', '\uD83D') != "\u1234bc\uD83D") return 56;

        Soil(ptr);
        Marshal.DestroyStructure<Ansi>(ptr);
        if (!BytesAre(ptr, 0, 0, 0, 0, 0, 0, Dirty)) return 60;
        Soil(ptr);
        Marshal.DestroyStructure<Unicode>(ptr);
        if (!BytesAre(ptr, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, Dirty)) return 61;
        // Replacing a structure already there leaves nothing of the longer string.
        Marshal.StructureToPtr(new Ansi { A = 1, S = "abc", B = 2 }, ptr, false);
        Marshal.StructureToPtr(new Ansi { A = 3, S = "d", B = 4 }, ptr, true);
        if (!BytesAre(ptr, 3, 0x64, 0, 0, 0, 4)) return 62;

        var mixed = new Mixed
        {
            First = 'x', S = "hello", When = new DateTime(2001, 2, 3), T = "no", Flag = true, Last = 'y'
        };
        if (Marshal.SizeOf<Mixed>() != 32) return 70;
        Soil(ptr);
        Marshal.StructureToPtr(mixed, ptr, false);
        if (!BytesAre(ptr, (byte)'x', (byte)'h', (byte)'e', (byte)'l', (byte)'l', 0, 0, 0)) return 71;
        if (BitConverter.Int64BitsToDouble(Marshal.ReadInt64(ptr, 8)) != mixed.When.ToOADate()) return 72;
        if (!BytesAre(IntPtr.Add(ptr, 16), (byte)'n', (byte)'o', 0, 0, 1, 0, 0, 0, (byte)'y', 0, 0, 0)) return 73;
        Mixed round = Marshal.PtrToStructure<Mixed>(ptr);
        if (round.First != 'x') return 74;
        if (round.S != "hell") return 75;
        if (round.When != mixed.When) return 76;
        if (round.T != "no") return 77;
        if (!round.Flag) return 78;
        if (round.Last != 'y') return 79;

        // Fields are declared out of offset order, and offsets 4..7 are padding.
        if (Marshal.SizeOf<Explicit>() != 16) return 80;
        Soil(ptr);
        Marshal.StructureToPtr(new Explicit { S = "world!", I = 0x01020304 }, ptr, false);
        if (!BytesAre(ptr, 4, 3, 2, 1, 0, 0, 0, 0, (byte)'w', (byte)'o', (byte)'r', (byte)'l', (byte)'d', 0, 0, 0, Dirty)) return 81;
        Explicit roundExplicit = Marshal.PtrToStructure<Explicit>(ptr);
        if (roundExplicit.S != "world" || roundExplicit.I != 0x01020304) return 82;

        return 0;
    }

    public static int Main(string[] args)
    {
        IntPtr ptr = Marshal.AllocHGlobal(BufferSize);
        try
        {
            return Run(ptr);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }
}
