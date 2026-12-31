namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Reflection
open System.Reflection.Emit
open NUnit.Framework

/// Enums whose definitions no compiler writes, against the real runtime. CoreCLR requires auto layout,
/// and one stored field of a primitive type or of another enum's, and does not care what the field is
/// called. PawPrint makes values only of an enum that a compiler could have written, and refuses every
/// other, whichever question about it is asked first. An array cast asks nothing about values, and is
/// answered: `TestEnumBackingType`.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFabricatedEnumDefinition =

    /// `Renamed`, over `int`, whose field is called `backing`, and `OverEnum`, over the enum `Inner`, which CoreCLR
    /// loads; and `OverString`, which it refuses. The rest are over `int`: `Sequential`, `WithMethod` and
    /// `Contradictory`, which has a literal field that is also init-only, and `WithByrefStatic`, are refused; `WithStatic`, which has a
    /// static field that is not a literal, `WithLiteral`, which has a literal that is not static, and
    /// `WithGap`, which has a vtable-gap marker, load.
    let private fabricate () : byte[] =
        let builder = PersistedAssemblyBuilder (AssemblyName "Enums", typeof<obj>.Assembly)
        let modul = builder.DefineDynamicModule "Enums"

        let define (name : string) (layout : TypeAttributes) (field : string) (backing : Type) : Type =
            let t =
                modul.DefineType (name, TypeAttributes.Public ||| TypeAttributes.Sealed ||| layout, typeof<Enum>)

            t.DefineField (field, backing, FieldAttributes.Public) |> ignore<FieldBuilder>
            t.CreateType ()

        define "Renamed" TypeAttributes.AutoLayout "backing" typeof<int> |> ignore<Type>

        define "Inner" TypeAttributes.AutoLayout "value__" typeof<int>
        |> define "OverEnum" TypeAttributes.AutoLayout "value__"
        |> ignore<Type>

        define "OverString" TypeAttributes.AutoLayout "value__" typeof<string>
        |> ignore<Type>

        define "Sequential" TypeAttributes.SequentialLayout "value__" typeof<int>
        |> ignore<Type>

        let defineOverInt (name : string) (addMember : TypeBuilder -> unit) : unit =
            let t =
                modul.DefineType (name, TypeAttributes.Public ||| TypeAttributes.Sealed, typeof<Enum>)

            t.DefineField ("value__", typeof<int>, FieldAttributes.Public)
            |> ignore<FieldBuilder>

            addMember t
            t.CreateType () |> ignore<Type>

        defineOverInt
            "WithMethod"
            (fun t ->
                let il =
                    t
                        .DefineMethod("M", MethodAttributes.Public ||| MethodAttributes.Static, typeof<Void>, [||])
                        .GetILGenerator ()

                il.Emit OpCodes.Ret
            )

        defineOverInt
            "WithGap"
            (fun t ->
                t.DefineMethod (
                    "_VtblGap1_3",
                    MethodAttributes.Public
                    ||| MethodAttributes.SpecialName
                    ||| MethodAttributes.RTSpecialName
                    ||| MethodAttributes.Static,
                    typeof<Void>,
                    [||]
                )
                |> fun marker -> marker.GetILGenerator().Emit OpCodes.Ret
            )

        defineOverInt
            "Contradictory"
            (fun t ->
                t
                    .DefineField(
                        "Field",
                        typeof<int>,
                        FieldAttributes.Public
                        ||| FieldAttributes.Static
                        ||| FieldAttributes.Literal
                        ||| FieldAttributes.InitOnly
                    )
                    .SetConstant (box 1)
            )

        defineOverInt
            "WithLiteral"
            (fun t ->
                t
                    .DefineField("Field", typeof<int>, FieldAttributes.Public ||| FieldAttributes.Literal)
                    .SetConstant (box 1)
            )

        for name, underlying in
            [
                "OverBoolean", typeof<bool>
                "OverChar", typeof<char>
                "OverSingle", typeof<single>
                "OverDouble", typeof<double>
            ] do
            define name TypeAttributes.AutoLayout "value__" underlying |> ignore<Type>

        defineOverInt
            "WithByrefStatic"
            (fun t ->
                t.DefineField (
                    "Field",
                    typeof<int>.MakeByRefType (),
                    FieldAttributes.Public ||| FieldAttributes.Static
                )
                |> ignore<FieldBuilder>
            )

        defineOverInt
            "WithStatic"
            (fun t ->
                t.DefineField ("Field", typeof<int>, FieldAttributes.Public ||| FieldAttributes.Static)
                |> ignore<FieldBuilder>
            )

        use image = new MemoryStream ()
        builder.Save image
        image.ToArray ()

    let private image : Lazy<byte[]> = lazy fabricate ()

    /// A driver whose `Main` returns 0 if `question` is true, 1 if it is false, and 2 if it raises a
    /// `TypeLoadException`.
    let private driver (question : string) : string =
        $$"""
using System;
using System.Runtime.CompilerServices;

public static class Driver
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool Ask() => {{question}};

    public static int Main()
    {
        try
        {
            return Ask() ? 0 : 1;
        }
        catch (TypeLoadException)
        {
            return 2;
        }
    }
}
"""

    /// Each question, of an enum `E` over `int`.
    let private questions : string list =
        [
            "Unsafe.SizeOf<E>() == 4"
            "Enum.GetUnderlyingType(typeof(E)) == typeof(int)"
            "Enum.GetNames(typeof(E)).Length <= 1"
            "Unsafe.Unbox<E>((object)1).GetHashCode() == 1"
            "(object)new int[1] is E[]"
        ]

    let cases : TestCaseData list =
        [
            for enum, host, reason in
                [
                    "Renamed", 0, "has a field called backing where it should be value__"
                    "WithLiteral", 0, "has a second field, Field, that is not a static literal"
                    "WithStatic", 0, "has a second field, Field, that is not a static literal"
                    "OverString", 2, "illegal backing-field signature"
                    "OverEnum", 0, "not a plain primitive"
                    "WithByrefStatic", 2, "a byref or a value type"
                    "Sequential", 2, "declares layout"
                    "WithMethod", 2, "declares methods"
                    "Contradictory", 2, "both literal and init-only"
                ] do
                for i, question in List.indexed questions do
                    // The one question that asks nothing about values.
                    if not (host = 0 && question.Contains "new int[1]") then
                        TestCaseData(enum, question.Replace ("E>", enum + ">"), host, reason)
                            .SetArgDisplayNames (enum, string<int> i)
        ]

    [<TestCaseSource(nameof cases)>]
    let ``an enum no compiler writes is refused``
        (enum : string, question : string, host : int, reason : string)
        : unit
        =
        let question = question.Replace("(E)", $"(%s{enum})").Replace ("E[]", $"%s{enum}[]")

        match FabricatedGuest.runOnBoth "Enums" image.Value $"%s{enum}Driver" (driver question) with
        | RealRuntimeResult.NormalExit code, FabricatedOutcome.Failed e when code = host && e.Message.Contains reason ->
            ()
        | onHost, onPawPrint -> failwith $"%s{question}: the host: %O{onHost}; PawPrint: %O{onPawPrint}"

    [<Test>]
    let ``a vtable-gap marker is not a method`` () : unit =
        FabricatedGuest.run
            "Enums"
            image.Value
            "WithGapDriver"
            (driver "Unsafe.SizeOf<WithGap>() == 4 && Enum.GetNames(typeof(WithGap)).Length == 0")
            0

    /// The primitives that have no signed or unsigned partner are still themselves.
    [<TestCase("OverBoolean", "bool")>]
    [<TestCase("OverChar", "char")>]
    [<TestCase("OverSingle", "float")>]
    [<TestCase("OverDouble", "double")>]
    let ``an array of an enum is one of its underlying type, and of no other``
        (enum : string, underlying : string)
        : unit
        =
        let others =
            [ "bool" ; "byte" ; "char" ; "ushort" ; "float" ; "int" ; "double" ; "long" ]
            |> List.filter (fun other -> other <> underlying)
            |> List.map (fun other -> $" && (object)new %s{other}[1] is not %s{enum}[]")
            |> String.concat ""

        FabricatedGuest.run
            "Enums"
            image.Value
            $"%s{enum}ArrayDriver"
            (driver
                $"(object)new %s{underlying}[1] is %s{enum}[] && (object)new %s{enum}[1] is %s{underlying}[]%s{others}")
            0
