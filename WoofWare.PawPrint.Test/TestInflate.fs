namespace WoofWare.PawPrint.Test

open System
open System.Buffers
open System.Collections.Immutable
open System.Runtime.InteropServices
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// The zlib entry points of the framework this test process runs on.
[<RequireQualifiedAccess>]
module private HostZlib =
    /// `PAL_ZStream`.
    [<Struct ; StructLayout(LayoutKind.Sequential)>]
    type ZStream =
        val mutable NextIn : nativeint
        val mutable NextOut : nativeint
        val mutable Msg : nativeint
        val mutable InternalState : nativeint
        val mutable AvailIn : uint32
        val mutable AvailOut : uint32

    [<DllImport("libSystem.IO.Compression.Native", EntryPoint = "CompressionNative_DeflateInit2_")>]
    extern int deflateInit2(ZStream& stream, int level, int method, int windowBits, int memLevel, int strategy)

    [<DllImport("libSystem.IO.Compression.Native", EntryPoint = "CompressionNative_Deflate")>]
    extern int deflate(ZStream& stream, int flush)

    [<DllImport("libSystem.IO.Compression.Native", EntryPoint = "CompressionNative_DeflateEnd")>]
    extern int deflateEnd(ZStream& stream)

    [<DllImport("libSystem.IO.Compression.Native", EntryPoint = "CompressionNative_InflateInit2_")>]
    extern int inflateInit2(ZStream& stream, int windowBits)

    [<DllImport("libSystem.IO.Compression.Native", EntryPoint = "CompressionNative_Inflate")>]
    extern int inflate(ZStream& stream, int flush)

    [<DllImport("libSystem.IO.Compression.Native", EntryPoint = "CompressionNative_InflateReset2_")>]
    extern int inflateReset2(ZStream& stream, int windowBits)

    [<DllImport("libSystem.IO.Compression.Native", EntryPoint = "CompressionNative_InflateEnd")>]
    extern int inflateEnd(ZStream& stream)

    /// `data` compressed whole.
    let compress (level : int) (windowBits : int) (memLevel : int) (strategy : int) (data : byte[]) : byte[] =
        let mutable stream = ZStream ()

        deflateInit2 (&stream, level, 8, windowBits, memLevel, strategy)
        |> shouldEqual 0

        try
            let output = Array.zeroCreate<byte> (data.Length * 2 + 1000)
            let input = GCHandle.Alloc (data, GCHandleType.Pinned)
            let pinned = GCHandle.Alloc (output, GCHandleType.Pinned)

            try
                stream.NextIn <- input.AddrOfPinnedObject ()
                stream.AvailIn <- uint32<int> data.Length
                stream.NextOut <- pinned.AddrOfPinnedObject ()
                stream.AvailOut <- uint32<int> output.Length
                deflate (&stream, 4) |> shouldEqual 1
                output.[.. output.Length - int<uint32> stream.AvailOut - 1]
            finally
                input.Free ()
                pinned.Free ()
        finally
            deflateEnd &stream |> ignore<int>

/// `Inflate` against the `inflate` of the framework this test process runs on, call by call.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestInflate =

    /// What a guest can see of one call.
    type private Observed =
        {
            Code : int
            Consumed : int
            Output : string
            Message : string option
        }

    /// One call to `inflate`: how much of the unconsumed input it is offered, and how much room for output.
    type private Call =
        {
            OfferedIn : int
            OfferedOut : int
            Finish : bool
        }

    let private codeNumber (code : InflateCode) : int =
        match code with
        | InflateCode.Ok -> 0
        | InflateCode.StreamEnd -> 1
        | InflateCode.NeedDictionary -> 2
        | InflateCode.DataError -> -3
        | InflateCode.BufferError -> -5

    /// Runs each `calls` over its `data` on the host, and on `Inflate`, comparing each call. One host stream reads
    /// them all, reset to each `windowBits` in turn, wherever the last was left. What each call showed.
    let private compareInTurn (streams : (int * byte[] * Call list) list) : Observed list =
        let mutable stream = HostZlib.ZStream ()
        let observed = ResizeArray<Observed> ()

        try
            for index, (windowBits, data, calls) in List.indexed streams do
                if index = 0 then
                    HostZlib.inflateInit2 (&stream, windowBits) |> shouldEqual 0
                else
                    HostZlib.inflateReset2 (&stream, windowBits) |> shouldEqual 0

                stream.Msg |> shouldEqual 0n

                // Never of length 0, so that no pointer passed is null.
                let input = GCHandle.Alloc (Array.append data [| 0uy |], GCHandleType.Pinned)

                try
                    let mutable state =
                        InflateParameters.ofWindowBits windowBits |> Option.get |> Inflate.start

                    let mutable offset = 0

                    for call in calls do
                        let offered = min call.OfferedIn (data.Length - offset)
                        // Rented, because the tests between them offer several gigabytes. What is past the end of
                        // the output offered, or in it before the call, is not looked at.
                        let output = ArrayPool<byte>.Shared.Rent (call.OfferedOut + 1)
                        let pinned = GCHandle.Alloc (output, GCHandleType.Pinned)

                        let host =
                            try
                                stream.NextIn <- input.AddrOfPinnedObject () + nativeint<int> offset
                                stream.AvailIn <- uint32<int> offered
                                stream.NextOut <- pinned.AddrOfPinnedObject ()
                                stream.AvailOut <- uint32<int> call.OfferedOut
                                let code = HostZlib.inflate (&stream, (if call.Finish then 4 else 0))
                                let written = call.OfferedOut - int<uint32> stream.AvailOut

                                {
                                    Code = code
                                    Consumed = offered - int<uint32> stream.AvailIn
                                    Output = Convert.ToHexString (output, 0, written)
                                    Message =
                                        if stream.Msg = 0n then
                                            None
                                        else
                                            Some (Marshal.PtrToStringUTF8 stream.Msg)
                                }
                            finally
                                pinned.Free ()
                                ArrayPool<byte>.Shared.Return output

                        let mutable nextRead = 0L

                        let read (i : int64) : byte =
                            i |> shouldEqual nextRead
                            nextRead <- nextRead + 1L
                            data.[offset + int<int64> i]

                        let outcome =
                            Inflate.run call.Finish read (uint32<int> offered) (uint32<int> call.OfferedOut) state

                        nextRead |> shouldEqual outcome.Consumed

                        {
                            Code = codeNumber outcome.Code
                            Consumed = int<int64> outcome.Consumed
                            Output = Convert.ToHexString (outcome.Output.AsSpan ())
                            Message = Inflate.message outcome.State
                        }
                        |> shouldEqual host

                        state <- outcome.State
                        offset <- offset + host.Consumed
                        observed.Add host
                finally
                    input.Free ()

            List.ofSeq observed
        finally
            HostZlib.inflateEnd &stream |> ignore<int>

    /// `compareInTurn` of one stream.
    let private compare (windowBits : int) (data : byte[]) (calls : Call list) : Observed list =
        compareInTurn [ windowBits, data, calls ]

    let private genByte : Gen<byte> = Gen.choose (0, 255) |> Gen.map byte<int>

    /// Data of every texture the compressor treats differently: incompressible, few symbols, long runs, and
    /// repeats of itself from far back.
    let private genData : Gen<byte[]> =
        gen {
            let! length =
                Gen.frequency
                    [
                        3, Gen.choose (0, 60)
                        3, Gen.choose (0, 3000)
                        1, Gen.choose (30000, 70000)
                    ]

            let! seed = Gen.choose (0, Int32.MaxValue)
            let! texture = Gen.choose (0, 3)
            let random = Random seed

            return
                match texture with
                | 0 ->
                    let data = Array.zeroCreate<byte> length
                    random.NextBytes data
                    data
                | 1 -> Array.init length (fun _ -> byte<int> (random.Next 5))
                | 2 ->
                    let mutable value = 0uy

                    Array.init
                        length
                        (fun _ ->
                            if random.Next 100 = 0 then
                                value <- byte<int> (random.Next 256)

                            value
                        )
                | _ ->
                    let block = Array.zeroCreate<byte> (random.Next (1, 40000))
                    random.NextBytes block
                    Array.init length (fun i -> block.[i % block.Length])
        }

    /// The window sizes each format is written with, and one the inflater may be given to read it.
    let private genWindowBits : Gen<int * int> =
        gen {
            let! bits = Gen.frequency [ 3, Gen.constant 15 ; 1, Gen.choose (9, 14) ]
            let! readBits = Gen.frequency [ 3, Gen.constant bits ; 1, Gen.choose (bits, 15) ; 1, Gen.choose (8, 15) ]
            let! format = Gen.choose (0, 4)

            return
                match format with
                | 0 -> -bits, -readBits
                | 1 -> bits, readBits
                | 2 -> bits + 16, readBits + 16
                | 3 -> bits, readBits + 32
                | _ -> bits + 16, readBits + 32
        }

    let private genStream : Gen<int * byte[]> =
        gen {
            let! writeBits, readBits = genWindowBits
            let! level = Gen.choose (0, 9)
            let! memLevel = Gen.elements [ 1 ; 8 ; 9 ]
            let! strategy = Gen.choose (0, 4)
            let! data = genData
            let! trailing = Gen.frequency [ 3, Gen.constant [||] ; 1, Gen.arrayOfLength 5 genByte ]
            return readBits, Array.append (HostZlib.compress level writeBits memLevel strategy data) trailing
        }

    /// Calls enough to get through any stream here, or nearly.
    let private genCalls : Gen<Call list> =
        gen {
            let! inCeiling = Gen.elements [ 1 ; 20 ; 1000 ; 100000 ]
            let! outCeiling = Gen.elements [ 1 ; 20 ; 1000 ; 100000 ]

            let genCall =
                gen {
                    let! offeredIn = Gen.choose (0, inCeiling)
                    let! offeredOut = Gen.choose (0, outCeiling)
                    let! finish = Gen.frequency [ 9, Gen.constant false ; 1, Gen.constant true ]

                    return
                        {
                            OfferedIn = offeredIn
                            OfferedOut = offeredOut
                            Finish = finish
                        }
                }

            return! Gen.listOfLength 60 genCall
        }

    let private whole : Call =
        {
            OfferedIn = Int32.MaxValue
            OfferedOut = 100000
            Finish = false
        }

    let private ended (observed : Observed list) : bool = (List.last observed).Code = 1

    [<Test>]
    let ``a valid stream inflates as on the host, however it is divided`` () : unit =
        let property (cover : bool -> unit) ((readBits : int, stream : byte[]), calls : Call list) : unit =
            compare readBits stream (calls @ [ whole ; whole ]) |> ended |> cover

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 400)
                (Arb.fromGen (Gen.zip genStream genCalls))
                property

        coverage.Count true |> shouldBeGreaterThan 200

    [<Test>]
    let ``a corrupted stream fails as on the host`` () : unit =
        let genCorrupted =
            gen {
                let! readBits, stream = genStream

                let! flips =
                    Gen.choose (1, 3)
                    >>= fun count ->
                        // Most of what can go wrong is in the headers.
                        Gen.listOfLength
                            count
                            (Gen.zip
                                (Gen.oneof
                                    [
                                        Gen.choose (0, min 100 (stream.Length - 1))
                                        Gen.choose (0, stream.Length - 1)
                                    ])
                                (Gen.choose (0, 7)))

                let corrupted = Array.copy stream

                for index, bit in flips do
                    corrupted.[index] <- corrupted.[index] ^^^ (1uy <<< bit)

                return readBits, corrupted
            }

        let property (cover : string -> unit) ((readBits : int, stream : byte[]), calls : Call list) : unit =
            compare readBits stream (calls @ [ whole ; whole ])
            |> List.choose _.Message
            |> List.tryHead
            |> Option.iter cover

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 1500)
                (Arb.fromGen (Gen.zip genCorrupted genCalls))
                property

        for message in
            [
                "incorrect header check"
                "invalid block type"
                "invalid stored block lengths"
                "invalid code lengths set"
                "invalid distance too far back"
                "incorrect data check"
            ] do
            coverage.Count message |> shouldBeGreaterThan 0

    /// Bits written lowest first, as deflate packs everything but its Huffman codes.
    let private pack (fields : (int * int) list) : byte[] =
        let bits =
            fields
            |> List.collect (fun (value, count) -> List.init count (fun i -> (value >>> i) &&& 1))
            |> Array.ofList

        Array.init
            ((bits.Length + 7) / 8)
            (fun i ->
                Seq.init
                    8
                    (fun j ->
                        if i * 8 + j < bits.Length then
                            bits.[i * 8 + j] <<< j
                        else
                            0
                    )
                |> Seq.sum
                |> byte<int>
            )

    /// Dynamic blocks whose tables are made up, which a compressor never writes and bit flips rarely reach.
    [<Test>]
    let ``made-up dynamic blocks are read as on the host`` () : unit =
        let genBlock =
            gen {
                let! literalLengths = Gen.choose (0, 31)
                let! distances = Gen.choose (0, 31)
                let! codeLengths = Gen.choose (0, 15)
                // Complete codes over few symbols, all zero, or anything.
                let! lengths =
                    Gen.frequency
                        [
                            3, Gen.constant (List.replicate (codeLengths + 4) 0)
                            3,
                            Gen.shuffle [| 1 ; 2 ; 2 |]
                            |> Gen.map (fun chosen ->
                                List.init (codeLengths + 4) (fun i -> if i >= 1 && i <= 3 then chosen.[i - 1] else 0)
                            )
                            3,
                            Gen.shuffle [| 1 ; 2 ; 3 ; 3 |]
                            |> Gen.map (fun chosen ->
                                List.init
                                    (codeLengths + 4)
                                    (fun i ->
                                        match i with
                                        | 0 -> chosen.[0]
                                        | 2 -> chosen.[1]
                                        | 3 -> chosen.[2]
                                        | i when i = codeLengths + 3 -> chosen.[3]
                                        | _ -> 0
                                    )
                            )
                            1, Gen.listOfLength (codeLengths + 4) (Gen.choose (0, 7))
                        ]

                let! rest = Gen.arrayOfLength 200 genByte

                return
                    pack (
                        [ 1, 1 ; 2, 2 ; literalLengths, 5 ; distances, 5 ; codeLengths, 4 ]
                        @ (lengths |> List.map (fun length -> length, 3))
                        @ (rest |> List.ofArray |> List.map (fun b -> int<byte> b, 8))
                    )
            }

        let property (cover : string -> unit) (stream : byte[], calls : Call list) : unit =
            compare -15 stream (calls @ [ whole ; whole ])
            |> List.choose _.Message
            |> List.tryHead
            |> Option.iter cover

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 3000)
                (Arb.fromGen (Gen.zip genBlock genCalls))
                property

        for message in
            [
                "too many length or distance symbols"
                "invalid code lengths set"
                "invalid bit length repeat"
                "invalid code -- missing end-of-block"
                "invalid literal/lengths set"
            ] do
            coverage.Count message |> shouldBeGreaterThan 0

    /// The fixed code's reserved symbols: length symbols 286 and 287, and distance symbols 30 and 31.
    [<Test>]
    let ``every bit pattern that opens a fixed block is read as on the host`` () : unit =
        for bits = 0 to 0xFFFF do
            compare -15 (pack [ 3, 3 ; bits, 16 ; 0, 40 ]) [ whole ]
            |> ignore<Observed list>

    /// Every optional field of the header (RFC 1952 section 2.3.1), which `deflate` never writes here.
    [<Test>]
    let ``every gzip header is read as on the host`` () : unit =
        let body = HostZlib.compress 6 -15 8 0 "some data"B

        let trailer =
            Array.append
                (BitConverter.GetBytes (Crc32.update (ImmutableArray.CreateRange "some data"B) 0u))
                (BitConverter.GetBytes 9u)

        let genHeader =
            gen {
                let! flags = Gen.frequency [ 9, Gen.choose (0, 31) ; 1, Gen.choose (0, 255) ]
                let! fixedFields = Gen.arrayOfLength 6 genByte
                // Long enough, sometimes, to need both bytes of the length.
                let! extraLength = Gen.frequency [ 2, Gen.choose (0, 20) ; 1, Gen.choose (256, 600) ]
                let! extra = Gen.arrayOfLength extraLength genByte
                let! nameLength = Gen.choose (0, 10)
                let! crcIsRight = Gen.frequency [ 3, Gen.constant true ; 1, Gen.constant false ]

                let header =
                    [|
                        yield! [| 0x1fuy ; 0x8buy ; 8uy ; byte<int> flags |]
                        yield! fixedFields

                        if flags &&& 4 <> 0 then
                            yield byte<int> extra.Length
                            yield byte<int> (extra.Length >>> 8)
                            yield! extra

                        if flags &&& 8 <> 0 then
                            yield! Array.create nameLength 65uy
                            yield 0uy

                        if flags &&& 16 <> 0 then
                            yield! Array.create nameLength 66uy
                            yield 0uy
                    |]

                let crc = Crc32.update (ImmutableArray.CreateRange header) 0u

                let crcField =
                    if flags &&& 2 = 0 then
                        [||]
                    elif crcIsRight then
                        [| byte<uint32> crc ; byte<uint32> (crc >>> 8) |]
                    else
                        [| byte<uint32> crc + 1uy ; byte<uint32> (crc >>> 8) |]

                return Array.concat [ header ; crcField ; body ; trailer ]
            }

        let property (cover : string -> unit) (stream : byte[], calls : Call list) : unit =
            let observed = compare 31 stream (calls @ [ whole ; whole ])

            if ended observed then
                cover "ended"

            observed |> List.choose _.Message |> List.tryHead |> Option.iter cover

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 600)
                (Arb.fromGen (Gen.zip genHeader genCalls))
                property

        coverage.Count "ended" |> shouldBeGreaterThan 200
        coverage.Count "header crc mismatch" |> shouldBeGreaterThan 20
        coverage.Count "unknown header flags set" |> shouldBeGreaterThan 10

    /// A Huffman code of `count` bits, which is packed highest bit first, and so is written here reversed.
    let private reverse (count : int) (value : int) : int * int =
        Seq.init count (fun i -> ((value >>> i) &&& 1) <<< (count - 1 - i)) |> Seq.sum, count

    /// The one incomplete code zlib accepts: a single symbol, of one bit. Here it is end-of-block, so the block is empty.
    [<Test>]
    let ``a literal code of only end-of-block is read as on the host`` () : unit =
        // The bit after the tables, and what it makes of a block whose distance code has no symbols or one.
        for bit, expected in [ 0, (1, None) ; 1, (-3, Some "invalid literal/length code") ] do
            for distanceLength in [ 0 ; 1 ] do
                // The code lengths' own code: 18 (a run of zeros) is 0, and lengths 0 and 1 are 10 and 11.
                let lengthOf (order : int) : int =
                    match order with
                    | 2 -> 1
                    | 3
                    | 17 -> 2
                    | _ -> 0

                let stream =
                    [ 1, 1 ; 2, 2 ; 0, 5 ; 0, 5 ; 14, 4 ]
                    @ List.init 18 (fun order -> lengthOf order, 3)
                    // Symbols 0 to 255 have no code: runs of 138 and 118.
                    @ [ 0, 1 ; 138 - 11, 7 ; 0, 1 ; 118 - 11, 7 ]
                    @ [ reverse 2 3 ; reverse 2 (2 + distanceLength) ; bit, 1 ; 0, 40 ]
                    |> pack

                let last = compare -15 stream [ whole ] |> List.last
                (last.Code, last.Message) |> shouldEqual expected

    /// Two blocks: a stored one of `written` bytes, and then one of the fixed code, which is a match of length 3 and
    /// the end of the block. The first is `written` and 5 bytes long.
    let private storedThenMatch (written : int) (symbol : int * int, extra : int * int) : byte[] =
        [ 0, 1 ; 0, 2 ; 0, 5 ; written, 16 ; written ^^^ 0xFFFF, 16 ]
        @ List.init written (fun i -> (i * 7) % 251, 8)
        @ [ 1, 1 ; 1, 2 ; reverse 7 1 ; symbol ; extra ; 0, 7 ]
        |> pack

    /// A match may reach back a whole window, and no further, even when an earlier call wrote what it copies.
    [<Test>]
    let ``a match reaches back exactly one window`` () : unit =
        // Distance symbols, with the value and number of their extra bits (RFC 1951 section 3.2.5).
        let distance512 = reverse 5 17, (512 - 385, 7)
        let distance513 = reverse 5 18, (0, 8)
        let distance32768 = reverse 5 29, (32768 - 24577, 13)

        for windowBits, written, (symbol, extra), reached in
            [
                9, 600, distance512, true
                9, 600, distance513, false
                15, 32767, distance32768, false
                15, 32768, distance32768, true
                15, 32769, distance32768, true
            ] do
            let stream = storedThenMatch written (symbol, extra)

            // The first call reads the stored block and its 5 bytes of header, and nothing more.
            compare
                -windowBits
                stream
                [
                    { whole with
                        OfferedIn = written + 5
                    }
                    whole
                ]
            |> ended
            |> shouldEqual reached

    /// The window is as `windowBits` says, or as the stream's own header says, or as both do.
    [<Test>]
    let ``a match reaches back as far as on the host, whichever says how long the window is`` () : unit =
        let gzipHeader =
            [| 0x1fuy ; 0x8buy ; 8uy ; 0uy ; 0uy ; 0uy ; 0uy ; 0uy ; 0uy ; 3uy |]

        // CMF says the window's length, and FLG makes the two a multiple of 31.
        let zlibHeader (bits : int) : byte[] =
            let cmf = (bits - 8) * 16 + 8
            [| byte<int> cmf ; byte<int> (30 - (cmf * 256 + 30) % 31) |]

        let headers =
            (None, gzipHeader) :: [ for bits in 8..16 -> Some bits, zlibHeader bits ]

        // RFC 1951 section 3.2.5: the longest distance of one symbol, and the shortest of the next. Each follows
        // enough output to reach back over.
        let streams =
            [
                for bits in 8..15 do
                    let written = (1 <<< bits) + 100

                    yield
                        written, storedThenMatch written (reverse 5 (2 * bits - 1), ((1 <<< (bits - 2)) - 1, bits - 2))

                    if bits < 15 then
                        yield written, storedThenMatch written (reverse 5 (2 * bits), (0, bits - 1))
            ]

        let observed =
            [
                for windowBits in [ 0 ; 8 ; 9 ; 12 ; 15 ; 16 ; 24 ; 31 ; 32 ; 40 ; 44 ; 47 ] do
                    for declared, header in headers do
                        for written, blocks in streams do
                            let stream = Array.append header blocks

                            let calls =
                                compare
                                    windowBits
                                    stream
                                    [
                                        { whole with
                                            OfferedIn = header.Length + written + 5
                                        }
                                        whole
                                    ]

                            yield declared, calls.[0].Output <> "", calls.[1].Message
            ]

        // Every header is read by some `windowBits`, but one that says a window longer than there can be; and each
        // that says less than the longest makes some match too far.
        for declared in None :: [ for bits in 8..16 -> Some bits ] do
            let read =
                observed |> List.filter (fun (header, wrote, _) -> header = declared && wrote)

            read.IsEmpty |> shouldEqual (declared = Some 16)

            if declared <> Some 16 then
                read
                |> List.exists (fun (_, _, message) -> message <> Some "invalid distance too far back")
                |> shouldEqual true

            match declared with
            | Some bits when bits < 15 ->
                read
                |> List.exists (fun (_, _, message) -> message = Some "invalid distance too far back")
                |> shouldEqual true
            | _ -> ()

    [<Test>]
    let ``a stream reset part of the way through another inflates as on the host`` () : unit =
        let property
            (cover : bool -> unit)
            ((first : int * byte[], firstCalls : Call list), (second : int * byte[], secondCalls : Call list))
            : unit
            =
            let observed =
                compareInTurn
                    [
                        fst first, snd first, List.truncate 5 firstCalls
                        fst second, snd second, secondCalls @ [ whole ; whole ]
                    ]

            let firstEnded = observed.[0..4] |> List.exists (fun call -> call.Code = 1)
            cover (not firstEnded && ended observed)

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 200)
                (Arb.fromGen (Gen.zip (Gen.zip genStream genCalls) (Gen.zip genStream genCalls)))
                property

        coverage.Count true |> shouldBeGreaterThan 30

    /// The header of a stream made with a preset dictionary, which the shim has no way to supply.
    [<Test>]
    let ``a preset dictionary is asked for as on the host`` () : unit =
        // CMF 0x78 and FLG 0x20, with the check bits that make them a multiple of 31, then the dictionary's id.
        let header = [| 0x78uy ; 0x20uy ; 1uy ; 2uy ; 3uy ; 4uy ; 5uy |]
        header.[1] <- header.[1] + byte<int> (31 - (0x78 * 256 + 0x20) % 31)

        compare
            15
            header
            [
                { whole with
                    OfferedIn = 4
                }
                whole
                whole
            ]
        |> List.map _.Code
        |> shouldEqual [ 0 ; 2 ; 2 ]

    [<Test>]
    let ``every windowBits is accepted or refused as on the host`` () : unit =
        for windowBits in Seq.concat [ seq { -70 .. 70 } ; seq [ Int32.MinValue ; Int32.MaxValue ] ] do
            let mutable stream = HostZlib.ZStream ()
            let host = HostZlib.inflateInit2 (&stream, windowBits)
            HostZlib.inflateEnd &stream |> ignore<int>

            (InflateParameters.ofWindowBits windowBits).IsSome |> shouldEqual (host = 0)
