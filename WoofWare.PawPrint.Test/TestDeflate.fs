namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Runtime.InteropServices
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `Deflate` against the `deflate` of the framework this test process runs on, call by call.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestDeflate =

    /// The arguments of `deflateInit2`, but for `method`.
    type private Arguments =
        {
            Level : int
            WindowBits : int
            MemLevel : int
            Strategy : int
        }

    /// One call to `deflate`: how much of the unconsumed input it is offered, and how much room for output.
    type private Call =
        {
            OfferedIn : int
            OfferedOut : int
            Flush : DeflateFlush
        }

    let private call (offeredIn : int) (offeredOut : int) (flush : DeflateFlush) : Call =
        {
            OfferedIn = offeredIn
            OfferedOut = offeredOut
            Flush = flush
        }

    /// What a guest can see of one call. `Output` is hexadecimal.
    type private Observed =
        {
            Code : int
            Consumed : int
            Output : string
            Message : string option
        }

    let private build : DeflateBuild =
        if OperatingSystem.IsMacOS () then
            DeflateBuild.Apple
        else
            DeflateBuild.Unix

    let private codeNumber (code : DeflateCode) : int =
        match code with
        | DeflateCode.Ok -> 0
        | DeflateCode.StreamEnd -> 1
        | DeflateCode.StreamError -> -2
        | DeflateCode.BufferError -> -5

    let private flushNumber (flush : DeflateFlush) : int =
        match flush with
        | DeflateFlush.NoFlush -> 0
        | DeflateFlush.Partial -> 1
        | DeflateFlush.Sync -> 2
        | DeflateFlush.Full -> 3
        | DeflateFlush.Finish -> 4
        | DeflateFlush.Block -> 5

    let private parameters (arguments : Arguments) : DeflateParameters =
        match
            DeflateParameters.ofArguments arguments.Level 8 arguments.WindowBits arguments.MemLevel arguments.Strategy
        with
        | DeflateArguments.Valid parameters -> parameters
        | other -> failwith $"expected %A{arguments} to be valid, got %A{other}"

    /// Runs `calls` over `data` on the host and on `Deflate`, comparing each call, and how the stream is then ended. What
    /// each call showed.
    let private compare (arguments : Arguments) (data : byte[]) (calls : Call list) : Observed list =
        let mutable stream = HostZlib.ZStream ()

        HostZlib.deflateInit2 (
            &stream,
            arguments.Level,
            8,
            arguments.WindowBits,
            arguments.MemLevel,
            arguments.Strategy
        )
        |> shouldEqual 0

        let mutable state = parameters arguments |> Deflate.start build
        let observed = ResizeArray<Observed> ()
        // Neither is of length 0, so that no pointer passed is null.
        let input = GCHandle.Alloc (Array.append data [| 0uy |], GCHandleType.Pinned)

        let output =
            Array.zeroCreate<byte> ((calls |> Seq.map _.OfferedOut |> Seq.append [ 0 ] |> Seq.max) + 1)

        let pinned = GCHandle.Alloc (output, GCHandleType.Pinned)

        try
            let mutable offset = 0

            for call in calls do
                let offered = min call.OfferedIn (data.Length - offset)
                stream.NextIn <- input.AddrOfPinnedObject () + nativeint<int> offset
                stream.AvailIn <- uint32<int> offered
                stream.NextOut <- pinned.AddrOfPinnedObject ()
                stream.AvailOut <- uint32<int> call.OfferedOut
                let code = HostZlib.deflate (&stream, flushNumber call.Flush)

                let host =
                    {
                        Code = code
                        Consumed = offered - int<uint32> stream.AvailIn
                        Output = Convert.ToHexString (output, 0, call.OfferedOut - int<uint32> stream.AvailOut)
                        Message =
                            if stream.Msg = 0n then
                                None
                            else
                                Some (Marshal.PtrToStringUTF8 stream.Msg)
                    }

                let mutable nextRead = 0L

                let read (from : int64) (count : int) : ImmutableArray<byte> =
                    from |> shouldEqual nextRead
                    count |> shouldBeGreaterThan 0
                    nextRead <- nextRead + int64<int> count
                    ImmutableArray.Create<byte> (data, offset + int<int64> from, count)

                let before = state

                let outcome =
                    Deflate.run call.Flush read (uint32<int> offered) (uint32<int> call.OfferedOut) before

                nextRead |> shouldEqual outcome.Consumed

                {
                    Code = codeNumber outcome.Code
                    Consumed = int<int64> outcome.Consumed
                    Output = Convert.ToHexString (outcome.Output.AsSpan ())
                    Message = Deflate.message outcome.State
                }
                |> shouldEqual host

                state <- outcome.State
                offset <- offset + host.Consumed
                observed.Add host
        finally
            input.Free ()
            pinned.Free ()

        HostZlib.deflateEnd &stream
        |> shouldEqual (if Deflate.isUnfinished state then -3 else 0)

        List.ofSeq observed

    let private genByte : Gen<byte> = Gen.choose (0, 255) |> Gen.map byte<int>

    /// `length` bytes of one of the textures that a compressor treats differently.
    let private genTexture (length : int) : Gen<byte[]> =
        gen {
            let! seed = Gen.choose (0, Int32.MaxValue)
            let! texture = Gen.choose (0, 10)
            let! first = genByte
            let random = Random seed

            return
                match texture with
                // Incompressible.
                | 0 ->
                    let data = Array.zeroCreate<byte> length
                    random.NextBytes data
                    data
                // Few symbols.
                | 1 -> Array.init length (fun _ -> first + byte<int> (random.Next 5))
                // Runs, short and long.
                | 2
                | 3 ->
                    let odds = if texture = 2 then 3 else 400
                    let mutable value = first

                    Array.init
                        length
                        (fun _ ->
                            if random.Next odds = 0 then
                                value <- byte<int> (random.Next 256)

                            value
                        )
                // Each symbol about 1.6 times as common as the next, so that some have codes as long as there can be.
                | 4 ->
                    Array.init
                        length
                        (fun _ -> first + byte<int> (int<float> (Math.Log (1.0 - random.NextDouble ()) / -0.48)))
                // Compressible by so little that a block is about as long stored as not, because of a few runs, or because
                // of a few bytes that are not there.
                | 5 ->
                    let odds = random.Next (100, 600)
                    let mutable value = first
                    let mutable run = 0

                    Array.init
                        length
                        (fun _ ->
                            if run > 0 then
                                run <- run - 1
                            else
                                value <- byte<int> (random.Next 256)

                                if random.Next odds = 0 then
                                    run <- random.Next 60

                            value
                        )
                | 6 ->
                    let symbols = random.Next (200, 257)
                    Array.init length (fun _ -> byte<int> (random.Next symbols))
                // Repeats of what came before, from as near or as far as there is, with a new byte or a few between them.
                | 7
                | 8 ->
                    let longest = if texture = 7 then 12 else 300
                    let furthest = pown 10 (random.Next (1, 6))
                    let data = Array.zeroCreate<byte> length
                    random.NextBytes data
                    let mutable i = 1

                    while i < length do
                        let distance = 1 + random.Next (min i furthest)

                        for _ in 1 .. random.Next (3, longest) do
                            if i < length then
                                data.[i] <- data.[i - distance]
                                i <- i + 1

                        i <- i + random.Next 4

                    data
                // Copies of the same bytes with a few of them changed, so that two may agree at both ends and not between.
                | 9 ->
                    let original =
                        Array.init (random.Next (20, 300)) (fun _ -> byte<int> (random.Next 256))

                    let odds = random.Next (10, 100)

                    Array.init
                        length
                        (fun i ->
                            if random.Next odds = 0 then
                                first
                            else
                                original.[i % original.Length]
                        )
                // A few words, so that much of it is a repeat of several places, some of them better than others.
                | _ ->
                    let words =
                        Array.init
                            (random.Next (2, 20))
                            (fun _ -> Array.init (random.Next (1, 9)) (fun _ -> byte<int> (random.Next 4)))

                    Seq.initInfinite (fun _ -> words.[random.Next words.Length])
                    |> Seq.collect id
                    |> Seq.take length
                    |> Array.ofSeq
        }

    let private genData : Gen<byte[]> =
        gen {
            let! ceiling = Gen.frequency [ 3, Gen.constant 60 ; 4, Gen.constant 3000 ; 3, Gen.constant 150000 ]
            let! parts = Gen.choose (1, 3)
            let! lengths = Gen.listOfLength parts (Gen.choose (0, ceiling / parts))
            let! textures = lengths |> List.map genTexture |> Gen.sequenceToList
            return Array.concat textures
        }

    /// Level 0, at which the strategy does not matter.
    let private genStoring : Gen<int * int> =
        Gen.zip (Gen.constant 0) (Gen.choose (0, 4))

    /// The level and strategy of each other way to compress that is implemented. With two of the strategies the level matters
    /// to no more than the header.
    let private genCompressing : Gen<int * int> =
        Gen.frequency
            [
                1, Gen.zip (Gen.constant 1) (Gen.elements [ 0 ; 1 ; 4 ])
                3, Gen.zip (Gen.constant 2) (Gen.elements [ 0 ; 1 ; 4 ; 4 ])
                3, Gen.zip (Gen.elements [ 3 ; 4 ]) (Gen.elements [ 0 ; 1 ; 4 ])
                4, Gen.zip (Gen.elements [ -1 ; 5 ; 6 ]) (Gen.elements [ 0 ; 1 ; 4 ])
                1, Gen.zip (Gen.elements [ -1 ; 1 ; 6 ; 9 ]) (Gen.constant 2)
                1, Gen.zip (Gen.elements [ -1 ; 1 ; 6 ; 9 ]) (Gen.constant 3)
            ]

    let private genArguments : Gen<Arguments> =
        gen {
            let! level, strategy = Gen.frequency [ 1, genStoring ; 8, genCompressing ]
            let! bits = Gen.frequency [ 2, Gen.constant 15 ; 2, Gen.choose (9, 14) ]
            let! windowBits = Gen.frequency [ 3, Gen.constant -bits ; 3, Gen.elements [ bits ; bits + 16 ; 8 ] ]
            let! memLevel = Gen.frequency [ 2, Gen.constant 8 ; 3, Gen.choose (1, 9) ]

            return
                {
                    Level = level
                    WindowBits = windowBits
                    MemLevel = memLevel
                    Strategy = strategy
                }
        }

    let private genFlush : Gen<DeflateFlush> =
        Gen.elements
            [
                DeflateFlush.Block
                DeflateFlush.Partial
                DeflateFlush.Sync
                DeflateFlush.Full
                DeflateFlush.Finish
            ]

    let private genCalls : Gen<Call list> =
        gen {
            let! inCeiling = Gen.elements [ 1 ; 20 ; 1000 ; 40000 ; 200000 ]
            let! outCeiling = Gen.elements [ 1 ; 8 ; 1000 ; 40000 ; 200000 ]
            let! flushOdds = Gen.elements [ 1 ; 10 ]

            let genCall =
                gen {
                    let! offeredIn = Gen.choose (0, inCeiling)
                    let! offeredOut = Gen.choose (0, outCeiling)
                    let! flush = Gen.frequency [ 10, Gen.constant DeflateFlush.NoFlush ; flushOdds, genFlush ]

                    return
                        {
                            OfferedIn = offeredIn
                            OfferedOut = offeredOut
                            Flush = flush
                        }
                }

            return! Gen.listOfLength 30 genCall
        }

    /// Ends any stream here, from wherever it has got to, and then asks an ended one for more.
    let private ending : Call list =
        let finish =
            {
                OfferedIn = Int32.MaxValue
                OfferedOut = 400000
                Flush = DeflateFlush.Finish
            }

        // A stream that was told to finish before all the input was offered takes no more of it, and answers any with an
        // error, so the later calls offer none.
        [
            finish
            { finish with
                OfferedIn = 0
            }
            { finish with
                OfferedIn = 0
            }
            { finish with
                OfferedIn = 0
                Flush = DeflateFlush.Sync
            }
        ]

    [<Test>]
    let ``a stream is compressed as on the host, however it is divided`` () : unit =
        let property (cover : string -> unit) ((arguments : Arguments, data : byte[]), calls : Call list) : unit =
            let observed = compare arguments data (calls @ ending)

            // The stream did end, so there was nothing that this did not compare.
            observed.[observed.Length - 2].Code |> shouldEqual 1

            let method =
                match arguments.Level, arguments.Strategy with
                | 0, _ -> "stored"
                | _, 2 -> "huffman"
                | _, 3 -> "runs"
                | 1, _ -> "quick"
                | 2, 4 -> "fast, fixed codes"
                | 2, _ -> "fast"
                | (3 | 4), _ -> "medium"
                | _ -> "medium, looking ahead"

            for call, result in List.zip calls (List.take calls.Length observed) do
                cover $"%s{method} %O{call.Flush} %d{result.Code}"

            if arguments.WindowBits < 0 then
                let first = observed |> Seq.map _.Output |> Seq.tryFind (fun output -> output <> "")

                match first with
                | Some output ->
                    cover $"%s{method} block %d{Convert.ToByte (output.Substring (0, 2), 16) >>> 1 &&& 3uy}"
                | None -> ()

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 1000)
                (Arb.fromGen (Gen.zip (Gen.zip genArguments genData) genCalls))
                property

        for method in
            [
                "stored"
                "huffman"
                "runs"
                "quick"
                "fast"
                "fast, fixed codes"
                "medium"
                "medium, looking ahead"
            ] do
            for flush in [ "NoFlush" ; "Block" ; "Partial" ; "Sync" ; "Full" ; "Finish" ] do
                for code in [ 0 ; -5 ] do
                    coverage.Count $"%s{method} %s{flush} %d{code}" |> shouldBeGreaterThan 10

            coverage.Count $"%s{method} Finish 1" |> shouldBeGreaterThan 10

        for method in [ "huffman" ; "runs" ; "fast" ; "medium" ; "medium, looking ahead" ] do
            for kind in 0..2 do
                coverage.Count $"%s{method} block %d{kind}" |> shouldBeGreaterThan 5

        coverage.Count "fast, fixed codes block 0" |> shouldBeGreaterThan 5
        coverage.Count "fast, fixed codes block 1" |> shouldBeGreaterThan 5
        coverage.Count "fast, fixed codes block 2" |> shouldEqual 0

    /// Every size that the compressor compares with another is small with a window of 512 bytes, and the input and the room
    /// offered here are mostly within a few bytes of one.
    [<TestCase true>]
    [<TestCase false>]
    let ``a stream is compressed as on the host, at the edges of its buffers`` (storing : bool) : unit =
        let genNear : Gen<int> =
            Gen.oneof
                [
                    Gen.choose (0, 12)
                    // How much a small block holds, then its buffer, and then the window.
                    Gen.choose (120, 135)
                    Gen.choose (250, 270)
                    Gen.choose (500, 520)
                    Gen.choose (755, 770)
                    Gen.choose (1010, 1030)
                    Gen.choose (0, 1100)
                ]

        let genCase =
            gen {
                let! level, strategy = if storing then genStoring else genCompressing
                let! memLevel = Gen.choose (1, 2)
                let! texture = genTexture 6000

                let! calls =
                    gen {
                        let! offeredIn = genNear
                        let! offeredOut = Gen.oneof [ genNear ; Gen.constant 5000 ]
                        let! flush = Gen.frequency [ 4, Gen.constant DeflateFlush.NoFlush ; 1, genFlush ]

                        return
                            {
                                OfferedIn = offeredIn
                                OfferedOut = offeredOut
                                Flush = flush
                            }
                    }
                    |> Gen.listOfLength 10

                return
                    {
                        Level = level
                        WindowBits = -9
                        MemLevel = memLevel
                        Strategy = strategy
                    },
                    texture,
                    calls
            }

        let property (arguments : Arguments, data : byte[], calls : Call list) : unit =
            compare arguments data (calls @ ending) |> ignore<Observed list>

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 6000, Prop.forAll (Arb.fromGen genCase) property)

    /// Each partial flush leaves two more bits that do not fill a byte, and how many there are decides whether a stored
    /// block's header fits.
    [<Test>]
    let ``a block is begun as on the host, whatever bits are left before it`` () : unit =
        for level, strategy in [ 0, 0 ; 6, 2 ; 6, 3 ; 1, 0 ; 2, 0 ; 6, 0 ] do
            let arguments =
                {
                    Level = level
                    WindowBits = -15
                    MemLevel = 1
                    Strategy = strategy
                }

            for partialFlushes in 0..4 do
                // A flush is worth doing again after a call that asked for less, though that one had nothing to do.
                let before =
                    List.replicate partialFlushes [ call 0 100 DeflateFlush.Partial ; call 0 100 DeflateFlush.NoFlush ]
                    |> List.concat

                for offeredOut in 1..16 do
                    for flush in [ DeflateFlush.NoFlush ; DeflateFlush.Sync ; DeflateFlush.Finish ] do
                        for offeredIn in [ 0 ; 1 ; 4 ; 600 ] do
                            before @ [ call offeredIn offeredOut flush ] @ ending
                            |> compare arguments (Array.init 600 byte<int>)
                            |> ignore<Observed list>

    /// zlib's fastest level looks at the latest place with a hash and no other, so it misses a repeat if a later place has
    /// been given that hash. It indexes a place by four bytes, of which the last may not have come. Here there are 700
    /// literals, but that four of them from 600 are a repeat from 10. They are also the bytes from `place` when one more
    /// has come after the first call, where the fourth has not and what is there is zero.
    ///
    /// After the first call the first case has a byte left and nothing to index, because the output held was full. The second
    /// has no byte left, and the last two to index.
    [<TestCase(505, 1, 503, true)>]
    [<TestCase(500, 5000, 498, false)>]
    let ``a place is indexed as soon as on the host``
        (offeredIn : int, offeredOut : int, place : int, isFound : bool)
        : unit
        =
        let random = Random 1
        // The fixed code gives each of these 8 bits.
        let data = Array.init 700 (fun _ -> byte<int> (random.Next (1, 144)))
        let repeated = [| data.[place] ; data.[place + 1] ; data.[place + 2] ; 0uy |]
        Array.blit repeated 0 data 10 4
        Array.blit repeated 0 data 600 4

        let arguments =
            {
                Level = 1
                WindowBits = -15
                MemLevel = 1
                Strategy = 0
            }

        let observed =
            [
                call offeredIn offeredOut DeflateFlush.Sync
                call 1 1000 DeflateFlush.NoFlush
            ]
            @ ending
            |> compare arguments data

        observed.[0].Consumed |> shouldEqual offeredIn

        // A block has a header of 3 bits and an end of 7. The repeat takes 20.
        let bytes (bits : int) : int = (bits + 7) / 8

        let expected =
            if isFound then
                bytes (2 * (3 + 7) + 8 * (data.Length - 4) + 20)
            else
                // The flush was not cut short, so it added an empty stored block.
                bytes (3 + 8 * offeredIn + 7 + 3)
                + 4
                + bytes (3 + 8 * (data.Length - offeredIn) + 7)

        observed
        |> List.sumBy (fun call -> call.Output.Length / 2)
        |> shouldEqual expected

    /// What zlib finds one repeat ahead is indexed at once, and forgotten if the call then ends. Its places are indexed again
    /// by the next call, and so a place can come to be before itself in the chain. zlib notices that only straight after a
    /// place that looked better than those before it, and otherwise takes the place to be a repeat of itself, and gives up
    /// what it had found.
    ///
    /// Here `x :: repeated` occurs, then `repeated @ after`, and then `x :: repeated @ after`, where the second repeat is
    /// moved back over all of the first but `x`. For one length of `padding`, `x` fills the block, and the call ends for want
    /// of room. The three places in `repeated` where `four` begins are then the ones indexed again, and the third is a longer
    /// repeat of the second than of the first.
    [<TestCase 5>]
    [<TestCase 6>]
    let ``a place that was indexed and forgotten is treated as on the host`` (level : int) : unit =
        let arguments =
            {
                Level = level
                WindowBits = -15
                MemLevel = 1
                Strategy = 0
            }

        let four = [ 1uy ; 2uy ; 3uy ; 4uy ]
        let repeated = four @ [ 5uy ] @ four @ [ 6uy ] @ four @ [ 6uy ; 7uy ]
        let after = [ 8uy .. 15uy ]
        let x = 16uy
        // The block that it fills has room for 127 symbols.
        for padding in 0..127 do
            let random = Random padding

            let junk (count : int) : byte list =
                List.init count (fun _ -> byte<int> (random.Next (32, 256)))

            let data =
                [
                    junk padding
                    x :: repeated
                    junk 1
                    repeated @ after
                    junk 1
                    x :: repeated @ after
                    junk 600
                ]
                |> List.concat
                |> Array.ofList

            call data.Length 10 DeflateFlush.NoFlush :: ending
            |> compare arguments data
            |> ignore<Observed list>

    /// `None` for arguments that only the host implements.
    let private isAccepted (arguments : Arguments) (method : int) : bool option =
        match
            DeflateParameters.ofArguments
                arguments.Level
                method
                arguments.WindowBits
                arguments.MemLevel
                arguments.Strategy
        with
        | DeflateArguments.Valid _ -> Some true
        | DeflateArguments.Invalid -> Some false
        | DeflateArguments.Unimplemented _ -> None

    [<Test>]
    let ``the arguments that the host refuses are refused`` () : unit =
        let extremes = [ Int32.MinValue ; Int32.MaxValue ]

        let check (arguments : Arguments) (method : int) : unit =
            let mutable stream = HostZlib.ZStream ()

            let code =
                HostZlib.deflateInit2 (
                    &stream,
                    arguments.Level,
                    method,
                    arguments.WindowBits,
                    arguments.MemLevel,
                    arguments.Strategy
                )

            HostZlib.deflateEnd &stream |> ignore<int>

            if code <> 0 then
                code |> shouldEqual -2

            match isAccepted arguments method with
            | Some accepted -> accepted |> shouldEqual (code = 0)
            | None -> code |> shouldEqual 0

        for windowBits in [ -18 .. 34 ] @ extremes do
            for memLevel in [ -1 ; 0 ; 1 ; 9 ; 10 ] @ extremes do
                for level in [ -2 .. 1 ] @ [ 9 ; 10 ] @ extremes do
                    for strategy in [ -1 .. 5 ] @ extremes do
                        let arguments =
                            {
                                Level = level
                                WindowBits = windowBits
                                MemLevel = memLevel
                                Strategy = strategy
                            }

                        check arguments 8

        for method in [ 0 ; 7 ; 9 ] @ extremes do
            check
                {
                    Level = 0
                    WindowBits = 15
                    MemLevel = 8
                    Strategy = 0
                }
                method

    [<Test>]
    let ``every level that searches further for a better match is refused, and says so`` () : unit =
        for level in 7..9 do
            for strategy in [ 0 ; 1 ; 4 ] do
                DeflateParameters.ofArguments level 8 15 8 strategy
                |> shouldEqual (DeflateArguments.Unimplemented $"level %d{level} with strategy %d{strategy}")

    /// The numbers of zlib.h, and those on either side of them.
    [<Test>]
    let ``flushes are numbered as zlib numbers them`` () : unit =
        for number in -2 .. 8 do
            match DeflateFlush.ofInt number with
            | Some flush ->
                (number >= 0 && number <= 5) |> shouldEqual true
                flushNumber flush |> shouldEqual number
            | None -> (number < 0 || number > 5) |> shouldEqual true

    /// zlib never gives a code fewer than two symbols (`build_tree`): it adds the first that it can from 0, 1 and 2.
    [<TestCase("", "0 1", 1)>]
    [<TestCase("0", "0 1", 1)>]
    [<TestCase("1", "1 2", 2)>]
    [<TestCase("2", "0 2", 2)>]
    [<TestCase("7", "0 7", 7)>]
    let ``a code of fewer than two symbols is given two`` (occurring : string, coded : string, last : int) : unit =
        let parse (symbols : string) : int list =
            symbols.Split (' ', StringSplitOptions.RemoveEmptyEntries)
            |> Seq.map int<string>
            |> List.ofSeq

        let frequencies =
            Array.init 30 (fun symbol -> if List.contains symbol (parse occurring) then 9 else 0)

        let lengths, lastSymbol =
            DeflateHuffman.codeLengths 15 (ImmutableArray.CreateRange frequencies)

        lastSymbol |> shouldEqual last

        lengths
        |> List.ofSeq
        |> shouldEqual (List.init 30 (fun symbol -> if List.contains symbol (parse coded) then 1 else 0))

    /// A run fills an outcome's arrays afresh, so an old state can be run again.
    [<Test>]
    let ``running a state leaves it as it was`` () : unit =
        let property ((arguments : Arguments, data : byte[]), calls : Call list) : unit =
            let run (state : DeflateState, offset : int) (call : Call) : (DeflateState * int) * string =
                let offered = min call.OfferedIn (data.Length - offset)

                let read (from : int64) (count : int) : ImmutableArray<byte> =
                    ImmutableArray.Create<byte> (data, offset + int<int64> from, count)

                let outcome =
                    Deflate.run call.Flush read (uint32<int> offered) (uint32<int> call.OfferedOut) state

                (outcome.State, offset + int<int64> outcome.Consumed), Convert.ToHexString (outcome.Output.AsSpan ())

            let start = Deflate.start build (parameters arguments), 0

            let outputs, _ =
                List.mapFold (fun state call -> run state call |> fun (s, o) -> o, s) start calls

            let states = calls |> List.scan (fun state call -> run state call |> fst) start

            for state, call, output in List.zip3 (List.take calls.Length states) calls outputs do
                run state call |> snd |> shouldEqual output

        Check.One (
            Config.QuickThrowOnFailure.WithMaxTest 100,
            Prop.forAll (Arb.fromGen (Gen.zip (Gen.zip genArguments genData) genCalls)) property
        )
