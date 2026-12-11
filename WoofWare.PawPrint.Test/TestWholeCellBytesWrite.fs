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
/// The oracle is the per-byte walk that serves every other byte write. That walk cannot write
/// into a cell holding a pointer-derived value, which has no bytes, but the whole-cell write
/// is defined not to read the cell; so it must agree with blanking the cell first (dropping
/// its provenance, keeping its type) and then walking the bytes in. Where the route declines,
/// it must leave the walk to serve the write, and change nothing itself.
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

    /// `struct { nint X; nint Y; }` under default layout: `X` at offset 0, `Y` at offset 8.
    let private pair (state : IlMachineState) (x : Held) (y : Held) : CliType =
        let field (name : string) (held : Held) : CliField =
            {
                Id = FieldId.named name
                Name = name
                Contents = nativeInt held
                Offset = None
                Type = intPtrHandle
                MarshallingDescriptor = None
            }

        [ field "X" x ; field "Y" y ]
        |> SynthesisedLayoutKind.ofFields
            baseClassTypes
            state.TypeSystem.ConcreteTypes
            intPtrHandle
            Layout.Default
            System.Runtime.InteropServices.CharSet.Ansi
        |> CliType.ValueType

    /// Which cell of a three-element array the write is aimed at.
    [<RequireQualifiedAccess>]
    type private Target =
        /// A `long` element, through a byref to the element.
        | Int64Element
        /// A `nint` element, through a byref to the element.
        | NativeIntElement
        /// Field `X` of a pair element, through a byref to the field.
        | PairField
        /// A whole pair element, through a byref to the element: the cell is sixteen bytes.
        | PairElement

    /// How the byref the route is given spells its way to the target cell.
    [<RequireQualifiedAccess>]
    type private Spelling =
        /// No byte view.
        | Plain
        /// A byte view landing `n` bytes past the start of the target cell, as a pointer into it
        /// spells it.
        | ByteView of n : int
        /// A byte view rooted at element `root`, landing on the target element, as `Unsafe.Add`
        /// through a pinned array's pointer spells it. Not for a field target.
        | FromElement of root : int

    type private Case =
        {
            Target : Target
            Spelling : Spelling
            /// Held in each element, or in each element's `X` and `Y`.
            Held : (Held * Held) list
            Index : int
            Bytes : byte[]
        }

    let private elementOf (state : IlMachineState) (target : Target) (x : Held, y : Held) : CliType =
        match target with
        | Target.Int64Element -> int64 x
        | Target.NativeIntElement -> nativeInt x
        | Target.PairField
        | Target.PairElement -> pair state x y

    let private elementHandle (target : Target) : ConcreteTypeHandle =
        match target with
        | Target.Int64Element -> int64Handle
        | Target.NativeIntElement
        | Target.PairField
        | Target.PairElement -> intPtrHandle

    /// The array `case` describes.
    let private allocate (case : Case) : IlMachineState * ManagedHeapAddress =
        let state = initialState ()
        let elements = case.Held |> List.map (elementOf state case.Target)

        let arr, state =
            IlMachineState.allocateArray
                (ConcreteTypeHandle.OneDimArrayZero (elementHandle case.Target))
                (fun () -> CliType.ZeroLike (List.head elements))
                elements.Length
                state

        let state =
            elements
            |> List.indexed
            |> List.fold (fun state (i, element) -> IlMachineThreadState.setArrayValue arr element i state) state

        state, arr

    /// The byref to the target cell, with `view` appended.
    let private byref (case : Case) (arr : ManagedHeapAddress) (view : ByrefProjection list) : AddressedByref =
        {
            Root = ByrefRoot.ArrayElement (arr, case.Index)
            Projections =
                match case.Target with
                | Target.PairField -> ByrefProjection.Field (FieldId.named "X") :: view
                | Target.Int64Element
                | Target.NativeIntElement
                | Target.PairElement -> view
        }

    let private cellWidth (target : Target) : int =
        match target with
        | Target.Int64Element
        | Target.NativeIntElement
        | Target.PairField -> 8
        | Target.PairElement -> 16

    /// The byref the route is given, spelt as `case.Spelling` says.
    let private spelt (case : Case) (arr : ManagedHeapAddress) : AddressedByref =
        let view (n : int) : ByrefProjection list =
            [ ByrefProjection.ReinterpretAs byteHandle ; ByrefProjection.ByteOffset n ]

        match case.Spelling with
        | Spelling.Plain -> byref case arr []
        | Spelling.ByteView n -> byref case arr (view n)
        | Spelling.FromElement root ->
            {
                Root = ByrefRoot.ArrayElement (arr, root)
                Projections = view ((case.Index - root) * cellWidth case.Target)
            }

    let private targetCell (case : Case) (arr : ManagedHeapAddress) (state : IlMachineState) : CliType =
        let element = ManagedHeap.getArrayValue arr case.Index state.ManagedHeap

        match case.Target with
        | Target.PairField -> CliType.getFieldById (FieldId.named "X") element
        | Target.Int64Element
        | Target.NativeIntElement
        | Target.PairElement -> element

    let private withTargetCell
        (case : Case)
        (arr : ManagedHeapAddress)
        (cell : CliType)
        (state : IlMachineState)
        : IlMachineState
        =
        let element = ManagedHeap.getArrayValue arr case.Index state.ManagedHeap

        let updated =
            match case.Target with
            | Target.PairField -> CliType.withFieldSetById (FieldId.named "X") cell element
            | Target.Int64Element
            | Target.NativeIntElement
            | Target.PairElement -> cell

        IlMachineThreadState.setArrayValue arr updated case.Index state

    /// The per-byte walk, as `NativeSystemNative.writeBytesThrough` makes it when the whole-cell
    /// route declines.
    let private walkBytesIn (case : Case) (arr : ManagedHeapAddress) (state : IlMachineState) : IlMachineState =
        let mutable state = state

        for i = 0 to case.Bytes.Length - 1 do
            state <-
                IlMachineState.writeManagedByrefBytesOrTypedCell
                    baseClassTypes
                    state
                    (byref case arr [ ByrefProjection.ReinterpretAs byteHandle ; ByrefProjection.ByteOffset i ])
                    (CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim case.Bytes.[i])))

        state

    /// What each element holds, leaf by leaf. A pair is compared by its fields' values rather than
    /// structurally, because a struct also records the order its fields were written in, and the
    /// walk writes a field eight times where the whole-cell write writes it once.
    let private elements (target : Target) (arr : ManagedHeapAddress) (state : IlMachineState) : CliType list list =
        let length = (ManagedHeap.getArrayShape arr state.ManagedHeap).Length

        List.init
            length
            (fun i ->
                let element = ManagedHeap.getArrayValue arr i state.ManagedHeap

                match target with
                | Target.Int64Element
                | Target.NativeIntElement -> [ element ]
                | Target.PairField
                | Target.PairElement ->
                    [
                        CliType.getFieldById (FieldId.named "X") element
                        CliType.getFieldById (FieldId.named "Y") element
                    ]
            )

    let private heldGen : Gen<Held> =
        Gen.oneof
            [
                ArbMap.defaults |> ArbMap.generate<int64> |> Gen.map Held.Number
                Gen.choose (0, 3) |> Gen.map Held.Pointer
            ]

    /// A pointer-derived value is likelier than not in the target, so that most cases exercise the
    /// route rather than its declining.
    let private caseGen (width : Target -> Gen<int>) (spelling : Target -> Gen<Spelling>) : Gen<Case> =
        gen {
            let! target =
                Gen.elements
                    [
                        Target.Int64Element
                        Target.NativeIntElement
                        Target.PairField
                        Target.PairElement
                    ]

            let! index = Gen.choose (0, 2)
            let! held = Gen.listOfLength 3 (Gen.zip heldGen heldGen)
            let! targetX = Gen.frequency [ 3, Gen.choose (0, 3) |> Gen.map Held.Pointer ; 1, heldGen ]
            let! targetY = heldGen

            let held =
                held |> List.mapi (fun i xy -> if i = index then (targetX, targetY) else xy)

            let! byteCount = width target
            let! bytes = Gen.arrayOfLength byteCount (ArbMap.defaults |> ArbMap.generate<byte>)
            let! spelling = spelling target

            return
                {
                    Target = target
                    Spelling = spelling
                    Held = held
                    Index = index
                    Bytes = bytes
                }
        }

    let private hasByteImage (cell : CliType) : bool =
        match CliType.ByteAddressability cell with
        | CliByteAddressability.ByteAddressable -> true
        | CliByteAddressability.SymbolicallyAddressable _
        | CliByteAddressability.Rejected _ -> false

    let private config : Config = Config.QuickThrowOnFailure.WithMaxTest 500

    [<Test>]
    let ``A write of a cell's width agrees with walking its bytes into the blanked cell`` () : unit =
        let property (case : Case) : unit =
            let state, arr = allocate case
            let before = targetCell case arr state

            let written =
                IlMachineState.tryWriteBytesOverWholeCell
                    baseClassTypes
                    state
                    (spelt case arr)
                    (ImmutableArray.CreateRange case.Bytes)

            if hasByteImage before then
                // The walk serves a cell with bytes, and the route leaves it to.
                written |> ValueOption.isNone |> shouldEqual true
            else

            match written with
            | ValueNone -> failwith $"expected the route to serve a write over %O{before}"
            | ValueSome written ->

            let expected =
                withTargetCell case arr (CliType.ZeroLike before) state |> walkBytesIn case arr

            elements case.Target arr written
            |> shouldEqual (elements case.Target arr expected)

        let onTheCell (target : Target) : Gen<Spelling> =
            match target with
            | Target.PairField -> Gen.elements [ Spelling.Plain ; Spelling.ByteView 0 ]
            | Target.Int64Element
            | Target.NativeIntElement
            | Target.PairElement ->
                Gen.oneof
                    [
                        Gen.elements [ Spelling.Plain ; Spelling.ByteView 0 ]
                        Gen.choose (0, 2) |> Gen.map Spelling.FromElement
                    ]

        Check.One (config, Prop.forAll (Arb.fromGen (caseGen (cellWidth >> Gen.constant) onTheCell)) property)

    [<Test>]
    let ``A write of any other width, or landing inside a cell, is left to the walk`` () : unit =
        let property (case : Case) : unit =
            let state, arr = allocate case

            IlMachineState.tryWriteBytesOverWholeCell
                baseClassTypes
                state
                (spelt case arr)
                (ImmutableArray.CreateRange case.Bytes)
            |> ValueOption.isNone
            |> shouldEqual true

        let otherWidth (target : Target) : Gen<int> =
            Gen.choose (0, 24) |> Gen.filter (fun n -> n <> cellWidth target)

        let anySpelling (target : Target) : Gen<Spelling> =
            Gen.oneof
                [
                    Gen.constant Spelling.Plain
                    Gen.choose (0, cellWidth target - 1) |> Gen.map Spelling.ByteView
                ]

        // The cell's width, landing past its start: the bytes are the right number for a cell,
        // but straddle two.
        let insideTheCell (target : Target) : Gen<Spelling> =
            Gen.choose (1, cellWidth target - 1) |> Gen.map Spelling.ByteView

        Check.One (config, Prop.forAll (Arb.fromGen (caseGen otherWidth anySpelling)) property)

        Check.One (config, Prop.forAll (Arb.fromGen (caseGen (cellWidth >> Gen.constant) insideTheCell)) property)
