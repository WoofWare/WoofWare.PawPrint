namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Runtime.InteropServices
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `ZLibArguments` against the zlib of the framework this test process runs on: which integers it refuses, and what it does
/// with the rest. The algorithms' own tests compare what they do with each setting, so here it is enough to tell each integer's
/// meaning from every other's.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestZLibArguments =

    let private extremes : int list = [ Int32.MinValue ; Int32.MaxValue ]

    /// What `calls` to the host's `deflate` over `inputs` answer and output, or what `deflateInit2` answers if it refuses.
    let private hostDeflate
        (level : int, method : int, windowBits : int, memLevel : int, strategy : int)
        (calls : (byte[] * int) list)
        : Result<(int * string) list, int>
        =
        let mutable stream = HostZlib.ZStream ()

        try
            match HostZlib.deflateInit2 (&stream, level, method, windowBits, memLevel, strategy) with
            | 0 ->
                let output = Array.zeroCreate<byte> 100000
                let pinned = GCHandle.Alloc (output, GCHandleType.Pinned)

                try
                    let answers = ResizeArray<int * string> ()

                    for data, flush in calls do
                        // Not of length 0, so that no pointer passed is null.
                        let input = GCHandle.Alloc (Array.append data [| 0uy |], GCHandleType.Pinned)

                        try
                            stream.NextIn <- input.AddrOfPinnedObject ()
                            stream.AvailIn <- uint32<int> data.Length
                            stream.NextOut <- pinned.AddrOfPinnedObject ()
                            stream.AvailOut <- uint32<int> output.Length
                            let code = HostZlib.deflate (&stream, flush)
                            let written = output.Length - int<uint32> stream.AvailOut
                            answers.Add (code, Convert.ToHexString (output, 0, written))
                        finally
                            input.Free ()

                    Ok (List.ofSeq answers)
                finally
                    pinned.Free ()
            | code -> Error code
        finally
            HostZlib.deflateEnd &stream |> ignore<int>

    /// The same of `Deflate`. `None` if it does not implement the arguments.
    let private ourDeflate
        (level : int, method : int, windowBits : int, memLevel : int, strategy : int)
        (calls : (byte[] * int) list)
        : Result<(int * string) list, int> option
        =
        let build =
            if OperatingSystem.IsMacOS () then
                DeflateBuild.Apple
            else
                DeflateBuild.Unix

        match
            ZLibArguments.deflateSettings level method windowBits memLevel strategy
            |> Option.map (DeflateParameters.create HostZlib.version)
        with
        | Some (Error DeflateSettingsError.LevelNotImplemented) -> None
        | None
        | Some (Error _) -> Some (Error -2)
        | Some (Ok parameters) ->

        (Deflate.start build parameters, calls)
        ||> List.mapFold (fun state (data, flush) ->
            match ZLibArguments.deflateFlush flush with
            | None -> (-2, ""), state
            | Some flush ->

            let input = ByteSource.ofImmutableArray (ImmutableArray.CreateRange data)
            let outcome = Deflate.run flush input 100000u state
            outcome.Consumed |> shouldEqual (int64<int> data.Length)

            let code =
                match outcome.Code with
                | DeflateCode.Ok -> 0
                | DeflateCode.StreamEnd -> 1
                | DeflateCode.StreamError -> -2
                | DeflateCode.BufferError -> -5

            (code, Convert.ToHexString (outcome.Output.AsSpan ())), outcome.State
        )
        |> fst
        |> Ok
        |> Some

    /// Bytes that come out differently for each level, strategy, window and `memLevel`: small numbers near each other, runs,
    /// copies from further and further back, and noise.
    let private telling : byte[] =
        let random = Random 1

        [|
            for distance in [ 200 ; 400 ; 900 ; 1900 ; 3900 ; 8000 ; 16000 ; 31000 ] do
                let block = Array.init distance (fun _ -> byte<int> (random.Next 256))
                yield! block
                yield! Array.truncate 60 block

            let words =
                Array.init 30 (fun _ -> Array.init (random.Next (2, 40)) (fun _ -> byte<int> (random.Next 6)))

            for _ in 1..600 do
                yield! words.[random.Next words.Length]

                if random.Next 3 = 0 then
                    yield byte<int> (random.Next 200)

            yield! Array.replicate 1000 7uy

            // Level 7 takes a repeat of 128 bytes without looking further back for a longer one, and level 8 does not.
            let long = Array.init 200 (fun _ -> byte<int> (random.Next 256))
            yield! long
            yield! Array.truncate 130 long
            yield! Array.init 50 (fun _ -> byte<int> (random.Next 256))
            yield! long
        |]

    [<Test>]
    let ``each argument of deflateInit2 means what it does to the host`` () : unit =
        let calls = [ telling, 4 ]

        /// Compares each of `arguments` with the host, and gives those that come to the same as one before.
        let repeats (arguments : (int * int * int * int * int) list) : (int * int * int * int * int) list =
            let outputs =
                arguments
                |> List.map (fun arguments ->
                    let expected = hostDeflate arguments calls
                    Result.isOk expected |> shouldEqual true
                    ourDeflate arguments calls |> shouldEqual (Some expected)
                    arguments, expected
                )

            outputs
            |> List.indexed
            |> List.filter (fun (index, (_, output)) -> outputs |> List.take index |> List.exists (snd >> (=) output))
            |> List.map (snd >> fst)

        // The default level is 6.
        [ 0 ; 1 ; 2 ; 3 ; 4 ; 5 ; 6 ; 7 ; 8 ; -1 ]
        |> List.map (fun level -> level, 8, -15, 8, 0)
        |> repeats
        |> shouldEqual [ -1, 8, -15, 8, 0 ]

        // `Z_FILTERED` is as the default to levels below 7.
        [ 0..4 ]
        |> List.map (fun strategy -> 8, 8, -15, 8, strategy)
        |> repeats
        |> shouldEqual []

        [ 1..9 ]
        |> List.map (fun memLevel -> 6, 8, -15, memLevel, 0)
        |> repeats
        |> shouldEqual []

        // zlib uses a window of 512 bytes when asked for one of 256, and then says so.
        [ -15 .. -9 ] @ [ 9..15 ] @ [ 25..31 ] @ [ 8 ]
        |> List.map (fun windowBits -> 6, 8, windowBits, 8, 0)
        |> repeats
        |> shouldEqual [ 6, 8, 8, 8, 0 ]

        // The best level, which only the header of a gzip stream can tell.
        [ 2 ; 3 ]
        |> List.map (fun strategy -> 9, 8, 31, 8, strategy)
        |> repeats
        |> shouldEqual []

    [<Test>]
    let ``the arguments of deflateInit2 that the host refuses are refused`` () : unit =
        let check (arguments : int * int * int * int * int) : unit =
            let host = hostDeflate arguments [] |> Result.map ignore<(int * string) list>

            match ourDeflate arguments [] with
            | Some ours -> ours |> Result.map ignore<(int * string) list> |> shouldEqual host
            | None -> host |> shouldEqual (Ok ())

        for windowBits in [ -18 .. 34 ] @ extremes do
            for memLevel in [ -1 ; 0 ; 1 ; 9 ; 10 ] @ extremes do
                for level in [ -2 .. 1 ] @ [ 9 ; 10 ] @ extremes do
                    for strategy in [ -1 .. 5 ] @ extremes do
                        check (level, 8, windowBits, memLevel, strategy)

        for method in [ 0 ; 7 ; 9 ] @ extremes do
            check (0, method, 15, 8, 0)

    [<Test>]
    let ``each flush of deflate means what it does to the host`` () : unit =
        let data = Array.init 300 (fun i -> byte<int> (i * i / 7))

        let answers =
            [
                for flush in [ 0..5 ] @ [ -1 ; 6 ; 7 ] @ extremes do
                    let arguments = 6, 8, -15, 8, 0
                    let data = if flush < 0 || flush > 5 then [||] else data
                    let calls = [ data, flush ; [||], flush ; (if flush = 4 then [||] else data), 4 ]
                    let expected = hostDeflate arguments calls
                    ourDeflate arguments calls |> shouldEqual (Some expected)

                    match expected with
                    | Ok answers -> yield flush, answers
                    | Error code -> failwith $"the host refused valid arguments with %d{code}"
            ]

        let refused, accepted =
            answers
            |> List.partition (fun (_, answers) -> answers |> List.truncate 2 |> List.map fst = [ -2 ; -2 ])

        refused |> List.map fst |> shouldEqual ([ -1 ; 6 ; 7 ] @ extremes)
        accepted |> List.map snd |> List.distinct |> List.length |> shouldEqual 6

    [<Test>]
    let ``each windowBits of inflateInit2 is refused, or means what it does to the host`` () : unit =
        // Each is a block and the same again, and needs a window of twice the last's size. With each is the length of the block.
        let bodies =
            [
                for distance in [ 200 ; 400 ; 900 ; 1900 ; 3900 ; 8000 ; 16000 ; 31000 ] do
                    let random = Random distance
                    let block = Array.init distance (fun _ -> byte<int> (random.Next 256))
                    distance, HostZlib.compress 6 15 8 0 (Array.append block block)
            ]

        let streams =
            [
                for distance, body in bodies do
                    let deflated = body.[2 .. body.Length - 5]
                    yield distance, deflated

                    yield
                        distance,
                        Array.append [| 0x1fuy ; 0x8buy ; 8uy ; 0uy ; 0uy ; 0uy ; 0uy ; 0uy ; 0uy ; 3uy |] deflated

                    // A header that names each window, whichever the data needs.
                    for bits in 8..15 do
                        let first = (bits - 8) * 16 + 8

                        yield
                            distance,
                            Array.concat [ [| byte<int> first ; byte<int> (31 - first * 256 % 31) |] ; body.[2..] ]
            ]

        // Decompresses `data` in two calls, the first with room for `distance` bytes. zlib holds a repeat to the window only if
        // what it repeats was output by an earlier call.
        let run (windowBits : int) (distance : int, data : byte[]) : (int * int * string option) list option =
            let mutable stream = HostZlib.ZStream ()
            let input = GCHandle.Alloc (data, GCHandleType.Pinned)
            let output = GCHandle.Alloc (Array.zeroCreate<byte> 100000, GCHandleType.Pinned)

            try
                let accepted = HostZlib.inflateInit2 (&stream, windowBits)

                match ZLibArguments.inflateFormat windowBits with
                | None ->
                    accepted |> shouldEqual -2
                    None
                | Some format ->

                accepted |> shouldEqual 0
                stream.NextIn <- input.AddrOfPinnedObject ()
                stream.AvailIn <- uint32<int> data.Length
                stream.NextOut <- output.AddrOfPinnedObject ()
                let mutable state = Inflate.start HostZlib.version format
                let answers = ResizeArray<int * int * string option> ()

                for room in [ distance ; 50000 ] do
                    let offered = stream.AvailIn
                    let offset = data.Length - int<uint32> offered
                    stream.AvailOut <- uint32<int> room
                    let hostCode = HostZlib.inflate (&stream, 0)

                    let expected =
                        hostCode, room - int<uint32> stream.AvailOut, Option.ofObj (Marshal.PtrToStringUTF8 stream.Msg)

                    let input =
                        ByteSource.ofImmutableArray (ImmutableArray.Create<byte> (data, offset, int<uint32> offered))

                    let outcome = Inflate.run false input (uint32<int> room) state

                    let code =
                        match outcome.Code with
                        | InflateCode.Ok -> 0
                        | InflateCode.StreamEnd -> 1
                        | InflateCode.NeedDictionary -> 2
                        | InflateCode.DataError -> -3
                        | InflateCode.BufferError -> -5

                    (code, outcome.Output.Length, Inflate.message outcome.State)
                    |> shouldEqual expected

                    state <- outcome.State
                    answers.Add expected

                Some (List.ofSeq answers)
            finally
                HostZlib.inflateEnd &stream |> ignore<int>
                input.Free ()
                output.Free ()

        for windowBits in [ -70 .. 70 ] @ extremes do
            run windowBits (1, [| 0uy |]) |> ignore<(int * int * string option) list option>

        let accepted =
            [ -15 .. 47 ]
            |> List.filter (fun windowBits -> (ZLibArguments.inflateFormat windowBits).IsSome)

        accepted
        |> shouldEqual (List.concat [ [ -15 .. -8 ] ; [ 0 ] ; [ 8..16 ] ; [ 24..32 ] ; [ 40..47 ] ])

        // Each reads some stream that another does not, but that 16 and 31 are both the largest window.
        accepted
        |> List.groupBy (fun windowBits -> streams |> List.map (run windowBits))
        |> List.map snd
        |> List.filter (fun alike -> alike.Length > 1)
        |> shouldEqual [ [ 16 ; 31 ] ]
