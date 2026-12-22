using System;
using System.Drawing;

// Field accesses through pointers to structs that only a field token names: no local, parameter or
// generic argument has the struct's type, so nothing has laid it out when the access runs. Each
// struct holds a field of a type from another assembly, and one of a struct declared here, which
// nothing else has mentioned either; every section has structs of its own, so that no section finds
// another's already laid out.
//
// Returns 0 on success, or the number of the first check that failed.
public struct NestedA { public int X; public int Y; }
public struct OuterA { public Point V; public NestedA N; }

public struct UnseenB { public int U; }
public struct NestedB { public int X; public int Y; }
public struct OuterB { public Point V; public UnseenB Unseen; public NestedB N; }

public struct UnseenC { public int U; }
public struct NestedC { public int X; public int Y; }
public struct OuterC { public Point V; public UnseenC Unseen; public NestedC N; }

public struct UnseenD { public int U; }
public struct NestedD { public int X; public int Y; }
public struct ViewD { public Point V; public UnseenD Unseen; public NestedD N; }
public struct OuterD { public long Before; public long L; }

public struct NestedE { public int X; public int Y; }
public struct OuterE { public Point V; public NestedE N; }

public struct Longs { public long A; public long B; public long C; public long D; }

public class Program
{
    // The address of a field of a field.
    static unsafe int* AddressA (byte* p) => &((OuterA*) p)->N.Y;

    // A field of the value of a field. A conditional expression gives a value, not a variable, so the
    // compiler loads the whole inner struct with `ldfld` and then its field with another, and no
    // local holds the struct in between.
    static unsafe int LastB (byte* p, bool which) => (which ? ((OuterB*) p)->N : ((OuterB*) p)->N).Y;

    static unsafe int LastC (byte* p, bool which) => (which ? ((OuterC*) p)->N : ((OuterC*) p)->N).Y;

    // The same through a cast of a field's address.
    static unsafe int LastD (byte* p, bool which) =>
        (which ? ((ViewD*) &((OuterD*) p)->L)->N : ((ViewD*) &((OuterD*) p)->L)->N).Y;

    // A store to a field of a field.
    static unsafe void StoreE (byte* p, int value) { ((OuterE*) p)->N.Y = value; }

    public static unsafe int Main (string[] args)
    {
        byte* raw = stackalloc byte[48];
        for (int i = 0; i < 12; i++)
            ((int*) raw)[i] = 100 + i;

        int* address = AddressA (raw);
        if (address != (int*) raw + 3 || *address != 103)
            return 1;

        // `N` is at byte 12, so `Y` is the int numbered 4.
        if (LastB (raw, args.Length == 0) != 104)
            return 2;

        Longs longs = default;
        longs.B = 7L << 32;
        longs.C = 8L;
        if (LastC ((byte*) &longs, args.Length == 0) != 8)
            return 3;

        // `L` is at byte 8, `N` is at byte 20, and `Y` is the int numbered 6.
        if (LastD (raw, args.Length == 0) != 106)
            return 4;

        StoreE (raw, 55);
        if (((int*) raw)[3] != 55 || ((int*) raw)[2] != 102 || ((int*) raw)[4] != 104)
            return 5;

        StoreE ((byte*) &longs, 66);
        if (longs.B != (66L << 32) || longs.A != 0 || longs.C != 8L)
            return 6;

        return 0;
    }
}
