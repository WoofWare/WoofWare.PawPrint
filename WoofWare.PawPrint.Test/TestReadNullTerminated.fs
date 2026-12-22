namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `NativeCall.readNullTerminatedUtf16` and `NativeCall.readNullTerminatedBytes` read what a guest
/// passed as a `char*` or a `byte*`: everything before the first terminator, however far along it
/// is. A pointer into storage with no terminator after it is refused at the storage's end, where
/// real .NET would go on into whatever memory came next.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestReadNullTerminated =

    let private baseClassTypes : BaseClassTypes<DumpedAssembly> =
        BaseClassTypes.ofCorelib ThreadFixtures.corelib

    /// What the pointer points into.
    type private Storage =
        | String
        | Array
        | StackMemory
        | NativeHeap

    /// A machine whose `storage` holds exactly `cells` and nothing after them, and a pointer to the
    /// cell at `start`.
    let private machine
        (elementType : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (storage : Storage)
        (cells : CliType[])
        (start : int)
        : IlMachineState * ManagedPointerSource
        =
        let _, loggerFactory = LoggerFactory.makeTest ()
        let state, frame = ThreadFixtures.aFrame (ThreadFixtures.bare ())
        let state, thread = IlMachineState.addThread frame state

        let concretise
            (ty : TypeInfo<GenericParamFromMetadata, TypeDefn>)
            (state : IlMachineState)
            : IlMachineState * ConcreteTypeHandle
            =
            LoadedTypeInfo.typeInfoToTypeDefn' baseClassTypes state.TypeSystem._LoadedAssemblies ty
            |> IlMachineState.concretizeType
                loggerFactory
                baseClassTypes
                state
                baseClassTypes.Corelib.DefinitionFullName
                ImmutableArray.Empty
                ImmutableArray.Empty

        let state, _ = concretise baseClassTypes.Byte state
        let state, _ = concretise baseClassTypes.Char state
        let state, _ = concretise baseClassTypes.Int32 state
        let state, element = concretise elementType state

        let elementZero =
            IlMachineManagedByref.zeroOfHandleWithoutLoading baseClassTypes state element

        let width = CliType.sizeOf elementZero

        let at (root : ByrefRoot) : ManagedPointerSource =
            ManagedPointerSource.Byref
                {
                    Root = root
                    Projections = []
                }

        /// The bytes of `cells`, one after another. A block is filled with them in one write: it finds
        /// what holds a byte by a linear search of its typed cells, so a store per cell would make a
        /// long block quadratic to fill and to read.
        let bytes () : byte[] = Array.collect CliType.ToBytes cells

        match storage with
        | Storage.String ->
            let contents =
                cells
                |> Array.map (fun cell ->
                    match cell with
                    | CliType.Char (high, low) -> char (int high * 256 + int low)
                    | other -> failwith $"a string holds chars, not %O{other}"
                )

            let str, state =
                IlMachineState.allocateManagedString loggerFactory baseClassTypes (System.String contents) state

            state, at (ByrefRoot.StringCharAt (str, start))
        | Storage.Array ->
            let arr, state =
                IlMachineState.allocateArray
                    (ConcreteTypeHandle.OneDimArrayZero element)
                    (fun () -> elementZero)
                    cells.Length
                    state

            let state =
                (state, Array.indexed cells)
                ||> Array.fold (fun state (i, cell) -> IlMachineState.setArrayValue arr cell i state)

            state, at (ByrefRoot.ArrayElement (arr, start))
        | Storage.StackMemory ->
            let first, state =
                IlMachineState.allocateStackMemory
                    thread
                    MemoryBlockInitialization.ZeroInitialized
                    (cells.Length * width)
                    state

            match (ManagedPointerSource.requireAddressed first).Root with
            | ByrefRoot.StackMemoryByte (thread, frame, block, 0) ->
                let pool =
                    IlMachineThreadState.getStackMemoryPool thread frame state
                    |> StackMemoryPool.writeBytes block 0 (bytes ())

                IlMachineThreadState.setStackMemoryPool thread frame pool state,
                at (ByrefRoot.StackMemoryByte (thread, frame, block, start * width))
            | other -> failwith $"expected a pointer to the first byte of a fresh stack block, got %O{other}"
        | Storage.NativeHeap ->
            let first, state =
                IlMachineState.allocateNativeMemory
                    MemoryBlockInitialization.ZeroInitialized
                    NativeBlockAlignment.malloc
                    (cells.Length * width)
                    state

            match (ManagedPointerSource.requireAddressed first).Root with
            | ByrefRoot.NativeMemoryByte (block, 0) ->
                let pool =
                    state.Kernel.NativeMemoryPool |> NativeMemoryPool.writeBytes block 0 (bytes ())

                IlMachineThreadState.setNativeMemoryPool pool state,
                at (ByrefRoot.NativeMemoryByte (block, start * width))
            | other -> failwith $"expected a pointer to the first byte of a fresh native block, got %O{other}"

    let private readUtf16 (storage : Storage) (contents : char[]) (start : int) : string =
        let state, ptr =
            machine baseClassTypes.Char storage (Array.map CliType.ofChar contents) start

        NativeCall.readNullTerminatedUtf16 "test" baseClassTypes state ptr

    let private readBytes (storage : Storage) (contents : byte[]) (start : int) : byte[] =
        let cells =
            contents
            |> Array.map (fun b -> CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim b)))

        let state, ptr = machine baseClassTypes.Byte storage cells start
        NativeCall.readNullTerminatedBytes "test" baseClassTypes state ptr

    /// What the storage says of an access past its end.
    let private refusalOf (storage : Storage) : string =
        match storage with
        | Storage.String -> "is beyond the null terminator of string"
        | Storage.Array -> "read past array bounds"
        | Storage.StackMemory -> "local memory byte-view read at offset"
        | Storage.NativeHeap -> "native-heap byte-view read at offset"

    let private shouldBeRefusedAtTheEnd (storage : Storage) (read : unit -> 'a) : unit =
        let message = Assert.Catch(fun () -> read () |> ignore<'a>).Message

        if not (message.Contains (refusalOf storage, StringComparison.Ordinal)) then
            failwith $"%O{storage}: expected a refusal of a read past the storage's end, got: %s{message}"

    [<RequireQualifiedAccess>]
    type private Ending =
        | EmptyResult
        | Terminated
        /// The terminator found is the one every string has after its contents.
        | StringsOwnTerminator
        | Unterminated

    /// The cells from `start` up to the first zero, or `None` when no zero follows.
    let private model (isZero : 'a -> bool) (contents : 'a[]) (start : int) : 'a[] option =
        let rest = Array.skip start contents

        Array.tryFindIndex isZero rest
        |> Option.map (fun length -> Array.take length rest)

    let private genCells (element : Gen<'a>) (zero : 'a) : Gen<'a[] * int> =
        gen {
            let! length = Gen.choose (1, 12)
            let! contents = Gen.arrayOfLength length (Gen.frequency [ 6, element ; 1, Gen.constant zero ])
            let! start = Gen.choose (0, length - 1)
            return contents, start
        }

    let private checkSmall
        (storages : Storage list)
        (element : Gen<'a>)
        (zero : 'a)
        (read : Storage -> 'a[] -> int -> 'a[])
        : unit
        =
        let property (cover : Storage * Ending -> unit) (storage : Storage, (contents : 'a[], start : int)) : unit =
            match model ((=) zero) contents start, storage with
            | Some expected, _ ->
                cover (
                    storage,
                    (if expected.Length = 0 then
                         Ending.EmptyResult
                     else
                         Ending.Terminated)
                )

                read storage contents start |> shouldEqual expected
            | None, Storage.String ->
                cover (storage, Ending.StringsOwnTerminator)
                read storage contents start |> shouldEqual (Array.skip start contents)
            | None, _ ->
                cover (storage, Ending.Unterminated)
                shouldBeRefusedAtTheEnd storage (fun () -> read storage contents start)

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 400)
                (Arb.fromGen (Gen.zip (Gen.elements storages) (genCells element zero)))
                property

        for storage in storages do
            let noZero =
                match storage with
                | Storage.String -> Ending.StringsOwnTerminator
                | Storage.Array
                | Storage.StackMemory
                | Storage.NativeHeap -> Ending.Unterminated

            for ending in [ Ending.EmptyResult ; Ending.Terminated ; noZero ] do
                coverage.Count (storage, ending) |> shouldBeGreaterThan 4

    [<Test>]
    let ``UTF-16 is read up to the first terminator, and refused without one`` () : unit =
        let element =
            Gen.frequency
                [
                    2, Gen.elements [ 'a' ; 'é' ; '日' ; char 0xD800 ; char 0xDC00 ; char 0xFF00 ]
                    1, Gen.choose (1, 0xFFFF) |> Gen.map char
                ]

        checkSmall
            [ Storage.String ; Storage.Array ; Storage.StackMemory ; Storage.NativeHeap ]
            element
            (char 0)
            (fun storage contents start -> (readUtf16 storage contents start).ToCharArray ())

    [<Test>]
    let ``bytes are read up to the first terminator, and refused without one`` () : unit =
        checkSmall
            [ Storage.Array ; Storage.StackMemory ; Storage.NativeHeap ]
            (Gen.choose (1, 255) |> Gen.map byte)
            0uy
            readBytes

    /// Lengths either side of what fits a signed or an unsigned 16-bit integer.
    let private longLengths : int list = [ 32767 ; 32768 ; 65535 ; 65536 ; 70000 ]

    let private longCases (storages : Storage list) : TestCaseData list =
        [
            for storage in storages do
                for length in longLengths do
                    yield TestCaseData (box storage, length)
        ]

    let private longUtf16Cases : TestCaseData list =
        longCases [ Storage.String ; Storage.Array ; Storage.StackMemory ; Storage.NativeHeap ]

    let private longByteCases : TestCaseData list =
        longCases [ Storage.Array ; Storage.StackMemory ; Storage.NativeHeap ]

    [<TestCaseSource(nameof longUtf16Cases)>]
    let ``long UTF-16 is read whole`` (storage : obj, length : int) : unit =
        let storage = unbox<Storage> storage
        let contents = Array.init length (fun i -> char (1 + i % 0xFFFF))

        readUtf16 storage (Array.append contents [| char 0 ; 'x' |]) 0
        |> shouldEqual (System.String contents)

    [<TestCaseSource(nameof longByteCases)>]
    let ``long bytes are read whole`` (storage : obj, length : int) : unit =
        let storage = unbox<Storage> storage
        let contents = Array.init length (fun i -> byte (1 + i % 255))

        readBytes storage (Array.append contents [| 0uy ; 1uy |]) 0
        |> shouldEqual contents

    [<Test>]
    let ``long storage without a terminator is refused at its end`` () : unit =
        for storage in [ Storage.Array ; Storage.StackMemory ; Storage.NativeHeap ] do
            shouldBeRefusedAtTheEnd storage (fun () -> readUtf16 storage (Array.create 70000 'a') 0)
            shouldBeRefusedAtTheEnd storage (fun () -> readBytes storage (Array.create 70000 1uy) 0)
