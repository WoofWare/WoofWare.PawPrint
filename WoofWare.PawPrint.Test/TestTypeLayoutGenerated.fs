namespace WoofWare.PawPrint.Test

open System
open System.Collections.Generic
open System.Collections.Immutable
open System.IO
open System.Reflection
open System.Reflection.Emit
open System.Reflection.Metadata
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Runtime.Intrinsics
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `TypeLayout` against the host's CoreCLR, over generated structs: the size of each, and where each of its
/// fields is.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestTypeLayoutGenerated =

    /// The type of a field.
    type private Spelling =
        /// This index into `leaves`.
        | Leaf of int
        /// This index into `byRefLikeLeaves`. Only a byref-like struct has such a field.
        | ByRefLikeLeaf of int
        /// One of the structs declared before this one, counted back from it. An `int` if there is none that
        /// this struct may hold.
        | Earlier of int
        /// `ValueTuple<byte, T>`, where `T` is what `Earlier` would be.
        | TupleOfEarlier of int

    type private Kind =
        | Auto
        | Sequential
        | Explicit
        /// `[InlineArray]` of this length, over the first of the declaration's fields. If true, with auto layout.
        | InlineArray of int * auto : bool

    type private Declaration =
        {
            Kind : Kind
            IsByRefLike : bool
            Pack : int
            Size : int
            Fields : Spelling list
        }

    let private leaves : Type list =
        [
            typeof<bool>
            typeof<char>
            typeof<sbyte>
            typeof<byte>
            typeof<int16>
            typeof<uint16>
            typeof<int>
            typeof<uint32>
            typeof<int64>
            typeof<uint64>
            typeof<single>
            typeof<double>
            typeof<nativeint>
            typeof<unativeint>
            typeof<obj>
            typeof<string>
            typeof<int[]>
            typeof<int>.MakePointerType ()
            typeof<Guid>
            typeof<decimal>
            typeof<DateTime>
            typeof<RuntimeTypeHandle>
            typeof<Int128>
            typeof<UInt128>
            typeof<Vector64<byte>>
            typeof<Vector128<byte>>
            typeof<Vector256<byte>>
            typeof<Vector512<byte>>
            typeof<Nullable<byte>>
            typeof<Nullable<Int128>>
            typeof<KeyValuePair<byte, obj>>
            typeof<KeyValuePair<byte, Vector128<byte>>>
            typeof<struct (byte * int64)>
            typeof<DayOfWeek>
            typeof<System.Security.SecurityRuleSet>
            typeof<System.Diagnostics.Tracing.EventKeywords>
        ]

    let private byRefLikeLeaves : Type list =
        let spanOf (definition : string) (element : Type) : Type =
            typeof<obj>.Assembly.GetType(definition, true).MakeGenericType element

        [
            typeof<int>.MakeByRefType ()
            typeof<obj>.MakeByRefType ()
            spanOf "System.Span`1" typeof<byte>
            spanOf "System.ReadOnlySpan`1" typeof<obj>
        ]

    let private genSpelling (isByRefLike : bool) : Gen<Spelling> =
        let ordinary =
            [
                6, Gen.choose (0, leaves.Length - 1) |> Gen.map Spelling.Leaf
                3, Gen.choose (1, 5) |> Gen.map Spelling.Earlier
                1, Gen.choose (1, 5) |> Gen.map Spelling.TupleOfEarlier
            ]

        if isByRefLike then
            (3, Gen.choose (0, byRefLikeLeaves.Length - 1) |> Gen.map Spelling.ByRefLikeLeaf)
            :: ordinary
            |> Gen.frequency
        else
            Gen.frequency ordinary

    let private genDeclaration : Gen<Declaration> =
        gen {
            let! kind =
                Gen.frequency
                    [
                        2, Gen.constant Kind.Auto
                        5, Gen.constant Kind.Sequential
                        1, Gen.constant Kind.Explicit
                        1, Gen.choose (1, 5) |> Gen.map (fun length -> Kind.InlineArray (length, false))
                        1, Gen.choose (1, 5) |> Gen.map (fun length -> Kind.InlineArray (length, true))
                    ]

            match kind with
            | Kind.Explicit ->
                let! fields =
                    Gen.choose (0, leaves.Length - 1)
                    |> Gen.map Spelling.Leaf
                    |> Gen.listOf
                    |> Gen.resize 5

                let! pack = Gen.elements [ 0 ; 0 ; 1 ; 4 ; 16 ]
                let! size = Gen.frequency [ 2, Gen.constant 0 ; 1, Gen.choose (1, 200) ]

                return
                    {
                        Kind = kind
                        IsByRefLike = false
                        Pack = pack
                        Size = size
                        Fields = fields
                    }
            | Kind.InlineArray _ ->
                let! field = genSpelling false
                let! pack = Gen.elements [ 0 ; 0 ; 1 ; 4 ; 16 ]

                return
                    {
                        Kind = kind
                        IsByRefLike = false
                        Pack = pack
                        Size = 0
                        Fields = [ field ]
                    }
            | Kind.Auto
            | Kind.Sequential ->
                let! isByRefLike = Gen.frequency [ 3, Gen.constant false ; 1, Gen.constant true ]
                let! fields = genSpelling isByRefLike |> Gen.listOf |> Gen.resize 6
                let! pack = Gen.elements [ 0 ; 0 ; 0 ; 1 ; 2 ; 4 ; 8 ; 16 ; 32 ; 64 ]
                let! size = Gen.frequency [ 3, Gen.constant 0 ; 1, Gen.choose (1, 200) ]

                return
                    {
                        Kind = kind
                        IsByRefLike = isByRefLike
                        Pack = pack
                        Size = size
                        Fields = fields
                    }
        }

    let private genModule : Gen<Declaration list> =
        Gen.nonEmptyListOf genDeclaration |> Gen.resize 6

    /// Fewer declarations, and fewer fields and no `Pack` or `Size` in each.
    let private shrinkModule (declarations : Declaration list) : Declaration list seq =
        seq {
            for i in 0 .. declarations.Length - 1 do
                if declarations.Length > 1 then
                    yield List.removeAt i declarations

                let declaration = declarations.[i]

                let simpler =
                    [
                        if declaration.Pack <> 0 then
                            { declaration with
                                Pack = 0
                            }
                        if declaration.Size <> 0 then
                            { declaration with
                                Size = 0
                            }
                        match declaration.Kind with
                        | Kind.InlineArray _ -> ()
                        | _ ->
                            for j in 0 .. declaration.Fields.Length - 1 do
                                { declaration with
                                    Fields = List.removeAt j declaration.Fields
                                }
                    ]

                for declaration in simpler do
                    yield List.updateAt i declaration declarations
        }

    let private nameOf (i : int) : string = $"S%d{i}"

    let private emit (assemblyName : string) (declarations : Declaration list) : byte[] =
        let builder =
            PersistedAssemblyBuilder (AssemblyName assemblyName, typeof<obj>.Assembly)

        let modul = builder.DefineDynamicModule assemblyName

        let marked (attribute : Type) (arguments : obj[]) : CustomAttributeBuilder =
            CustomAttributeBuilder (
                attribute.GetConstructor (arguments |> Array.map (fun argument -> argument.GetType ())),
                arguments
            )

        let define (earlier : (TypeBuilder * Declaration) list) (i : int) (declaration : Declaration) : TypeBuilder =
            let layout =
                match declaration.Kind with
                | Kind.Auto
                | Kind.InlineArray (_, true) -> TypeAttributes.AutoLayout
                | Kind.Sequential
                | Kind.InlineArray (_, false) -> TypeAttributes.SequentialLayout
                | Kind.Explicit -> TypeAttributes.ExplicitLayout

            let ty =
                modul.DefineType (
                    nameOf i,
                    TypeAttributes.Public ||| TypeAttributes.Sealed ||| layout,
                    typeof<ValueType>,
                    enum<PackingSize> declaration.Pack,
                    declaration.Size
                )

            if declaration.IsByRefLike then
                ty.SetCustomAttribute (marked typeof<IsByRefLikeAttribute> [||])

            match declaration.Kind with
            | Kind.InlineArray (length, _) -> ty.SetCustomAttribute (marked typeof<InlineArrayAttribute> [| length |])
            | _ -> ()

            let earlierOr (orElse : Type) (mayBeByRefLike : bool) (back : int) : Type =
                match List.tryItem (back - 1) earlier with
                | Some (ty, held) when mayBeByRefLike || not held.IsByRefLike -> ty :> Type
                | _ -> orElse

            declaration.Fields
            |> List.iteri (fun j spelling ->
                let fieldType =
                    match spelling with
                    | Spelling.Leaf leaf -> leaves.[leaf]
                    | Spelling.ByRefLikeLeaf leaf -> byRefLikeLeaves.[leaf]
                    | Spelling.Earlier back -> earlierOr typeof<int> declaration.IsByRefLike back
                    | Spelling.TupleOfEarlier back ->
                        typedefof<struct (int * int)>.MakeGenericType (typeof<byte>, earlierOr typeof<int> false back)

                let field = ty.DefineField ($"F%d{j}", fieldType, FieldAttributes.Public)

                // Far enough apart that no two leaves overlap, which a reference may not.
                match declaration.Kind with
                | Kind.Explicit -> field.SetOffset (j * 128 + (j % 3) * 8)
                | _ -> ()
            )

            ty.CreateType () |> ignore<Type>
            ty

        ([], List.indexed declarations)
        ||> List.fold (fun earlier (i, declaration) -> (define earlier i declaration, declaration) :: earlier)
        |> ignore<(TypeBuilder * Declaration) list>

        use stream = new MemoryStream ()
        builder.Save stream
        stream.ToArray ()

    /// Where a field is, which its `FieldDesc` (field.h) has in the low 27 bits of its second `DWORD`, after a
    /// pointer and the first.
    let private offsetOnHost (field : FieldInfo) : int =
        Marshal.ReadInt32 (field.FieldHandle.Value, IntPtr.Size + 4) &&& 0x7FFFFFF

    /// A struct's size and its fields' offsets, or the exception that loading it throws.
    let private onHost (assembly : Assembly) (i : int) (declaration : Declaration) : Result<int * int list, string> =
        try
            let ty = assembly.GetType (nameOf i, true)
            let size = RuntimeHelpers.SizeOf ty.TypeHandle

            let offsets =
                List.init declaration.Fields.Length (fun j -> offsetOnHost (ty.GetField $"F%d{j}"))

            Ok (size, offsets)
        with
        | :? TypeLoadException as e -> Error (string<exn> e)
        | :? InvalidProgramException as e -> Error (string<exn> e)

    let private loggerFactory = snd (LoggerFactory.makeTest ())

    let private corelib : DumpedAssembly =
        Assembly.readFile loggerFactory HostImage.coreLibPath

    let private bct : BaseClassTypes<DumpedAssembly> = BaseClassTypes.ofCorelib corelib

    let private loader : IAssemblyLoad =
        TypeResolution.directoryLoader loggerFactory HostImage.runtimeDirs

    let private baseAssemblies : LoadedAssemblies =
        LoadedAssemblies.ofAssemblies (NativeRuntimeMachine.ofCoreLib corelib) [ corelib ]

    let private baseTypes : AllConcreteTypes =
        Corelib.concretizeAll baseAssemblies bct AllConcreteTypes.Empty

    let private ours (image : DumpedAssembly) (i : int) (context : TypeLayoutContext) =
        let ty =
            image.TryGetTopLevelTypeDef "" (nameOf i)
            |> Option.defaultWith (fun () -> failwith $"expected %s{nameOf i}")

        let handle, concretization =
            TypeConcretization.concretizeTypeDefinition
                loader
                {
                    ConcreteTypes = context.ConcreteTypes
                    LoadedAssemblies = context.LoadedAssemblies
                    BaseTypes = bct
                }
                ty.Identity

        let context =
            TypeLayoutContext.withTypes concretization.ConcreteTypes concretization.LoadedAssemblies context

        TypeLayout.ofHandle loader bct context (BindingResult.value handle)

    [<Test>]
    let ``a generated struct is laid out as the host lays it out`` () : unit =
        // `offsetOnHost` reads the runtime's own structure, so check that it is where this says.
        [ "_a" ; "_b" ; "_c" ; "_d" ; "_k" ]
        |> List.map (fun name ->
            offsetOnHost (typeof<Guid>.GetField (name, BindingFlags.Instance ||| BindingFlags.NonPublic))
        )
        |> shouldEqual [ 0 ; 4 ; 6 ; 8 ; 15 ]

        let mutable modules = 0

        let property (cover : string -> unit) (declarations : Declaration list) : unit =
            modules <- modules + 1
            let image = emit $"Generated%d{modules}" declarations
            // Collectible, or every generated assembly would last as long as the test host.
            let loadContext =
                System.Runtime.Loader.AssemblyLoadContext ($"Generated%d{modules}", isCollectible = true)

            try
                let host =
                    use stream = new MemoryStream (image)
                    loadContext.LoadFromStream stream

                use stream = new MemoryStream (image)
                use image = AssemblyApi.read loggerFactory None stream

                let mutable context =
                    TypeLayoutContext.make baseTypes (baseAssemblies.WithLoadedAssembly image)

                for i, declaration in List.indexed declarations do
                    let expected = onHost host i declaration
                    let actual, after = ours image i context
                    context <- after

                    match expected, actual with
                    | Ok expected, Ok (TypeLayout.ValueType layout) ->
                        cover "laid out"

                        match declaration.Kind with
                        | Kind.InlineArray _ -> cover "inline array"
                        | kind -> cover (string<Kind> kind)

                        if declaration.IsByRefLike then
                            cover "byref-like"

                        if layout.Shape.ContainsReferences then
                            cover "holds references"

                        if layout.Shape.Size.Alignment > 8 then
                            cover "aligned to more than a pointer"

                        let actual = layout.Shape.Size.Size, layout.Fields |> List.map _.Offset

                        if actual <> expected then
                            failwith $"%s{nameOf i}: the host has %O{expected}, PawPrint %O{actual}"
                    | Error _, Error (TypeLayoutFailure.Refused _) -> cover "refused"
                    | Ok expected, Error (TypeLayoutFailure.Refused refusal) ->
                        failwith
                            $"%s{nameOf i}: the host has %O{expected}, but PawPrint refuses it: %s{TypeLayoutRefusal.describe context refusal}"
                    | expected, actual -> failwith $"%s{nameOf i}: the host has %O{expected}, PawPrint %O{actual}"
            finally
                loadContext.Unload ()

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 300)
                (Arb.fromGenShrink (genModule, shrinkModule))
                property

        for label in
            [
                "laid out"
                "Auto"
                "Sequential"
                "Explicit"
                "inline array"
                "byref-like"
                "holds references"
                "aligned to more than a pointer"
            ] do
            coverage.Count label |> shouldBeGreaterThan 20
