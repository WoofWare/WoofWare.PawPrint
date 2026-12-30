namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Reflection
open System.Reflection.Emit
open NUnit.Framework

/// An enum whose instance field is not called `value__`, against the real runtime. ECMA-335 II.14.3
/// does not name the field, every compiler calls it `value__`, and CoreCLR accepts any name.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFabricatedEnumBackingFieldName =

    /// The underlying types: ones an enum of which PawPrint flattens to its integer, and ones it
    /// keeps wrapped.
    let private underlyings : (string * Type) list =
        [
            "Byte", typeof<byte>
            "Int32", typeof<int>
            "UInt64", typeof<uint64>
            "IntPtr", typeof<nativeint>
            "Char", typeof<char>
        ]

    /// For each of `underlyings`, `E_<name>`, an enum over it whose field is called `backing`, and
    /// whose member `Seven` is 7.
    let private fabricate () : byte[] =
        let builder = PersistedAssemblyBuilder (AssemblyName "Enums", typeof<obj>.Assembly)
        let modul = builder.DefineDynamicModule "Enums"

        for name, underlying in underlyings do
            let t =
                modul.DefineType ("E_" + name, TypeAttributes.Public ||| TypeAttributes.Sealed, typeof<Enum>)

            t.DefineField ("backing", underlying, FieldAttributes.Public)
            |> ignore<FieldBuilder>

            t.CreateType () |> ignore<Type>

        use image = new MemoryStream ()
        builder.Save image
        image.ToArray ()

    let private image : Lazy<byte[]> = lazy fabricate ()

    /// `Main` returns the number of the first check that is false, or 0.
    let private driver (name : string) (underlying : Type) : string =
        let u = underlying.FullName
        let e = "E_" + name

        let checks =
            [
                $"Unsafe.SizeOf<%s{e}>() == Unsafe.SizeOf<%s{u}>()"
                $"Unsafe.As<%s{e}, %s{u}>(ref e) == (%s{u})7"
                $"boxed is %s{e}"
                $"Unsafe.Unbox<%s{e}>(boxed).Equals(e)"
                "boxed.Equals(e)"
                $"!boxed.Equals(default(%s{e}))"
                "holder.Field.Equals(e) && holder.Before == 1"
                $"((%s{e}[])array.Clone())[1].Equals(e)"
                $"typeof(%s{e}).IsEnum"
                $"Enum.GetUnderlyingType(typeof(%s{e})) == typeof(%s{u})"
                $"HashOf(e) == ((%s{u})7).GetHashCode()"
            ]
            |> List.mapi (fun i check -> $"        if (!({check})) return {i + 1};")
            |> String.concat "\n"

        $$"""
using System;
using System.Runtime.CompilerServices;

public struct Holder
{
    public byte Before;
    public {{e}} Field;
}

public static class Driver
{
    static int HashOf<T>(T value) => value.GetHashCode();
    static object Box<T>(T value) => value;
    static T[] Two<T>(T value) => new[] { default, value };

    public static int Main()
    {
        {{e}} e = default;
        Unsafe.As<{{e}}, {{u}}>(ref e) = ({{u}})7;
        object boxed = Box(e);
        var holder = new Holder { Before = 1, Field = e };
        var array = Two(e);
{{checks}}
        return 0;
    }
}
"""

    let underlyingNames : string list = underlyings |> List.map fst

    [<TestCaseSource(nameof underlyingNames)>]
    let ``an enum's field may have any name`` (name : string) : unit =
        let _, underlying =
            underlyings |> List.find (fun (candidate, _) -> candidate = name)

        FabricatedGuest.run "Enums" image.Value $"%s{name}Driver" (driver name underlying) 0
