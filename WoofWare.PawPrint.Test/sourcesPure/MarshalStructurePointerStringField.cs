using System;
using System.Runtime.InteropServices;

public class Program
{
    // A `string` field without `ByValTStr` is a pointer in the native struct, to a null-terminated
    // copy allocated with `AllocCoTaskMem`. The copy is UTF-8 off Windows under an Ansi or Auto
    // `CharSet`, UTF-16 under Unicode, and whatever a `[MarshalAs]` names over either.
    struct Plain { public byte A; public string S; public byte B; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    struct Auto { public byte A; public string S; public byte B; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Unicode { public byte A; public string S; public byte B; }

    // The descriptor wins over the `CharSet`. `LPTStr` is UTF-16 even where `CharSet.Auto` is not.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    struct AnsiDescribed
    {
        [MarshalAs(UnmanagedType.LPStr)] public string S;
        [MarshalAs(UnmanagedType.LPWStr)] public string W;
        [MarshalAs(UnmanagedType.LPTStr)] public string T;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string U;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct UnicodeDescribed
    {
        [MarshalAs(UnmanagedType.LPStr)] public string S;
        [MarshalAs(UnmanagedType.LPWStr)] public string W;
        [MarshalAs(UnmanagedType.LPTStr)] public string T;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string U;
    }

    [BestFitMapping(false, ThrowOnUnmappableChar = true)]
    struct NoBestFit { public string S; }

    // Conversions of every kind in one struct, each of which must reach its own field.
    struct Mixed
    {
        public string First;
        public char C;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 4)] public string Fixed;
        [MarshalAs(UnmanagedType.LPWStr)] public string Wide;
        public DateTime When;
        public string Null;
        public bool Flag;
        public string Last;
    }

    [StructLayout(LayoutKind.Explicit)]
    struct Explicit
    {
        [FieldOffset(16)] public string S;
        [FieldOffset(8)] [MarshalAs(UnmanagedType.LPWStr)] public string W;
        [FieldOffset(0)] public int I;
    }

    const int BufferSize = 80;
    const byte Dirty = 0xAB;

    // Replace the buffer with a fresh one whose every byte is `Dirty`.
    static unsafe void Soil(ref IntPtr ptr)
    {
        Marshal.FreeHGlobal(ptr);
        ptr = Marshal.AllocHGlobal(BufferSize);
        for (int i = 0; i < BufferSize; i += 8) *(ulong*)((byte*)ptr + i) = 0xABABABABABABABAB;
    }

    static bool BytesAre(IntPtr ptr, params byte[] expected)
    {
        for (int i = 0; i < expected.Length; i++)
        {
            if (Marshal.ReadByte(ptr, i) != expected[i]) return false;
        }
        return true;
    }

    static bool CharsAre(IntPtr ptr, string expected)
    {
        for (int i = 0; i < expected.Length; i++)
        {
            if ((char)Marshal.ReadInt16(ptr, 2 * i) != expected[i]) return false;
        }
        return Marshal.ReadInt16(ptr, 2 * expected.Length) == 0;
    }

    static bool ZeroUpTo(IntPtr ptr, int size)
    {
        for (int i = 0; i < size; i++)
        {
            if (Marshal.ReadByte(ptr, i) != 0) return false;
        }
        return Marshal.ReadByte(ptr, size) == Dirty;
    }

    // Marshal `s` under an Ansi and an Auto `CharSet`, expecting `utf8` and a terminator at the end
    // of the pointer; and under Unicode, expecting the string's own code units.
    static bool Writes(ref IntPtr ptr, string s, params byte[] utf8)
    {
        Soil(ref ptr);
        Marshal.StructureToPtr(new Plain { A = 7, S = s, B = 9 }, ptr, false);
        if (!BytesAre(ptr, 7, 0, 0, 0, 0, 0, 0, 0)) return false;
        if (!BytesAre(IntPtr.Add(ptr, 16), 9, 0, 0, 0, 0, 0, 0, 0, Dirty)) return false;
        IntPtr native = Marshal.ReadIntPtr(ptr, 8);
        if (native == IntPtr.Zero) return false;
        if (!BytesAre(native, utf8) || Marshal.ReadByte(native, utf8.Length) != 0) return false;
        Marshal.DestroyStructure<Plain>(ptr);
        if (!ZeroUpTo(ptr, 24)) return false;

        Soil(ref ptr);
        Marshal.StructureToPtr(new Auto { A = 7, S = s, B = 9 }, ptr, false);
        native = Marshal.ReadIntPtr(ptr, 8);
        if (!BytesAre(native, utf8) || Marshal.ReadByte(native, utf8.Length) != 0) return false;
        Marshal.DestroyStructure<Auto>(ptr);
        if (!ZeroUpTo(ptr, 24)) return false;

        Soil(ref ptr);
        Marshal.StructureToPtr(new Unicode { A = 7, S = s, B = 9 }, ptr, false);
        if (!CharsAre(Marshal.ReadIntPtr(ptr, 8), s)) return false;
        Marshal.DestroyStructure<Unicode>(ptr);
        return ZeroUpTo(ptr, 24);
    }

    static string PlainReads(IntPtr ptr, params byte[] bytes)
    {
        IntPtr native = Marshal.AllocCoTaskMem(bytes.Length);
        for (int i = 0; i < bytes.Length; i++) Marshal.WriteByte(native, i, bytes[i]);
        Marshal.WriteByte(ptr, 0, 7);
        Marshal.WriteIntPtr(ptr, 8, native);
        Marshal.WriteByte(ptr, 16, 9);
        Plain read = Marshal.PtrToStructure<Plain>(ptr);
        // Reading leaves the native string alone.
        bool intact = Marshal.ReadIntPtr(ptr, 8) == native && BytesAre(native, bytes);
        Marshal.FreeCoTaskMem(native);
        Marshal.WriteIntPtr(ptr, 8, IntPtr.Zero);
        return intact && read.A == 7 && read.B == 9 ? read.S : "wrong neighbour";
    }

    static string UnicodeReads(IntPtr ptr, params char[] chars)
    {
        IntPtr native = Marshal.AllocCoTaskMem(2 * chars.Length);
        for (int i = 0; i < chars.Length; i++) Marshal.WriteInt16(native, 2 * i, (short)chars[i]);
        Marshal.WriteByte(ptr, 0, 7);
        Marshal.WriteIntPtr(ptr, 8, native);
        Marshal.WriteByte(ptr, 16, 9);
        Unicode read = Marshal.PtrToStructure<Unicode>(ptr);
        Marshal.FreeCoTaskMem(native);
        Marshal.WriteIntPtr(ptr, 8, IntPtr.Zero);
        return read.A == 7 && read.B == 9 ? read.S : "wrong neighbour";
    }

    // The UTF-16 copy ends with whatever follows the string's last character, which unsafe code can
    // have overwritten. The UTF-8 encodings write a terminator of their own.
    static unsafe int OverwrittenTerminator(ref IntPtr ptr)
    {
        string s = new string('q', 3);
        fixed (char* chars = s) chars[3] = 'x';

        Soil(ref ptr);
        Marshal.StructureToPtr(new AnsiDescribed { S = s, W = s, T = s, U = s }, ptr, false);

        // Nothing may look for the end of the string while it has no terminator.
        fixed (char* chars = s) chars[3] = '\0';

        if (!BytesAre(Marshal.ReadIntPtr(ptr, 0), (byte)'q', (byte)'q', (byte)'q', 0)) return 1;
        if (!BytesAre(Marshal.ReadIntPtr(ptr, 8), (byte)'q', 0, (byte)'q', 0, (byte)'q', 0, (byte)'x', 0)) return 2;
        if (!BytesAre(Marshal.ReadIntPtr(ptr, 16), (byte)'q', 0, (byte)'q', 0, (byte)'q', 0, (byte)'x', 0)) return 3;
        if (!BytesAre(Marshal.ReadIntPtr(ptr, 24), (byte)'q', (byte)'q', (byte)'q', 0)) return 4;
        Marshal.DestroyStructure<AnsiDescribed>(ptr);
        return ZeroUpTo(ptr, 32) ? 0 : 5;
    }

    static int Run(ref IntPtr ptr)
    {
        if (Marshal.SizeOf<Plain>() != 24) return 1;
        if (Marshal.SizeOf<Auto>() != 24) return 2;
        if (Marshal.SizeOf<Unicode>() != 24) return 3;
        if (Marshal.SizeOf<AnsiDescribed>() != 32) return 4;
        if (Marshal.SizeOf<UnicodeDescribed>() != 32) return 5;
        if ((int)Marshal.OffsetOf<Plain>("B") != 16) return 6;

        if (!Writes(ref ptr, "a", 0x61)) return 10;
        if (!Writes(ref ptr, "hello, world", (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o', (byte)',', (byte)' ', (byte)'w', (byte)'o', (byte)'r', (byte)'l', (byte)'d')) return 11;
        // An empty string is a pointer to a terminator, and not a null pointer.
        if (!Writes(ref ptr, "")) return 12;
        // What follows an embedded null is still copied.
        if (!Writes(ref ptr, "a\0b", 0x61, 0, 0x62)) return 13;
        if (!Writes(ref ptr, "\u00E9\u20AC\U0001F600", 0xC3, 0xA9, 0xE2, 0x82, 0xAC, 0xF0, 0x9F, 0x98, 0x80)) return 14;
        // A lone surrogate encodes as U+FFFD in UTF-8, and as itself in UTF-16.
        if (!Writes(ref ptr, "x\uD800", 0x78, 0xEF, 0xBF, 0xBD)) return 15;

        Soil(ref ptr);
        Marshal.StructureToPtr(new Plain { A = 7, S = null, B = 9 }, ptr, false);
        if (!BytesAre(ptr, 7, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 9, 0, 0, 0, 0, 0, 0, 0, Dirty)) return 20;
        if (Marshal.PtrToStructure<Plain>(ptr).S != null) return 21;
        Marshal.DestroyStructure<Plain>(ptr);
        if (!ZeroUpTo(ptr, 24)) return 22;
        Soil(ref ptr);
        Marshal.StructureToPtr(new Unicode { A = 7, S = null, B = 9 }, ptr, false);
        if (Marshal.ReadIntPtr(ptr, 8) != IntPtr.Zero) return 23;
        if (Marshal.PtrToStructure<Unicode>(ptr).S != null) return 24;

        Soil(ref ptr);
        Marshal.StructureToPtr(new AnsiDescribed { S = "\u00E9s", W = "\u00E9w", T = "\u00E9t", U = "\u00E9u" }, ptr, false);
        if (!BytesAre(Marshal.ReadIntPtr(ptr, 0), 0xC3, 0xA9, (byte)'s', 0)) return 30;
        if (!CharsAre(Marshal.ReadIntPtr(ptr, 8), "\u00E9w")) return 31;
        if (!CharsAre(Marshal.ReadIntPtr(ptr, 16), "\u00E9t")) return 32;
        if (!BytesAre(Marshal.ReadIntPtr(ptr, 24), 0xC3, 0xA9, (byte)'u', 0)) return 33;
        AnsiDescribed ansi = Marshal.PtrToStructure<AnsiDescribed>(ptr);
        if (ansi.S != "\u00E9s" || ansi.W != "\u00E9w" || ansi.T != "\u00E9t" || ansi.U != "\u00E9u") return 34;
        Marshal.DestroyStructure<AnsiDescribed>(ptr);
        if (!ZeroUpTo(ptr, 32)) return 35;

        Soil(ref ptr);
        Marshal.StructureToPtr(new UnicodeDescribed { S = "\u00E9s", W = "\u00E9w", T = "\u00E9t", U = "\u00E9u" }, ptr, false);
        if (!BytesAre(Marshal.ReadIntPtr(ptr, 0), 0xC3, 0xA9, (byte)'s', 0)) return 36;
        if (!CharsAre(Marshal.ReadIntPtr(ptr, 8), "\u00E9w")) return 37;
        if (!CharsAre(Marshal.ReadIntPtr(ptr, 16), "\u00E9t")) return 38;
        if (!BytesAre(Marshal.ReadIntPtr(ptr, 24), 0xC3, 0xA9, (byte)'u', 0)) return 39;
        UnicodeDescribed unicode = Marshal.PtrToStructure<UnicodeDescribed>(ptr);
        if (unicode.S != "\u00E9s" || unicode.W != "\u00E9w" || unicode.T != "\u00E9t" || unicode.U != "\u00E9u") return 40;
        Marshal.DestroyStructure<UnicodeDescribed>(ptr);

        // Null pointers of every encoding, each way.
        Soil(ref ptr);
        Marshal.StructureToPtr(new AnsiDescribed(), ptr, false);
        if (!ZeroUpTo(ptr, 32)) return 41;
        ansi = Marshal.PtrToStructure<AnsiDescribed>(ptr);
        if (ansi.S != null || ansi.W != null || ansi.T != null || ansi.U != null) return 42;
        Marshal.DestroyStructure<AnsiDescribed>(ptr);

        Marshal.StructureToPtr(new NoBestFit { S = "\u00E9" }, ptr, false);
        if (!BytesAre(Marshal.ReadIntPtr(ptr, 0), 0xC3, 0xA9, 0)) return 43;
        Marshal.DestroyStructure<NoBestFit>(ptr);

        int overwritten = OverwrittenTerminator(ref ptr);
        if (overwritten != 0) return 100 + overwritten;

        if (PlainReads(ptr, 0x61, 0x62, 0, 0x63) != "ab") return 50;
        if (PlainReads(ptr, 0) != "") return 51;
        if (PlainReads(ptr, 0xC3, 0xA9, 0xC3, 0) != "\u00E9\uFFFD") return 52;
        if (UnicodeReads(ptr, 'a', 'b', '\0', 'c') != "ab") return 53;
        if (UnicodeReads(ptr, '\0') != "") return 54;
        if (UnicodeReads(ptr, '\u1234', '\uD83D', '\0') != "\u1234\uD83D") return 55;

        // Two fields holding one managed string get a native copy each.
        string shared = "shared";
        Soil(ref ptr);
        Marshal.StructureToPtr(new AnsiDescribed { S = shared, U = shared }, ptr, false);
        if (Marshal.ReadIntPtr(ptr, 0) == Marshal.ReadIntPtr(ptr, 24)) return 60;
        // Replacing a structure already there.
        Marshal.StructureToPtr(new AnsiDescribed { W = "wide" }, ptr, true);
        if (Marshal.ReadIntPtr(ptr, 0) != IntPtr.Zero) return 61;
        if (Marshal.PtrToStructure<AnsiDescribed>(ptr).W != "wide") return 62;
        Marshal.DestroyStructure<AnsiDescribed>(ptr);

        var mixed = new Mixed
        {
            First = "first", C = 'c', Fixed = "fix", Wide = "wide", When = new DateTime(2001, 2, 3), Null = null, Flag = true, Last = "last"
        };
        if (Marshal.SizeOf<Mixed>() != 56) return 70;
        Soil(ref ptr);
        Marshal.StructureToPtr(mixed, ptr, false);
        if (!BytesAre(Marshal.ReadIntPtr(ptr, 0), (byte)'f', (byte)'i', (byte)'r', (byte)'s', (byte)'t', 0)) return 71;
        if (!BytesAre(IntPtr.Add(ptr, 8), (byte)'c', (byte)'f', (byte)'i', (byte)'x', 0, 0, 0, 0)) return 72;
        if (!CharsAre(Marshal.ReadIntPtr(ptr, 16), "wide")) return 73;
        if (BitConverter.Int64BitsToDouble(Marshal.ReadInt64(ptr, 24)) != mixed.When.ToOADate()) return 74;
        if (Marshal.ReadIntPtr(ptr, 32) != IntPtr.Zero) return 75;
        if (Marshal.ReadInt64(ptr, 40) != 1) return 76;
        if (!BytesAre(Marshal.ReadIntPtr(ptr, 48), (byte)'l', (byte)'a', (byte)'s', (byte)'t', 0)) return 77;
        Mixed round = Marshal.PtrToStructure<Mixed>(ptr);
        if (round.First != "first" || round.C != 'c' || round.Fixed != "fix" || round.Wide != "wide") return 78;
        if (round.When != mixed.When || round.Null != null || !round.Flag || round.Last != "last") return 79;
        Marshal.DestroyStructure<Mixed>(ptr);

        // A conversion that throws leaves the whole image zeroed, the strings before it included.
        mixed.Fixed = "\u20AC\u20AC";
        Soil(ref ptr);
        try
        {
            Marshal.StructureToPtr(mixed, ptr, false);
            return 80;
        }
        catch (ArgumentException)
        {
        }
        if (!ZeroUpTo(ptr, Marshal.SizeOf<Mixed>())) return 81;

        // Fields are declared out of offset order, and offsets 4..7 are padding.
        if (Marshal.SizeOf<Explicit>() != 24) return 90;
        Soil(ref ptr);
        Marshal.StructureToPtr(new Explicit { S = "narrow", W = "wide", I = 5 }, ptr, false);
        if (!BytesAre(ptr, 5, 0, 0, 0, 0, 0, 0, 0)) return 91;
        if (!CharsAre(Marshal.ReadIntPtr(ptr, 8), "wide")) return 92;
        Explicit roundExplicit = Marshal.PtrToStructure<Explicit>(ptr);
        if (roundExplicit.S != "narrow" || roundExplicit.W != "wide" || roundExplicit.I != 5) return 93;
        Marshal.DestroyStructure<Explicit>(ptr);
        if (!ZeroUpTo(ptr, 24)) return 94;

        return 0;
    }

    public static int Main(string[] args)
    {
        IntPtr ptr = Marshal.AllocHGlobal(BufferSize);
        try
        {
            return Run(ref ptr);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }
}
