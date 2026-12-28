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

/// The Brotli entry points of the framework this test process runs on.
///
/// The devshell's .NET links Brotli 1.2.1 where the runtime's own tree has 1.1.0. Their decoders differ
/// only on a metablock that runs out of blocks, which `BrotliDecoder` refuses, so either is an oracle for decoding.
/// Their encoders are only a source of streams here.
[<RequireQualifiedAccess>]
module private HostBrotli =
    /// The version whose answers these are, but for that metablock.
    let version : BrotliVersion = BrotliVersion.Brotli_1_1_0

    [<DllImport("libSystem.IO.Compression.Native")>]
    extern nativeint BrotliDecoderCreateInstance(nativeint alloc, nativeint free, nativeint opaque)

    [<DllImport("libSystem.IO.Compression.Native")>]
    extern int BrotliDecoderDecompressStream(
        nativeint state,
        unativeint& availableIn,
        nativeint& nextIn,
        unativeint& availableOut,
        nativeint& nextOut,
        unativeint& totalOut
    )

    [<DllImport("libSystem.IO.Compression.Native")>]
    extern int BrotliDecoderIsFinished(nativeint state)

    [<DllImport("libSystem.IO.Compression.Native")>]
    extern void BrotliDecoderDestroyInstance(nativeint state)

    [<DllImport("libSystem.IO.Compression.Native")>]
    extern nativeint BrotliEncoderCreateInstance(nativeint alloc, nativeint free, nativeint opaque)

    [<DllImport("libSystem.IO.Compression.Native")>]
    extern int BrotliEncoderSetParameter(nativeint state, int parameter, uint32 value)

    [<DllImport("libSystem.IO.Compression.Native")>]
    extern int BrotliEncoderCompressStream(
        nativeint state,
        int operation,
        unativeint& availableIn,
        nativeint& nextIn,
        unativeint& availableOut,
        nativeint& nextOut,
        unativeint& totalOut
    )

    [<DllImport("libSystem.IO.Compression.Native")>]
    extern void BrotliEncoderDestroyInstance(nativeint state)

    let withPinned (data : byte[]) (f : nativeint -> 'a) : 'a =
        let pinned = GCHandle.Alloc (data, GCHandleType.Pinned)

        try
            f (pinned.AddrOfPinnedObject ())
        finally
            pinned.Free ()

    /// The pieces compressed as one stream, each followed by `BROTLI_OPERATION_FLUSH` (1) or, if it is to be metadata
    /// rather than data, `BROTLI_OPERATION_EMIT_METADATA` (3).
    let compress (mode : int) (quality : int) (windowBits : int) (pieces : (byte[] * bool) list) : byte[] =
        let state = BrotliEncoderCreateInstance (0n, 0n, 0n)

        try
            for parameter, value in [ 0, mode ; 1, quality ; 2, windowBits ] do
                BrotliEncoderSetParameter (state, parameter, uint32<int> value) |> shouldEqual 1

            [|
                for data, operation in
                    [
                        for data, isMetadata in pieces do
                            data, (if isMetadata then 3 else 1)

                        [||], 2
                    ] do
                    let output = Array.zeroCreate<byte> (data.Length * 2 + 1000)

                    withPinned
                        (Array.append data [| 0uy |])
                        (fun input ->
                            withPinned
                                output
                                (fun pinned ->
                                    let mutable availableIn = unativeint<int> data.Length
                                    let mutable nextIn = input
                                    let mutable availableOut = unativeint<int> output.Length
                                    let mutable nextOut = pinned
                                    let mutable total = 0un

                                    BrotliEncoderCompressStream (
                                        state,
                                        operation,
                                        &availableIn,
                                        &nextIn,
                                        &availableOut,
                                        &nextOut,
                                        &total
                                    )
                                    |> shouldEqual 1

                                    availableIn |> shouldEqual 0un
                                    output.[.. output.Length - int<unativeint> availableOut - 1]
                                )
                        )
            |]
            |> Array.concat
        finally
            BrotliEncoderDestroyInstance state

/// Writes made-up streams, with parts that a compressor never writes.
[<Sealed>]
type private StreamWriter (random : Random) =
    let bits = ResizeArray<bool> ()

    member _.Bits (value : int) (count : int) : unit =
        for i in 0 .. count - 1 do
            bits.Add ((value >>> i) &&& 1 = 1)

    member this.Align () : unit =
        while bits.Count % 8 <> 0 do
            bits.Add false

    member this.Bytes (data : byte[]) : unit =
        for b in data do
            this.Bits (int<byte> b) 8

    member _.ToArray () : byte[] =
        Array.init
            ((bits.Count + 7) / 8)
            (fun i ->
                Seq.init
                    8
                    (fun j ->
                        if i * 8 + j < bits.Count && bits.[i * 8 + j] then
                            1 <<< j
                        else
                            0
                    )
                |> Seq.sum
                |> byte<int>
            )

    /// The lengths of a random complete code of `count` symbols, none longer than `longest`.
    member private _.Lengths (count : int) (longest : int) : int[] =
        let lengths = ResizeArray<int> [ 0 ]
        // Half the time, as many of the longest as there can be.
        let deep = random.Next 2 = 0

        while lengths.Count < count do
            let mutable i =
                if deep then
                    lengths.Count - 1
                else
                    random.Next lengths.Count

            while lengths.[i] = longest do
                i <- random.Next lengths.Count

            lengths.[i] <- lengths.[i] + 1
            lengths.Add lengths.[i]

        let lengths = lengths.ToArray ()
        random.Shuffle lengths
        lengths

    /// Each symbol's code, in the order its bits are written, and its length.
    member private _.Codes (lengths : (int * int) list) : Map<int, int * int> =
        let mutable code = 0
        let mutable previous = 0

        lengths
        |> List.sortBy (fun (symbol, length) -> length, symbol)
        |> List.map (fun (symbol, length) ->
            code <- code <<< (length - previous)
            previous <- length

            let reversed =
                Seq.init length (fun i -> ((code >>> i) &&& 1) <<< (length - 1 - i)) |> Seq.sum

            code <- code + 1
            symbol, (reversed, length)
        )
        |> Map.ofList

    /// RFC 7932 section 9.2's code for a number from 0 to 255.
    member this.SmallNumber (value : int) : unit =
        if value = 0 then
            this.Bits 0 1
        else
            let width = Numerics.BitOperations.Log2 (uint32<int> value)
            this.Bits 1 1
            this.Bits width 3
            this.Bits (value - (1 <<< width)) width

    /// Writes a prefix code for just these symbols, in one of the two ways that there are. How to write each symbol.
    member this.PrefixCode (alphabet : int) (symbols : int list) : Map<int, int * int> =
        let count = symbols.Length

        if count = 1 || (count <= 4 && random.Next 4 <> 0) then
            let width = Numerics.BitOperations.Log2 (uint32<int> (alphabet - 1)) + 1
            this.Bits 1 2
            this.Bits (count - 1) 2

            for symbol in symbols do
                this.Bits symbol width

            match symbols with
            | [ only ] -> Map.ofList [ only, (0, 0) ]
            | [ _ ; _ ] -> this.Codes (symbols |> List.map (fun symbol -> symbol, 1))
            | [ first ; second ; third ] -> this.Codes [ first, 1 ; second, 2 ; third, 2 ]
            | [ first ; second ; third ; fourth ] ->
                let skewed = random.Next 2
                this.Bits skewed 1

                if skewed = 1 then
                    this.Codes [ first, 1 ; second, 2 ; third, 3 ; fourth, 3 ]
                else
                    this.Codes (symbols |> List.map (fun symbol -> symbol, 2))
            | _ -> failwith "unreachable"
        else

        let lengthOf =
            Array.zip (Array.ofList symbols) (this.Lengths count 15) |> Map.ofArray

        // Each instruction, and the value and number of its extra bits.
        let instructions = ResizeArray<int * int * int> ()

        /// A number of repeats, as section 3.5 composes it from successive instructions.
        let repeat (instruction : int) (extraBits : int) (times : int) : unit =
            let rec digits (left : int) (acc : int list) : int list =
                let acc = (left &&& ((1 <<< extraBits) - 1)) :: acc

                match left >>> extraBits with
                | 0 -> acc
                | left -> digits (left - 1) acc

            for digit in digits (times - 3) [] do
                instructions.Add (instruction, digit, extraBits)

        let mutable previous = 8
        let mutable symbol = 0
        let last = List.max symbols

        while symbol <= last do
            let length = lengthOf |> Map.tryFind symbol |> Option.defaultValue 0

            let run =
                Seq.initInfinite (fun i -> symbol + i)
                |> Seq.takeWhile (fun next ->
                    next <= last && (lengthOf |> Map.tryFind next |> Option.defaultValue 0) = length
                )
                |> Seq.length

            if run >= 3 && length = 0 && random.Next 8 <> 0 then
                repeat 17 3 run
                symbol <- symbol + run
            elif run >= 3 && length = previous && length > 0 && random.Next 8 <> 0 then
                repeat 16 2 run
                symbol <- symbol + run
            else
                instructions.Add (length, 0, 0)

                if length > 0 then
                    previous <- length

                symbol <- symbol + 1

        let used =
            instructions |> Seq.map (fun (i, _, _) -> i) |> Seq.distinct |> List.ofSeq

        let order =
            [
                1
                2
                3
                4
                0
                5
                17
                6
                16
                7
                8
                9
                10
                11
                12
                13
                14
                15
            ]

        let instructionLengths =
            if used.Length = 1 then
                Map.ofList [ used.[0], random.Next (1, 6) ]
            else
                Array.zip (Array.ofList used) (this.Lengths used.Length 5) |> Map.ofArray

        let unused =
            order
            |> List.takeWhile (fun i -> not (instructionLengths.ContainsKey i))
            |> List.length

        let skipped = if unused >= 2 then min unused 3 else 0
        this.Bits skipped 2
        let mutable space = 32

        for i in List.skip skipped order do
            if space > 0 then
                match Map.tryFind i instructionLengths with
                | None -> this.Bits 0 2
                | Some length ->
                    let value, bits = [ 7, 4 ; 3, 3 ; 2, 2 ; 1, 2 ; 15, 4 ].[length - 1]

                    this.Bits value bits
                    space <- space - (32 >>> length)

        let codes =
            if used.Length = 1 then
                Map.ofList [ used.[0], (0, 0) ]
            else
                this.Codes (Map.toList instructionLengths)

        for instruction, extra, extraBits in instructions do
            let code, length = codes.[instruction]
            this.Bits code length
            this.Bits extra extraBits

        this.Codes (Map.toList lengthOf)

    member private _.Distinct (count : int) (below : int) : int list =
        let count = min count below
        let chosen = Collections.Generic.HashSet<int> ()

        while chosen.Count < count do
            chosen.Add (random.Next below) |> ignore<bool>

        let chosen = Seq.toArray chosen
        random.Shuffle chosen
        List.ofArray chosen

    /// How many of something, usually few.
    member private _.Few (most : int) : int =
        match random.Next 20 with
        | 0 -> random.Next (1, most + 1)
        | n when n < 6 -> random.Next (1, min 6 most + 1)
        | _ -> 1

    member private this.ContextMap (size : int) : int =
        let trees = this.Few (min size 256)
        this.SmallNumber (trees - 1)

        if trees > 1 then
            let longestRun = if random.Next 2 = 0 then 0 else random.Next (1, 17)
            let symbols = ResizeArray<int * int * int> ()
            let mutable written = 0

            while written < size do
                let run = random.Next (longestRun + 1)

                if run > 0 && written + (1 <<< run) <= size then
                    let extra = random.Next (min (1 <<< run) (size - written - (1 <<< run) + 1))
                    symbols.Add (run, extra, run)
                    written <- written + (1 <<< run) + extra
                else
                    let value = random.Next trees
                    symbols.Add ((if value = 0 then 0 else value + longestRun), 0, 0)
                    written <- written + 1

            // Now and then the last run is one too long.
            match Seq.tryLast symbols with
            | Some (run, extra, bits) when bits > 0 && extra + 1 < (1 <<< bits) && random.Next 4 = 0 ->
                symbols.[symbols.Count - 1] <- (run, extra + 1, bits)
            | _ -> ()

            if longestRun = 0 then
                this.Bits 0 1
            else
                this.Bits 1 1
                this.Bits (longestRun - 1) 4

            let used = symbols |> Seq.map (fun (s, _, _) -> s) |> Seq.distinct |> List.ofSeq
            let codes = this.PrefixCode (trees + longestRun) used

            for symbol, extra, extraBits in symbols do
                let code, length = codes.[symbol]
                this.Bits code length
                this.Bits extra extraBits

            this.Bits (random.Next 2) 1

        trees

    member this.WindowBits () : unit =
        match random.Next 20 with
        | 0 -> this.Bits (random.Next 128) 7
        | n when n < 5 -> this.Bits 0 1
        | n when n < 14 ->
            // 10 to 15, whose ring buffers are soon full.
            this.Bits 1 4
            this.Bits (random.Next (2, 8)) 3
        | _ ->
            this.Bits 1 1
            this.Bits (random.Next (1, 8)) 3

    /// The header of a metablock of `length` bytes, up to whether it is uncompressed.
    member this.Length (isLast : bool) (length : int) : unit =
        this.Bits (if isLast then 1 else 0) 1

        if isLast then
            this.Bits 0 1

        let nibbles =
            if length - 1 < 0x10000 then 4
            elif length - 1 < 0x100000 then 5
            else 6

        this.Bits (nibbles - 4) 2
        this.Bits (length - 1) (4 * nibbles)

    member this.Uncompressed (data : byte[]) : unit =
        this.Length false data.Length
        this.Bits 1 1
        this.Align ()
        this.Bytes data

    member this.Metadata (isLast : bool) (data : byte[]) : unit =
        this.Bits (if isLast then 1 else 0) 1

        if isLast then
            this.Bits 0 1

        this.Bits 3 2
        this.Bits 0 1

        if data.Length = 0 then
            this.Bits 0 2
        else
            let bytes = if data.Length - 1 < 0x100 then 1 else 2
            this.Bits bytes 2
            this.Bits (data.Length - 1) (8 * bytes)

        this.Align ()
        this.Bytes data

    /// Everything of a compressed metablock but its commands.
    member this.Codes () : unit =
        let types =
            List.init
                3
                (fun _ ->
                    let types = this.Few 256
                    this.SmallNumber (types - 1)

                    if types > 1 then
                        this.PrefixCode (types + 2) (this.Distinct (random.Next (1, 8)) (types + 2))
                        |> ignore<Map<int, int * int>>

                        let lengths =
                            this.Distinct (random.Next (1, 6)) (if random.Next 4 = 0 then 26 else 8)

                        let codes = this.PrefixCode 26 lengths
                        let code, length = codes.[lengths.[0]]
                        this.Bits code length

                        let extraBits =
                            if lengths.[0] < 16 then
                                2 + lengths.[0] / 4
                            elif lengths.[0] = 25 then
                                24
                            else
                                [ 6 ; 6 ; 7 ; 8 ; 9 ; 10 ; 11 ; 12 ; 13 ].[lengths.[0] - 16]

                        this.Bits (random.Next (1 <<< extraBits)) extraBits

                    types
                )

        let postfix = random.Next 4
        let direct = if random.Next 2 = 0 then 0 else random.Next 16
        this.Bits postfix 2
        this.Bits direct 4

        for _ in 1 .. types.[0] do
            this.Bits (random.Next 4) 2

        let literalTrees = this.ContextMap (types.[0] * 64)
        let distanceTrees = this.ContextMap (types.[2] * 4)

        for _ in 1..literalTrees do
            this.PrefixCode 256 (this.Distinct (random.Next (1, 30)) 256)
            |> ignore<Map<int, int * int>>

        for _ in 1 .. types.[1] do
            // Mostly commands that are not long, so that there are many.
            let below = if random.Next 4 = 0 then 704 else 192

            this.PrefixCode 704 (this.Distinct (random.Next (1, 30)) below)
            |> ignore<Map<int, int * int>>

        for _ in 1..distanceTrees do
            // Mostly distances that are not far, so that the output has them.
            let alphabet = 16 + (direct <<< postfix) + (24 <<< (postfix + 1))
            let below = if random.Next 4 = 0 then alphabet else 24

            this.PrefixCode alphabet (this.Distinct (random.Next (1, 10)) below)
            |> ignore<Map<int, int * int>>

    /// The last metablock, up to the first symbol that takes any bits, which is one of the longest in its code. Most
    /// other codes are of one symbol, which takes none, so that what follows is often read as soon as that symbol has
    /// arrived, and soon fails. The number of bytes that come before the end of that symbol's first bit.
    member this.LongSymbol () : int =
        let most (alphabet : int) : int list =
            this.Distinct (random.Next (alphabet * 3 / 4, alphabet + 1)) alphabet

        let scenario = random.Next 3

        let typesOfLiteral, length, literals, commands, distances =
            match scenario with
            // Commands: of every sort, or those that mostly have no extra bits. Most insert more than there is room for.
            | 0 -> 1, random.Next (1, 4), most 256, most (if random.Next 2 = 0 then 192 else 704), most 64
            // Distances, for a command that copies two bytes. Most are too far back, and the dictionary has no words of
            // that length.
            | 1 -> 1, random.Next (1, 4), [ 65 ], [ 128 ], most (if random.Next 2 = 0 then 16 else 64)
            // Types of block, for a command that inserts five literals, which are the whole metablock. The first block
            // is shorter. The bits left over at the end should be 0, and mostly are not.
            | _ -> 256, 5, [ 65 ], [ 40 ], [ 1 ]

        this.Length true length
        this.SmallNumber (typesOfLiteral - 1)

        let typeCodes =
            if typesOfLiteral = 1 then
                Map.empty
            else
                let codes = this.PrefixCode 258 (most 258)
                this.PrefixCode 26 [ 0 ] |> ignore<Map<int, int * int>>
                this.Bits (random.Next 4) 2
                codes

        // One type of block for commands and distances, no direct distances, the first context mode for each type of
        // literal, and one code in each context map.
        this.Bits 0 8
        this.Bits 0 typesOfLiteral
        this.Bits 0 typesOfLiteral
        this.Bits 0 2
        this.PrefixCode 256 literals |> ignore<Map<int, int * int>>
        let commandCodes = this.PrefixCode 704 commands
        let distanceCodes = this.PrefixCode 64 distances

        let codes =
            match scenario with
            | 0 -> commandCodes
            | 1 -> distanceCodes
            | _ -> typeCodes

        let code, length =
            codes
            |> Map.toSeq
            |> Seq.map snd
            |> Seq.sortByDescending snd
            |> Seq.item (random.Next 8)

        let header = bits.Count / 8 + 1
        this.Bits code length
        header

/// `BrotliDecoder` against the decoder of the framework this test process runs on, call by call.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestBrotliDecoder =
    let private orFail (result : Result<BrotliOutcome, BrotliUndecidable>) : BrotliOutcome =
        match result with
        | Ok outcome -> outcome
        | Error undecidable -> failwith (BrotliUndecidable.describe undecidable)

    /// What a guest can see of one call.
    type private Observed =
        {
            Result : int
            Consumed : int
            Output : string
            TotalOut : int64
            IsFinished : bool
        }

    /// How much of the unconsumed input one call is offered, and how much room for output.
    type private Call =
        {
            OfferedIn : int
            OfferedOut : int
        }

    let private resultNumber (result : BrotliResult) : int =
        match result with
        | BrotliResult.Error -> 0
        | BrotliResult.Success -> 1
        | BrotliResult.NeedsMoreInput -> 2
        | BrotliResult.NeedsMoreOutput -> 3

    /// Runs `calls` over `data` on the host, and on `BrotliDecoder`, comparing each call. What each showed.
    let private compare (data : byte[]) (calls : Call list) : Observed list =
        let host = HostBrotli.BrotliDecoderCreateInstance (0n, 0n, 0n)
        let observed = ResizeArray<Observed> ()

        try
            // Never of length 0, so that no pointer passed is null.
            HostBrotli.withPinned
                (Array.append data [| 0uy |])
                (fun input ->
                    let mutable state = BrotliDecoder.start HostBrotli.version
                    let mutable offset = 0

                    for call in calls do
                        let offered = min call.OfferedIn (data.Length - offset)
                        // Rented, because the tests between them offer several gigabytes. What is past the end of the
                        // output offered is not looked at.
                        let output = ArrayPool<byte>.Shared.Rent (call.OfferedOut + 1)

                        let expected =
                            try
                                HostBrotli.withPinned
                                    output
                                    (fun pinned ->
                                        let mutable availableIn = unativeint<int> offered
                                        let mutable nextIn = input + nativeint<int> offset
                                        let mutable availableOut = unativeint<int> call.OfferedOut
                                        let mutable nextOut = pinned
                                        let mutable total = 0un

                                        let result =
                                            HostBrotli.BrotliDecoderDecompressStream (
                                                host,
                                                &availableIn,
                                                &nextIn,
                                                &availableOut,
                                                &nextOut,
                                                &total
                                            )

                                        let consumed = offered - int<unativeint> availableIn
                                        let written = call.OfferedOut - int<unativeint> availableOut
                                        nextOut - pinned |> shouldEqual (nativeint<int> written)

                                        // An error that is found while waiting for input leaves both as they were.
                                        nextIn - input - nativeint<int> offset
                                        |> shouldEqual (nativeint<int> consumed)

                                        {
                                            Result = result
                                            Consumed = consumed
                                            Output = Convert.ToHexString (output, 0, written)
                                            TotalOut = int64<unativeint> total
                                            IsFinished = HostBrotli.BrotliDecoderIsFinished host <> 0
                                        }
                                    )
                            finally
                                ArrayPool<byte>.Shared.Return output

                        let input =
                            ByteSource.ofImmutableArray (ImmutableArray.Create<byte> (data, offset, offered))

                        let outcome = BrotliDecoder.run input (uint64<int> call.OfferedOut) state |> orFail

                        state <- outcome.State

                        {
                            Result = resultNumber outcome.Result
                            Consumed = int<int64> outcome.Consumed
                            Output = Convert.ToHexString (outcome.Output.AsSpan ())
                            TotalOut = BrotliDecoder.totalOut state
                            IsFinished = BrotliDecoder.isFinished state
                        }
                        |> shouldEqual expected

                        offset <- offset + expected.Consumed
                        observed.Add expected
                )

            List.ofSeq observed
        finally
            HostBrotli.BrotliDecoderDestroyInstance host

    let private whole : Call =
        {
            OfferedIn = Int32.MaxValue
            OfferedOut = 1 <<< 18
        }

    let private ended (observed : Observed list) : bool = (List.last observed).IsFinished

    /// Calls enough to get through any stream here, or nearly.
    let private genCalls : Gen<Call list> =
        gen {
            let! inCeiling = Gen.elements [ 1 ; 3 ; 20 ; 1000 ; 100000 ]
            let! outCeiling = Gen.elements [ 1 ; 20 ; 1000 ; 100000 ]

            let genCall =
                gen {
                    let! offeredIn = Gen.choose (0, inCeiling)
                    let! offeredOut = Gen.choose (0, outCeiling)

                    return
                        {
                            OfferedIn = offeredIn
                            OfferedOut = offeredOut
                        }
                }

            return! Gen.listOfLength 80 genCall
        }

    let private genRandom : Gen<Random> =
        Gen.choose (0, Int32.MaxValue) |> Gen.map Random

    /// Data of every texture the compressor treats differently: incompressible, few symbols, long runs, repeats of
    /// itself from far back, and words of the dictionary.
    let private makeData (random : Random) : byte[] =
        let length =
            match random.Next 7 with
            | n when n < 3 -> random.Next 60
            | n when n < 6 -> random.Next 5000
            | _ -> random.Next (30000, 70000)

        match random.Next 5 with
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
        | 3 ->
            let block = Array.zeroCreate<byte> (random.Next (1, 40000))
            random.NextBytes block
            Array.init length (fun i -> block.[i % block.Length])
        | _ ->
            let words = ResizeArray<byte> ()

            while words.Count < length do
                match BrotliDictionary.tryCopy (random.Next (4, 25)) (random.Next 60000) with
                | Some word -> words.AddRange word
                | None -> words.Add 32uy

            words.ToArray ()

    let private genStream : Gen<byte[]> =
        gen {
            let! random = genRandom
            let! mode = Gen.choose (0, 2)
            let! quality = Gen.choose (0, 11)
            let! windowBits = Gen.frequency [ 2, Gen.choose (10, 14) ; 1, Gen.choose (15, 24) ]
            let! pieces = Gen.frequency [ 3, Gen.constant 1 ; 1, Gen.choose (2, 4) ]
            let! trailing = Gen.frequency [ 3, Gen.constant 0 ; 1, Gen.constant 5 ]

            let pieces =
                List.init
                    pieces
                    (fun _ ->
                        let isMetadata = random.Next 5 = 0
                        let data = makeData random
                        (if isMetadata then Array.truncate 3000 data else data), isMetadata
                    )

            return
                Array.append
                    (HostBrotli.compress mode quality windowBits pieces)
                    (Array.init trailing (fun _ -> 0xA5uy))
        }

    [<Test>]
    let ``a valid stream is read as on the host, however it is divided`` () : unit =
        let property (cover : bool -> unit) (stream : byte[], calls : Call list) : unit =
            compare stream (calls @ [ whole ; whole ]) |> ended |> cover

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 300)
                (Arb.fromGen (Gen.zip genStream genCalls))
                property

        coverage.Count true |> shouldBeGreaterThan 150

    [<Test>]
    let ``a corrupted stream fails as on the host`` () : unit =
        let genCorrupted =
            gen {
                let! stream = genStream
                let! random = genRandom
                let corrupted = Array.copy stream

                for _ in 0 .. random.Next 3 do
                    // Most of what can go wrong is in the headers.
                    let index =
                        random.Next (
                            if random.Next 2 = 0 then
                                min 100 stream.Length
                            else
                                stream.Length
                        )

                    corrupted.[index] <- corrupted.[index] ^^^ (1uy <<< random.Next 8)

                return corrupted
            }

        let property (cover : int -> unit) (stream : byte[], calls : Call list) : unit =
            (compare stream (calls @ [ whole ; whole ]) |> List.last).Result |> cover

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 1000)
                (Arb.fromGen (Gen.zip genCorrupted genCalls))
                property

        coverage.Count 0 |> shouldBeGreaterThan 300

    /// Metablocks whose codes are made up, with random bits for their commands.
    [<Test>]
    let ``made-up metablocks are read as on the host`` () : unit =
        let genMadeUp =
            gen {
                let! random = genRandom

                let bytes (count : int) : byte[] =
                    let data = Array.zeroCreate<byte> count
                    random.NextBytes data
                    data

                let writer = StreamWriter random
                writer.WindowBits ()

                for _ in 1 .. random.Next 3 do
                    match random.Next 3 with
                    | 0 -> writer.Metadata false (bytes (random.Next 300))
                    | _ -> writer.Uncompressed (bytes (random.Next (1, 3000)))

                match random.Next 10 with
                | 0 -> writer.Metadata true (bytes (random.Next 3))
                | _ ->
                    let isLast = random.Next 2 = 0
                    writer.Length isLast (random.Next (1, [| 20 ; 3000 ; 200000 |].[random.Next 3]))

                    if not isLast then
                        writer.Bits 0 1

                    writer.Codes ()
                    writer.Bytes (bytes (random.Next 3000))

                return writer.ToArray ()
            }

        let property (cover : string -> unit) (stream : byte[], calls : Call list) : unit =
            let observed = compare stream (calls @ [ whole ; whole ])
            let last = List.last observed
            cover $"result %d{last.Result}"

            if last.TotalOut > 5000L then
                cover "much output"

            // Found before it was output, though a later call had room for it.
            if last.Result = 0 && observed |> List.exists (fun call -> call.Result = 2) then
                cover "error after waiting"

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 2500)
                (Arb.fromGen (Gen.zip genMadeUp genCalls))
                property

        coverage.Count "result 0" |> shouldBeGreaterThan 500
        coverage.Count "result 1" |> shouldBeGreaterThan 20
        coverage.Count "result 2" |> shouldBeGreaterThan 100
        coverage.Count "much output" |> shouldBeGreaterThan 100
        coverage.Count "error after waiting" |> shouldBeGreaterThan 100

    /// The library keeps the bytes of a symbol that has not all arrived, but takes back those of a symbol whose extra bits
    /// have not. Which it did shows only if a later call fails: in how much input that call consumes, and in whether it
    /// first writes output that there was no room for before.
    [<Test>]
    let ``commands that arrive in parts are read as on the host`` () : unit =
        let genArriving =
            gen {
                let! random = genRandom
                let writer = StreamWriter random
                writer.Bits 11 4
                writer.Uncompressed "some data"B
                let header = writer.LongSymbol ()
                let commands = Array.zeroCreate<byte> 40
                random.NextBytes commands
                writer.Bytes commands

                // No room for output at first, and then plenty.
                let roomless = random.Next 4

                let calls =
                    {
                        OfferedIn = header + random.Next 2
                        OfferedOut = 0
                    }
                    :: List.init
                        40
                        (fun index ->
                            {
                                OfferedIn = 1
                                OfferedOut = (if index < roomless then 0 else 1000)
                            }
                        )

                return writer.ToArray (), calls
            }

        let property (cover : string -> unit) (stream : byte[], calls : Call list) : unit =
            match compare stream calls |> List.tryFind (fun call -> call.Result = 0) with
            | None -> ()
            | Some failed ->
                cover (
                    if failed.Consumed = 0 then
                        "consumed nothing"
                    else
                        "consumed"
                )

                cover (if failed.Output = "" then "wrote nothing" else "wrote")

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 300) (Arb.fromGen genArriving) property

        for label in [ "consumed nothing" ; "consumed" ; "wrote nothing" ; "wrote" ] do
            coverage.Count label |> shouldBeGreaterThan 4

    [<Test>]
    let ``every opening of a stream is read as on the host`` () : unit =
        let rest = Array.zeroCreate<byte> 30
        Random(1).NextBytes rest

        for bits = 0 to 0xFFFF do
            compare (Array.append [| byte<int> bits ; byte<int> (bits >>> 8) |] rest) [ whole ]
            |> ignore<Observed list>

    /// A stream with a window of `windowBits` bits, from 10 to 24 but not 16 or 17, that holds `before` and then one
    /// metablock of `length` bytes, whose codes have one symbol each, and which says `extra` for all their extra bits.
    let private oneOfEach
        (windowBits : int)
        (before : byte[])
        (length : int)
        (literal : int)
        (command : int)
        (postfix : int, direct : int)
        (distance : int)
        (extra : (int * int) list)
        : byte[]
        =
        let writer = StreamWriter (Random 0)
        writer.Bits 1 1

        if windowBits > 17 then
            writer.Bits (windowBits - 17) 3
        else
            writer.Bits 0 3
            writer.Bits (windowBits - 8) 3

        if before.Length > 0 then
            writer.Uncompressed before

        writer.Length true length
        // One type of block in each category.
        writer.Bits 0 3
        writer.Bits postfix 2
        writer.Bits direct 4
        // The first context mode, and one code in each context map.
        writer.Bits 0 4
        writer.PrefixCode 256 [ literal ] |> ignore<Map<int, int * int>>
        writer.PrefixCode 704 [ command ] |> ignore<Map<int, int * int>>

        writer.PrefixCode (16 + (direct <<< postfix) + (24 <<< (postfix + 1))) [ distance ]
        |> ignore<Map<int, int * int>>

        for value, count in extra do
            writer.Bits value count

        writer.Align ()
        writer.ToArray ()

    /// Codes of each command, with extra bits all 0 and all 1, and then with those of a second command beginning.
    [<Test>]
    let ``every command is read as on the host`` () : unit =
        let before = Array.init 20 (fun i -> byte<int> (i * 7))

        for command = 0 to 703 do
            for ones in [ 0 ; 0xFF ] do
                for length in [ 1 ; 1 <<< 16 ] do
                    let stream =
                        oneOfEach 22 before length 65 command (0, 0) 1 [ for _ in 1..12 -> ones, 8 ]

                    // One call to each byte of the last few, so that what was decoded is seen before any error.
                    compare
                        stream
                        [
                            {
                                OfferedIn = stream.Length - 12
                                OfferedOut = 1 <<< 18
                            }
                            for _ in 1..12 do
                                {
                                    OfferedIn = 1
                                    OfferedOut = 1 <<< 18
                                }
                        ]
                    |> ignore<Observed list>

    /// Command symbol 130: no literals, and a copy of 4 bytes from a distance that is read. A distance past the start
    /// of the output picks a word of the dictionary, so the output tells most distances apart.
    [<Test>]
    let ``every distance code is read as on the host`` () : unit =
        let before = Array.zeroCreate<byte> 200
        Random(2).NextBytes before
        let mutable seen = 0
        let mutable all = 0

        for postfix = 0 to 3 do
            for direct in [ 0 ; 1 ; 6 ; 15 ] do
                let alphabet = 16 + (direct <<< postfix) + (24 <<< (postfix + 1))

                for distance = 0 to alphabet - 1 do
                    for ones in [ 0 ; 0x55 ; 0xFF ] do
                        // Longer than the input has commands for, so that waiting for more of it shows what they did.
                        let stream =
                            oneOfEach 22 before 1000 65 130 (postfix, direct) distance [ for _ in 1..4 -> ones, 8 ]

                        all <- all + 1

                        if (compare stream [ whole ]).[0].TotalOut > 200L then
                            seen <- seen + 1

        seen * 3 |> shouldBeGreaterThan all

    /// RFC 7932's appendix A: the base-two logarithm of how many words there are of `length` bytes, for 4 to 24.
    let private wordBits (length : int) : int =
        Convert.ToInt32 (string<char> "aabbaaaaa998778776655".[length - 4], 16)

    /// `before`, and then a metablock of `metablock` bytes of nothing but copies of `length` bytes from `address`
    /// beyond the reach of the window, of which the input has one. RFC 7932 sections 4 and 5.
    let private wordAfter
        (windowBits : int)
        (before : byte[])
        (length : int)
        (address : int)
        (metablock : int)
        : byte[]
        =
        // Symbols 128 to 135 for up to 9 bytes, and after them those with extra bits.
        let command, copyExtra =
            if length <= 9 then
                128 + length - 2, (0, 0)
            else
                [ 192, 10, 1 ; 193, 12, 1 ; 194, 14, 2 ; 195, 18, 2 ; 196, 22, 3 ]
                |> List.pick (fun (command, first, bits) ->
                    if length < first + (1 <<< bits) then
                        Some (command, (length - first, bits))
                    else
                        None
                )

        let distance = min before.Length ((1 <<< windowBits) - 16) + 1 + address
        let bits = Numerics.BitOperations.Log2 (uint32<int> (distance + 3)) - 1
        let high = ((distance + 3) >>> bits) &&& 1
        let extra = distance + 3 - ((2 + high) <<< bits)
        oneOfEach windowBits before metablock 65 command (0, 0) (16 + 2 * (bits - 1) + high) [ copyExtra ; extra, bits ]

    [<Test>]
    let ``every transform of a word of every length is as on the host`` () : unit =
        let random = Random 3
        let before = Array.create 200 32uy
        let mutable empty = 0

        for transform = 0 to 121 do
            for length = 3 to 25 do
                // There are no words of the first length or the last.
                let bits = if length = 3 || length = 25 then 5 else wordBits length

                for word in [ 0 ; (1 <<< bits) - 1 ; random.Next (1 <<< bits) ] do
                    let address = (transform <<< bits) + word

                    let written =
                        BrotliDictionary.tryCopy length address
                        |> Option.map _.Length
                        |> Option.defaultValue 1

                    if written = 0 then
                        empty <- empty + 1

                    compare
                        (wordAfter 22 before length address (max 1 written))
                        [
                            { whole with
                                OfferedOut = 200
                            }
                            whole
                        ]
                    |> ignore<Observed list>

        empty |> shouldBeGreaterThan 10

    /// A metablock with one more command than a block can hold, or one more distance, and one type of block for them.
    /// The commands are all the same, and output nothing. The host is no oracle for this.
    [<TestCase "commands">]
    [<TestCase "distances">]
    let ``a metablock that outlasts its only block is refused`` (outlasted : string) : unit =
        let writer = StreamWriter (Random 0)
        // A window of 22 bits.
        writer.Bits 11 4
        writer.Length true 4
        writer.SmallNumber 0

        if outlasted = "commands" then
            writer.SmallNumber 0
        else
            // The first of two blocks of commands, and longer than the only block of distances.
            writer.SmallNumber 1
            writer.PrefixCode 4 [ 0 ] |> ignore<Map<int, int * int>>
            writer.PrefixCode 26 [ 25 ] |> ignore<Map<int, int * int>>
            writer.Bits 0xFFFFFF 24

        writer.SmallNumber 0
        // NPOSTFIX is 3. The first context mode, and one code in each context map.
        writer.Bits 3 2
        writer.Bits 0 8
        writer.PrefixCode 256 [ 65 ] |> ignore<Map<int, int * int>>

        // No literals, and a copy of four bytes.
        for _ in 1 .. (if outlasted = "commands" then 1 else 2) do
            writer.PrefixCode 704 [ 130 ] |> ignore<Map<int, int * int>>

        // A distance with 11 extra bits: section 4 makes it ((4092 + extra) <<< 3) + 1. With no output yet to copy from,
        // that is the first word of four bytes with the transform `OmitFirst 4`, which leaves nothing of it.
        writer.PrefixCode 400 [ 16 + (20 <<< 3) ] |> ignore<Map<int, int * int>>

        BrotliDictionary.tryCopy 4 (4352 <<< 3)
        |> Option.map _.Length
        |> shouldEqual (Some 0)

        let header = writer.ToArray().Length

        // Eight commands are 11 bytes, so from the header on the bytes repeat.
        for _ in 1..16 do
            writer.Bits (4352 - 4092) 11

        let opening = writer.ToArray ()

        let byteAt (index : int64) : byte =
            if index < int64<int> header then
                opening.[int<int64> index]
            else
                opening.[header + int<int64> ((index - int64<int> header) % 11L)]

        /// `length` bytes from `start` on.
        let from (start : int64) (length : int64) : ByteSource =
            ByteSource.create
                (uint64<int64> length)
                (fun position count ->
                    Array.init count (fun i -> byteAt (start + position + int64<int> i))
                    |> ImmutableCollectionsMarshal.AsImmutableArray
                )

        // All but the last byte of as many as one block holds, and then more.
        let offered = int64<int> header + 11L * (1L <<< 21) - 1L

        let before =
            BrotliDecoder.run (from 0L offered) 100UL (BrotliDecoder.start HostBrotli.version)
            |> orFail

        before.Result |> shouldEqual BrotliResult.NeedsMoreInput
        before.Consumed |> shouldEqual offered
        BrotliDecoder.totalOut before.State |> shouldEqual 0L

        let element =
            if outlasted = "commands" then
                BrotliElement.Command
            else
                BrotliElement.Distance

        let undecidable = BrotliUndecidable.OutlastsOnlyBlock (element, 16777216)

        BrotliDecoder.run (from offered 100L) 100UL before.State
        |> Result.map ignore<BrotliOutcome>
        |> shouldEqual (Error undecidable)

        BrotliUndecidable.describe undecidable
        |> shouldContainText $"a metablock of more than 16777216 %s{outlasted}"

    /// Two metablocks, the second of up to 16 MiB. Its first command has all but ten of the literals that one block can hold, and
    /// its second has many more than the metablock may output. That is an error when the ring buffer is next full, which is before
    /// the block's end unless `written` bytes came before.
    let private manyLiterals (written : int) : byte[] =
        let writer = StreamWriter (Random 0)
        // A window of 16 bits.
        writer.Bits 0 1

        if written > 0 then
            writer.Length false written
            // Not compressed.
            writer.Bits 1 1
            writer.Align ()

            for _ in 1..written do
                writer.Bits 65 8

        writer.Length true (1 <<< 24)
        // One type of block for everything, no postfix bits, the first context mode, and one code in each context map.
        writer.SmallNumber 0
        writer.SmallNumber 0
        writer.SmallNumber 0
        writer.Bits 0 10
        writer.PrefixCode 256 [ 65 ] |> ignore<Map<int, int * int>>
        // 22,594 literals and more, for which there are 24 bits, and a copy of two bytes, from the last distance again.
        writer.PrefixCode 704 [ 504 ] |> ignore<Map<int, int * int>>
        writer.PrefixCode 64 [ 0 ] |> ignore<Map<int, int * int>>
        writer.Bits ((1 <<< 24) - 10 - 22594) 24
        writer.Bits 0 24
        writer.ToArray ()

    [<Test>]
    let ``literals that outlast their only block are refused, unless the ring buffer is full first`` () : unit =
        let run (written : int) : Result<BrotliResult, BrotliUndecidable> =
            BrotliDecoder.run
                (ByteSource.ofImmutableArray (ImmutableArray.CreateRange (manyLiterals written)))
                20000000UL
                (BrotliDecoder.start HostBrotli.version)
            |> Result.map _.Result

        run 0 |> shouldEqual (Ok BrotliResult.Error)

        run 20
        |> shouldEqual (Error (BrotliUndecidable.OutlastsOnlyBlock (BrotliElement.Literal, 16777216)))

        // `TestBrotliNativeRefusals` has a guest that decodes this.
        Convert.ToHexString (manyLiterals 20)
        |> shouldEqual "3001104141414141414141414141414141414141414141F9FFFF0F002228F00B80F6F41F000000"

    /// The library writes a whole word past the end of its ring buffer, and moves that part to the start once the
    /// output has gone.
    [<Test>]
    let ``a word that runs over the end of the ring buffer is as on the host`` () : unit =
        let length = 24

        for before = 990 to 1023 do
            let output = Array.init before (fun i -> byte<int> (i * 7 % 251))

            // Transform 5 adds five bytes.
            for transform in [ 0 ; 5 ] do
                let address = (transform <<< wordBits length) + 3
                let written = (BrotliDictionary.tryCopy length address).Value.Length

                for metablock in [ written ; 3000 ] do
                    let stream = wordAfter 10 output length address metablock

                    for room in [ 0 ; 10 ; 1000 ; 1030 ] do
                        // With no room at first, and then with room for a part of it.
                        let calls =
                            [ 0 ; room ; room ; whole.OfferedOut ]
                            |> List.map (fun room ->
                                { whole with
                                    OfferedOut = room
                                }
                            )

                        if metablock = written then
                            compare stream calls |> ended |> shouldEqual true
                        else
                            (compare stream calls |> List.last).TotalOut
                            |> shouldBeGreaterThan (int64<int> before)

    /// The host shows this only of an instance that has been given room without a buffer. That is an error, after which it
    /// has no output waiting, and so has finished if it has read the stream to its end.
    [<Test>]
    let ``a stream has been read whole when it has on the host`` () : unit =
        for streamIsWhole, room in List.allPairs [ false ; true ] [ 3 ; 100 ] do
            let stream = HostBrotli.compress 0 5 22 [ "some data"B, false ]

            let offered = if streamIsWhole then stream.Length else stream.Length - 1

            let host = HostBrotli.BrotliDecoderCreateInstance (0n, 0n, 0n)

            try
                let output = Array.zeroCreate<byte> 100

                let call (offered : int) (nextOut : nativeint) : int * unativeint =
                    HostBrotli.withPinned
                        stream
                        (fun input ->
                            let mutable availableIn = unativeint<int> offered
                            let mutable nextIn = input
                            let mutable availableOut = unativeint<int> room
                            let mutable nextOut = nextOut
                            let mutable total = 0un

                            let result =
                                HostBrotli.BrotliDecoderDecompressStream (
                                    host,
                                    &availableIn,
                                    &nextIn,
                                    &availableOut,
                                    &nextOut,
                                    &total
                                )

                            result, total
                        )

                let first = HostBrotli.withPinned output (call offered)
                call 0 0n |> fst |> shouldEqual (resultNumber BrotliResult.Error)
                let finished = HostBrotli.BrotliDecoderIsFinished host <> 0

                let outcome =
                    BrotliDecoder.run
                        (ByteSource.ofImmutableArray (ImmutableArray.Create<byte> (stream, 0, offered)))
                        (uint64<int> room)
                        (BrotliDecoder.start HostBrotli.version)
                    |> orFail

                (resultNumber outcome.Result, unativeint<int64> (BrotliDecoder.totalOut outcome.State))
                |> shouldEqual first

                BrotliDecoder.isReadWhole outcome.State |> shouldEqual finished
                finished |> shouldEqual streamIsWhole

                fst first
                |> shouldEqual (
                    if not streamIsWhole then 2
                    elif room = 3 then 3
                    else 1
                )
            finally
                HostBrotli.BrotliDecoderDestroyInstance host

    let private crc (bytes : byte seq) : uint32 =
        Crc32.update (ImmutableArray.CreateRange bytes) 0u

    /// The check values that RFC 7932 gives for its tables: appendix A, appendix B and section 7.1.
    [<Test>]
    let ``the tables are those of RFC 7932`` () : unit =
        let words = BrotliDictionary.words.Force ()
        (words.Length, crc words) |> shouldEqual (122784, 0x5136cb04u)

        let transforms =
            BrotliDictionary.transforms
            |> Seq.collect (fun (prefix, change, suffix) ->
                let number =
                    match change with
                    | WordChange.Unchanged -> 0
                    | WordChange.UppercaseFirst -> 1
                    | WordChange.UppercaseAll -> 2
                    | WordChange.OmitFirst n -> 2 + n
                    | WordChange.OmitLast n -> 11 + n

                Seq.concat [ Seq.append prefix [ 0uy ; byte<int> number ] ; Seq.append suffix [ 0uy ] ]
            )
            |> Array.ofSeq

        (transforms.Length, crc transforms) |> shouldEqual (648, 0x3d965f81u)

        for table, expected in
            [
                BrotliTables.utf8Last, 0x8e91efb7u
                BrotliTables.utf8SecondLast, 0xd01a32f4u
                BrotliTables.signedMagnitude, 0x0dd7a0d6u
            ] do
            Seq.init 256 (fun b -> byte<int> (table (byte<int> b)))
            |> crc
            |> shouldEqual expected
