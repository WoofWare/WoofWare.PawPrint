namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Reading a cell of a pointer-element array (`int*[]`) through a byte cursor over the array's
/// data, which is what `MemoryMarshal.GetArrayDataReference(Array)` hands out.
///
/// A read that covers exactly one cell, as a native int or as an `int64`, hands back the pointer the
/// cell holds, provenance and all. Any other is a read of some of the pointer's bytes, which have
/// numbers only if the pointer is of known bits. `sourcesPure/PointerArrayCellThroughByteView.cs` checks the guest
/// sees the right pointee. This file checks the two things a guest cannot: that the value read is
/// *the same value* a plain `ldind.i` of the cell would push, and that a read needing the number
/// of a byte that has none is refused rather than answered with an invented one. Real .NET
/// answers those, so a differential guest could only ever be parked.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestPointerArrayCellByteView =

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

    let private int32Handle : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle concreteTypes baseClassTypes.Int32

    let private intPtrHandle : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle concreteTypes baseClassTypes.IntPtr

    let private byteType : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle concreteTypes baseClassTypes.Byte

    let private state () : IlMachineState =
        let _, loggerFactory = LoggerFactory.makeTest ()

        let initialState =
            IlMachineState.initial loggerFactory ImmutableArray.Empty HostImage.nativeRuntime corelib

        { initialState with
            TypeSystem =
                { initialState.TypeSystem with
                    ConcreteTypes = concreteTypes
                }
        }

    let private pointerStride : int = 8

    let private nativeIntTemplate : CliType =
        CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L))

    /// `System.IntPtr` as `Unsafe.ReadUnaligned<IntPtr>` asks for it: the wrapper, not the bare
    /// native int it flattens to.
    let private intPtrTemplate : CliType =
        let zero, _, _ =
            CliType.zeroOf IAssemblyLoad.alreadyLoadedOnly concreteTypes loadedAssemblies baseClassTypes intPtrHandle

        zero

    let private pointerGen : Gen<CliRuntimePointer> =
        let local =
            gen {
                let! frame = Gen.choose (0, 20)
                let! slot = Gen.choose (0, 5)

                return
                    ManagedPointerSource.Byref
                        {
                            Root =
                                ByrefRoot.LocalVariable (ThreadId.ThreadId 0, FrameId.FrameId frame, uint16<int> slot)
                            Projections = []
                        }
                    |> CliRuntimePointer.Managed
            }

        Gen.oneof
            [
                ArbMap.defaults |> ArbMap.generate<int64> |> Gen.map CliRuntimePointer.Verbatim
                ArbMap.defaults
                |> ArbMap.generate<int64>
                |> Gen.map CliRuntimePointer.FieldRegistryHandle
                Gen.constant (CliRuntimePointer.Managed ManagedPointerSource.Null)
                local
                Gen.constant (CliRuntimePointer.TypeHandlePtr (RuntimeTypeHandleTarget.Closed int32Handle))
            ]

    /// An `int*[]` holding `cells`.
    let private pointerArray (cells : CliRuntimePointer list) : IlMachineState * ManagedHeapAddress =
        let state = state ()

        let arr, state =
            IlMachineState.allocateArray
                (ConcreteTypeHandle.OneDimArrayZero (ConcreteTypeHandle.Pointer int32Handle))
                (fun () -> CliType.RuntimePointer (CliRuntimePointer.Managed ManagedPointerSource.Null))
                cells.Length
                state

        let state =
            cells
            |> List.indexed
            |> List.fold
                (fun state (i, cell) -> IlMachineThreadState.setArrayValue arr (CliType.RuntimePointer cell) i state)
                state

        state, arr

    /// A byte cursor rooted at element `root`, displaced `byteOffset` bytes: the shape
    /// `GetArrayDataReference(Array)` followed by `Unsafe.Add(ref byte, n)` produces.
    let private byteCursor
        (state : IlMachineState)
        (arr : ManagedHeapAddress)
        (root : int)
        (byteOffset : int)
        : ManagedPointerSource
        =
        ManagedPointerSource.Byref
            {
                Root = ByrefRoot.ArrayElement (arr, root)
                Projections = []
            }
        |> ManagedPointerByteView.addByteOffset state byteType byteOffset

    type private Case =
        {
            Cells : CliRuntimePointer list
            Root : int
            Target : int
        }

    let private caseGen : Gen<Case> =
        gen {
            let! length = Gen.choose (1, 4)
            let! cells = Gen.listOfLength length pointerGen
            let! root = Gen.choose (0, length - 1)
            let! target = Gen.choose (0, length - 1)

            return
                {
                    Cells = cells
                    Root = root
                    Target = target
                }
        }

    let private config : Config = Config.QuickThrowOnFailure.WithMaxTest 200

    let private messageOf (f : unit -> 'a) : string =
        let outcome =
            try
                f () |> ignore
                None
            with e ->
                Some e.Message

        match outcome with
        | None -> failwith "expected the access to be refused, but it succeeded"
        | Some message -> message

    /// The read agrees with a plain `ldind.i` of the target cell, which pushes
    /// `ofCliType cell` — so the pointer's provenance survives — and it comes back in the
    /// *template's* shape, so a caller asking for an `IntPtr` gets an `IntPtr` rather than the
    /// cell's `RuntimePointer`.
    [<TestCase true>]
    [<TestCase false>]
    let ``a cell-aligned native-int read through a byte cursor hands over the pointer`` (wrapped : bool) : unit =
        let template = if wrapped then intPtrTemplate else nativeIntTemplate

        let property (case : Case) : unit =
            let state, arr = pointerArray case.Cells

            let cursor =
                byteCursor state arr case.Root ((case.Target - case.Root) * pointerStride)

            let expected =
                CliType.RuntimePointer case.Cells.[case.Target]
                |> EvalStackValue.ofCliType
                |> EvalStackValue.toCliTypeCoerced template

            IlMachineManagedByref.readManagedByrefBytesAs
                baseClassTypes
                state
                (ManagedPointerSource.requireAddressed cursor)
                template
            |> shouldEqual expected

        Check.One (config, Prop.forAll (Arb.fromGen caseGen) property)

    /// The bytes of the whole array.
    let private image (case : Case) : UInt8Source[] =
        case.Cells |> List.toArray |> Array.collect PointerByteModel.bytesOf

    /// Which way a load went.
    [<RequireQualifiedAccess>]
    type private LoadKind =
        | Number
        | NamedByte
        | RefusedForAName
        | RefusedPastTheEnd

    /// A load that is not a native int or an `int64` covering a cell exactly reads the bytes it reaches: as a
    /// number if they all are numbers, as a name if it is of one byte, and otherwise not at all.
    [<Test>]
    let ``a load that is not of a whole pointer reads its bytes, or is refused`` () : unit =
        let gen =
            gen {
                let! case = caseGen

                let! template, residues =
                    Gen.elements
                        [
                            // At residue 0 these two are the whole cell, which is handed over as such.
                            nativeIntTemplate, (1, pointerStride - 1)
                            CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim 0L)), (1, pointerStride - 1)
                            CliType.Numeric (CliNumericType.Int32 0), (0, pointerStride - 1)
                            CliType.Numeric (CliNumericType.UInt16 0us), (0, pointerStride - 1)
                            CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim 0uy)), (0, pointerStride - 1)
                        ]

                let! residue = Gen.choose residues
                return case, template, residue
            }

        let property (cover : LoadKind -> unit) (case : Case, template : CliType, residue : int) : unit =
            let state, arr = pointerArray case.Cells
            let offset = case.Target * pointerStride + residue
            let cursor = byteCursor state arr case.Root (offset - case.Root * pointerStride)

            let load () =
                IlMachineManagedByref.readManagedByrefBytesAs
                    baseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed cursor)
                    template

            let image = image case
            let size = CliType.sizeOf template

            if offset + size > image.Length then
                cover LoadKind.RefusedPastTheEnd
                messageOf load |> shouldContainText "past array bounds"
            else

            match PointerByteModel.load template image.[offset .. offset + size - 1] with
            | Some expected ->
                match expected with
                | CliType.Numeric (CliNumericType.UInt8 (UInt8Source.NativeIntByte _)) -> cover LoadKind.NamedByte
                | _ -> cover LoadKind.Number

                load () |> shouldEqual expected
            | None ->
                cover LoadKind.RefusedForAName

                messageOf load
                |> shouldContainText "refusing byte view over runtime pointer in array"

        let coverage =
            CoverageSample.check (config.WithMaxTest 500) (Arb.fromGen gen) property

        // Counted over a fixed sample: a run cannot miss one by chance.
        for kind in
            [
                LoadKind.Number
                LoadKind.NamedByte
                LoadKind.RefusedForAName
                LoadKind.RefusedPastTheEnd
            ] do
            if coverage.Count kind = 0 then
                failwith $"the property never reached %A{kind}"

    /// A read of a pointer cell as an `int64` agrees with a plain `ldind.i` of the cell followed by
    /// `conv.i8`, which widens the pointer without losing its provenance.
    [<Test>]
    let ``a cell-aligned int64 read of a pointer cell hands over the widened pointer`` () : unit =
        let property (case : Case) : unit =
            let state, arr = pointerArray case.Cells

            let cursor =
                byteCursor state arr case.Root ((case.Target - case.Root) * pointerStride)

            let expected =
                match
                    CliType.RuntimePointer case.Cells.[case.Target]
                    |> EvalStackValue.ofCliType
                    |> EvalStackValue.toCliTypeCoerced nativeIntTemplate
                with
                | CliType.Numeric (CliNumericType.NativeInt source) ->
                    CliType.Numeric (CliNumericType.Int64 (Int64Source.widenedNativeInt source true))
                | other -> failwith $"expected a native int, got %O{other}"

            IlMachineManagedByref.readManagedByrefBytesAs
                baseClassTypes
                state
                (ManagedPointerSource.requireAddressed cursor)
                (CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim 0L)))
            |> shouldEqual expected

        Check.One (config, Prop.forAll (Arb.fromGen caseGen) property)
