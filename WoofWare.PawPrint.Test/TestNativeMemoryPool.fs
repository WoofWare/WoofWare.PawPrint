namespace WoofWare.PawPrint.Test

open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestNativeMemoryPool =

    let private config : Config = Config.QuickThrowOnFailure.WithMaxTest 200

    let private allocateZeroInitialized
        (byteCount : int)
        (pool : NativeMemoryPool)
        : NativeMemoryBlockId * NativeMemoryPool
        =
        NativeMemoryPool.allocate MemoryBlockInitialization.ZeroInitialized NativeBlockAlignment.malloc byteCount pool

    let private allocateUninitialized
        (byteCount : int)
        (pool : NativeMemoryPool)
        : NativeMemoryBlockId * NativeMemoryPool
        =
        NativeMemoryPool.allocate MemoryBlockInitialization.Uninitialized NativeBlockAlignment.malloc byteCount pool

    [<Test>]
    let ``Allocated block ids are unique`` () : unit =
        let block1, pool = allocateZeroInitialized 0 NativeMemoryPool.empty
        let block2, pool = allocateZeroInitialized 0 pool
        let block3, _ = allocateZeroInitialized 0 pool

        (block1 = block2) |> shouldEqual false
        (block1 = block3) |> shouldEqual false
        (block2 = block3) |> shouldEqual false

    [<Test>]
    let ``Allocated memory is zero initialised`` () : unit =
        let property (NonNegativeInt blockLength) : unit =
            let blockLength = blockLength % 129
            let block, pool = allocateZeroInitialized blockLength NativeMemoryPool.empty
            let actual = NativeMemoryPool.readBytes block 0 blockLength pool
            actual |> shouldEqual (Array.zeroCreate<byte> blockLength)

        Check.One (config, property)

    [<Test>]
    let ``Round-trip read of a freshly written byte range returns what was written`` () : unit =
        let property (NonNegativeInt rawOffset) (bytes : byte[]) : unit =
            // Avoid the empty-block edge case so we actually exercise read/write.
            let bytes =
                if isNull bytes || bytes.Length = 0 then
                    [| 0uy |]
                else
                    bytes

            let blockLength = bytes.Length + (rawOffset % 32)
            let offset = blockLength - bytes.Length
            let block, pool = allocateZeroInitialized blockLength NativeMemoryPool.empty
            let pool = NativeMemoryPool.writeBytes block offset bytes pool

            NativeMemoryPool.readBytes block offset bytes.Length pool |> shouldEqual bytes

        Check.One (config, property)

    [<Test>]
    let ``Blocks in the same pool are isolated`` () : unit =
        let block1, pool = allocateZeroInitialized 4 NativeMemoryPool.empty
        let block2, pool = allocateZeroInitialized 4 pool

        let pool = NativeMemoryPool.writeBytes block1 1 [| 1uy ; 2uy |] pool

        NativeMemoryPool.readBytes block1 0 4 pool
        |> shouldEqual [| 0uy ; 1uy ; 2uy ; 0uy |]

        NativeMemoryPool.readBytes block2 0 4 pool
        |> shouldEqual [| 0uy ; 0uy ; 0uy ; 0uy |]

    [<Test>]
    let ``free removes the block from the pool`` () : unit =
        let block, pool = allocateZeroInitialized 4 NativeMemoryPool.empty
        NativeMemoryPool.isLive block pool |> shouldEqual true

        let pool = NativeMemoryPool.free block pool
        NativeMemoryPool.isLive block pool |> shouldEqual false

    [<Test>]
    let ``Use-after-free is caught on read`` () : unit =
        let block, pool = allocateZeroInitialized 4 NativeMemoryPool.empty
        let pool = NativeMemoryPool.free block pool

        let exn =
            Assert.Throws<System.Exception> (fun () -> NativeMemoryPool.readBytes block 0 1 pool |> ignore)

        exn.Message |> shouldContainText "Use-after-free"

    [<Test>]
    let ``Use-after-free is caught on write`` () : unit =
        let block, pool = allocateZeroInitialized 4 NativeMemoryPool.empty
        let pool = NativeMemoryPool.free block pool

        let exn =
            Assert.Throws<System.Exception> (fun () -> NativeMemoryPool.writeBytes block 0 [| 1uy |] pool |> ignore)

        exn.Message |> shouldContainText "Use-after-free"

    [<Test>]
    let ``Use-after-free is caught on tryReadCell`` () : unit =
        let block, pool = allocateZeroInitialized 4 NativeMemoryPool.empty
        let pool = NativeMemoryPool.free block pool

        let exn =
            Assert.Throws<System.Exception> (fun () -> NativeMemoryPool.tryReadCell block 0 pool |> ignore)

        exn.Message |> shouldContainText "Use-after-free"

    [<Test>]
    let ``Use-after-free is caught on writeCell`` () : unit =
        let block, pool = allocateZeroInitialized 4 NativeMemoryPool.empty
        let pool = NativeMemoryPool.free block pool

        let cell = CliType.Numeric (CliNumericType.Int32 0x11223344)

        let exn =
            Assert.Throws<System.Exception> (fun () -> NativeMemoryPool.writeCell block 0 cell pool |> ignore)

        exn.Message |> shouldContainText "Use-after-free"

    [<Test>]
    let ``Freeing a never-allocated handle is rejected`` () : unit =
        let bogus = NativeMemoryBlockId.NativeMemoryBlockId 99

        Assert.Throws<System.Exception> (fun () -> NativeMemoryPool.free bogus NativeMemoryPool.empty |> ignore)
        |> ignore

    [<Test>]
    let ``Double free is rejected`` () : unit =
        let block, pool = allocateZeroInitialized 4 NativeMemoryPool.empty
        let pool = NativeMemoryPool.free block pool

        Assert.Throws<System.Exception> (fun () -> NativeMemoryPool.free block pool |> ignore)
        |> ignore

    [<Test>]
    let ``Freeing one block leaves siblings live`` () : unit =
        let block1, pool = allocateZeroInitialized 4 NativeMemoryPool.empty
        let block2, pool = allocateZeroInitialized 4 pool

        let pool =
            NativeMemoryPool.writeBytes block2 0 [| 0xAAuy ; 0xBBuy ; 0xCCuy ; 0xDDuy |] pool

        let pool = NativeMemoryPool.free block1 pool

        NativeMemoryPool.isLive block1 pool |> shouldEqual false
        NativeMemoryPool.isLive block2 pool |> shouldEqual true

        NativeMemoryPool.readBytes block2 0 4 pool
        |> shouldEqual [| 0xAAuy ; 0xBBuy ; 0xCCuy ; 0xDDuy |]

    [<Test>]
    let ``Re-allocation after free yields a fresh handle`` () : unit =
        let block1, pool = allocateZeroInitialized 4 NativeMemoryPool.empty
        let pool = NativeMemoryPool.free block1 pool
        let block2, _ = allocateZeroInitialized 4 pool

        // Deterministic monotonic IDs: a freed handle is never recycled.
        (block1 = block2) |> shouldEqual false

    [<Test>]
    let ``Uninitialised memory reads as 0xCD before any write`` () : unit =
        let block, pool = allocateUninitialized 4 NativeMemoryPool.empty

        NativeMemoryPool.readBytes block 0 4 pool
        |> shouldEqual [| 0xCDuy ; 0xCDuy ; 0xCDuy ; 0xCDuy |]

    [<Test>]
    let ``Negative size allocation is rejected`` () : unit =
        Assert.Throws<System.Exception> (fun () -> allocateZeroInitialized -1 NativeMemoryPool.empty |> ignore)
        |> ignore

    [<Test>]
    let ``Out-of-range reads and writes fail visibly`` () : unit =
        let block, pool = allocateZeroInitialized 4 NativeMemoryPool.empty

        Assert.Throws<System.Exception> (fun () -> NativeMemoryPool.readBytes block -1 1 pool |> ignore)
        |> ignore

        Assert.Throws<System.Exception> (fun () -> NativeMemoryPool.readBytes block 4 1 pool |> ignore)
        |> ignore

        Assert.Throws<System.Exception> (fun () -> NativeMemoryPool.writeBytes block 3 [| 1uy ; 2uy |] pool |> ignore)
        |> ignore

    [<Test>]
    let ``writeCell keeps the bytes of a cell it overlaps at its tail`` () : unit =
        let block, pool = allocateZeroInitialized 16 NativeMemoryPool.empty

        let pool =
            NativeMemoryPool.writeCell
                block
                4
                (CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim 0x1122334455667788L)))
                pool

        let pool =
            NativeMemoryPool.writeCell
                block
                0
                (CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim 0x0102030405060708L)))
                pool

        NativeMemoryPool.readBytes block 8 8 pool
        |> shouldEqual [| 0x44uy ; 0x33uy ; 0x22uy ; 0x11uy ; 0uy ; 0uy ; 0uy ; 0uy |]

        NativeMemoryPool.tryReadCell block 4 pool |> shouldEqual None

    [<Test>]
    let ``writeCell keeps the zero bytes of a null reference cell it overlaps`` () : unit =
        let block, pool = allocateZeroInitialized 16 NativeMemoryPool.empty
        let pool = NativeMemoryPool.writeCell block 4 (CliType.ObjectRef None) pool

        let pool =
            NativeMemoryPool.writeCell
                block
                0
                (CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim 0x0102030405060708L)))
                pool

        NativeMemoryPool.readBytes block 8 4 pool
        |> shouldEqual [| 0uy ; 0uy ; 0uy ; 0uy |]

        NativeMemoryPool.tryReadCell block 4 pool |> shouldEqual None
        NativeMemoryPool.checkInvariants block pool

    /// One step in the life of a block which is written to and reallocated.
    [<RequireQualifiedAccess>]
    type private ReallocStep =
        /// Write these bytes at this offset, both reduced to fit the block.
        | WriteBytes of offset : int * bytes : byte[]
        /// Store this value as one eight-byte cell, at an offset reduced to fit the block.
        | WriteCell of offset : int * value : int64
        | Reallocate of size : int

    let private genReallocStep : Gen<ReallocStep> =
        Gen.frequency
            [
                2,
                gen {
                    let! offset = Gen.choose (0, 63)
                    let! length = Gen.choose (1, 6)
                    let! bytes = Gen.listOfLength length (Gen.choose (0, 255))
                    return ReallocStep.WriteBytes (offset, bytes |> List.map byte |> Array.ofList)
                }
                2,
                gen {
                    let! offset = Gen.choose (0, 63)
                    let! high = Gen.choose (1, System.Int32.MaxValue)
                    let! low = Gen.choose (1, System.Int32.MaxValue)
                    return ReallocStep.WriteCell (offset, (int64 high <<< 32) ||| int64 low)
                }
                3, Gen.choose (0, 64) |> Gen.map ReallocStep.Reallocate
            ]

    [<RequireQualifiedAccess>]
    type private ReallocShape =
        | GrewZeroedBlock
        | ShrankThenGrew
        | CutACell

    /// The model is the block's bytes in an array.
    [<Test>]
    let ``Reallocating keeps the bytes that fit and leaves the rest uninitialised`` () : unit =
        let seen = System.Collections.Concurrent.ConcurrentDictionary<ReallocShape, unit> ()

        let property (zeroed : bool) (size : int) (steps : ReallocStep list) : unit =
            let unwritten = if zeroed then 0uy else 0xCDuy

            let allocate =
                if zeroed then
                    allocateZeroInitialized
                else
                    allocateUninitialized

            let block, pool = allocate size NativeMemoryPool.empty
            let mutable block = block
            let mutable pool = pool
            let mutable model = Array.create size unwritten
            let mutable hasShrunk = false

            for step in steps do
                match step with
                | ReallocStep.WriteBytes (offset, bytes) ->
                    if bytes.Length <= model.Length then
                        let offset = offset % (model.Length - bytes.Length + 1)
                        pool <- NativeMemoryPool.writeBytes block offset bytes pool
                        Array.blit bytes 0 model offset bytes.Length
                | ReallocStep.WriteCell (offset, value) ->
                    if model.Length >= 8 then
                        let offset = offset % (model.Length - 8 + 1)
                        let cell = CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim value))
                        pool <- NativeMemoryPool.writeCell block offset cell pool
                        Array.blit (CliType.ToBytes cell) 0 model offset 8
                | ReallocStep.Reallocate newSize ->
                    if newSize < model.Length then
                        hasShrunk <- true

                        match NativeMemoryPool.tryFindCellCovering block newSize pool with
                        | Some (cellOffset, _) when cellOffset < newSize -> seen.[ReallocShape.CutACell] <- ()
                        | _ -> ()
                    elif newSize > model.Length then
                        if zeroed then
                            seen.[ReallocShape.GrewZeroedBlock] <- ()

                        if hasShrunk then
                            seen.[ReallocShape.ShrankThenGrew] <- ()

                    let old = block
                    let oldAddress = NativeMemoryPool.tryAddressOf old 0L pool

                    let moved, newPool =
                        NativeMemoryPool.reallocate old NativeBlockAlignment.malloc newSize pool

                    NativeMemoryPool.isLive old newPool |> shouldEqual false
                    NativeMemoryPool.liveBlockCount newPool |> shouldEqual 1

                    (NativeMemoryPool.tryAddressOf moved 0L newPool = oldAddress)
                    |> shouldEqual false

                    block <- moved
                    pool <- newPool

                    model <- Array.init newSize (fun i -> if i < model.Length then model.[i] else 0xCDuy)

                NativeMemoryPool.checkInvariants block pool
                NativeMemoryPool.checkAddressInvariants pool
                NativeMemoryPool.blockSize block pool |> shouldEqual model.Length
                NativeMemoryPool.readBytes block 0 model.Length pool |> shouldEqual model

                NativeMemoryPool.tryReadBytes block 0 model.Length pool
                |> shouldEqual (ValueSome model)

        let cases =
            gen {
                let! zeroed = Gen.elements [ true ; false ]
                let! size = Gen.choose (0, 64)
                let! count = Gen.choose (1, 12)
                let! steps = Gen.listOfLength count genReallocStep
                return zeroed, size, steps
            }

        Check.One (config, Prop.forAll (Arb.fromGen cases) (fun (zeroed, size, steps) -> property zeroed size steps))

        seen.Keys
        |> Set.ofSeq
        |> shouldEqual (
            Set.ofList
                [
                    ReallocShape.GrewZeroedBlock
                    ReallocShape.ShrankThenGrew
                    ReallocShape.CutACell
                ]
        )

    [<Test>]
    let ``Reallocating carries a pointer across, and refuses to cut one`` () : unit =
        let cell =
            CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.FieldHandlePtr 5L))

        let block, pool = allocateUninitialized 16 NativeMemoryPool.empty
        let pool = NativeMemoryPool.writeCell block 8 cell pool

        for size in [ 16 ; 17 ; 40 ] do
            let moved, pool =
                NativeMemoryPool.reallocate block NativeBlockAlignment.malloc size pool

            NativeMemoryPool.tryReadCell moved 8 pool |> shouldEqual (Some cell)

        // Wholly discarded, so nothing of it need have a value.
        let moved, shrunk =
            NativeMemoryPool.reallocate block NativeBlockAlignment.malloc 8 pool

        NativeMemoryPool.readBytes moved 0 8 shrunk
        |> shouldEqual (Array.create 8 0xCDuy)

        for size in 9..15 do
            let exn =
                Assert.Throws<System.Exception> (fun () ->
                    NativeMemoryPool.reallocate block NativeBlockAlignment.malloc size pool
                    |> ignore<NativeMemoryBlockId * NativeMemoryPool>
                )

            exn.Message |> shouldContainText "no byte image to keep"

    [<Test>]
    let ``Reallocating a freed block is rejected`` () : unit =
        let block, pool = allocateUninitialized 4 NativeMemoryPool.empty
        let pool = NativeMemoryPool.free block pool

        let exn =
            Assert.Throws<System.Exception> (fun () ->
                NativeMemoryPool.reallocate block NativeBlockAlignment.malloc 8 pool
                |> ignore<NativeMemoryBlockId * NativeMemoryPool>
            )

        exn.Message |> shouldContainText "Use-after-free"
