namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Reflection
open System.Reflection.Emit
open NUnit.Framework

/// An enum whose instance field is not called `value__`, against the real runtime. ECMA-335 II.14.3
/// does not name the field, every compiler calls it `value__`, and CoreCLR accepts any name. It does
/// have rules for the rest of the enum, which are all that then tells a well-formed one.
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

    /// The other types an enum may be over that are stored unlike any above.
    let private otherUnderlyings : (string * Type) list =
        [
            "Boolean", typeof<bool>
            "Single", typeof<single>
            "Double", typeof<double>
        ]

    /// For each of `underlyings` and `otherUnderlyings`, `E_<name>`, an enum over it whose field is called `backing`; `OverString`
    /// and `Sequential`, which break CoreCLR's rules; and `OverEnum`, which does not.
    let private fabricate () : byte[] =
        let builder = PersistedAssemblyBuilder (AssemblyName "Enums", typeof<obj>.Assembly)
        let modul = builder.DefineDynamicModule "Enums"

        let define (name : string) (layout : TypeAttributes) (backing : Type) : Type =
            let t =
                modul.DefineType (name, TypeAttributes.Public ||| TypeAttributes.Sealed ||| layout, typeof<Enum>)

            t.DefineField ("backing", backing, FieldAttributes.Public)
            |> ignore<FieldBuilder>

            t.CreateType ()

        for name, underlying in underlyings @ otherUnderlyings do
            define ("E_" + name) TypeAttributes.AutoLayout underlying |> ignore<Type>

        define "OverString" TypeAttributes.AutoLayout typeof<string> |> ignore<Type>
        define "Sequential" TypeAttributes.SequentialLayout typeof<int> |> ignore<Type>

        define "Inner" TypeAttributes.AutoLayout typeof<int>
        |> define "OverEnum" TypeAttributes.AutoLayout
        |> ignore<Type>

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

    let allUnderlyingNames : string list =
        underlyings @ otherUnderlyings |> List.map fst

    [<TestCaseSource(nameof allUnderlyingNames)>]
    let ``an array of an enum is one of its underlying type, and of no other`` (name : string) : unit =
        let checks =
            underlyings @ otherUnderlyings
            |> List.map (fun (other, ty) ->
                let expected = if other = name then "" else "!"
                $"        if (%s{expected}(array is not %s{ty.FullName}[])) return 1;"
            )
            |> String.concat "\n"

        let source =
            $$"""
using System;

public static class Driver
{
    public static int Main()
    {
        object array = Array.CreateInstance(typeof(E_{{name}}), 1);
{{checks}}
        return 0;
    }
}
"""

        FabricatedGuest.run "Enums" image.Value $"%s{name}ArrayDriver" source 0

    /// CoreCLR loads `OverEnum`, as an `int`; PawPrint refuses it too.
    [<TestCase("OverString", "illegal backing-field signature", false)>]
    [<TestCase("Sequential", "declares layout", false)>]
    [<TestCase("OverEnum", "names a value type", true)>]
    let ``an enum is refused for its field's type or its layout``
        (name : string, reason : string, loadsOnHost : bool)
        : unit
        =
        let source =
            $$"""
using System;
using System.Runtime.CompilerServices;

public static class Driver
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Use() => Unsafe.SizeOf<{{name}}>();

    public static int Main()
    {
        try
        {
            return Use();
        }
        catch (TypeLoadException)
        {
            return 100;
        }
    }
}
"""

        let expected = if loadsOnHost then 4 else 100

        match FabricatedGuest.runOnBoth "Enums" image.Value $"%s{name}Driver" source with
        | RealRuntimeResult.NormalExit code, FabricatedOutcome.Failed e when
            code = expected && e.Message.Contains reason
            ->
            ()
        | host, pawPrint -> failwith $"the host: %O{host}; PawPrint: %O{pawPrint}"
