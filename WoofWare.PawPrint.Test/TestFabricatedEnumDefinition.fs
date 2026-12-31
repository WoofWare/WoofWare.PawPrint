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
    /// loads; and `OverString` and `Sequential`, over `int`, which it refuses.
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
                ] do
                for i, question in List.indexed questions do
                    // The one question whose answer does not depend on the name.
                    if not (enum = "Renamed" && question.Contains "new int[1]") then
                        TestCaseData(enum, question.Replace ("E>", enum + ">"), host, reason)
                            .SetArgDisplayNames (enum, string<int> i)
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
