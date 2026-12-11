namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `IlMachineState.tryWriteBytesOverWholeCell`: bytes copied over the whole of a typed cell,
/// as a native shim's `*out = value` stores them.
///
/// The storage is an array of three elements, each a `long`, a `nint`, or a pair of `nint`s, any
/// of which may hold a value that came from a pointer and so has no bytes. A model of the
/// element's layout says which byte ranges are whole cells; the route must serve exactly the
/// writes whose range is one of them, in an element with no byte image.
///
/// The oracle for a served write is the per-byte walk that serves every other byte write. That
/// walk cannot write into a cell holding a pointer-derived value, but the whole-cell write is
/// defined not to read the cell; so it must agree with blanking the cell first (dropping its
/// provenance, keeping its type) and then walking the bytes in, through a byref that names the
/// cell. Where the route declines, it changes nothing, and leaves the write to the walk.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestWholeCellBytesWrite =

    let private corelib : DumpedAssembly =
        let corelibPath = HostImage.coreLibPath
        let _, loggerFactory = LoggerFactory.makeTest ()
        Assembly.readFile loggerFactory corelibPath

    let private baseClassTypes : BaseClassTypes<DumpedAssembly> =
        BaseClassTypes.ofCorelib corelib

    let private loadedAssemblies : LoadedAssemblies =
        LoadedAssemblies.ofAssemblies (NativeRuntimeMachine.ofCoreLib corelib) [ corelib ]

    let private concreteTypes : AllConcreteTypes =
        Corelib.concretizeAll loadedAssemblies baseClassTypes AllConcreteTypes.Empty

    let private handleFor (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>) : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle concreteTypes typeInfo

    let private byteHandle : ConcreteTypeHandle = handleFor baseClassTypes.Byte
    let private int64Handle : ConcreteTypeHandle = handleFor baseClassTypes.Int64
    let private intPtrHandle : ConcreteTypeHandle = handleFor baseClassTypes.IntPtr

    let private initialState () : IlMachineState =
        let _, loggerFactory = LoggerFactory.makeTest ()

        let initialState =
            IlMachineState.initial loggerFactory ImmutableArray.Empty HostImage.nativeRuntime corelib

        { initialState with
            TypeSystem =
                { initialState.TypeSystem with
                    ConcreteTypes = concreteTypes
                }
        }

    /// A pointer's value: the address of a local, which PawPrint holds as provenance rather than
    /// as a number.
    let private pointerSource (slot : int) : NativeIntSource =
        {
            Root = ByrefRoot.LocalVariable (ThreadId.ThreadId 0, FrameId.FrameId 0, uint16<int> slot)
            Projections = []
        }
        |> NativeIntSource.ManagedPointer

    /// What a slot holds: a number, or a value that came from a pointer.
    [<RequireQualifiedAccess>]
    type private Held =
        | Number of int64
        | Pointer of slot : int

    let private nativeInt (held : Held) : CliType =
        match held with
        | Held.Number n -> NativeIntSource.Verbatim n
        | Held.Pointer slot -> pointerSource slot
        |> CliNumericType.NativeInt
        |> CliType.Numeric

    let private int64 (held : Held) : CliType =
        match held with
        | Held.Number n -> Int64Source.Verbatim n
        | Held.Pointer slot -> Int64Source.widenedNativeInt (pointerSource slot) false
        |> CliNumericType.Int64
        |> CliType.Numeric

    [<RequireQualifiedAccess>]
    type private Kind =
        | Int64
        | NativeInt
        /// `struct { nint X; nint Y; }` under default layout: `X` at offset 0, `Y` at offset 8.
        | Pair

    [<RequireQualifiedAccess>]
    type private PairField =
        | X
        | Y

    let private fieldId (field : PairField) : FieldId =
        match field with
        | PairField.X -> FieldId.named "X"
        | PairField.Y -> FieldId.named "Y"

    let private fieldOffset (field : PairField) : int =
        match field with
        | PairField.X -> 0
        | PairField.Y -> 8

    let private stride (kind : Kind) : int =
        match kind with
        | Kind.Int64
        | Kind.NativeInt -> 8
        | Kind.Pair -> 16

    /// The model: every cell of an element, as the field it is (`None` for the element itself),
    /// where it starts in the element, and how wide it is.
    let private cells (kind : Kind) : (PairField option * int * int) list =
        match kind with
        | Kind.Int64
        | Kind.NativeInt -> [ None, 0, 8 ]
        | Kind.Pair -> [ None, 0, 16 ; Some PairField.X, 0, 8 ; Some PairField.Y, 8, 8 ]

    /// How the byref the route is given spells its way into the target element.
    [<RequireQualifiedAccess>]
    type private Spelling =
        /// To the element, or to one of its fields, with no byte view.
        | Plain of PairField option
        /// A byte view `n` bytes past the start of the element or field.
        | ByteView of PairField option * n : int
        /// A byte view rooted at element `root`, landing `n` bytes into the target element, as
        /// `Unsafe.Add` through a pinned array's pointer spells it.
        | FromElement of root : int * n : int

    type private Case =
        {
            Kind : Kind
            /// Held in each element, or in each element's `X` and `Y`.
            Held : (Held * Held) list
            Index : int
            Spelling : Spelling
            Bytes : byte[]
        }

    let private pair (state : IlMachineState) (x : Held) (y : Held) : CliType =
        let field (name : PairField) (held : Held) : CliField =
            {
                Id = fieldId name
                Name = (fieldId name).ToString ()
                Contents = nativeInt held
                Offset = None
                Type = intPtrHandle
                MarshallingDescriptor = None
            }

        [ field PairField.X x ; field PairField.Y y ]
        |> SynthesisedLayoutKind.ofFields
            baseClassTypes
            state.TypeSystem.ConcreteTypes
            intPtrHandle
            Layout.Default
            System.Runtime.InteropServices.CharSet.Ansi
        |> CliType.ValueType

    let private elementOf (state : IlMachineState) (kind : Kind) (x : Held, y : Held) : CliType =
        match kind with
        | Kind.Int64 -> int64 x
        | Kind.NativeInt -> nativeInt x
        | Kind.Pair -> pair state x y

    /// The array `case` describes.
    let private allocate (case : Case) : IlMachineState * ManagedHeapAddress =
        let state = initialState ()
        let elements = case.Held |> List.map (elementOf state case.Kind)

        let elementHandle =
            match case.Kind with
            | Kind.Int64 -> int64Handle
            | Kind.NativeInt
            | Kind.Pair -> intPtrHandle

        let arr, state =
            IlMachineState.allocateArray
                (ConcreteTypeHandle.OneDimArrayZero elementHandle)
                (fun () -> CliType.ZeroLike (List.head elements))
                elements.Length
                state

        let state =
            elements
            |> List.indexed
            |> List.fold (fun state (i, element) -> IlMachineThreadState.setArrayValue arr element i state) state

        state, arr

    let private byteView (n : int) : ByrefProjection list =
        [ ByrefProjection.ReinterpretAs byteHandle ; ByrefProjection.ByteOffset n ]

    let private toField (field : PairField option) : ByrefProjection list =
        field |> Option.map (fieldId >> ByrefProjection.Field) |> Option.toList

    /// The byref the route is given, spelt as `case.Spelling` says.
    let private spelt (case : Case) (arr : ManagedHeapAddress) : AddressedByref =
        match case.Spelling with
        | Spelling.Plain field ->
            {
                Root = ByrefRoot.ArrayElement (arr, case.Index)
                Projections = toField field
            }
        | Spelling.ByteView (field, n) ->
            {
                Root = ByrefRoot.ArrayElement (arr, case.Index)
                Projections = toField field @ byteView n
            }
        | Spelling.FromElement (root, n) ->
            {
                Root = ByrefRoot.ArrayElement (arr, root)
                Projections = byteView ((case.Index - root) * stride case.Kind + n)
            }

    /// The model's verdict: the cell the write names, or `None` if it names none. A byref spelt
    /// through a field reaches only cells within that field.
    let private namedCell (case : Case) : PairField option option =
        let within, landing =
            match case.Spelling with
            | Spelling.Plain field -> field, (field |> Option.map fieldOffset |> Option.defaultValue 0)
            | Spelling.ByteView (field, n) -> field, (field |> Option.map fieldOffset |> Option.defaultValue 0) + n
            | Spelling.FromElement (_, n) -> None, n

        cells case.Kind
        |> List.tryFind (fun (cell, offset, width) ->
            offset = landing
            && width = case.Bytes.Length
            && (within.IsNone || cell = within)
        )
        |> Option.map (fun (cell, _, _) -> cell)

    let private cellOf (field : PairField option) (element : CliType) : CliType =
        match field with
        | None -> element
        | Some field -> CliType.getFieldById (fieldId field) element

    /// What each element holds, leaf by leaf. A pair is compared by its fields' values rather than
    /// structurally, because a struct also records the order its fields were written in, and the
    /// walk writes a field eight times where the whole-cell write writes it once.
    let private elements (kind : Kind) (arr : ManagedHeapAddress) (state : IlMachineState) : CliType list list =
        List.init
            (ManagedHeap.getArrayShape arr state.ManagedHeap).Length
            (fun i ->
                let element = ManagedHeap.getArrayValue arr i state.ManagedHeap

                match kind with
                | Kind.Int64
                | Kind.NativeInt -> [ element ]
                | Kind.Pair -> [ cellOf (Some PairField.X) element ; cellOf (Some PairField.Y) element ]
            )

    /// The oracle: blank the cell, then walk the bytes in, one at a time, through a byref naming
    /// it.
    let private blankAndWalk
        (case : Case)
        (field : PairField option)
        (arr : ManagedHeapAddress)
        (state : IlMachineState)
        : IlMachineState
        =
        let element = ManagedHeap.getArrayValue arr case.Index state.ManagedHeap
        let blank = cellOf field element |> CliType.ZeroLike

        let blanked =
            match field with
            | None -> blank
            | Some field -> CliType.withFieldSetById (fieldId field) blank element

        let mutable state = IlMachineThreadState.setArrayValue arr blanked case.Index state

        for i = 0 to case.Bytes.Length - 1 do
            state <-
                IlMachineState.writeManagedByrefBytesOrTypedCell
                    baseClassTypes
                    state
                    {
                        Root = ByrefRoot.ArrayElement (arr, case.Index)
                        Projections = toField field @ byteView i
                    }
                    (CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim case.Bytes.[i])))

        state

    let private heldGen : Gen<Held> =
        Gen.oneof
            [
                ArbMap.defaults |> ArbMap.generate<int64> |> Gen.map Held.Number
                Gen.choose (0, 3) |> Gen.map Held.Pointer
            ]

    let private fieldGen (kind : Kind) : Gen<PairField option> =
        match kind with
        | Kind.Int64
        | Kind.NativeInt -> Gen.constant None
        | Kind.Pair -> Gen.elements [ None ; Some PairField.X ; Some PairField.Y ]

    /// Widths and landing offsets are drawn mostly from the model's own cells, so that most cases
    /// name one; a pointer-derived value is likelier than not in the target element, so that most
    /// of those are served.
    let private caseGen : Gen<Case> =
        gen {
            let! kind = Gen.elements [ Kind.Int64 ; Kind.NativeInt ; Kind.Pair ]
            let! index = Gen.choose (0, 2)
            let! held = Gen.listOfLength 3 (Gen.zip heldGen heldGen)

            let pointerish =
                Gen.frequency [ 3, Gen.choose (0, 3) |> Gen.map Held.Pointer ; 1, heldGen ]

            let! targetHeld = Gen.zip pointerish pointerish

            let held = held |> List.mapi (fun i xy -> if i = index then targetHeld else xy)

            let! _, cellOffset, cellWidth = Gen.elements (cells kind)
            let! width = Gen.frequency [ 3, Gen.constant cellWidth ; 1, Gen.choose (0, 24) ]
            let! nudge = Gen.frequency [ 3, Gen.constant 0 ; 1, Gen.choose (-4, 12) ]
            let! field = fieldGen kind

            let! spelling =
                Gen.oneof
                    [
                        Gen.constant (Spelling.Plain field)
                        Gen.choose (0, 7) |> Gen.map (fun n -> Spelling.ByteView (field, n))
                        Gen.constant (Spelling.ByteView (None, cellOffset + nudge))
                        Gen.choose (0, 2)
                        |> Gen.map (fun root -> Spelling.FromElement (root, cellOffset + nudge))
                    ]

            let! bytes = Gen.arrayOfLength width (ArbMap.defaults |> ArbMap.generate<byte>)

            return
                {
                    Kind = kind
                    Held = held
                    Index = index
                    Spelling = spelling
                    Bytes = bytes
                }
        }

    let private hasByteImage (cell : CliType) : bool =
        match CliType.ByteAddressability cell with
        | CliByteAddressability.ByteAddressable -> true
        | CliByteAddressability.SymbolicallyAddressable _
        | CliByteAddressability.Rejected _ -> false

    let private config : Config = Config.QuickThrowOnFailure.WithMaxTest 2000

    [<Test>]
    let ``The route serves exactly a whole cell of storage with no byte image, as the walk would`` () : unit =
        let property (case : Case) : unit =
            let state, arr = allocate case
            let element = ManagedHeap.getArrayValue arr case.Index state.ManagedHeap

            // A byte view that lands outside the target element, before element 0 or past the last,
            // is outside the model; the walk refuses those.
            let landsInArray =
                match case.Spelling with
                | Spelling.FromElement (_, n)
                | Spelling.ByteView (None, n) -> n >= 0 && n < stride case.Kind
                | Spelling.ByteView (Some _, _)
                | Spelling.Plain _ -> true

            let written =
                if landsInArray then
                    IlMachineState.tryWriteBytesOverWholeCell
                        baseClassTypes
                        state
                        (spelt case arr)
                        (ImmutableArray.CreateRange case.Bytes)
                else
                    ValueNone

            match namedCell case with
            | Some field when landsInArray && not (hasByteImage element) ->
                match written with
                | ValueNone -> failwith $"expected the route to serve a write of %O{case}"
                | ValueSome written ->

                elements case.Kind arr written
                |> shouldEqual (elements case.Kind arr (blankAndWalk case field arr state))
            | Some _
            | None -> written |> ValueOption.isNone |> shouldEqual true

        Check.One (config, Prop.forAll (Arb.fromGen caseGen) property)
