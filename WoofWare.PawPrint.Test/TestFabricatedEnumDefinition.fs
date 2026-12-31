namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Reflection
open System.Reflection.Emit
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Enums whose definitions no compiler writes, against the real runtime. CoreCLR loads some of them, and
/// refuses the rest. PawPrint refuses them all, whichever question about them is asked first.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFabricatedEnumDefinition =

    /// One enum for each thing about an enum that a compiler would not write, and `Over<name>` over primitives
    /// that C# cannot name in one, which are otherwise ordinary.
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

        define "WindowsRuntime" TypeAttributes.WindowsRuntime "value__" typeof<int>
        |> ignore<Type>

        // All of the access bits, which is no accessibility there is.
        let unreadable =
            modul.DefineType ("BadAccess", TypeAttributes.Public ||| TypeAttributes.Sealed, typeof<Enum>)

        unreadable.DefineField ("value__", typeof<int>, FieldAttributes.FieldAccessMask)
        |> ignore<FieldBuilder>

        unreadable.CreateType () |> ignore<Type>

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
            "WithEvent"
            (fun t ->
                t.DefineEvent ("Event", EventAttributes.None, typeof<EventHandler>)
                |> ignore<EventBuilder>
            )

        defineOverInt "WithInterface" (fun t -> t.AddInterfaceImplementation typeof<IDisposable>)

        defineOverInt
            "WithInlineArray"
            (fun t ->
                t.SetCustomAttribute (
                    CustomAttributeBuilder (
                        typeof<System.Runtime.CompilerServices.InlineArrayAttribute>.GetConstructor [| typeof<int> |],
                        [| box 1 |]
                    )
                )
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
            "WithoutConstant"
            (fun t ->
                t.DefineField (
                    "Field",
                    typeof<int>,
                    FieldAttributes.Public ||| FieldAttributes.Static ||| FieldAttributes.Literal
                )
                |> ignore<FieldBuilder>
            )

        defineOverInt
            "WithLongMember"
            (fun t ->
                t
                    .DefineField(
                        "Field",
                        typeof<int64>,
                        FieldAttributes.Public ||| FieldAttributes.Static ||| FieldAttributes.Literal
                    )
                    .SetConstant (box 5L)
            )

        defineOverInt
            "WithStringMember"
            (fun t ->
                t
                    .DefineField(
                        "Field",
                        typeof<string>,
                        FieldAttributes.Public ||| FieldAttributes.Static ||| FieldAttributes.Literal
                    )
                    .SetConstant
                    "x"
            )

        defineOverInt
            "WithStatic"
            (fun t ->
                t.DefineField ("Field", typeof<int>, FieldAttributes.Public ||| FieldAttributes.Static)
                |> ignore<FieldBuilder>
            )

        // `Own<T>.E`, whose member is of the type `Own<T>.E`, and `Other<T>.E`, whose member is of `Other<int>.E`.
        for name in [ "Own" ; "Other" ] do
            let outer =
                modul.DefineType ($"%s{name}`1", TypeAttributes.Public ||| TypeAttributes.Sealed)

            outer.DefineGenericParameters "T" |> ignore<GenericTypeParameterBuilder[]>

            let nested =
                outer.DefineNestedType ("E", TypeAttributes.NestedPublic ||| TypeAttributes.Sealed, typeof<Enum>)

            let parameter = nested.DefineGenericParameters("T").[0]

            nested.DefineField ("value__", typeof<int>, FieldAttributes.Public)
            |> ignore<FieldBuilder>

            let argument : Type = if name = "Own" then (parameter :> Type) else typeof<int>

            nested
                .DefineField(
                    "Member",
                    nested.MakeGenericType argument,
                    FieldAttributes.Public ||| FieldAttributes.Static ||| FieldAttributes.Literal
                )
                .SetConstant (box 1)

            outer.CreateType () |> ignore<Type>
            nested.CreateType () |> ignore<Type>

        use image = new MemoryStream ()
        builder.Save image
        image.ToArray ()

    let private image : Lazy<byte[]> = lazy fabricate ()

    /// A driver, with `declarations`, whose `Main` returns 0 if `question` is true, 1 if it is false, and 2 if it raises a
    /// `TypeLoadException`.
    let private driver (declarations : string) (question : string) : string =
        $$"""
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

{{declarations}}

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
                    "Renamed", 0, "where a compiler writes one public field called value__"
                    "BadAccess", 2, "where a compiler writes one public field called value__"
                    "OverEnum", 0, "not a plain primitive"
                    "WithLiteral", 0, "where a compiler writes one public field called value__"
                    "WithStatic", 0, "where a compiler writes one public field called value__"
                    "WithoutConstant", 0, "where a compiler writes one public field called value__"
                    "WithLongMember", 0, "where a compiler writes one public field called value__"
                    "WithStringMember", 0, "where a compiler writes one public field called value__"
                    "Other<string>.E", 0, "where a compiler writes one public field called value__"
                    "WithGap", 0, "it declares methods"
                    "WithMethod", 2, "it declares methods"
                    "WithInterface", 2, "it implements an interface"
                    "WithEvent", 0, "it declares events"
                    "WithInlineArray", 0, "it is an [InlineArray]"
                    "WithByrefStatic", 2, "where a compiler writes one public field called value__"
                    "Contradictory", 2, "where a compiler writes one public field called value__"
                    "OverString", 2, "illegal backing-field signature"
                    "Sequential", 2, "declares layout"
                    "WindowsRuntime", 2, "it has the type attributes WindowsRuntime"
                ] do
                for i, question in List.indexed questions do
                    // Refused for its literal before anything asks whether it is an enum:
                    // `TestFabricatedLiteralInstanceField`.
                    if not (enum = "WithLiteral" && question.Contains "SizeOf") then
                        TestCaseData(enum, question.Replace ("E>", enum + ">"), host, reason)
                            .SetArgDisplayNames (enum, string<int> i)
        ]

    [<TestCaseSource(nameof cases)>]
    let ``an enum no compiler writes is refused``
        (enum : string, question : string, host : int, reason : string)
        : unit
        =
        let question = question.Replace("(E)", $"(%s{enum})").Replace ("E[]", $"%s{enum}[]")

        let driverName = String.filter Char.IsLetter enum + "Driver"

        match FabricatedGuest.runOnBoth "Enums" image.Value driverName (driver "" question) with
        | RealRuntimeResult.NormalExit code, FabricatedOutcome.Failed e when code = host && e.Message.Contains reason ->
            ()
        | onHost, onPawPrint -> failwith $"%s{question}: the host: %O{onHost}; PawPrint: %O{onPawPrint}"

    /// CoreCLR allows the cast, as it does for an enum over an integer.
    [<TestCase("OverBoolean", "bool")>]
    [<TestCase("OverChar", "char")>]
    [<TestCase("OverSingle", "float")>]
    [<TestCase("OverDouble", "double")>]
    let ``a cast from an array of a primitive to one of an enum over it is refused, unless it is an integer``
        (enum : string, underlying : string)
        : unit
        =
        match
            driver "" $"(object)new %s{underlying}[1] is %s{enum}[]"
            |> FabricatedGuest.runOnBoth "Enums" image.Value $"%s{enum}ArrayDriver"
        with
        | RealRuntimeResult.NormalExit 0, FabricatedOutcome.Failed e when
            e.Message.Contains "cannot yet read an element through an array cast this way"
            ->
            ()
        | onHost, onPawPrint -> failwith $"the host: %O{onHost}; PawPrint: %O{onPawPrint}"

    /// Different primitives, of one size or of none in common, are never the same array.
    [<TestCase("OverBoolean", "byte")>]
    [<TestCase("OverChar", "ushort")>]
    [<TestCase("OverSingle", "int")>]
    [<TestCase("OverDouble", "long")>]
    let ``an array of an enum is not one of another primitive`` (enum : string, other : string) : unit =
        FabricatedGuest.run
            "Enums"
            image.Value
            $"%s{enum}OtherArrayDriver"
            (driver "" $"(object)new %s{other}[1] is not %s{enum}[] && (object)new %s{enum}[1] is not %s{other}[]")
            0

    /// Marshalling reads the underlying type of the elements of an array field, whose values it never sees.
    [<TestCase("Sequential", 2, "declares layout")>]
    [<TestCase("WithMethod", 2, "it declares methods")>]
    [<TestCase("Renamed", 0, "where a compiler writes one public field called value__")>]
    let ``an array field of an enum no compiler writes is refused``
        (enum : string, host : int, reason : string)
        : unit
        =
        let declarations =
            $"public struct Marshalled {{ [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)] public %s{enum}[] Array; }}"

        match
            driver declarations "Marshal.SizeOf<Marshalled>() == 8"
            |> FabricatedGuest.runOnBoth "Enums" image.Value $"%s{enum}MarshalDriver"
        with
        | RealRuntimeResult.NormalExit code, FabricatedOutcome.Failed e when code = host && e.Message.Contains reason ->
            ()
        | onHost, onPawPrint -> failwith $"the host: %O{onHost}; PawPrint: %O{onPawPrint}"

    /// Only CoreLib's own `System.Int32` is the primitive, whatever another assembly calls itself and its types.
    [<Test>]
    let ``an enum named as a primitive is over its own underlying type`` () : unit =
        let declarations =
            """
public static class Impostor
{
    public static Type Make()
    {
        var module = System.Reflection.Emit.AssemblyBuilder
            .DefineDynamicAssembly(
                new System.Reflection.AssemblyName("System.Private.CoreLib"),
                System.Reflection.Emit.AssemblyBuilderAccess.Run)
            .DefineDynamicModule("Impostor");
        var type = module.DefineType(
            "System.Int32",
            System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Sealed,
            typeof(Enum));
        type.DefineField("value__", typeof(byte), System.Reflection.FieldAttributes.Public);
        return type.CreateType();
    }
}
"""

        let appContext =
            AppContextProperties.ofMap (
                Map.ofList
                    [
                        "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                    ]
            )

        FabricatedGuest.runOnBothUnder
            appContext
            "Enums"
            image.Value
            "ImpostorDriver"
            (driver
                declarations
                "Impostor.Make().MakeArrayType() is var t && !typeof(int[]).IsAssignableFrom(t) && typeof(byte[]).IsAssignableFrom(t)")
        |> shouldEqual (RealRuntimeResult.NormalExit 0, FabricatedOutcome.Exited 0)

    [<Test>]
    let ``an enum nested in a generic type is an ordinary enum`` () : unit =
        FabricatedGuest.run
            "Enums"
            image.Value
            "OwnDriver"
            (driver
                ""
                "Unsafe.SizeOf<Own<string>.E>() == 4 && Enum.GetNames(typeof(Own<string>.E))[0] == \"Member\" && (object)new int[1] is Own<string>.E[]")
            0

    /// C# writes these attributes as flags of the field, not as custom attributes.
    [<Test>]
    let ``an enum whose members have attributes is an ordinary enum`` () : unit =
        let declarations =
            """
[Serializable, Flags]
public enum E : byte
{
    None = 0,
    [NonSerialized] One = 1,
    [SpecialName] Two = 2,
    [MarshalAs(UnmanagedType.U1)] Four = 4,
    [Obsolete] Eight = 8,
}
"""

        FabricatedGuest.run
            "Enums"
            image.Value
            "MembersWithAttributesDriver"
            (driver
                declarations
                "Unsafe.SizeOf<E>() == 1 && Enum.GetNames(typeof(E)).Length == 5 && (E.One | E.Two).ToString() == \"One, Two\"")
            0
