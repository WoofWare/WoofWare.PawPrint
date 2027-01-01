namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Reflection
open System.Reflection.Emit
open FsUnitTyped
open NUnit.Framework

/// `ldelem`, `stelem` and `ldelema` whose instruction names another element type than the array
/// holds, against the real runtime.
///
/// The JIT takes the width and kind of the access from the instruction, and the address is
/// `index * sizeof(the instruction's type)` bytes into the array's data; only the bounds check
/// is about the array, whose own length the index is compared with. An `ldelema` of a reference
/// type with no `readonly.` prefix also compares the array's element type with the one named. No C# compiler emits such an
/// access, and no verifier admits one.
[<RequireQualifiedAccess>]
module internal ElementAccessWidth =

    /// Each short form: the suffix its methods are named with, its load, its store where there is
    /// one of its own (the unsigned loads have none), and the C# stack type it loads and stores.
    let private shortForms : (string * OpCode * OpCode option * Type) list =
        [
            "I1", OpCodes.Ldelem_I1, Some OpCodes.Stelem_I1, typeof<int>
            "U1", OpCodes.Ldelem_U1, None, typeof<int>
            "I2", OpCodes.Ldelem_I2, Some OpCodes.Stelem_I2, typeof<int>
            "U2", OpCodes.Ldelem_U2, None, typeof<int>
            "I4", OpCodes.Ldelem_I4, Some OpCodes.Stelem_I4, typeof<int>
            "U4", OpCodes.Ldelem_U4, None, typeof<int>
            "I8", OpCodes.Ldelem_I8, Some OpCodes.Stelem_I8, typeof<int64>
            "I", OpCodes.Ldelem_I, Some OpCodes.Stelem_I, typeof<nativeint>
            "R4", OpCodes.Ldelem_R4, Some OpCodes.Stelem_R4, typeof<float32>
            "R8", OpCodes.Ldelem_R8, Some OpCodes.Stelem_R8, typeof<float>
        ]

    /// Enums over the primitives PawPrint leaves wrapped in the enum's `value__`, which no C# source
    /// can declare.
    let private wrappedEnums : (string * Type) list =
        [
            "NIntEnum", typeof<nativeint>
            "NUIntEnum", typeof<unativeint>
            "BoolEnum", typeof<bool>
            "CharEnum", typeof<char>
        ]

    /// `El`, a static class whose methods take the array as a `System.Array` and hand it to one
    /// instruction: `Load<T>(Array, int)` and `Store<T>(Array, int, T)` to `ldelem !!T` and
    /// `stelem !!T`, and `Load<form>` and `Store<form>` to each of `shortForms`. `NotLoaded<T>(Array,
    /// int)` complements what `ldelem !!T` pushes, as a native int, and `StoreInt32<T>(Array, int,
    /// int)` gives `stelem !!T` an int32. `LoadPointer` and `StorePointer` name `int*`, and `StoreI1Of<T>` gives `stelem.i1` a `T`.
    /// `Address<T>(Array, int)` returns what `ldelema !!T` pushes, as a `ref T`, and
    /// `ReadonlyAddress<T>` what it does under `readonly.`; `AddressMd<T>(Array, int, int)` and
    /// `ReadonlyAddressMd<T>` do so for `!!T[,]::Address`. Beside it are `wrappedEnums`.
    let fabricate () : byte[] =
        let builder =
            PersistedAssemblyBuilder (AssemblyName "ElementAccess", typeof<obj>.Assembly)

        let modul = builder.DefineDynamicModule "ElementAccess"

        for name, underlying in wrappedEnums do
            modul.DefineEnum(name, TypeAttributes.Public, underlying).CreateType ()
            |> ignore<Type>

        let el =
            modul.DefineType ("El", TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed)

        let attributes = MethodAttributes.Public ||| MethodAttributes.Static

        let emitLoad (il : ILGenerator) (emit : ILGenerator -> unit) : unit =
            il.Emit OpCodes.Ldarg_0
            il.Emit OpCodes.Ldarg_1
            emit il
            il.Emit OpCodes.Ret

        let emitStore (il : ILGenerator) (emit : ILGenerator -> unit) : unit =
            il.Emit OpCodes.Ldarg_0
            il.Emit OpCodes.Ldarg_1
            il.Emit OpCodes.Ldarg_2
            emit il
            il.Emit OpCodes.Ret

        let load = el.DefineMethod ("Load", attributes)
        let t = (load.DefineGenericParameters [| "T" |]).[0] :> Type
        load.SetReturnType t
        load.SetParameters [| typeof<Array> ; typeof<int> |]
        emitLoad (load.GetILGenerator ()) (fun il -> il.Emit (OpCodes.Ldelem, t))

        let store = el.DefineMethod ("Store", attributes)
        let t = (store.DefineGenericParameters [| "T" |]).[0] :> Type
        store.SetReturnType typeof<Void>
        store.SetParameters [| typeof<Array> ; typeof<int> ; t |]
        emitStore (store.GetILGenerator ()) (fun il -> il.Emit (OpCodes.Stelem, t))

        let notLoaded = el.DefineMethod ("NotLoaded", attributes)
        let t = (notLoaded.DefineGenericParameters [| "T" |]).[0] :> Type
        notLoaded.SetReturnType typeof<nativeint>
        notLoaded.SetParameters [| typeof<Array> ; typeof<int> |]

        emitLoad
            (notLoaded.GetILGenerator ())
            (fun il ->
                il.Emit (OpCodes.Ldelem, t)
                il.Emit OpCodes.Not
            )

        let storeInt32 = el.DefineMethod ("StoreInt32", attributes)
        let t = (storeInt32.DefineGenericParameters [| "T" |]).[0] :> Type
        storeInt32.SetReturnType typeof<Void>
        storeInt32.SetParameters [| typeof<Array> ; typeof<int> ; typeof<int> |]
        emitStore (storeInt32.GetILGenerator ()) (fun il -> il.Emit (OpCodes.Stelem, t))

        let storeI1Of = el.DefineMethod ("StoreI1Of", attributes)
        let t = (storeI1Of.DefineGenericParameters [| "T" |]).[0] :> Type
        storeI1Of.SetReturnType typeof<Void>
        storeI1Of.SetParameters [| typeof<Array> ; typeof<int> ; t |]
        emitStore (storeI1Of.GetILGenerator ()) (fun il -> il.Emit OpCodes.Stelem_I1)

        for prefixed in [ false ; true ] do
            let name = if prefixed then "ReadonlyAddress" else "Address"

            let prefix (il : ILGenerator) : unit =
                if prefixed then
                    il.Emit OpCodes.Readonly

            let address = el.DefineMethod (name, attributes)
            let t = (address.DefineGenericParameters [| "T" |]).[0] :> Type
            address.SetReturnType (t.MakeByRefType ())
            address.SetParameters [| typeof<Array> ; typeof<int> |]

            emitLoad
                (address.GetILGenerator ())
                (fun il ->
                    prefix il
                    il.Emit (OpCodes.Ldelema, t)
                )

            let addressMd = el.DefineMethod (name + "Md", attributes)
            let t = (addressMd.DefineGenericParameters [| "T" |]).[0] :> Type
            addressMd.SetReturnType (t.MakeByRefType ())
            addressMd.SetParameters [| typeof<Array> ; typeof<int> ; typeof<int> |]

            let accessor =
                modul.GetArrayMethod (
                    t.MakeArrayType 2,
                    "Address",
                    CallingConventions.HasThis,
                    t.MakeByRefType (),
                    [| typeof<int> ; typeof<int> |]
                )

            emitStore
                (addressMd.GetILGenerator ())
                (fun il ->
                    prefix il
                    il.Emit (OpCodes.Call, accessor)
                )

        let pointer = typeof<int>.MakePointerType ()

        let loadPointer =
            el.DefineMethod ("LoadPointer", attributes, typeof<nativeint>, [| typeof<Array> ; typeof<int> |])

        emitLoad (loadPointer.GetILGenerator ()) (fun il -> il.Emit (OpCodes.Ldelem, pointer))

        let storePointer =
            el.DefineMethod (
                "StorePointer",
                attributes,
                typeof<Void>,
                [| typeof<Array> ; typeof<int> ; typeof<nativeint> |]
            )

        emitStore (storePointer.GetILGenerator ()) (fun il -> il.Emit (OpCodes.Stelem, pointer))

        let loadRef =
            el.DefineMethod ("LoadRef", attributes, typeof<obj>, [| typeof<Array> ; typeof<int> |])

        emitLoad (loadRef.GetILGenerator ()) (fun il -> il.Emit OpCodes.Ldelem_Ref)

        let storeRef =
            el.DefineMethod ("StoreRef", attributes, typeof<Void>, [| typeof<Array> ; typeof<int> ; typeof<obj> |])

        emitStore (storeRef.GetILGenerator ()) (fun il -> il.Emit OpCodes.Stelem_Ref)

        for name, ldelem, stelem, stackType in shortForms do
            let load =
                el.DefineMethod ("Load" + name, attributes, stackType, [| typeof<Array> ; typeof<int> |])

            emitLoad (load.GetILGenerator ()) (fun il -> il.Emit ldelem)

            match stelem with
            | None -> ()
            | Some stelem ->
                let store =
                    el.DefineMethod (
                        "Store" + name,
                        attributes,
                        typeof<Void>,
                        [| typeof<Array> ; typeof<int> ; stackType |]
                    )

                emitStore (store.GetILGenerator ()) (fun il -> il.Emit stelem)

        el.CreateType () |> ignore<Type>

        use image = new MemoryStream ()
        builder.Save image
        image.ToArray ()

    /// The element types swept, as C# spells them. An access is made at each of these over an array
    /// of each of these.
    let elementTypes : string list =
        [
            "sbyte"
            "byte"
            "bool"
            "short"
            "ushort"
            "char"
            "int"
            "uint"
            "long"
            "ulong"
            "nint"
            "nuint"
            "float"
            "double"
            "ByteEnum"
            "IntEnum"
            "LongEnum"
            "TwoShorts"
            "TwoInts"
            "OneFloat"
            "TwoLongs"
            "Three"
        ]
        @ List.map fst wrappedEnums

    let driver (body : string) : string =
        $$"""
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public enum ByteEnum : byte { A }
public enum IntEnum : int { A }
public enum LongEnum : long { A }
public struct TwoShorts { public short A, B; }
public struct TwoInts { public int A, B; }
public struct OneFloat { public float F; }
public struct TwoLongs { public long A, B; }
public struct Three { public byte A, B, C; }
public unsafe struct BesidePointer { public int A, B; public int* P; }
// The runtime lays the reference out first, so A and B are the third and fourth ints.
public struct BesideNativeInt { public int A, B; public nint N; }
public struct BesideReference { public int A, B; public object O; }

public static class Driver
{
    // Long enough that the widest access fits an array of the narrowest element.
    const int Length = 16;

    // The elements accessed: two at which the strides have fallen out of step, and the last.
    static int[] Indices<E>(int size)
    {
        int last = Math.Min(Length, Length * Unsafe.SizeOf<E>() / size) - 1;
        if (last < 0) throw new Exception("no element of this size fits");
        return last <= 1 ? new[] { last } : last == 2 ? new[] { 1, 2 } : new[] { 1, 2, last };
    }

    // Never 0x7f or 0xff, so that no float32 or double these bytes spell is a NaN, whose payload a
    // conversion between the two widths may change. The top bit is set in some, so that a load that
    // sign-extends differs from one that does not.
    static byte[] Pattern(int count, int seed)
    {
        var bytes = new byte[count];
        for (int i = 0; i < count; i++)
        {
            byte b = (byte)(i * 53 + seed);
            bytes[i] = (b & 0x7f) == 0x7f ? (byte)0x5a : b;
        }
        return bytes;
    }

    static Span<byte> BytesOf<T>(T[] a) where T : struct => MemoryMarshal.AsBytes(new Span<T>(a));

    // The bytes of a filled array of `E`, which nothing may change.
    static class Image<E> { public static readonly byte[] Bytes = Pattern(Length * Unsafe.SizeOf<E>(), 11); }

    static readonly byte[] Payload = Pattern(16, 131);

    static E[] Filled<E>() where E : struct
    {
        var a = new E[Length];
        Image<E>.Bytes.AsSpan().CopyTo(BytesOf(a));
        return a;
    }

    static bool Holds<E>(E[] a, byte[] expected) where E : struct => BytesOf(a).SequenceEqual(expected);

    // Whether element `i` at a width of `size` lies inside an array of `E`.
    static bool Inside<E>(int i, int size) => (i + 1) * size <= Length * Unsafe.SizeOf<E>();

    // The bytes a filled array of `E` holds after `size` bytes of `value` are stored at element `i`.
    static byte[] After<E>(int i, int size, byte[] value)
    {
        var expected = Image<E>.Bytes.AsSpan().ToArray();
        Array.Copy(value, 0, expected, i * size, size);
        return expected;
    }

    static int Token<E, T>(int code) where E : struct where T : struct
    {
        int size = Unsafe.SizeOf<T>();
        foreach (int i in Indices<E>(size))
        {
            var a = Filled<E>();
            var before = Image<E>.Bytes;
            var loaded = new T[] { El.Load<T>(a, i) };
            if (!BytesOf(loaded).SequenceEqual(before.AsSpan(i * size, size))) return code + i;
            if (!Holds(a, before)) return code + 20 + i;

            var value = new T[1];
            Payload.AsSpan(0, size).CopyTo(BytesOf(value));
            El.Store<T>(a, i, value[0]);
            if (!Holds(a, After<E>(i, size, Payload))) return code + 40 + i;
        }
        return 0;
    }

    // Reads and writes through `r`, which should name element `i` of `a` at a stride of `T`'s own.
    static int Through<E, T>(E[] a, int i, ref T r, int code) where E : struct where T : struct
    {
        int size = Unsafe.SizeOf<T>();
        ref byte start = ref MemoryMarshal.GetArrayDataReference((Array)a);
        if (Unsafe.ByteOffset(ref start, ref Unsafe.As<T, byte>(ref r)) != (nint)i * size) return code + i;
        var loaded = new T[] { r };
        if (!BytesOf(loaded).SequenceEqual(Image<E>.Bytes.AsSpan(i * size, size))) return code + 20 + i;

        var value = new T[1];
        Payload.AsSpan(0, size).CopyTo(BytesOf(value));
        r = value[0];
        return Holds(a, After<E>(i, size, Payload)) ? 0 : code + 40 + i;
    }

    static int ByAddress<E, T>(int code) where E : struct where T : struct
    {
        foreach (int i in Indices<E>(Unsafe.SizeOf<T>()))
        {
            var a = Filled<E>();
            int r = Through(a, i, ref El.Address<T>(a, i), code);
            if (r != 0) return r;
            a = Filled<E>();
            r = Through(a, i, ref El.ReadonlyAddress<T>(a, i), code + 100);
            if (r != 0) return r;
        }
        return 0;
    }

    static int Short<E>() where E : struct
    {
        var indices = new HashSet<int>();
        foreach (int size in new[] { 1, 2, 4, 8 }) indices.UnionWith(Indices<E>(size));
        foreach (int i in indices)
        {
            var b = Image<E>.Bytes;
            var v = Payload;

            if (Inside<E>(i, 1))
            {
                if (El.LoadI1(Filled<E>(), i) != (sbyte)b[i]) return 100 + i;
                if (El.LoadU1(Filled<E>(), i) != b[i]) return 110 + i;
                // The bits above the width stored are dropped.
                var a = Filled<E>();
                El.StoreI1(a, i, BitConverter.ToInt32(v, 0));
                if (!Holds(a, After<E>(i, 1, v))) return 120 + i;
            }

            if (Inside<E>(i, 2))
            {
                if (El.LoadI2(Filled<E>(), i) != BitConverter.ToInt16(b, i * 2)) return 200 + i;
                if (El.LoadU2(Filled<E>(), i) != BitConverter.ToUInt16(b, i * 2)) return 210 + i;
                var a = Filled<E>();
                El.StoreI2(a, i, BitConverter.ToInt32(v, 0));
                if (!Holds(a, After<E>(i, 2, v))) return 220 + i;
            }

            if (Inside<E>(i, 4))
            {
                if (El.LoadI4(Filled<E>(), i) != BitConverter.ToInt32(b, i * 4)) return 400 + i;
                if (El.LoadU4(Filled<E>(), i) != BitConverter.ToInt32(b, i * 4)) return 410 + i;
                if (El.LoadR4(Filled<E>(), i) != BitConverter.ToSingle(b, i * 4)) return 420 + i;
                var a = Filled<E>();
                El.StoreI4(a, i, BitConverter.ToInt32(v, 0));
                if (!Holds(a, After<E>(i, 4, v))) return 430 + i;
                a = Filled<E>();
                El.StoreR4(a, i, BitConverter.ToSingle(v, 0));
                if (!Holds(a, After<E>(i, 4, v))) return 440 + i;
            }

            if (Inside<E>(i, 8))
            {
                if (El.LoadI8(Filled<E>(), i) != BitConverter.ToInt64(b, i * 8)) return 800 + i;
                if (El.LoadI(Filled<E>(), i) != (nint)BitConverter.ToInt64(b, i * 8)) return 810 + i;
                if (El.LoadR8(Filled<E>(), i) != BitConverter.ToDouble(b, i * 8)) return 820 + i;
                var a = Filled<E>();
                El.StoreI8(a, i, BitConverter.ToInt64(v, 0));
                if (!Holds(a, After<E>(i, 8, v))) return 830 + i;
                a = Filled<E>();
                El.StoreI(a, i, (nint)BitConverter.ToInt64(v, 0));
                if (!Holds(a, After<E>(i, 8, v))) return 840 + i;
                a = Filled<E>();
                El.StoreR8(a, i, BitConverter.ToDouble(v, 0));
                if (!Holds(a, After<E>(i, 8, v))) return 850 + i;
            }
        }
        return 0;
    }

    static bool OutOfRange(Action act)
    {
        try { act(); }
        catch (IndexOutOfRangeException) { return true; }
        return false;
    }

    public static int Main(string[] args)
    {
{{body}}
    }
}
"""

    /// Call the driver's `test` at every one of `elementTypes` over an array of `arrayOf`.
    let private sweep (test : string) (arrayOf : string) : unit =
        let body =
            [
                yield "        int r;"

                for i, accessedAs in List.indexed elementTypes do
                    yield
                        $"        r = %s{test}<%s{arrayOf}, %s{accessedAs}>(%d{(i + 1) * 1000}); if (r != 0) return r;"

                yield "        return 0;"
            ]
            |> String.concat "\n"

        FabricatedGuest.run "ElementAccess" (fabricate ()) $"%s{test}%s{arrayOf}Driver" (driver body) 0

    /// Make an access by token at every one of `elementTypes` over an array of `arrayOf`.
    let sweepTokenForm (arrayOf : string) : unit = sweep "Token" arrayOf

    /// Take an element's address, with and without `readonly.`, at every one of `elementTypes` over
    /// an array of `arrayOf`, and read and write through it.
    let sweepAddresses (arrayOf : string) : unit = sweep "ByAddress" arrayOf

    /// Make an access by every short form over an array of `arrayOf`.
    let sweepShortForms (arrayOf : string) : unit =
        FabricatedGuest.run
            "ElementAccess"
            (fabricate ())
            $"Short%s{arrayOf}Driver"
            (driver $"        return Short<%s{arrayOf}>();")
            0

/// Every form of `ldelem` and `stelem`, and `ldelema`, over an array of each of `ElementAccessWidth.elementTypes`.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
[<Category("Guest")>]
[<Explicit>]
module TestElementAccessWidthSweep =

    let arrayElementTypes : string list = ElementAccessWidth.elementTypes

    [<TestCaseSource(nameof arrayElementTypes)>]
    let ``a token form reads and writes its own type's bytes at its own stride`` (arrayOf : string) : unit =
        ElementAccessWidth.sweepTokenForm arrayOf

    [<TestCaseSource(nameof arrayElementTypes)>]
    let ``a short form reads and writes its own width at its own stride`` (arrayOf : string) : unit =
        ElementAccessWidth.sweepShortForms arrayOf

    [<TestCaseSource(nameof arrayElementTypes)>]
    let ``an element's address is that of its token's type at its own stride`` (arrayOf : string) : unit =
        ElementAccessWidth.sweepAddresses arrayOf

/// The accesses `TestElementAccessWidthSweep` makes, over a few array types, and the ones it does not
/// make: what is refused, and what a pointer or an enum over a native int does.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFabricatedElementAccessWidth =

    let private fabricate : unit -> byte[] = ElementAccessWidth.fabricate
    let private driver : string -> string = ElementAccessWidth.driver

    [<TestCase("byte")>]
    [<TestCase("float")>]
    [<TestCase("NIntEnum")>]
    let ``a token form reads and writes its own type's bytes at its own stride`` (arrayOf : string) : unit =
        ElementAccessWidth.sweepTokenForm arrayOf

    [<TestCase("int")>]
    [<TestCase("nint")>]
    [<TestCase("Three")>]
    let ``a short form reads and writes its own width at its own stride`` (arrayOf : string) : unit =
        ElementAccessWidth.sweepShortForms arrayOf

    [<TestCase("int")>]
    [<TestCase("BoolEnum")>]
    [<TestCase("TwoShorts")>]
    let ``an element's address is that of its token's type at its own stride`` (arrayOf : string) : unit =
        ElementAccessWidth.sweepAddresses arrayOf

    [<Test>]
    let ``only a reference type's address is checked against the array's element type`` () : unit =
        let body =
            """
        static bool Mismatched(Action act)
        {
            try { act(); }
            catch (ArrayTypeMismatchException) { return true; }
            return false;
        }

        var strings = new string[] { "a", "b" };
        var structs = new RuntimeTypeHandle[2];
        var ints = new int[] { 1, 2, 3, 4 };
        if (!Mismatched(() => El.Address<object>(strings, 1) = "c")) return 1;
        if (!Mismatched(() => El.Address<object>(ints, 1) = "c")) return 2;
        if (!Mismatched(() => El.Address<object>(structs, 1) = "c")) return 3;
        if (!Mismatched(() => El.AddressMd<object>(new string[2, 2], 1, 1) = "c")) return 4;
        if (!Mismatched(() => El.AddressMd<object>(new int[2, 2], 1, 1) = "c")) return 5;
        if (!ReferenceEquals(El.ReadonlyAddress<object>(strings, 1), strings[1])) return 6;
        if (!ReferenceEquals(El.ReadonlyAddressMd<object>(new string[,] { { "a" }, { "b" } }, 1, 0), "b")) return 7;
        El.Address<string>(strings, 1) = "d";
        if (strings[1] != "d" || strings[0] != "a") return 8;

        // The index is compared with the array's own length, and that before the types are.
        if (!OutOfRange(() => El.Address<object>(strings, 2) = "c")) return 9;
        if (!OutOfRange(() => El.Address<byte>(ints, 4) = 1)) return 10;
        if (!OutOfRange(() => El.ReadonlyAddress<byte>(ints, 4) = 1)) return 11;
        try { El.Address<byte>(null, 0) = 1; return 12; }
        catch (NullReferenceException) { }
        return 0;
"""

        FabricatedGuest.run "ElementAccess" (fabricate ()) "CheckedAddressDriver" (driver body) 0

    /// Every pair of `nint`, `nuint` and an enum over each, as the element held and the one named, with
    /// each way to store `v`, of type `$T`, through `r`. A handle has no bytes in PawPrint, so an
    /// access to one must recognise the element as an integer.
    ///
    /// C# compiles an access to an enum over a native int correctly only where it is a type parameter,
    /// so what needs the type by name is for `nint` and `nuint` alone.
    [<TestCase(true, "r = v; if (!Same(r, v)) return 3;")>]
    [<TestCase(true,
               "Unsafe.WriteUnaligned(ref Unsafe.As<$T, byte>(ref r), v); if (!Same(Unsafe.ReadUnaligned<$T>(ref Unsafe.As<$T, byte>(ref r)), v)) return 3;")>]
    [<TestCase(true,
               "MemoryMarshal.CreateSpan(ref r, 1)[0] = v; if (!Same(MemoryMarshal.CreateReadOnlySpan(ref r, 1)[0], v)) return 3;")>]
    [<TestCase(true, "new Span<$T>(new $T[] { v }).CopyTo(MemoryMarshal.CreateSpan(ref r, 1));")>]
    [<TestCase(true, "Unsafe.Add(ref El.Address<$T>(a, 0), 1) = v; if (!Same(Unsafe.Add(ref r, 0), v)) return 3;")>]
    [<TestCase(true, "r = default; if (El.LoadI(a, 1) != 0) return 3; r = v;")>]
    [<TestCase(false, "r = v; if (r != v) return 3;")>]
    [<TestCase(false, "if (k % 2 == 0) r = v; else System.Threading.Volatile.Write(ref r, v);")>]
    [<TestCase(false,
               "System.Threading.Volatile.Write(ref r, v); if (System.Threading.Volatile.Read(ref r) != v) return 3;")>]
    [<TestCase(false, "System.Threading.Interlocked.Exchange(ref r, v); if (r != v) return 3;")>]
    [<TestCase(false, "System.Threading.Interlocked.CompareExchange(ref r, v, r); if (r != v) return 3;")>]
    [<TestCase(false, "unsafe { fixed ($T* p = &El.Address<$T>(a, 0)) { p[1] = v; if (p[1] != v) return 3; } }")>]
    let ``a runtime handle passes through an element's address, and the element keeps its type``
        (ofAnyType : bool, store : string)
        : unit
        =
        let held = [ "nint" ; "nuint" ; "NIntEnum" ; "NUIntEnum" ]
        let named = if ofAnyType then held else [ "nint" ; "nuint" ]

        /// Stores a handle and then a number, twice over, as a `named` in an array of `E`.
        let alternate (name : string) (named : string) : string =
            """
        static int NAME
        {
            var a = new E[3];
            var values = new $T[2];
            El.StoreI(values, 0, typeof(int).TypeHandle.Value);
            El.StoreI(values, 1, 3);
            ref $T r = ref El.Address<$T>(a, 1);
            for (int k = 0; k < 4; k++)
            {
                $T v = values[k % 2];
                STORE
                if (El.LoadI(a, 1) != El.LoadI(values, k % 2) || El.LoadI(a, 0) != 0 || El.LoadI(a, 2) != 0) return 1;
                if (a.GetValue(1).GetType() != typeof(E)) return 2;
            }
            return 0;
        }
"""
                .Replace("NAME", name)
                .Replace("STORE", store)
                .Replace ("$T", named)

        let body =
            [
                yield
                    "        static bool Same<T>(T x, T y) where T : struct => El.LoadI(new T[] { x }, 0) == El.LoadI(new T[] { y }, 0);"

                if ofAnyType then
                    yield alternate "Alternate<E, T>() where E : struct where T : struct" "T"
                else
                    for named in named do
                        yield alternate $"Alternate_%s{named}<E>() where E : struct" named

                yield "        int r;"

                for i, (held, named) in List.indexed (List.allPairs held named) do
                    let call =
                        if ofAnyType then
                            $"Alternate<%s{held}, %s{named}>()"
                        else
                            $"Alternate_%s{named}<%s{held}>()"

                    yield $"        r = %s{call}; if (r != 0) return %d{(i + 1) * 10} + r;"

                yield "        return 0;"
            ]
            |> String.concat "\n"

        FabricatedGuest.run "ElementAccess" (fabricate ()) "HandleThroughAddressDriver" (driver body) 0

    [<Test>]
    let ``a multi-dimensional element's address is that of its token's type at its own stride`` () : unit =
        let body =
            """
        var a = new int[2, 4];
        El.AddressMd<uint>(a, 1, 2) = 0xfffffffe;
        if (a[1, 2] != -2 || a[1, 1] != 0 || a[1, 3] != 0) return 1;
        El.AddressMd<IntEnum>(a, 0, 1) = (IntEnum)9;
        if (a[0, 1] != 9 || (int)El.ReadonlyAddressMd<IntEnum>(a, 0, 1) != 9) return 2;
        // Bytes 5 and 6 of the data, and the fourth int64 of it.
        El.AddressMd<byte>(a, 1, 1) = 1;
        El.ReadonlyAddressMd<byte>(a, 1, 2) = 2;
        if (a[0, 1] != 9 + (1 << 8) + (2 << 16)) return 3;
        El.AddressMd<long>(a, 0, 3) = 3L << 32;
        if (a[1, 2] != 0 || a[1, 3] != 3) return 4;
        El.AddressMd<float>(a, 0, 0) = 1.0f;
        return a[0, 0] == 0x3f800000 ? 0 : 5;
"""

        FabricatedGuest.run "ElementAccess" (fabricate ()) "MultiDimensionalAddressDriver" (driver body) 0

    /// An `int[]` of two has eight bytes, so a byte at index 2 is inside its data and outside its
    /// bounds.
    [<Test>]
    let ``the index is compared with the array's own length`` () : unit =
        let body =
            """
        var a = new int[] { 1, 2 };
        if (!OutOfRange(() => El.Load<byte>(a, 2))) return 1;
        if (!OutOfRange(() => El.Store<byte>(a, 2, 9))) return 2;
        if (!OutOfRange(() => El.LoadI1(a, 2))) return 3;
        if (!OutOfRange(() => El.StoreI1(a, 2, 9))) return 4;
        if (!OutOfRange(() => El.LoadI8(a, 2))) return 5;
        return a[0] == 1 && a[1] == 2 ? 0 : 6;
"""

        FabricatedGuest.run "ElementAccess" (fabricate ()) "OwnLengthDriver" (driver body) 0

    [<Test>]
    let ``a native int enum is accessed as the native int it is`` () : unit =
        let body =
            """
        var ints = new nint[] { 0, 5 };
        if (El.NotLoaded<NIntEnum>(ints, 1) != ~(nint)5) return 1;
        nint handle = typeof(int).TypeHandle.Value;
        var enums = new NIntEnum[2];
        El.StoreI(enums, 1, handle);
        if (El.LoadI(enums, 1) != handle) return 2;
        if (El.LoadI(enums, 0) != 0) return 3;
        El.Store<NIntEnum>(ints, 0, El.Load<NIntEnum>(enums, 1));
        if (ints[0] != handle) return 4;
        El.StoreI(enums, 0, 5);
        if (El.NotLoaded<NIntEnum>(enums, 0) != ~(nint)5) return 5;
        El.Store<NIntEnum>(enums, 1, El.Load<NIntEnum>(enums, 0));
        return El.LoadI(enums, 1) == 5 ? 0 : 6;
"""

        FabricatedGuest.run "ElementAccess" (fabricate ()) "NativeIntEnumDriver" (driver body) 0

    [<TestCase("nint")>]
    [<TestCase("long")>]
    [<TestCase("NIntEnum")>]
    [<TestCase("int*")>]
    let ``a pointer token accesses any array of 8-byte integers`` (arrayOf : string) : unit =
        let body =
            [
                $"        var a = new %s{arrayOf}[2];"
                "        nint handle = typeof(int).TypeHandle.Value;"
                "        El.StorePointer(a, 1, 42);"
                "        if (El.LoadPointer(a, 1) != 42 || El.LoadI(a, 1) != 42 || El.LoadI8(a, 1) != 42) return 1;"
                "        El.StorePointer(a, 0, handle);"
                "        if (El.LoadPointer(a, 0) != handle || El.LoadI(a, 0) != handle) return 2;"
                "        El.StoreI(a, 1, handle);"
                "        if (El.LoadPointer(a, 1) != handle) return 3;"
                "        return (nint)El.LoadI8(a, 1) == handle ? 0 : 4;"
            ]
            |> String.concat "\n"

        FabricatedGuest.run
            "ElementAccess"
            (fabricate ())
            "PointerTokenDriver"
            ((driver body).Replace ("public static class Driver", "public static unsafe class Driver"))
            0

    [<Test>]
    let ``a field beside a pointer or a reference is accessed at its own width`` () : unit =
        let body =
            """
        int x = 7;
        var p = new BesidePointer[2];
        p[0].P = &x; p[1].P = &x;
        El.StoreI4(p, 0, 11); El.StoreI4(p, 1, 12);
        if (p[0].A != 11 || p[0].B != 12 || *p[0].P != 7) return 1;
        if (El.LoadI4(p, 0) != 11 || El.LoadI4(p, 1) != 12) return 2;

        var o = new object();
        var r = new BesideReference[4];
        r[0].O = o;
        El.StoreI4(r, 2, 21); El.StoreI4(r, 3, 22);
        if (r[0].A != 21 || r[0].B != 22 || !ReferenceEquals(r[0].O, o)) return 3;
        return El.LoadI4(r, 2) == 21 && El.LoadI4(r, 3) == 22 ? 0 : 4;
"""

        FabricatedGuest.run
            "ElementAccess"
            (fabricate ())
            "BesidePointerDriver"
            ((driver body).Replace ("public static class Driver", "public static unsafe class Driver"))
            0

    /// Every form that stores 8 bytes, over a pointer field, a native int field and two ints, each of
    /// which held something else before.
    [<TestCase("address")>]
    [<TestCase("handle")>]
    [<TestCase("number")>]
    let ``a pointer is stored where it is not a whole element`` (value : string) : unit =
        let body =
            """
        int n = 7, old = 8;
        nint address = (nint)(&n), handle = typeof(int).TypeHandle.Value, number = unchecked((nint)0x1234567890);
        nint v = VALUE;
        var stores = new Action<Array>[]
        {
            a => El.StorePointer(a, 1, v), a => El.StoreI(a, 1, v), a => El.StoreI8(a, 1, (long)v),
            a => El.Store<nint>(a, 1, v), a => El.Store<nuint>(a, 1, (nuint)v), a => El.Store<long>(a, 1, (long)v),
        };
        for (int i = 0; i < stores.Length; i++)
        {
            var p = new BesidePointer[2];
            p[0].A = 1; p[0].B = 2; p[0].P = &old;
            stores[i](p);
            if ((nint)p[0].P != v || p[0].A != 1 || p[0].B != 2 || p[1].P != null) return 10 + i;
            if (El.LoadPointer(p, 1) != v || El.LoadI(p, 1) != v) return 20 + i;

            var q = new BesideNativeInt[2];
            q[0].A = 1; q[0].B = 2; q[0].N = (nint)(&old);
            stores[i](q);
            if (q[0].N != v || q[0].A != 1 || q[0].B != 2 || q[1].N != 0) return 30 + i;
            if (El.LoadPointer(q, 1) != v || (nint)El.LoadI8(q, 1) != v) return 40 + i;

            if ("VALUE" != "number") continue;
            var ints = new int[] { 1, 2, 3, 4 };
            stores[i](ints);
            if (ints[0] != 1 || ints[1] != 2 || ints[2] != 0x34567890 || ints[3] != 0x12) return 50 + i;
            if (El.LoadPointer(ints, 1) != v || El.LoadI(ints, 1) != v) return 60 + i;
        }
        return n == 7 && old == 8 ? 0 : 1;
"""

        FabricatedGuest.run
            "ElementAccess"
            (fabricate ())
            "PointerWithinElementDriver"
            ((driver (body.Replace ("VALUE", value)))
                .Replace ("public static class Driver", "public static unsafe class Driver"))
            0

    let private refusedByPawPrint (message : string) (outcome : FabricatedOutcome) : unit =
        match outcome with
        | FabricatedOutcome.Failed e -> e.ToString () |> shouldContainText message
        | FabricatedOutcome.Exited code -> failwith $"PawPrint served the access, exiting %d{code}"

    /// What the upper half of the element becomes depends on what the JIT left in the register.
    [<TestCase("nint", "nint")>]
    [<TestCase("NIntEnum", "nint")>]
    [<TestCase("NIntEnum", "int")>]
    [<TestCase("long", "nint")>]
    [<TestCase("long", "long")>]
    let ``an int32 stored as 8 bytes is refused`` (accessedAs : string) (arrayOf : string) : unit =
        FabricatedGuest.runOnPawPrintBounded
            "ElementAccess"
            (fabricate ())
            "Int32AsNativeIntDriver"
            (driver $"        El.StoreInt32<%s{accessedAs}>(new %s{arrayOf}[4], 1, -1); return 0;")
            50_000_000L
        |> refusedByPawPrint "the upper 32 bits have no defined value"

    /// What real .NET stores varies from run to run: the JIT does not take the struct's first field.
    [<TestCase("int")>]
    [<TestCase("byte")>]
    let ``a struct stored by an instruction naming a primitive is refused`` (arrayOf : string) : unit =
        FabricatedGuest.runOnPawPrintBounded
            "ElementAccess"
            (fabricate ())
            "StructAsPrimitiveDriver"
            (driver $"        El.StoreI1Of(new %s{arrayOf}[4], 1, new Three {{ A = 2, B = 3, C = 4 }}); return 0;")
            50_000_000L
        |> refusedByPawPrint "stores a struct as the primitive"

    /// A `RuntimeTypeHandle` is a struct whose one field is a reference.
    [<Test>]
    let ``a reference is not stored into an array of structs that hold one`` () : unit =
        let body =
            """
        try { El.StoreRef(new RuntimeTypeHandle[1], 0, new object()); }
        catch (ArrayTypeMismatchException) { return 7; }
        return 0;
"""

        let onHost, onPawPrint =
            FabricatedGuest.runOnBoth "ElementAccess" (fabricate ()) "ReferenceAmongStructsDriver" (driver body)

        onHost |> shouldEqual (RealRuntimeResult.NormalExit 7)
        onPawPrint |> refusedByPawPrint "only one of the two is an object reference"

    /// Real .NET takes the address at a vector's data offset, which in a multi-dimensional array is
    /// where its bounds are: here it reads the first dimension's length, 2.
    [<TestCase("Address")>]
    [<TestCase("ReadonlyAddress")>]
    let ``ldelema of a multi-dimensional array is refused`` (instruction : string) : unit =
        let onHost, onPawPrint =
            FabricatedGuest.runOnBoth
                "ElementAccess"
                (fabricate ())
                "VectorAddressOfMultiDimensionalDriver"
                (driver
                    $"        var a = new int[2, 3]; a[0, 0] = 100; return El.%s{instruction}<int>(a, 0) + El.%s{instruction}<uint>(a, 0) == 4 ? 7 : 8;")

        onHost |> shouldEqual (RealRuntimeResult.NormalExit 7)
        onPawPrint |> refusedByPawPrint "is not a single-dimension zero-based array"

    /// Real .NET gives out an address, at the stride of a reference, whose target is no reference.
    [<TestCase("El.ReadonlyAddress<object>(new int[4], 1)")>]
    [<TestCase("El.ReadonlyAddress<object>(new RuntimeTypeHandle[4], 1)")>]
    [<TestCase("El.ReadonlyAddressMd<object>(new int[2, 2], 0, 1)")>]
    let ``the address of a value as a reference is refused`` (access : string) : unit =
        FabricatedGuest.runOnPawPrintBounded
            "ElementAccess"
            (fabricate ())
            "ValueAsReferenceDriver"
            (driver $"        ref object r = ref %s{access}; return 0;")
            50_000_000L
        |> refusedByPawPrint "names a reference type, but the array holds values"

    /// Real .NET compares the index with the array's length alone, so it reads, or overwrites,
    /// whatever the heap holds after the array. The driver is therefore run on PawPrint alone.
    [<TestCase("El.LoadI8(a, 1);")>]
    [<TestCase("El.StoreI8(a, 1, 5L);")>]
    [<TestCase("El.Load<TwoInts>(a, 1);")>]
    [<TestCase("El.Store<TwoLongs>(a, 0, default);")>]
    [<TestCase("El.Address<long>(a, 1) = 5;")>]
    [<TestCase("El.ReadonlyAddress<TwoLongs>(a, 0) = default;")>]
    [<TestCase("El.AddressMd<long>(new int[1, 2], 0, 1) = 5;")>]
    let ``an access that runs past the end of the array's data is refused`` (access : string) : unit =
        let body =
            [
                "        var a = new int[] { 1, 2 };"
                $"        %s{access}"
                "        return 0;"
            ]
            |> String.concat "\n"

        let outcome =
            FabricatedGuest.runOnPawPrintBounded
                "ElementAccess"
                (fabricate ())
                "PastEndDriver"
                (driver body)
                50_000_000L

        match outcome with
        | FabricatedOutcome.Failed e -> e.ToString () |> shouldContainText "past the end of the array's data"
        | FabricatedOutcome.Exited code -> failwith $"PawPrint made up what follows an array, exiting %d{code}"
