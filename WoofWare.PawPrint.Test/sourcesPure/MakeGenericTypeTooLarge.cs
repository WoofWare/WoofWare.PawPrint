using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Either side of the limit on a field's offset, 0x7FFFFF8, and of Int32.MaxValue.
[StructLayout(LayoutKind.Sequential, Size = 0x7FFFFF8)]
public struct AtLimit { byte b; }

[StructLayout(LayoutKind.Sequential, Size = 0x7FFFFF9)]
public struct OverLimit { byte b; }

[StructLayout(LayoutKind.Sequential, Size = 0x7FFFFFFF)]
public struct Max { byte b; }

public struct Pair<A, B> { A a; B b; }

public struct Triple<T> { T a; T b; T c; }

public struct OfStruct<T> where T : struct { T a; T b; }

public struct WithReference<T> { object o; T t; }

public struct Mentions<T> { Pair<T, T>[] array; Class<T> reference; static T shared; }

[InlineArray(2)]
public struct Two<T> { T t; }

public class Class<T> { }

namespace Sample
{
    public struct WithReference<T> { object o; T t; }

    public class Outer<T>
    {
        public struct Nested { T t; object o; }
    }
}

// Loading a type lays it out, and CoreCLR refuses to load one that comes out too large. That is
// `MakeGenericType`'s business even though nothing here has an instance.
//
// Exit code is the index of the first failing check, so a failure names itself.
public static class Program
{
    const int Loads = 0;
    const int TooLarge = 1;
    const int BareTypeLoad = 2;
    const int OutOfMemory = 3;

    static bool Check(int expected, string typeName, Type definition, params Type[] arguments)
    {
        try
        {
            Type made = definition.MakeGenericType(arguments);
            return expected == Loads && made.IsConstructedGenericType;
        }
        catch (TypeLoadException e) when (e.TypeName == "")
        {
            return expected == BareTypeLoad
                && e.GetType() == typeof(TypeLoadException)
                && e.HResult == unchecked((int)0x80131522)
                && e.Message == "Could not find or load a type. (0x80131522)";
        }
        catch (TypeLoadException e)
        {
            string assembly = definition.Assembly.FullName;

            return expected == TooLarge
                && e.GetType() == typeof(TypeLoadException)
                && e.TypeName == typeName
                && e.Message == $"Size of field of type '{typeName}' from assembly '{assembly}' is too large.";
        }
        catch (OutOfMemoryException e)
        {
            return expected == OutOfMemory
                && e.HResult == unchecked((int)0x8007000E)
                && e.Message == "Exception of type 'System.OutOfMemoryException' was thrown.";
        }
    }

    // `definition` over two of `definition` over two of ... `root`, `depth` deep.
    static Type Nest(Type definition, Type root, int depth)
    {
        Type nested = root;

        for (int i = 0; i < depth; i++)
        {
            nested = definition.MakeGenericType(nested, nested);
        }

        return nested;
    }

    static int DoublingDepth(Type definition, Type root, int expected, string typeName, int deepest)
    {
        Type below = Nest(definition, root, deepest);

        return Check(expected, typeName, definition, below, below) ? 0 : 1;
    }

    public static int Main()
    {
        Type variable = typeof(List<>).GetGenericArguments()[0];
        Type structVariable = typeof(OfStruct<>).GetGenericArguments()[0];
        Type kvp = typeof(KeyValuePair<,>);
        string kvpName = "System.Collections.Generic.KeyValuePair`2";

        // The reference doubles 23 times, to 0x4000000 bytes, and is refused at the 24th.
        if (DoublingDepth(kvp, typeof(string), TooLarge, kvpName, 23) != 0) return 1;

        // A type variable is laid out as a reference, whatever its constraints.
        if (DoublingDepth(kvp, variable, TooLarge, kvpName, 23) != 0) return 2;
        if (DoublingDepth(kvp, structVariable, TooLarge, kvpName, 23) != 0) return 3;

        // With no reference in it, the same type has sequential layout. Only its offsets are limited.
        if (DoublingDepth(kvp, typeof(int), BareTypeLoad, "", 25) != 0) return 4;

        if (!Check(Loads, "", typeof(Pair<,>), typeof(byte), typeof(AtLimit))) return 10;
        if (!Check(Loads, "", typeof(Pair<,>), typeof(AtLimit), typeof(byte))) return 11;
        if (!Check(BareTypeLoad, "", typeof(Pair<,>), typeof(OverLimit), typeof(byte))) return 12;
        if (!Check(Loads, "", typeof(Pair<,>), typeof(byte), typeof(OverLimit))) return 13;
        if (!Check(TooLarge, "Pair`2", typeof(Pair<,>), typeof(byte), typeof(Max))) return 14;
        if (!Check(OutOfMemory, "", typeof(Triple<>), typeof(Max))) return 15;

        if (!Check(Loads, "", typeof(WithReference<>), typeof(Pair<byte, byte>))) return 20;
        if (!Check(TooLarge, "WithReference`1", typeof(WithReference<>), typeof(AtLimit))) return 21;
        if (!Check(TooLarge, "Sample.WithReference`1", typeof(Sample.WithReference<>), typeof(AtLimit))) return 22;
        // A nested type is named without the type it is nested in.
        if (!Check(TooLarge, "Nested", typeof(Sample.Outer<>.Nested), typeof(AtLimit))) return 23;
        if (!Check(TooLarge, "Two`1", typeof(Two<>), typeof(AtLimit))) return 24;

        // Neither what an array or a class holds, nor a static field, is part of an instance.
        if (!Check(Loads, "", typeof(Mentions<>), typeof(OverLimit))) return 30;
        if (!Check(Loads, "", typeof(Mentions<>), Nest(kvp, variable, 23))) return 31;

        // Open and closed arguments together, half the limit and then all but the whole of it.
        Type half = Nest(kvp, variable, 23);
        if (!Check(Loads, "", typeof(Pair<,>), half, typeof(string))) return 40;
        if (!Check(TooLarge, "Pair`2", typeof(Pair<,>), half, Nest(kvp, typeof(string), 23))) return 41;

        return 0;
    }
}
