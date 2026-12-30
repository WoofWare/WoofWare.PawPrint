namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Reflection
open System.Reflection.Emit
open System.Runtime.CompilerServices
open NUnit.Framework

/// A literal field that is not static, against the real runtime. ECMA-335 II.22.15 requires a literal
/// to be static, so no C# source declares one, but CoreCLR loads the type and gives the field no
/// storage: it takes no part in the type's size, layout, contents or GC references, and does not
/// count as the field of an enum or of an inline array.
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

        // Explicit layout, as above, is what tells a class whose literal is stored from one whose is not:
        // nothing else about where a class's fields are can be seen from C#.
        let klass = define "Class" TypeAttributes.ExplicitLayout typeof<obj>
        (field klass "A" typeof<int>).SetOffset 0
        literalField klass typeof<int64> (box 5L)
        (field klass "B" typeof<int>).SetOffset 4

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

        let unloadable = define "InitOnlyClass" TypeAttributes.AutoLayout typeof<obj>

        unloadable
            .DefineField("Literal", typeof<int>, literal ||| FieldAttributes.InitOnly ||| FieldAttributes.Static)
            .SetConstant (box 1)

        finish unloadable

        let holder = define "HoldsInitOnlyClass" TypeAttributes.AutoLayout typeof<obj>
        field holder "Unloadable" unloadable |> ignore<FieldBuilder>
        field holder "A" typeof<int> |> ignore<FieldBuilder>

        holder.DefineDefaultConstructor MethodAttributes.Public
        |> ignore<ConstructorBuilder>

        finish holder

        initOnly "InitOnlyInstance" (enum 0)
        initOnly "InitOnlyStatic" FieldAttributes.Static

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

    public static int Main()
    {
        {{setup}}
{{checks}}
        return 0;
    }
}
"""

    let private cases : (string * string * string list) list =
        [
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
            [
                "Unsafe.SizeOf<Reference>() == 4"
                "!RuntimeHelpers.IsReferenceOrContainsReferences<Reference>()"
                "array[2].A == 1"
            ]
            // An empty struct occupies one byte.
            "Only", "object boxed = new Only();", [ "Unsafe.SizeOf<Only>() == 1" ; "boxed is Only" ]
            "Inline",
            "var s = new Inline(); Unsafe.Add(ref s.A, 2) = 7; var copy = s;",
            [ "Unsafe.SizeOf<Inline>() == 12" ; "Unsafe.Add(ref copy.A, 2) == 7" ]
            "Class", "var c = new Class { A = 1, B = 2 };", [ "c.A == 1" ; "c.B == 2" ]
            // The type of its other field is one CoreCLR refuses to load, and has no cause to.
            "HoldsInitOnlyClass", "var c = new HoldsInitOnlyClass { A = 1 };", [ "c.A == 1" ]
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
                "Enum.GetUnderlyingType(typeof(Enumeration)) == typeof(int)"
                "((int[])(object)array)[0] == 7"
            ]
        ]

    let caseNames : string list = cases |> List.map (fun (name, _, _) -> name)

    [<TestCaseSource(nameof caseNames)>]
    let ``a literal field that is not static has no storage`` (name : string) : unit =
        let _, setup, checks =
            cases |> List.find (fun (candidate, _, _) -> candidate = name)

        FabricatedGuest.run "Literals" image.Value $"%s{name}Driver" (driver setup checks) 0

    /// CoreCLR refuses to load the type, whether or not the field is static. PawPrint refuses the run,
    /// naming the exception, rather than raise it in the guest.
    [<TestCase "InitOnlyInstance">]
    [<TestCase "InitOnlyStatic">]
    let ``a type with a literal field that is also init-only is refused`` (name : string) : unit =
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
        catch (TypeLoadException e) when (e.Message == "Field is Literal and InitOnly.")
        {
            return 100;
        }
    }
}
"""

        match FabricatedGuest.runOnBoth "Literals" image.Value $"%s{name}Driver" source with
        | RealRuntimeResult.NormalExit 100, FabricatedOutcome.Failed e when
            e.Message.Contains $"%s{name}: its field Literal is both literal and init-only"
            ->
            ()
        | host, pawPrint -> failwith $"the host: %O{host}; PawPrint: %O{pawPrint}"
