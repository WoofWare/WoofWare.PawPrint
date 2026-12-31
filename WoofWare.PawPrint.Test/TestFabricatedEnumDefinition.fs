namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Reflection
open System.Reflection.Emit
open NUnit.Framework

/// Enums whose definitions no compiler writes, against the real runtime. CoreCLR requires auto layout,
/// and one stored field of a primitive type or of another enum's, and does not care what the field is
/// called. PawPrint makes values only of an enum over a primitive whose field is called `value__`, and
/// refuses every other enum, whichever question about it is asked first. (An array cast asks nothing about
/// values, and is answered: `TestEnumBackingType`.)
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFabricatedEnumDefinition =

    /// `Renamed`, over `int`, whose field is called `backing`, and `OverEnum`, over the enum `Inner`, which CoreCLR
    /// loads; and `OverString`, which it refuses. The rest are over `int`: `Sequential`, `WithMethod` and
    /// `Contradictory`, which has a literal field that is also init-only, are refused; `WithStatic`, which has a
    /// static field that is not a literal, and `WithGap`, which has a vtable-gap marker, load.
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
            "Enum.GetNames(typeof(E)).Length == 0"
            "Unsafe.Unbox<E>((object)1).GetHashCode() == 1"
            "(object)new int[1] is E[]"
        ]

    let cases : TestCaseData list =
        [
            for enum, host, reason in
                [
                    "Renamed", 0, "PawPrint supports only an enum whose field is called value__"
                    "OverString", 2, "illegal backing-field signature"
                    "Sequential", 2, "declares layout"
                    "WithMethod", 2, "declares methods"
                    "Contradictory", 2, "both literal and init-only"
                ] do
                for i, question in List.indexed questions do
                    // The one question whose answer does not depend on the name.
                    if not (enum = "Renamed" && question.Contains "new int[1]") then
                        TestCaseData(enum, question.Replace ("E>", enum + ">"), host, reason)
                            .SetArgDisplayNames (enum, string<int> i)
            TestCaseData("WithStatic", "Enum.GetNames(typeof(WithStatic)).Length == 1", 0, "and not a literal")
                .SetArgDisplayNames ("WithStatic", "0")
            // Resolving the inner enum answers the other questions.
            TestCaseData("OverEnum", "Unsafe.SizeOf<OverEnum>() == 4", 0, "names a value type")
                .SetArgDisplayNames ("OverEnum", "0")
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
