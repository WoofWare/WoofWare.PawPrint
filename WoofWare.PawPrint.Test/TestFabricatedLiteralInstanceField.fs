namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Reflection
open System.Reflection.Emit
open System.Runtime.CompilerServices
open NUnit.Framework

/// A literal field that is not static. ECMA-335 II.22.15 requires a literal to be static, so no C# source
/// declares one, but CoreCLR loads the type and gives the field no storage. PawPrint refuses to look at
/// the type's instance fields, rather than give one of them storage it should not have.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFabricatedLiteralInstanceField =

    let private literal : FieldAttributes =
        FieldAttributes.Public ||| FieldAttributes.Literal

    let private fabricate () : byte[] =
        let builder =
            PersistedAssemblyBuilder (AssemblyName "Literals", typeof<obj>.Assembly)

        let modul = builder.DefineDynamicModule "Literals"

        let define (name : string) (layout : TypeAttributes) (parent : Type) : TypeBuilder =
            modul.DefineType (name, TypeAttributes.Public ||| TypeAttributes.Sealed ||| layout, parent)

        let field (t : TypeBuilder) (name : string) (fieldType : Type) : FieldBuilder =
            t.DefineField (name, fieldType, FieldAttributes.Public)

        let literalField (t : TypeBuilder) (fieldType : Type) (value : obj) : unit =
            t.DefineField("Literal", fieldType, literal).SetConstant value

        // Between two fields, so that storage for it would move the second.
        let between (t : TypeBuilder) : unit =
            field t "A" typeof<int> |> ignore<FieldBuilder>
            literalField t typeof<int64> (box 5L)
            field t "B" typeof<int> |> ignore<FieldBuilder>

        let finish (t : TypeBuilder) : unit = t.CreateType () |> ignore<Type>

        let sequential =
            define "Sequential" TypeAttributes.SequentialLayout typeof<ValueType>

        between sequential
        finish sequential

        let auto = define "Auto" TypeAttributes.AutoLayout typeof<ValueType>
        between auto
        finish auto

        // The literal has no FieldLayout row, which an explicit-layout type requires of each field
        // it stores.
        let explicitLayout =
            define "Explicit" TypeAttributes.ExplicitLayout typeof<ValueType>

        (field explicitLayout "A" typeof<int>).SetOffset 0
        literalField explicitLayout typeof<int64> (box 5L)
        (field explicitLayout "B" typeof<int>).SetOffset 4
        finish explicitLayout

        let reference = define "Reference" TypeAttributes.SequentialLayout typeof<ValueType>
        field reference "A" typeof<int> |> ignore<FieldBuilder>
        literalField reference typeof<string> (box "x")
        finish reference

        let only = define "Only" TypeAttributes.SequentialLayout typeof<ValueType>
        literalField only typeof<int64> (box 5L)
        finish only

        let inlineArray = define "Inline" TypeAttributes.SequentialLayout typeof<ValueType>
        literalField inlineArray typeof<int64> (box 5L)
        field inlineArray "A" typeof<int> |> ignore<FieldBuilder>

        inlineArray.SetCustomAttribute (
            CustomAttributeBuilder (typeof<InlineArrayAttribute>.GetConstructor [| typeof<int> |], [| box 3 |])
        )

        finish inlineArray

        let klass = define "Class" TypeAttributes.AutoLayout typeof<obj>
        between klass

        klass.DefineDefaultConstructor MethodAttributes.Public
        |> ignore<ConstructorBuilder>

        finish klass

        let enumeration = define "Enumeration" TypeAttributes.AutoLayout typeof<Enum>

        enumeration.DefineField (
            "value__",
            typeof<int>,
            FieldAttributes.Public
            ||| FieldAttributes.SpecialName
            ||| FieldAttributes.RTSpecialName
        )
        |> ignore<FieldBuilder>

        literalField enumeration typeof<int> (box 1)
        finish enumeration

        let initOnly (name : string) (scope : FieldAttributes) : unit =
            let t = define name TypeAttributes.SequentialLayout typeof<ValueType>
            field t "A" typeof<int> |> ignore<FieldBuilder>

            t.DefineField("Literal", typeof<int>, literal ||| FieldAttributes.InitOnly ||| scope).SetConstant (box 1)

            finish t

        // Its literal is of its own type, as an ordinary enum's members are.
        let ownType = define "OwnType" TypeAttributes.AutoLayout typeof<Enum>

        ownType.DefineField ("value__", typeof<int>, FieldAttributes.Public)
        |> ignore<FieldBuilder>

        literalField ownType ownType (box 1)
        finish ownType

        let holder = define "HoldsClass" TypeAttributes.AutoLayout typeof<obj>
        field holder "Unused" klass |> ignore<FieldBuilder>
        field holder "A" typeof<int> |> ignore<FieldBuilder>

        holder.DefineDefaultConstructor MethodAttributes.Public
        |> ignore<ConstructorBuilder>

        finish holder

        use image = new MemoryStream ()
        builder.Save image
        image.ToArray ()

    let private image : Lazy<byte[]> = lazy fabricate ()

    /// A driver whose `Main` returns the number of the first of `checks` that is false, or 0. `setup`
    /// runs before them.
    let private driver (setup : string) (checks : string list) : string =
        let checks =
            checks
            |> List.mapi (fun i check -> $"        if (!({check})) return {i + 1};")
            |> String.concat "\n"

        $$"""
using System;
using System.Runtime.CompilerServices;

public static class Driver
{
    static int Offset<TStruct, TField>(ref TStruct s, ref TField f) =>
        (int)Unsafe.ByteOffset(ref Unsafe.As<TStruct, byte>(ref s), ref Unsafe.As<TField, byte>(ref f));

    static object Box<T>(T value) => value;
    static T[] Of<T>(T value) => new[] { value };
    static int Mention<T>() => 11;

    public static int Main()
    {
        {{setup}}
{{checks}}
        return 0;
    }
}
"""

    /// The type a case is about, with what its driver does. No two questions about one type share a case, so
    /// that none hides behind another's refusal.
    let private cases : (string * string * string list) list =
        [
            // Asked without a value of the type, which would be refused as it was zeroed.
            "Reference", "", [ "!RuntimeHelpers.IsReferenceOrContainsReferences<Reference>()" ]
            // The auto-layout struct is included for its fields, not its placement: both fields are `int`s.
            for name in [ "Sequential" ; "Auto" ; "Explicit" ] do
                name,
                $"var s = new %s{name} {{ A = 1, B = 2 }}; object boxed = s; var unboxed = (%s{name})boxed;",
                [
                    $"Unsafe.SizeOf<%s{name}>() == 8"
                    "Offset(ref s, ref s.A) == 0"
                    "Offset(ref s, ref s.B) == 4"
                    "unboxed.A == 1 && unboxed.B == 2"
                    "boxed.Equals(s)"
                ]
            "Reference",
            "var s = new Reference { A = 1 }; var array = new Reference[3]; Array.Fill(array, s);",
            [ "Unsafe.SizeOf<Reference>() == 4" ; "array[2].A == 1" ]
            // An empty struct occupies one byte.
            "Only", "object boxed = new Only();", [ "Unsafe.SizeOf<Only>() == 1" ; "boxed is Only" ]
            "Inline",
            "var s = new Inline(); Unsafe.Add(ref s.A, 2) = 7; var copy = s;",
            [ "Unsafe.SizeOf<Inline>() == 12" ; "Unsafe.Add(ref copy.A, 2) == 7" ]
            "Class", "var c = new Class { A = 1, B = 2 };", [ "c.A == 1" ; "c.B == 2" ]
            // Roslyn takes the literal for a second instance field, so it miscompiles code that handles
            // the enum outside a generic method.
            "Enumeration",
            "Enumeration e = default; Unsafe.As<Enumeration, int>(ref e) = 7; object boxed = Box(e); var array = Of(e);",
            [
                "Unsafe.SizeOf<Enumeration>() == 4"
                "(int)boxed == 7"
                "boxed is Enumeration"
                "boxed.Equals(e)"
                "boxed.GetHashCode() == 7"
                "((int[])(object)array)[0] == 7"
            ]
        ]

    let caseNumbers : TestCaseData list =
        cases
        |> List.mapi (fun i (name, _, _) -> TestCaseData(i).SetArgDisplayNames $"%i{i}, %s{name}")

    [<TestCaseSource(nameof caseNumbers)>]
    let ``a type with a literal field that is not static is refused`` (case : int) : unit =
        let name, setup, checks = cases.[case]

        match FabricatedGuest.runOnBoth "Literals" image.Value $"%s{name}Driver%i{case}" (driver setup checks) with
        | RealRuntimeResult.NormalExit 0, FabricatedOutcome.Failed e when
            e.Message.Contains $"%s{name}.Literal is a literal field that is not static"
            ->
            ()
        | host, pawPrint -> failwith $"the host: %O{host}; PawPrint: %O{pawPrint}"

    [<Test>]
    let ``a type is not refused for what one of its reference fields could hold`` () : unit =
        FabricatedGuest.run
            "Literals"
            image.Value
            "HoldsClassDriver"
            (driver "var c = new HoldsClass { A = 1 };" [ "c.A == 1" ])
            0

    /// The rules for an enum's one field do not count a literal, static or not, so what depends on nothing
    /// but the enum's underlying type is answered.
    [<Test>]
    let ``an enum with a literal field that is not static has its underlying type`` () : unit =
        FabricatedGuest.run
            "Literals"
            image.Value
            "UnderlyingTypeDriver"
            (driver
                ""
                [
                    "Enum.GetUnderlyingType(typeof(Enumeration)) == typeof(int)"
                    "(object)new int[1] is Enumeration[]"
                    "(object)new long[1] is not Enumeration[]"
                ])
            0

    /// Binding a method follows the types of the fields its types store, and a literal is not stored.
    [<Test>]
    let ``a method may mention a type whose literal, which is not static, is of the type itself`` () : unit =
        FabricatedGuest.run "Literals" image.Value "OwnTypeDriver" (driver "" [ "Mention<OwnType>() == 11" ]) 0
