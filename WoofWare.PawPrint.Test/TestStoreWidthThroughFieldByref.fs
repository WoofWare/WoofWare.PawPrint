namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Runtime.InteropServices
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// A store through a byref to a field takes its width from the value stored, not from the field.
///
/// `*(int*)&s.B = v`, `Unsafe.Write<int>(&s.B, v)` and `stobj !!T` through a `T*` that came from
/// `&s.B` all reach the interpreter as a byref whose projections are `Field` steps and nothing
/// else, with a value wider, narrower, or of another kind than the field. Real .NET writes the
/// value's bytes at the field's address. So does this: the bytes the store covers change, in the
/// field and in whatever follows it, no other byte does, and every field goes on being of its
/// declared type.
///
/// The oracle is a byte image of the storage built from a layout stated here (each field aligned
/// to its width, a struct to its widest field), not from the layout PawPrint computes, with the
/// stored bytes spliced into it. A store is served exactly when it stays inside the storage that
/// holds the struct: the box, the argument slot, or the array the struct is an element of. One
/// that runs past the end of that storage has nowhere to put its last bytes and is refused.
///
/// `sourcesPure/IndirectStoreWiderThanTheFieldItsPointerNames.cs` holds the same stores to what
/// real .NET does, on the storage a guest can build.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestStoreWidthThroughFieldByref =

    // Factory intentionally undisposed: corelib.Logger outlives this scope.
    let private corelib : DumpedAssembly =
        let corelibPath = HostImage.coreLibPath
        let _, loggerFactory = LoggerFactory.makeTest ()
        Assembly.readFile loggerFactory corelibPath

    let private bct : BaseClassTypes<DumpedAssembly> = BaseClassTypes.ofCorelib corelib

    let private loadedAssemblies : LoadedAssemblies =
        LoadedAssemblies.ofAssemblies (NativeRuntimeMachine.ofCoreLib corelib) [ corelib ]

    /// The type a field is declared with.
    [<RequireQualifiedAccess>]
    type private Kind =
        | Bool
        | Byte
        | SByte
        | Char
        | Int16
        | UInt16
        | Int32
        | Single
        | Int64
        | Double
        /// `System.IntPtr`: a struct whose one field is a native int, which the evaluation stack
        /// holds as the native int alone.
        | IntPtr

    let private systemType (name : string) : TypeInfo<GenericParamFromMetadata, TypeDefn> =
        corelib.TypeDefs.Values
        |> Seq.filter (fun ty -> ty.Namespace = "System" && ty.Name = name)
        |> Seq.exactlyOne

    /// The CoreLib structs a case nests and stores, each with the name and kind of its instance
    /// fields in layout order. The layouts are stated here, and the check that opens every case
    /// holds them to the ones PawPrint computes.
    let private structFields : (string * (string * Kind) list) list =
        [
            "DateTime", [ "_dateData", Kind.Int64 ]
            "TimeSpan", [ "_ticks", Kind.Int64 ]
            "Guid",
            [
                "_a", Kind.Int32
                "_b", Kind.Int16
                "_c", Kind.Int16
                "_d", Kind.Byte
                "_e", Kind.Byte
                "_f", Kind.Byte
                "_g", Kind.Byte
                "_h", Kind.Byte
                "_i", Kind.Byte
                "_j", Kind.Byte
                "_k", Kind.Byte
            ]
            "Decimal", [ "_flags", Kind.Int32 ; "_hi32", Kind.Int32 ; "_lo64", Kind.Int64 ]
            "Half", [ "_value", Kind.UInt16 ]
            "Index", [ "_value", Kind.Int32 ]
            "DateOnly", [ "_dayNumber", Kind.Int32 ]
        ]

    /// Most of those structs are not among the types `Corelib.concretizeAll` registers up front,
    /// so they are registered here.
    let private concreteTypes : AllConcreteTypes =
        let baseline = Corelib.concretizeAll loadedAssemblies bct AllConcreteTypes.Empty

        (baseline, structFields |> List.map (fst >> systemType))
        ||> List.fold (fun concreteTypes ty ->
            let ctx : TypeConcretization.ConcretizationContext<DumpedAssembly> =
                {
                    TypeConcretization.ConcretizationContext.ConcreteTypes = concreteTypes
                    TypeConcretization.ConcretizationContext.LoadedAssemblies = loadedAssemblies
                    TypeConcretization.ConcretizationContext.BaseTypes = bct
                }

            let _handle, ctx =
                TypeConcretization.concretizeType
                    ctx
                    IAssemblyLoad.alreadyLoadedOnly
                    ty.AssemblyFullName
                    ImmutableArray.Empty
                    ImmutableArray.Empty
                    (TypeDefn.FromDefinition (ty.Identity, LoadedTypeInfo.signatureTypeKind bct loadedAssemblies ty))

            ctx.ConcreteTypes
        )

    let private handleOf (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>) : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle concreteTypes typeInfo

    /// A stand-in for the declared type of the struct the byref points into, whose fields are a
    /// case's own. All that matters is that it differs from the type of every field. No store
    /// asks what it declares, because it is never the type of a field.
    let private outerDeclared : ConcreteTypeHandle = handleOf bct.TypedReference

    let private intPtrHandle : ConcreteTypeHandle = handleOf bct.IntPtr

    let private kinds : Kind list =
        [
            Kind.Bool
            Kind.Byte
            Kind.SByte
            Kind.Char
            Kind.Int16
            Kind.UInt16
            Kind.Int32
            Kind.Single
            Kind.Int64
            Kind.Double
            Kind.IntPtr
        ]

    let private width (kind : Kind) : int =
        match kind with
        | Kind.Bool
        | Kind.Byte
        | Kind.SByte -> 1
        | Kind.Char
        | Kind.Int16
        | Kind.UInt16 -> 2
        | Kind.Int32
        | Kind.Single -> 4
        | Kind.Int64
        | Kind.Double
        | Kind.IntPtr -> 8

    let private kindHandle (kind : Kind) : ConcreteTypeHandle =
        match kind with
        | Kind.Bool -> handleOf bct.Boolean
        | Kind.Byte -> handleOf bct.Byte
        | Kind.SByte -> handleOf bct.SByte
        | Kind.Char -> handleOf bct.Char
        | Kind.Int16 -> handleOf bct.Int16
        | Kind.UInt16 -> handleOf bct.UInt16
        | Kind.Int32 -> handleOf bct.Int32
        | Kind.Single -> handleOf bct.Single
        | Kind.Int64 -> handleOf bct.Int64
        | Kind.Double -> handleOf bct.Double
        | Kind.IntPtr -> intPtrHandle

    let private field (name : string) (handle : ConcreteTypeHandle) (contents : CliType) : CliField =
        {
            Id = FieldId.named name
            Name = name
            Contents = contents
            Offset = None
            Type = handle
            MarshallingDescriptor = None
        }

    let private synthesise (declared : ConcreteTypeHandle) (fields : CliField list) : CliValueType =
        SynthesisedLayoutKind.ofFields bct concreteTypes declared Layout.Default CharSet.Ansi fields

    /// The cell of a `kind` field whose bytes are `bytes`.
    let private cellOf (kind : Kind) (bytes : byte[]) : CliType =
        match kind with
        | Kind.Bool -> CliType.Bool bytes.[0]
        | Kind.Byte -> CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim bytes.[0]))
        | Kind.SByte -> CliType.Numeric (CliNumericType.Int8 (sbyte<byte> bytes.[0]))
        | Kind.Char -> CliType.Char (bytes.[1], bytes.[0])
        | Kind.Int16 -> CliType.Numeric (CliNumericType.Int16 (GuestBytes.ToInt16 (bytes, 0)))
        | Kind.UInt16 -> CliType.Numeric (CliNumericType.UInt16 (GuestBytes.ToUInt16 (bytes, 0)))
        | Kind.Int32 -> CliType.Numeric (CliNumericType.Int32 (GuestBytes.ToInt32 (bytes, 0)))
        | Kind.Single -> CliType.Numeric (CliNumericType.Float32 (GuestBytes.ToSingle (bytes, 0)))
        | Kind.Int64 -> CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim (GuestBytes.ToInt64 (bytes, 0))))
        | Kind.Double -> CliType.Numeric (CliNumericType.Float64 (GuestBytes.ToDouble (bytes, 0)))
        | Kind.IntPtr ->
            [
                CliNumericType.NativeInt (NativeIntSource.Verbatim (GuestBytes.ToInt64 (bytes, 0)))
                |> CliType.Numeric
                |> field "_value" intPtrHandle
            ]
            |> synthesise intPtrHandle
            |> CliType.ValueType

    /// The bytes of `cell` if it is still a cell of a `kind` field, and `None` if it has become a
    /// cell of some other type.
    let private bytesOfKind (kind : Kind) (cell : CliType) : byte[] option =
        match kind, cell with
        | Kind.Bool, CliType.Bool b -> Some [| b |]
        | Kind.Byte, CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim b)) -> Some [| b |]
        | Kind.SByte, CliType.Numeric (CliNumericType.Int8 v) -> Some [| byte<sbyte> v |]
        | Kind.Char, CliType.Char (high, low) -> Some [| low ; high |]
        | Kind.Int16, CliType.Numeric (CliNumericType.Int16 v) -> Some (GuestBytes.GetBytes v)
        | Kind.UInt16, CliType.Numeric (CliNumericType.UInt16 v) -> Some (GuestBytes.GetBytes v)
        | Kind.Int32, CliType.Numeric (CliNumericType.Int32 v) -> Some (GuestBytes.GetBytes v)
        | Kind.Single, CliType.Numeric (CliNumericType.Float32 v) -> Some (GuestBytes.GetBytes v)
        | Kind.Int64, CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim v)) -> Some (GuestBytes.GetBytes v)
        | Kind.Double, CliType.Numeric (CliNumericType.Float64 v) -> Some (GuestBytes.GetBytes v)
        | Kind.IntPtr, CliType.ValueType vt when vt.Declared = intPtrHandle ->
            match CliType.getFieldById (FieldId.named "_value") cell with
            | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim v)) -> Some (GuestBytes.GetBytes v)
            | _ -> None
        // An `IntPtr` field also holds the native int alone, which is how `stind.i` stores one.
        | Kind.IntPtr, CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim v)) ->
            Some (GuestBytes.GetBytes v)
        | _, _ -> None

    /// A field of the struct the byref points into: a primitive, or the case's nested struct.
    [<RequireQualifiedAccess>]
    type private Member =
        | Leaf of Kind
        | Inner

    /// Offsets of members of the given sizes and alignments laid out in order, each at the next
    /// multiple of its alignment, with the size and alignment of the struct they make.
    let private layOut (members : (int * int) list) : int list * int * int =
        let alignment = members |> List.map snd |> List.max

        let roundUp (n : int) (to' : int) : int = (n + to' - 1) / to' * to'

        let offsets, unpadded =
            (0, members)
            ||> List.mapFold (fun cursor (size, alignment) ->
                let offset = roundUp cursor alignment
                offset, offset + size
            )

        offsets, roundUp unpadded alignment, alignment

    let private layOutKinds (fields : Kind list) : int list * int * int =
        fields |> List.map (fun kind -> width kind, width kind) |> layOut

    /// The byte image of a struct of `fields`, its primitives taking `seed`'s bytes at their own
    /// offsets and its padding zero.
    let private imageOfKinds (fields : Kind list) (seed : byte[]) : byte[] =
        let offsets, size, _ = layOutKinds fields
        let image = Array.zeroCreate<byte> size

        for kind, offset in List.zip fields offsets do
            Array.blit seed offset image offset (width kind)

        image

    /// One of `structFields`' types.
    type private StructType =
        {
            Name : string
            Declared : ConcreteTypeHandle
            /// The type's zero, as PawPrint builds it.
            Zero : CliType
            Fields : (string * Kind) list
        }

        member this.Kinds : Kind list = this.Fields |> List.map snd

    let private structTypes : StructType list =
        structFields
        |> List.map (fun (name, fields) ->
            let declared = handleOf (systemType name)

            let zero, _, _ =
                CliType.zeroOf IAssemblyLoad.alreadyLoadedOnly concreteTypes loadedAssemblies bct declared

            {
                Name = name
                Declared = declared
                Zero = zero
                Fields = fields
            }
        )

    [<RequireQualifiedAccess>]
    type private RootKind =
        /// A boxed struct: the box is all the storage there is.
        | Boxed
        /// An argument slot holding the struct, which is likewise all the storage there is.
        | Argument
        /// Element 1 of a three-element array of the struct.
        | ArrayElement

    /// How the store reaches the interpreter.
    [<RequireQualifiedAccess>]
    type private Writer =
        /// `stobj`, `Unsafe.Write` and `initobj`.
        | Stobj
        /// `stind.*`.
        | Stind
        /// `Unsafe.WriteUnaligned`.
        | WriteUnaligned

    /// The type of the value stored.
    [<RequireQualifiedAccess>]
    type private Stored =
        | Primitive of Kind
        | NativeInt
        /// A value of the case's nested struct type.
        | Inner
        /// A value of a struct type other than the nested struct's.
        | Foreign

    type private Case =
        {
            Inner : StructType
            Foreign : StructType
            Outer : Member list
            RootKind : RootKind
            /// One seed per struct the storage holds: one, or three for an array. A struct's
            /// primitives take the seed's bytes at their own offsets.
            Seeds : byte[] list
            /// The field of the struct the byref names.
            Field : int
            /// The field of that field it goes on to name, when that field is the nested struct
            /// and the byref does not stop there.
            InnerField : int option
            Writer : Writer
            Stored : Stored
            /// The bytes of the value stored, for a primitive; the seed of its fields, for a struct.
            StoredSeed : byte[]
        }

    let private innerExtent (case : Case) : int * int =
        let _, size, alignment = layOutKinds case.Inner.Kinds
        size, alignment

    let private outerLayout (case : Case) : int list * int =
        let offsets, size, _ =
            case.Outer
            |> List.map (fun m ->
                match m with
                | Member.Leaf kind -> width kind, width kind
                | Member.Inner -> innerExtent case
            )
            |> layOut

        offsets, size

    let private outerSize (case : Case) : int = snd (outerLayout case)

    /// The byte image of one struct of the storage.
    let private outerImage (case : Case) (seed : byte[]) : byte[] =
        let offsets, size = outerLayout case
        let image = Array.zeroCreate<byte> size

        for m, offset in List.zip case.Outer offsets do
            match m with
            | Member.Leaf kind -> Array.blit seed offset image offset (width kind)
            | Member.Inner ->
                let inner = imageOfKinds case.Inner.Kinds seed.[offset..]
                Array.blit inner 0 image offset inner.Length

        image

    /// The byte image of the whole storage.
    let private containerImage (case : Case) : byte[] =
        case.Seeds |> List.map (outerImage case) |> Array.concat

    /// The index, among the storage's structs, of the one the byref points into.
    let private rootIndex (case : Case) : int =
        match case.RootKind with
        | RootKind.Boxed
        | RootKind.Argument -> 0
        | RootKind.ArrayElement -> 1

    /// Where the store lands, in bytes from the start of the storage.
    let private storeAddress (case : Case) : int =
        let offsets, size = outerLayout case

        let within =
            match case.InnerField with
            | None -> 0
            | Some innerField ->
                let innerOffsets, _, _ = layOutKinds case.Inner.Kinds
                innerOffsets.[innerField]

        rootIndex case * size + offsets.[case.Field] + within

    /// The extent of the field the byref names, and the type it is declared with.
    let private namedField (case : Case) : int * Stored =
        match case.Outer.[case.Field], case.InnerField with
        | Member.Leaf kind, _ -> width kind, Stored.Primitive kind
        | Member.Inner, None -> fst (innerExtent case), Stored.Inner
        | Member.Inner, Some innerField ->
            let kind = case.Inner.Kinds.[innerField]
            width kind, Stored.Primitive kind

    /// The bytes the store writes.
    let private storedBytes (case : Case) : byte[] =
        match case.Stored with
        | Stored.Primitive kind -> case.StoredSeed.[.. width kind - 1]
        | Stored.NativeInt -> case.StoredSeed.[..7]
        | Stored.Inner -> imageOfKinds case.Inner.Kinds case.StoredSeed
        | Stored.Foreign -> imageOfKinds case.Foreign.Kinds case.StoredSeed

    /// Whether the store stays inside the storage, which is whether it is served.
    let private staysInside (case : Case) : bool =
        storeAddress case + (storedBytes case).Length <= (containerImage case).Length

    /// Longer than the largest struct a case can have: five fields of at most 16 bytes each.
    let private seedLength : int = 192

    let private seedGen : Gen<byte[]> =
        Gen.arrayOfLength seedLength (Gen.choose (0, 255) |> Gen.map byte<int>)

    let private caseGen : Gen<Case> =
        gen {
            let! inner = Gen.elements structTypes
            let! foreign = Gen.elements (structTypes |> List.filter (fun ty -> ty.Name <> inner.Name))
            let! count = Gen.choose (1, 5)

            let! outer =
                Gen.listOfLength
                    count
                    (Gen.frequency [ 4, Gen.elements kinds |> Gen.map Member.Leaf ; 1, Gen.constant Member.Inner ])

            let! rootKind = Gen.elements [ RootKind.Boxed ; RootKind.Argument ; RootKind.ArrayElement ]

            let! seeds =
                match rootKind with
                | RootKind.Boxed
                | RootKind.Argument -> Gen.listOfLength 1 seedGen
                | RootKind.ArrayElement -> Gen.listOfLength 3 seedGen

            let! field = Gen.choose (0, count - 1)

            let! innerField =
                match outer.[field] with
                | Member.Leaf _ -> Gen.constant None
                | Member.Inner ->
                    Gen.oneof [ Gen.constant None ; Gen.choose (0, inner.Fields.Length - 1) |> Gen.map Some ]

            let! writer = Gen.elements [ Writer.Stobj ; Writer.Stind ; Writer.WriteUnaligned ]

            let! stored =
                match writer with
                | Writer.Stind ->
                    // What the `stind.*` opcodes store: `i1`, `i2`, `i4`, `i8`, `i`, `r4` and `r8`.
                    Gen.elements
                        [
                            Stored.Primitive Kind.SByte
                            Stored.Primitive Kind.Int16
                            Stored.Primitive Kind.Int32
                            Stored.Primitive Kind.Int64
                            Stored.NativeInt
                            Stored.Primitive Kind.Single
                            Stored.Primitive Kind.Double
                        ]
                | Writer.Stobj
                | Writer.WriteUnaligned ->
                    Gen.frequency
                        [
                            6, Gen.elements kinds |> Gen.map Stored.Primitive
                            1, Gen.constant Stored.NativeInt
                            2, Gen.constant Stored.Inner
                            2, Gen.constant Stored.Foreign
                        ]

            let! storedSeed = seedGen

            return
                {
                    Inner = inner
                    Foreign = foreign
                    Outer = outer
                    RootKind = rootKind
                    Seeds = seeds
                    Field = field
                    InnerField = innerField
                    Writer = writer
                    Stored = stored
                    StoredSeed = storedSeed
                }
        }

    let private outerFieldName (index : int) : string = $"F%d{index}"

    /// A value of `ty`, its fields taking `seed`'s bytes at their own offsets.
    let private structOf (ty : StructType) (seed : byte[]) : CliType =
        CliType.ofBytesLike ty.Zero (imageOfKinds ty.Kinds seed)

    let private outerValue (case : Case) (seed : byte[]) : CliValueType =
        let offsets, _ = outerLayout case

        List.zip case.Outer offsets
        |> List.mapi (fun index (m, offset) ->
            match m with
            | Member.Leaf kind -> field (outerFieldName index) (kindHandle kind) (cellOf kind seed.[offset..])
            | Member.Inner ->
                structOf case.Inner seed.[offset..]
                |> field (outerFieldName index) case.Inner.Declared
        )
        |> synthesise outerDeclared

    let private storedValue (case : Case) : CliType =
        match case.Stored with
        | Stored.Primitive kind -> cellOf kind case.StoredSeed
        | Stored.NativeInt ->
            CliType.Numeric (
                CliNumericType.NativeInt (NativeIntSource.Verbatim (GuestBytes.ToInt64 (case.StoredSeed, 0)))
            )
        | Stored.Inner -> structOf case.Inner case.StoredSeed
        | Stored.Foreign -> structOf case.Foreign case.StoredSeed

    let private methodFrame (arguments : ImmutableArray<CliType>) (state : IlMachineState) : IlMachineState * ThreadId =
        let _, loggerFactory = LoggerFactory.makeTest ()

        let objectToString =
            bct.Object.Methods
            |> List.find (fun method -> method.Name = "ToString" && (MethodInfo.arity method = 0))

        let state, signature =
            IlMachineState.concretizeMethodSignature
                loggerFactory
                bct
                state
                corelib.DefinitionFullName
                ImmutableArray.Empty
                ImmutableArray.Empty
                objectToString.Signature

        let method =
            objectToString
            |> MethodInfo.mapTypeGenerics (fun _ -> failwith "System.Object::ToString is not type-generic")
            |> MethodInfo.mapMethodGenerics (fun _ _ -> failwith "System.Object::ToString is not method-generic")
            |> MethodInfo.setMethodVars (MethodBody.Il (MethodInstructions.onlyRet ())) signature

        let methodState =
            match
                MethodState.Empty
                    state.TypeSystem.ConcreteTypes
                    bct
                    state.TypeSystem._LoadedAssemblies
                    corelib
                    method
                    ImmutableArray.Empty
                    ImmutableArray.Empty
                    arguments
                    None
            with
            | Ok methodState -> methodState
            | Error missing -> failwith $"Unexpected missing assembly references creating a frame: %O{missing}"

        let thread = ThreadId.ThreadId 0

        { state with
            ThreadState = Map.empty |> Map.add thread (ThreadState.New methodState)
        },
        thread

    /// The state holding the storage, and the root of each struct in it, in address order.
    let private allocate (case : Case) : IlMachineState * ByrefRoot list =
        let _, loggerFactory = LoggerFactory.makeTest ()

        let state =
            let initialState =
                IlMachineState.initial loggerFactory ImmutableArray.Empty HostImage.nativeRuntime corelib

            { initialState with
                TypeSystem =
                    { initialState.TypeSystem with
                        ConcreteTypes = concreteTypes
                    }
            }

        let values = case.Seeds |> List.map (outerValue case)

        match case.RootKind with
        | RootKind.Boxed ->
            let addr, state =
                IlMachineState.allocateManagedObject outerDeclared (List.exactlyOne values) state

            state, [ ByrefRoot.HeapValue addr ]
        | RootKind.Argument ->
            let state, thread =
                methodFrame (ImmutableArray.Create (CliType.ValueType (List.exactlyOne values))) state

            let frame = state.ThreadState.[thread].ActiveMethodState
            state, [ ByrefRoot.Argument (thread, frame, 0us) ]
        | RootKind.ArrayElement ->
            let values = values |> List.map CliType.ValueType

            let arr, state =
                IlMachineState.allocateArray
                    (ConcreteTypeHandle.OneDimArrayZero outerDeclared)
                    (fun () -> List.head values)
                    values.Length
                    state

            let state =
                (state, List.indexed values)
                ||> List.fold (fun state (index, value) -> IlMachineState.setArrayValue arr value index state)

            state, List.init values.Length (fun index -> ByrefRoot.ArrayElement (arr, index))

    /// The byref the store goes through: `Field` steps from the root, and nothing else.
    let private destination (case : Case) (roots : ByrefRoot list) : AddressedByref =
        {
            Root = roots.[rootIndex case]
            Projections =
                [
                    ByrefProjection.Field (FieldId.named (outerFieldName case.Field))
                    match case.InnerField with
                    | None -> ()
                    | Some innerField -> ByrefProjection.Field (FieldId.named (fst case.Inner.Fields.[innerField]))
                ]
        }

    let private write (case : Case) (state : IlMachineState) (dest : AddressedByref) : IlMachineState =
        let value = storedValue case

        match case.Writer with
        | Writer.Stobj -> IlMachineState.writeManagedByrefWithBase bct state dest value
        | Writer.Stind -> IlMachineState.writeIndirectPrimitiveStore bct state dest value
        | Writer.WriteUnaligned -> IlMachineState.writeManagedByrefBytesOrTypedCell bct state dest value

    /// Fails unless `value` is a `ty`, each field a cell of the type it was declared with, holding
    /// `image`'s bytes at its own offset.
    let private assertStructIs (what : string) (ty : StructType) (image : byte[]) (value : CliType) : unit =
        match value with
        | CliType.ValueType vt when vt.Declared = ty.Declared ->
            let offsets, _, _ = layOutKinds ty.Kinds

            for (name, kind), offset in List.zip ty.Fields offsets do
                let cell = CliType.getFieldById (FieldId.named name) value

                match bytesOfKind kind cell with
                | Some bytes -> bytes |> shouldEqual image.[offset .. offset + width kind - 1]
                | None -> failwith $"%s{what}.%s{name}, declared %O{kind}, now holds %O{cell}"
        | other -> failwith $"%s{what}, a %s{ty.Name}, now holds %O{other}"

    /// Fails unless the storage's bytes are `expected`, read both as each struct's whole image and
    /// field by field, and every field is still a cell of the type it was declared with.
    let private assertStorageIs
        (case : Case)
        (roots : ByrefRoot list)
        (state : IlMachineState)
        (expected : byte[])
        : unit
        =
        let offsets, size = outerLayout case

        for index, root in List.indexed roots do
            let image = expected.[index * size .. (index + 1) * size - 1]

            let value =
                IlMachineState.readManagedByref
                    bct
                    state
                    {
                        Root = root
                        Projections = []
                    }

            CliType.ToBytes value |> shouldEqual image

            match value with
            | CliType.ValueType vt when vt.Declared = outerDeclared -> ()
            | other -> failwith $"struct %d{index}, declared %O{outerDeclared}, now holds %O{other}"

            for fieldIndex, (m, offset) in List.indexed (List.zip case.Outer offsets) do
                let name = outerFieldName fieldIndex
                let cell = CliType.getFieldById (FieldId.named name) value

                match m with
                | Member.Leaf kind ->
                    match bytesOfKind kind cell with
                    | Some bytes -> bytes |> shouldEqual image.[offset .. offset + width kind - 1]
                    | None -> failwith $"struct %d{index}'s %s{name}, declared %O{kind}, now holds %O{cell}"
                | Member.Inner -> assertStructIs $"struct %d{index}'s %s{name}" case.Inner image.[offset..] cell

    let private checkStore (case : Case) : unit =
        let state, roots = allocate case
        let before = containerImage case

        // The layout stated here is the one the storage really has.
        assertStorageIs case roots state before

        let dest = destination case roots

        if staysInside case then
            let stored = storedBytes case
            let expected = Array.copy before
            Array.blit stored 0 expected (storeAddress case) stored.Length

            assertStorageIs case roots (write case state dest) expected
        else
            let ex = Assert.Throws<Exception> (fun () -> write case state dest |> ignore)

            if ex.Message.Contains "interpreter bug" then
                failwith $"a store past the end of its storage was refused as an interpreter bug: %s{ex.Message}"

    /// How a pointer is held in the field before the store.
    [<RequireQualifiedAccess>]
    type private PointerShape =
        /// The native int alone, as `stind.i` stores it.
        | Bare
        /// `System.IntPtr` around the native int, as `stobj` of an `nint` stores it.
        | Wrapped

    /// A pointer to `target` as a native int, which has no byte image.
    let private pointerTo (shape : PointerShape) (target : AddressedByref) : CliType =
        let bare =
            CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.ManagedPointer target))

        match shape with
        | PointerShape.Bare -> bare
        | PointerShape.Wrapped ->
            [ field "_value" intPtrHandle bare ]
            |> synthesise intPtrHandle
            |> CliType.ValueType

    /// A case whose store is exactly as wide as a pointer and as the field its byref names.
    let private pointerWideCaseGen : Gen<Case> =
        caseGen
        |> Gen.filter (fun case -> fst (namedField case) = 8 && (storedBytes case).Length = 8)

    /// The store of `case`, made after a pointer has been stored in the field it names.
    let private checkStoreOverAPointer (shape : PointerShape) (case : Case) : unit =
        let state, roots = allocate case
        let dest = destination case roots

        let pointer =
            pointerTo
                shape
                {
                    Root = roots.[rootIndex case]
                    Projections = []
                }

        let state = IlMachineState.writeManagedByrefWithBase bct state dest pointer

        let stored = storedBytes case
        let expected = containerImage case
        Array.blit stored 0 expected (storeAddress case) stored.Length

        assertStorageIs case roots (write case state dest) expected

    /// How the width and type of the value stored stand to those of the field the byref names.
    [<RequireQualifiedAccess>]
    type private Relation =
        | SameType
        | SameWidthAnotherType
        | Narrower
        | WiderInsideTheStruct
        | WiderIntoTheNextElement
        | PastTheEndOfTheStorage

    let private relation (case : Case) : Relation =
        let fieldWidth, fieldType = namedField case
        let storedWidth = (storedBytes case).Length
        let endsAt = storeAddress case + storedWidth

        if not (staysInside case) then
            Relation.PastTheEndOfTheStorage
        elif storedWidth < fieldWidth then
            Relation.Narrower
        elif storedWidth = fieldWidth && case.Stored = fieldType then
            Relation.SameType
        elif storedWidth = fieldWidth then
            Relation.SameWidthAnotherType
        elif endsAt <= (rootIndex case + 1) * outerSize case then
            Relation.WiderInsideTheStruct
        else
            Relation.WiderIntoTheNextElement

    [<Test>]
    let ``a store through a byref to a field writes the value's bytes there and leaves every field its type``
        ()
        : unit
        =
        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 2000)
                (Arb.fromGen caseGen)
                (fun (cover : Relation * Writer -> unit) (case : Case) ->
                    cover (relation case, case.Writer)
                    checkStore case
                )

        // Counted over a fixed sample, so a run cannot fall short by chance. The sample reaches the
        // rarest pairing 23 times; the floor catches only a generator that has lost one.
        for relation in
            [
                Relation.SameType
                Relation.SameWidthAnotherType
                Relation.Narrower
                Relation.WiderInsideTheStruct
                Relation.WiderIntoTheNextElement
                Relation.PastTheEndOfTheStorage
            ] do
            for writer in [ Writer.Stobj ; Writer.Stind ; Writer.WriteUnaligned ] do
                let count = coverage.Count (relation, writer)

                if count < 10 then
                    failwith $"only %d{count} of 2000 cases are %O{relation} through %O{writer}"

    [<Test>]
    let ``a store of a field's own width over a pointer the field held leaves the field its type`` () : unit =
        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 1000)
                (Arb.fromGen (Gen.zip (Gen.elements [ PointerShape.Bare ; PointerShape.Wrapped ]) pointerWideCaseGen))
                (fun (cover : PointerShape * Writer * bool -> unit) (shape : PointerShape, case : Case) ->
                    cover (shape, case.Writer, case.Stored = snd (namedField case))
                    checkStoreOverAPointer shape case
                )

        // Counted over a fixed sample; the floor catches only a generator that has lost a pairing.
        for shape in [ PointerShape.Bare ; PointerShape.Wrapped ] do
            for writer in [ Writer.Stobj ; Writer.Stind ; Writer.WriteUnaligned ] do
                for sameType in [ true ; false ] do
                    let count = coverage.Count (shape, writer, sameType)

                    if count < 10 then
                        failwith
                            $"only %d{count} of 1000 cases store through %O{writer} over a %O{shape} pointer, same type %b{sameType}"

    /// What a store refused for the storage it would write over says. An exception that says none of
    /// these is a failure of the interpreter and not a refusal.
    let private refusalDiagnostics : string list =
        [
            "refusing byte view"
            "cannot preserve destination's existing"
            "would write its bytes over a field declared"
            "which holds a cell of another type than it declares"
        ]

    /// The state `store` leaves, or `None` when it refuses the store. Any other exception escapes.
    let private servedOrRefused (store : unit -> IlMachineState) : IlMachineState option =
        try
            Some (store ())
        with ex when refusalDiagnostics |> List.exists ex.Message.Contains ->
            None

    /// What became of a store that real .NET performs.
    [<RequireQualifiedAccess>]
    type private Outcome =
        | Served
        | Refused

    /// The store of `case`, made after a pointer has been stored in the field it names. A pointer
    /// has no bytes, so PawPrint may refuse the store; if it serves it, the storage is what real
    /// .NET leaves, every field of its declared type.
    let private checkStoreOverAPointerIsExactOrRefused (shape : PointerShape) (case : Case) : Outcome =
        let state, roots = allocate case
        let dest = destination case roots

        let pointer =
            pointerTo
                shape
                {
                    Root = roots.[rootIndex case]
                    Projections = []
                }

        let state = IlMachineState.writeManagedByrefWithBase bct state dest pointer

        let stored = storedBytes case
        let expected = containerImage case
        Array.blit stored 0 expected (storeAddress case) stored.Length

        let written = servedOrRefused (fun () -> write case state dest)

        match written with
        | None -> Outcome.Refused
        | Some state ->
            assertStorageIs case roots state expected
            Outcome.Served

    /// A store wider or narrower than the field its byref names, over a pointer the field held.
    /// Half the cases store zero bytes, the one run of bytes that storage with no byte image can
    /// be cleared by.
    [<Test>]
    let ``a store of another width over a pointer the field held is exact or refused`` () : unit =
        let caseGen : Gen<PointerShape * bool * Case> =
            gen {
                let! shape = Gen.elements [ PointerShape.Bare ; PointerShape.Wrapped ]
                let! zero = Gen.elements [ true ; false ]

                let! case =
                    caseGen
                    |> Gen.filter (fun case ->
                        fst (namedField case) = 8 && (storedBytes case).Length <> 8 && staysInside case
                    )

                let case =
                    if zero then
                        { case with
                            StoredSeed = Array.zeroCreate case.StoredSeed.Length
                        }
                    else
                        case

                return shape, zero, case
            }

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 2000)
                (Arb.fromGen caseGen)
                (fun (cover : RootKind * bool * bool -> unit) (shape : PointerShape, zero : bool, case : Case) ->
                    checkStoreOverAPointerIsExactOrRefused shape case |> ignore<Outcome>
                    cover (case.RootKind, zero, (storedBytes case).Length > 8)
                )

        // Counted over a fixed sample; the floor catches only a generator that has lost a pairing.
        for rootKind in [ RootKind.Boxed ; RootKind.Argument ; RootKind.ArrayElement ] do
            for zero in [ true ; false ] do
                for wider in [ true ; false ] do
                    let count = coverage.Count (rootKind, zero, wider)

                    if count < 10 then
                        failwith
                            $"only %d{count} of 2000 cases store in %O{rootKind}, zero bytes %b{zero}, wider than the field %b{wider}"

    /// `stobj` of a struct wider than an array element, through a bare byref to the element, after
    /// a pointer has been stored in a field of it. The store runs on into the next element, and
    /// the array serves it. Half the cases store zero bytes.
    [<Test>]
    let ``a store wider than an array element over a pointer a field of it held is exact or refused`` () : unit =
        let caseGen : Gen<PointerShape * bool * Case> =
            gen {
                let! shape = Gen.elements [ PointerShape.Bare ; PointerShape.Wrapped ]
                let! zero = Gen.elements [ true ; false ]
                let! stored = Gen.elements [ Stored.Inner ; Stored.Foreign ]

                let! case =
                    caseGen
                    |> Gen.map (fun case ->
                        { case with
                            RootKind = RootKind.ArrayElement
                            Seeds = List.replicate 3 case.Seeds.Head
                            InnerField = None
                            Writer = Writer.Stobj
                            Stored = stored
                            StoredSeed =
                                if zero then
                                    Array.zeroCreate case.StoredSeed.Length
                                else
                                    case.StoredSeed
                        }
                    )
                    |> Gen.filter (fun case ->
                        let _, size = outerLayout case
                        let width = (storedBytes case).Length
                        fst (namedField case) = 8 && width > size && width <= 2 * size
                    )

                return shape, zero, case
            }

        let check (shape : PointerShape) (case : Case) : Outcome =
            let state, roots = allocate case
            let _, size = outerLayout case

            let element : AddressedByref =
                {
                    Root = roots.[rootIndex case]
                    Projections = []
                }

            let state =
                IlMachineState.writeManagedByrefWithBase bct state (destination case roots) (pointerTo shape element)

            let stored = storedBytes case
            let expected = containerImage case
            Array.blit stored 0 expected (rootIndex case * size) stored.Length

            let written = servedOrRefused (fun () -> write case state element)

            match written with
            | None -> Outcome.Refused
            | Some state ->
                assertStorageIs case roots state expected
                Outcome.Served

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 1000)
                (Arb.fromGen caseGen)
                (fun (cover : PointerShape * bool -> unit) (shape : PointerShape, zero : bool, case : Case) ->
                    check shape case |> ignore<Outcome>
                    cover (shape, zero)
                )

        // Counted over a fixed sample; the floor catches only a generator that has lost a pairing.
        for shape in [ PointerShape.Bare ; PointerShape.Wrapped ] do
            for zero in [ true ; false ] do
                let count = coverage.Count (shape, zero)

                if count < 10 then
                    failwith $"only %d{count} of 1000 cases store over a %O{shape} pointer, zero bytes %b{zero}"

    /// A local, an argument or a static does not say what it declares: it holds the cell of the last
    /// store as wide as it. So a store of bytes over a pointer held there cannot be given the
    /// slot's type, and is refused rather than left in the pointer's shape.
    [<TestCase(false)>]
    [<TestCase(true)>]
    let ``a store of bytes through a bare byref to a slot holding a wrapped pointer is refused``
        (throughTheStindWriter : bool)
        : unit
        =
        let _, loggerFactory = LoggerFactory.makeTest ()

        let state =
            let initialState =
                IlMachineState.initial loggerFactory ImmutableArray.Empty HostImage.nativeRuntime corelib

            { initialState with
                TypeSystem =
                    { initialState.TypeSystem with
                        ConcreteTypes = concreteTypes
                    }
            }

        let state, thread =
            methodFrame (ImmutableArray.Create (cellOf Kind.IntPtr (Array.zeroCreate 8))) state

        let slot : AddressedByref =
            {
                Root = ByrefRoot.Argument (thread, state.ThreadState.[thread].ActiveMethodState, 0us)
                Projections = []
            }

        let state =
            IlMachineState.writeManagedByrefWithBase bct state slot (pointerTo PointerShape.Wrapped slot)

        let stored =
            CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 5L))

        let ex =
            Assert.Throws<Exception> (fun () ->
                if throughTheStindWriter then
                    IlMachineState.writeIndirectPrimitiveStore bct state slot stored |> ignore
                else
                    IlMachineState.writeManagedByrefBytesOrTypedCell bct state slot stored |> ignore
            )

        ex.Message |> shouldContainText "refusing byte view"

    /// A struct of one field, declared `fieldType` and holding `contents`, in an argument slot, with
    /// a byref to the field.
    let private oneFieldInAnArgument
        (fieldType : ConcreteTypeHandle)
        (contents : IlMachineState -> CliType * IlMachineState)
        : IlMachineState * AddressedByref
        =
        let _, loggerFactory = LoggerFactory.makeTest ()

        let state =
            let initialState =
                IlMachineState.initial loggerFactory ImmutableArray.Empty HostImage.nativeRuntime corelib

            { initialState with
                TypeSystem =
                    { initialState.TypeSystem with
                        ConcreteTypes = concreteTypes
                    }
            }

        let contents, state = contents state

        let value =
            [ field "F" fieldType contents ]
            |> synthesise outerDeclared
            |> CliType.ValueType

        let state, thread = methodFrame (ImmutableArray.Create value) state

        state,
        {
            Root = ByrefRoot.Argument (thread, state.ThreadState.[thread].ActiveMethodState, 0us)
            Projections = [ ByrefProjection.Field (FieldId.named "F") ]
        }

    let private storeThrough
        (writer : Writer)
        (state : IlMachineState)
        (dest : AddressedByref)
        (value : CliType)
        : IlMachineState
        =
        match writer with
        | Writer.Stobj -> IlMachineState.writeManagedByrefWithBase bct state dest value
        | Writer.Stind -> IlMachineState.writeIndirectPrimitiveStore bct state dest value
        | Writer.WriteUnaligned -> IlMachineState.writeManagedByrefBytesOrTypedCell bct state dest value

    let private nullPointer : CliType =
        CliType.RuntimePointer (CliRuntimePointer.Managed ManagedPointerSource.Null)

    let private pointerType : ConcreteTypeHandle =
        ConcreteTypeHandle.Pointer (kindHandle Kind.Int32)

    /// A field declared a pointer or an object reference has no byte image, so the bytes of a
    /// value of another type cannot be stored in it and leave it what it is declared. Each such
    /// store is refused, whichever writer it comes through.
    [<Test>]
    let ``a store of bytes over a field declared a pointer or an object reference is refused`` () : unit =
        let fields : (string * ConcreteTypeHandle * (IlMachineState -> CliType * IlMachineState)) list =
            [
                "a pointer", pointerType, (fun state -> nullPointer, state)
                "a null object reference", handleOf bct.Object, (fun state -> CliType.ObjectRef None, state)
                "an object reference",
                handleOf bct.Object,
                (fun state ->
                    let boxed =
                        [ field "F" (kindHandle Kind.Int32) (cellOf Kind.Int32 (Array.zeroCreate 4)) ]

                    let addr, state =
                        IlMachineState.allocateManagedObject outerDeclared (synthesise outerDeclared boxed) state

                    CliType.ObjectRef (Some addr), state
                )
            ]

        let served =
            [
                for what, fieldType, contents in fields do
                    for kind in [ Kind.Int64 ; Kind.Double ] do
                        for writer in [ Writer.Stobj ; Writer.Stind ; Writer.WriteUnaligned ] do
                            let state, dest = oneFieldInAnArgument fieldType contents
                            let stored = cellOf kind (GuestBytes.GetBytes 0x7ff8000000000000L)

                            match servedOrRefused (fun () -> storeThrough writer state dest stored) with
                            | None -> ()
                            | Some state ->
                                let now = IlMachineState.readManagedByref bct state dest
                                yield $"%O{kind} through %O{writer} over %s{what} left %O{now}"
            ]

        served |> shouldEqual []

    /// A native int is what `stind.i` stores in a pointer field, and the field holds it, whether
    /// it is a pointer, which has no byte image, or a number, which has one.
    [<Test>]
    let ``a native int stored over a field declared a pointer is held there`` () : unit =
        for shape in [ PointerShape.Bare ; PointerShape.Wrapped ] do
            for writer in [ Writer.Stobj ; Writer.Stind ; Writer.WriteUnaligned ] do
                // The byte writer is given bytes, and a pointer has none.
                let sources =
                    match writer with
                    | Writer.WriteUnaligned -> [ false ]
                    | Writer.Stobj
                    | Writer.Stind -> [ true ; false ]

                for isAPointer in sources do
                    let state, dest = oneFieldInAnArgument pointerType (fun state -> nullPointer, state)

                    let source : NativeIntSource =
                        if isAPointer then
                            NativeIntSource.ManagedPointer
                                {
                                    Root = dest.Root
                                    Projections = []
                                }
                        else
                            NativeIntSource.Verbatim 5L

                    let bare = CliType.Numeric (CliNumericType.NativeInt source)

                    let stored =
                        match shape with
                        | PointerShape.Bare -> bare
                        | PointerShape.Wrapped ->
                            [ field "_value" intPtrHandle bare ]
                            |> synthesise intPtrHandle
                            |> CliType.ValueType

                    let state = storeThrough writer state dest stored

                    match
                        IlMachineState.readManagedByref bct state dest
                        |> CliType.unwrapPrimitiveLikeDeep
                    with
                    | CliType.Numeric (CliNumericType.NativeInt held) when held = source -> ()
                    | other -> failwith $"%O{stored} stored through %O{writer} left %O{other}"

    /// Which of three neighbouring cells, each as wide as the others, hold a cell of another type
    /// than they are declared. The wide store of the tests below covers the first two.
    [<RequireQualifiedAccess>]
    type private Retyped =
        | Neither
        | First
        | Second
        | Both
        | Third

    let private isRetyped (retyped : Retyped) (index : int) : bool =
        match retyped, index with
        | Retyped.First, 0
        | Retyped.Second, 1
        | Retyped.Both, 0
        | Retyped.Both, 1
        | Retyped.Third, 2 -> true
        | _, _ -> false

    let private freshState () : IlMachineState =
        let _, loggerFactory = LoggerFactory.makeTest ()

        let initialState =
            IlMachineState.initial loggerFactory ImmutableArray.Empty HostImage.nativeRuntime corelib

        { initialState with
            TypeSystem =
                { initialState.TypeSystem with
                    ConcreteTypes = concreteTypes
                }
        }

    /// Three zero cells declared `fieldKind`, those `retyped` names being cells of `otherKind`.
    let private threeCells (fieldKind : Kind) (otherKind : Kind) (retyped : Retyped) : CliType list =
        List.init
            3
            (fun index ->
                let kind = if isRetyped retyped index then otherKind else fieldKind
                cellOf kind (Array.zeroCreate (width fieldKind))
            )

    /// A struct of three fields X, Y and Z declared `fieldKind`, holding `threeCells`.
    let private threeFields (fieldKind : Kind) (otherKind : Kind) (retyped : Retyped) : CliValueType =
        List.zip [ "X" ; "Y" ; "Z" ] (threeCells fieldKind otherKind retyped)
        |> List.map (fun (name, cell) -> field name (kindHandle fieldKind) cell)
        |> synthesise outerDeclared

    /// Bytes are written into a cell as a value of the cell's type, so a store that reaches a cell
    /// holding another type than it is declared would leave the cell reading back as a value the
    /// bytes are not the bytes of. Each store here is as wide as two of three neighbouring cells
    /// and goes through a byref to the first: it must be refused, or leave both cells of their
    /// declared type holding its bytes, and where neither cell it covers is retyped it must be
    /// served. `allocate` gives the state and a byref to each of the three cells, from the cells'
    /// kind, the kind the retyped ones hold, and which are retyped. The failures are returned.
    let private wideStoresOverRetypedCells
        (writers : Writer list)
        (allocate : Kind -> Kind -> Retyped -> IlMachineState * AddressedByref list)
        : string list
        =
        // The cells' kind, the kind a retyped cell holds, and the kinds of a store as wide as two
        // cells together.
        let shapes : (Kind * Kind * Kind list) list =
            [
                Kind.Single, Kind.Int32, [ Kind.Int64 ; Kind.Double ]
                Kind.Int32, Kind.Single, [ Kind.Int64 ; Kind.Double ]
                Kind.Int16, Kind.UInt16, [ Kind.Int32 ; Kind.Single ]
                Kind.Byte, Kind.SByte, [ Kind.Int16 ; Kind.UInt16 ; Kind.Char ]
            ]

        [
            for fieldKind, otherKind, wideKinds in shapes do
                for retyped in
                    [
                        Retyped.Neither
                        Retyped.First
                        Retyped.Second
                        Retyped.Both
                        Retyped.Third
                    ] do
                    for wideKind in wideKinds do
                        for writer in writers do
                            let state, cells = allocate fieldKind otherKind retyped
                            let cellWidth = width fieldKind
                            let bytes = Array.init (2 * cellWidth) (fun i -> byte<int> (0x11 * (i + 1)))

                            let what =
                                $"%O{wideKind} through %O{writer} over two of three %O{fieldKind} cells, %O{retyped} holding %O{otherKind}"

                            match
                                servedOrRefused (fun () -> storeThrough writer state cells.[0] (cellOf wideKind bytes))
                            with
                            | None ->
                                match retyped with
                                | Retyped.Neither
                                | Retyped.Third -> yield $"%s{what}: refused"
                                | Retyped.First
                                | Retyped.Second
                                | Retyped.Both -> ()
                            | Some state ->
                                for index in [ 0 ; 1 ] do
                                    let now = IlMachineState.readManagedByref bct state cells.[index]
                                    let expected = bytes.[index * cellWidth .. (index + 1) * cellWidth - 1]

                                    if bytesOfKind fieldKind now <> Some expected then
                                        yield $"%s{what}: left cell %d{index} as %O{now}"
        ]

    let private everyWriter : Writer list =
        [ Writer.Stobj ; Writer.Stind ; Writer.WriteUnaligned ]

    /// The cells are an object's fields, and a store of a field's own width through a bare byref
    /// to the field is what retypes one: it replaces what the field holds, type and all
    /// (`TestNarrowByrefAccess`).
    [<Test>]
    let ``a store wider than an object's field over a field holding another type is exact or refused`` () : unit =
        wideStoresOverRetypedCells
            everyWriter
            (fun fieldKind otherKind retyped ->
                let addr, state =
                    IlMachineState.allocateManagedObject
                        outerDeclared
                        (threeFields fieldKind fieldKind Retyped.Neither)
                        (freshState ())

                let cells : AddressedByref list =
                    [ "X" ; "Y" ; "Z" ]
                    |> List.map (fun name ->
                        {
                            Root = ByrefRoot.HeapObjectField (addr, FieldId.named name)
                            Projections = []
                        }
                    )

                let state =
                    (state, List.indexed cells)
                    ||> List.fold (fun state (index, cell) ->
                        if isRetyped retyped index then
                            IlMachineState.writeManagedByrefWithBase
                                bct
                                state
                                cell
                                (cellOf otherKind (Array.zeroCreate (width fieldKind)))
                        else
                            state
                    )

                state, cells
            )
        |> shouldEqual []

    /// Where the struct of the next test is.
    [<RequireQualifiedAccess>]
    type private Holder =
        | Argument
        | ArrayElement
        | Boxed

    /// The cells are the fields of a struct, reached by a `Field` step from the struct's root. The
    /// storage is built holding the retyped cells, whichever store it is that leaves one so.
    [<Test>]
    let ``a store wider than a struct's field over a field holding another type is exact or refused`` () : unit =
        let allocate
            (holder : Holder)
            (fieldKind : Kind)
            (otherKind : Kind)
            (retyped : Retyped)
            : IlMachineState * AddressedByref list
            =
            let value = threeFields fieldKind otherKind retyped

            let state, root =
                match holder with
                | Holder.Argument ->
                    let state, thread =
                        methodFrame (ImmutableArray.Create (CliType.ValueType value)) (freshState ())

                    state, ByrefRoot.Argument (thread, state.ThreadState.[thread].ActiveMethodState, 0us)
                | Holder.ArrayElement ->
                    let arr, state =
                        IlMachineState.allocateArray
                            (ConcreteTypeHandle.OneDimArrayZero outerDeclared)
                            (fun () -> CliType.ValueType (threeFields fieldKind fieldKind Retyped.Neither))
                            2
                            (freshState ())

                    IlMachineState.setArrayValue arr (CliType.ValueType value) 0 state, ByrefRoot.ArrayElement (arr, 0)
                | Holder.Boxed ->
                    let addr, state =
                        IlMachineState.allocateManagedObject outerDeclared value (freshState ())

                    state, ByrefRoot.HeapValue addr

            state,
            [ "X" ; "Y" ; "Z" ]
            |> List.map (fun name ->
                {
                    Root = root
                    Projections = [ ByrefProjection.Field (FieldId.named name) ]
                }
            )

        [
            for holder in [ Holder.Argument ; Holder.ArrayElement ; Holder.Boxed ] do
                for failure in wideStoresOverRetypedCells everyWriter (allocate holder) do
                    yield $"%O{holder}: %s{failure}"
        ]
        |> shouldEqual []

    /// The cells are the elements of an array, reached by a bare byref to the first. Only `stobj`
    /// is held to this. `stind` and `Unsafe.WriteUnaligned` through a byref to an array element
    /// are byte views of the array, which take each element for what it holds.
    [<Test>]
    let ``a store wider than an array's element over an element holding another type is exact or refused`` () : unit =
        wideStoresOverRetypedCells
            [ Writer.Stobj ]
            (fun fieldKind otherKind retyped ->
                let arr, state =
                    IlMachineState.allocateArray
                        (ConcreteTypeHandle.OneDimArrayZero (kindHandle fieldKind))
                        (fun () -> cellOf fieldKind (Array.zeroCreate (width fieldKind)))
                        3
                        (freshState ())

                let state =
                    (state, List.indexed (threeCells fieldKind otherKind retyped))
                    ||> List.fold (fun state (index, cell) -> IlMachineState.setArrayValue arr cell index state)

                state,
                List.init
                    3
                    (fun index ->
                        {
                            Root = ByrefRoot.ArrayElement (arr, index)
                            Projections = []
                        }
                    )
            )
        |> shouldEqual []

    /// The retyped cell is a field of a struct nested in the one the store goes through: an `int`
    /// field followed by a `Guid`, whose first field, an `int`, holds a `float`.
    [<Test>]
    let ``a store wider than a struct's field over a field of a nested struct holding another type is exact or refused``
        ()
        : unit
        =
        let guid = structTypes |> List.find (fun ty -> ty.Name = "Guid")
        let bytes = Array.init 8 (fun i -> byte<int> (0x11 * (i + 1)))

        let failures : string list =
            [
                for retyped in [ false ; true ] do
                    for wideKind in [ Kind.Int64 ; Kind.Double ] do
                        for writer in everyWriter do
                            let nested =
                                if retyped then
                                    CliType.withFieldSet "_a" (cellOf Kind.Single (Array.zeroCreate 4)) guid.Zero
                                else
                                    guid.Zero

                            let value =
                                [
                                    field "X" (kindHandle Kind.Int32) (cellOf Kind.Int32 (Array.zeroCreate 4))
                                    field "G" guid.Declared nested
                                ]
                                |> synthesise outerDeclared
                                |> CliType.ValueType

                            let state, thread = methodFrame (ImmutableArray.Create value) (freshState ())

                            let through (projections : ByrefProjection list) : AddressedByref =
                                {
                                    Root =
                                        ByrefRoot.Argument (thread, state.ThreadState.[thread].ActiveMethodState, 0us)
                                    Projections = projections
                                }

                            let first = through [ ByrefProjection.Field (FieldId.named "X") ]

                            let second =
                                through
                                    [
                                        ByrefProjection.Field (FieldId.named "G")
                                        ByrefProjection.Field (FieldId.named "_a")
                                    ]

                            let what =
                                $"%O{wideKind} through %O{writer} over an int field and the nested one after it, retyped %b{retyped}"

                            match
                                servedOrRefused (fun () -> storeThrough writer state first (cellOf wideKind bytes))
                            with
                            | None ->
                                if not retyped then
                                    yield $"%s{what}: refused"
                            | Some state ->
                                for cell, expected in [ first, bytes.[0..3] ; second, bytes.[4..7] ] do
                                    let now = IlMachineState.readManagedByref bct state cell

                                    if bytesOfKind Kind.Int32 now <> Some expected then
                                        yield $"%s{what}: left %O{cell} as %O{now}"
            ]

        failures |> shouldEqual []

    /// The retyped cell is a field that overlaps the struct the store lands in. Explicit layout puts
    /// a `double` over the first eight bytes of a `Decimal`; the store is through a byref to the
    /// `Decimal`'s first field, an `int`, and is of eight bytes, which lands in the `Decimal`, or
    /// of two, which lands in the `int`. Both hold what they declare. The `double` covers the same
    /// bytes, and holds a `long`.
    [<Test>]
    let ``a store wider than a struct's field over bytes an overlapping field holds as another type is exact or refused``
        ()
        : unit
        =
        let decimalType = structTypes |> List.find (fun ty -> ty.Name = "Decimal")

        let failures : string list =
            [
                for inAnObject in [ false ; true ] do
                    for retyped in [ false ; true ] do
                        for wideKind in [ Kind.Int64 ; Kind.Double ; Kind.Int16 ] do
                            for writer in everyWriter do
                                let overlaid : CliValueType =
                                    [
                                        { field "P" decimalType.Declared decimalType.Zero with
                                            Offset = Some 0u
                                        }
                                        { field
                                              "D"
                                              (kindHandle Kind.Double)
                                              (cellOf (if retyped then Kind.Int64 else Kind.Double) (Array.zeroCreate 8)) with
                                            Offset = Some 0u
                                        }
                                    ]
                                    |> SynthesisedLayoutKind.ofFields
                                        bct
                                        concreteTypes
                                        outerDeclared
                                        (Layout.Custom (size = 16, packingSize = 0))
                                        CharSet.Ansi

                                let state, through =
                                    if inAnObject then
                                        let addr, state =
                                            IlMachineState.allocateManagedObject outerDeclared overlaid (freshState ())

                                        state,
                                        (fun (name : string) (rest : ByrefProjection list) ->
                                            ({
                                                Root = ByrefRoot.HeapObjectField (addr, FieldId.named name)
                                                Projections = rest
                                            }
                                            : AddressedByref)
                                        )
                                    else
                                        let state, thread =
                                            methodFrame
                                                (ImmutableArray.Create (CliType.ValueType overlaid))
                                                (freshState ())

                                        let root =
                                            ByrefRoot.Argument (
                                                thread,
                                                state.ThreadState.[thread].ActiveMethodState,
                                                0us
                                            )

                                        state,
                                        (fun (name : string) (rest : ByrefProjection list) ->
                                            ({
                                                Root = root
                                                Projections = ByrefProjection.Field (FieldId.named name) :: rest
                                            }
                                            : AddressedByref)
                                        )

                                let bytes = Array.init (width wideKind) (fun i -> byte<int> (0x11 * (i + 1)))
                                // The first eight bytes of the storage, all zero before the store.
                                let image = Array.append bytes (Array.zeroCreate (8 - bytes.Length))
                                let flags = through "P" [ ByrefProjection.Field (FieldId.named "_flags") ]
                                let hi32 = through "P" [ ByrefProjection.Field (FieldId.named "_hi32") ]

                                let what =
                                    $"%O{wideKind} through %O{writer} at the first field of a Decimal a double overlaps, in an object %b{inAnObject}, the double holding a long %b{retyped}"

                                match
                                    servedOrRefused (fun () -> storeThrough writer state flags (cellOf wideKind bytes))
                                with
                                | None ->
                                    if not retyped then
                                        yield $"%s{what}: refused"
                                | Some state ->
                                    for cell, kind, expected in
                                        [
                                            flags, Kind.Int32, image.[0..3]
                                            hi32, Kind.Int32, image.[4..7]
                                            through "D" [], Kind.Double, image
                                        ] do
                                        let now = IlMachineState.readManagedByref bct state cell

                                        if bytesOfKind kind now <> Some expected then
                                            yield $"%s{what}: left %O{cell} as %O{now}"
            ]

        failures |> shouldEqual []

    /// A pointer field that holds a native int holds what it declares: it is what `stind.i` leaves
    /// there. A store wider than the field before it, which reaches the pointer field, writes its
    /// bytes into both.
    [<Test>]
    let ``a store wider than a struct's field over a pointer field holding a native int is served`` () : unit =
        let decimalType = structTypes |> List.find (fun ty -> ty.Name = "Decimal")
        let seed = Array.init 16 (fun i -> byte<int> (0x11 + i))

        for writer in [ Writer.Stobj ; Writer.WriteUnaligned ] do
            let value =
                [
                    field "X" (kindHandle Kind.Int64) (cellOf Kind.Int64 (Array.zeroCreate 8))
                    field "P" pointerType (CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 5L)))
                ]
                |> synthesise outerDeclared
                |> CliType.ValueType

            let state, thread = methodFrame (ImmutableArray.Create value) (freshState ())

            let fieldOf (name : string) : AddressedByref =
                {
                    Root = ByrefRoot.Argument (thread, state.ThreadState.[thread].ActiveMethodState, 0us)
                    Projections = [ ByrefProjection.Field (FieldId.named name) ]
                }

            let state = storeThrough writer state (fieldOf "X") (structOf decimalType seed)

            IlMachineState.readManagedByref bct state (fieldOf "X")
            |> bytesOfKind Kind.Int64
            |> shouldEqual (Some seed.[0..7])

            match IlMachineState.readManagedByref bct state (fieldOf "P") with
            | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim held)) ->
                GuestBytes.GetBytes held |> shouldEqual seed.[8..15]
            | other -> failwith $"a Decimal stored through %O{writer} left the pointer field holding %O{other}"

    /// Where the storage of the next test is.
    [<RequireQualifiedAccess>]
    type private Placed =
        /// The struct is an argument.
        | InAnArgument
        /// The struct is the second field of an object, after an `int`.
        | InAnObject
        /// Two of the struct are the elements of an array.
        | InAnArray

    /// The cells of `{ X : int ; G : Guid ; Y : int }` in layout order, each by the fields that
    /// lead to it and its kind. They leave no gap: the struct is 24 bytes.
    let private placedStructCells : (string list * Kind) list =
        let guid = structTypes |> List.find (fun ty -> ty.Name = "Guid")

        [
            yield [ "X" ], Kind.Int32
            for name, kind in guid.Fields do
                yield [ "G" ; name ], kind
            yield [ "Y" ], Kind.Int32
        ]

    /// A kind as wide as `kind` that is another type.
    let private anotherKindOfTheSameWidth (kind : Kind) : Kind =
        match kind with
        | Kind.Int32 -> Kind.Single
        | Kind.Int16 -> Kind.UInt16
        | Kind.Byte -> Kind.SByte
        | other -> failwith $"no kind chosen to retype a %O{other} cell as"

    /// The struct of `placedStructCells`, zero, the cell at `retyped` holding another type than it
    /// is declared.
    let private placedStruct (retyped : int option) : CliValueType =
        let guid = structTypes |> List.find (fun ty -> ty.Name = "Guid")

        let cell (index : int) : CliType option =
            if retyped = Some index then
                let kind = snd placedStructCells.[index]
                Some (cellOf (anotherKindOfTheSameWidth kind) (Array.zeroCreate (width kind)))
            else
                None

        let outerInt (index : int) : CliType =
            cell index |> Option.defaultValue (cellOf Kind.Int32 (Array.zeroCreate 4))

        let nested : CliType =
            (guid.Zero, List.indexed guid.Fields)
            ||> List.fold (fun nested (index, (name, _)) ->
                match cell (index + 1) with
                | Some retyped -> CliType.withFieldSet name retyped nested
                | None -> nested
            )

        [
            field "X" (kindHandle Kind.Int32) (outerInt 0)
            field "G" guid.Declared nested
            field "Y" (kindHandle Kind.Int32) (outerInt (placedStructCells.Length - 1))
        ]
        |> synthesise outerDeclared

    /// The storage `placed` names, zero but for the cell at `retyped`, which holds another type
    /// than it is declared: the state, and a byref to each cell with the cell's kind, in the order
    /// of their addresses. The cells leave no gap.
    let private placedCells (placed : Placed) (retyped : int option) : IlMachineState * (AddressedByref * Kind) list =
        let throughFields (root : ByrefRoot) (leading : ByrefProjection list) : (AddressedByref * Kind) list =
            placedStructCells
            |> List.map (fun (names, kind) ->
                {
                    Root = root
                    Projections =
                        leading
                        @ (names |> List.map (fun name -> ByrefProjection.Field (FieldId.named name)))
                },
                kind
            )

        match placed with
        | Placed.InAnArgument ->
            let state, thread =
                methodFrame (ImmutableArray.Create (CliType.ValueType (placedStruct retyped))) (freshState ())

            state, throughFields (ByrefRoot.Argument (thread, state.ThreadState.[thread].ActiveMethodState, 0us)) []
        | Placed.InAnObject ->
            let pad : CliType =
                cellOf (if retyped = Some 0 then Kind.Single else Kind.Int32) (Array.zeroCreate 4)

            let contents : CliValueType =
                [
                    field "Pad" (kindHandle Kind.Int32) pad
                    field
                        "S"
                        outerDeclared
                        (CliType.ValueType (placedStruct (retyped |> Option.map (fun index -> index - 1))))
                ]
                |> synthesise outerDeclared

            let addr, state =
                IlMachineState.allocateManagedObject outerDeclared contents (freshState ())

            let padCell : AddressedByref =
                {
                    Root = ByrefRoot.HeapObjectField (addr, FieldId.named "Pad")
                    Projections = []
                }

            state,
            (padCell, Kind.Int32)
            :: throughFields (ByrefRoot.HeapObjectField (addr, FieldId.named "S")) []
        | Placed.InAnArray ->
            let count = placedStructCells.Length

            let arr, state =
                IlMachineState.allocateArray
                    (ConcreteTypeHandle.OneDimArrayZero outerDeclared)
                    (fun () -> CliType.ValueType (placedStruct None))
                    2
                    (freshState ())

            let state =
                match retyped with
                | None -> state
                | Some index ->
                    IlMachineState.setArrayValue
                        arr
                        (CliType.ValueType (placedStruct (Some (index % count))))
                        (index / count)
                        state

            state,
            [ 0 ; 1 ]
            |> List.collect (fun element -> throughFields (ByrefRoot.ArrayElement (arr, element)) [])

    /// A store wider than the field it is made through is refused for a cell of another type than
    /// declared only where the cell is among the bytes it writes: not for one that ends where the
    /// store begins, or begins where it ends. The cells are an `int`, the eleven fields of a `Guid`
    /// and an `int`, so a store lands in the struct, in the struct nested in it at an offset, or
    /// across both; the struct is an argument, a field of an object after another field, or an
    /// array element whose neighbour the store reaches. Every store that covers whole cells is
    /// made, with no cell retyped and with each cell it covers and each neighbour of those.
    [<Test>]
    let ``a wide store is refused for a cell of another type only among the bytes it writes`` () : unit =
        let failures : string list =
            [
                for placed in [ Placed.InAnArgument ; Placed.InAnObject ; Placed.InAnArray ] do
                    let kinds : Kind list = placedCells placed None |> snd |> List.map snd
                    let offsets : int list = kinds |> List.map width |> List.scan (+) 0

                    for start in 0 .. kinds.Length - 1 do
                        for wideKind in [ Kind.Int16 ; Kind.Single ; Kind.Int64 ] do
                            let storeWidth = width wideKind

                            // The cells the store covers, when it ends where one of them does.
                            let covered : int list option =
                                let after =
                                    [ start .. kinds.Length - 1 ]
                                    |> List.takeWhile (fun index -> offsets.[index] < offsets.[start] + storeWidth)

                                if offsets.[List.last after + 1] = offsets.[start] + storeWidth then
                                    Some after
                                else
                                    None

                            match covered with
                            | Some covered when storeWidth > width kinds.[start] ->
                                let neighbours : int list =
                                    [ start - 1 ; List.last covered + 1 ]
                                    |> List.filter (fun index -> index >= 0 && index < kinds.Length)

                                for retyped in None :: (covered @ neighbours |> List.map Some) do
                                    for writer in everyWriter do
                                        let state, cells = placedCells placed retyped
                                        let bytes = Array.init storeWidth (fun i -> byte<int> (0x11 * (i + 1)))

                                        let what =
                                            $"%O{wideKind} through %O{writer} at cell %d{start} of %O{placed}, cell %O{retyped} retyped"

                                        let isCovered : bool =
                                            match retyped with
                                            | Some index -> List.contains index covered
                                            | None -> false

                                        match
                                            servedOrRefused (fun () ->
                                                storeThrough writer state (fst cells.[start]) (cellOf wideKind bytes)
                                            )
                                        with
                                        | None ->
                                            if not isCovered then
                                                yield $"%s{what}: refused"
                                        | Some state ->
                                            for index in covered do
                                                let now = IlMachineState.readManagedByref bct state (fst cells.[index])
                                                let from = offsets.[index] - offsets.[start]
                                                let expected = bytes.[from .. from + width kinds.[index] - 1]

                                                if bytesOfKind kinds.[index] now <> Some expected then
                                                    yield $"%s{what}: left cell %d{index} as %O{now}"
                            | Some _
                            | None -> ()
            ]

        failures |> shouldEqual []

    /// The same for a store narrower than the field it is made through, which writes into that
    /// field's cell alone: it is refused only when that cell holds another type than declared, and
    /// otherwise leaves the cell of its declared type, the store's bytes in its first bytes. A
    /// store through a bare byref to an object's field is a byte view of the field, which takes
    /// the cell for what it holds: it is served, and leaves the cell of the type it held.
    [<Test>]
    let ``a narrow store is refused for a cell of another type only where it writes`` () : unit =
        let failures : string list =
            [
                for placed in [ Placed.InAnArgument ; Placed.InAnObject ; Placed.InAnArray ] do
                    let kinds : Kind list = placedCells placed None |> snd |> List.map snd

                    for start in 0 .. kinds.Length - 1 do
                        let isBareByref : bool =
                            (placedCells placed None |> snd).[start]
                            |> fst
                            |> fun cell -> cell.Projections.IsEmpty

                        for narrowKind in [ Kind.Byte ; Kind.Int16 ] do
                            let storeWidth = width narrowKind

                            if storeWidth < width kinds.[start] then
                                let neighbours : int list =
                                    [ start - 1 ; start + 1 ]
                                    |> List.filter (fun index -> index >= 0 && index < kinds.Length)

                                for retyped in None :: (start :: neighbours |> List.map Some) do
                                    for writer in everyWriter do
                                        let state, cells = placedCells placed retyped
                                        let bytes = Array.init storeWidth (fun i -> byte<int> (0x11 * (i + 1)))

                                        let what =
                                            $"%O{narrowKind} through %O{writer} at cell %d{start} of %O{placed}, cell %O{retyped} retyped"

                                        match
                                            servedOrRefused (fun () ->
                                                storeThrough writer state (fst cells.[start]) (cellOf narrowKind bytes)
                                            )
                                        with
                                        | None ->
                                            if retyped <> Some start || isBareByref then
                                                yield $"%s{what}: refused"
                                        | Some state ->
                                            let now = IlMachineState.readManagedByref bct state (fst cells.[start])

                                            let expected =
                                                Array.append bytes (Array.zeroCreate (width kinds.[start] - storeWidth))

                                            let leaves : Kind =
                                                if isBareByref && retyped = Some start then
                                                    anotherKindOfTheSameWidth kinds.[start]
                                                else
                                                    kinds.[start]

                                            if bytesOfKind leaves now <> Some expected then
                                                yield $"%s{what}: left cell %d{start} as %O{now}"
            ]

        failures |> shouldEqual []

    /// A value as wide as the field and of another type that wraps the same thing, a `nuint` over
    /// an `nint` field, is not a value of the field's type: the field goes on being an `nint`,
    /// holding the value's bytes.
    [<Test>]
    let ``a store of a field's own width in another wrapper leaves the field its declared type`` () : unit =
        let uintPtrHandle = handleOf bct.UIntPtr
        let bytes = Array.init 8 (fun i -> byte<int> (0x11 * (i + 1)))

        let stored : CliType =
            [
                CliNumericType.NativeInt (NativeIntSource.Verbatim (GuestBytes.ToInt64 (bytes, 0)))
                |> CliType.Numeric
                |> field "_value" uintPtrHandle
            ]
            |> synthesise uintPtrHandle
            |> CliType.ValueType

        for writer in everyWriter do
            let state, dest =
                oneFieldInAnArgument intPtrHandle (fun state -> cellOf Kind.IntPtr (Array.zeroCreate 8), state)

            let state = storeThrough writer state dest stored
            let now = IlMachineState.readManagedByref bct state dest

            if bytesOfKind Kind.IntPtr now <> Some bytes then
                failwith $"a UIntPtr stored through %O{writer} left the IntPtr field holding %O{now}"
