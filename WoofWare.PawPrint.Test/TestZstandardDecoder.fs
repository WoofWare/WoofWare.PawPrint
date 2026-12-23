namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.IO
open System.Runtime.InteropServices
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

[<Struct ; StructLayout(LayoutKind.Sequential)>]
type private ZstdBuffer =
    {
        mutable Address : nativeint
        mutable Size : unativeint
        mutable Position : unativeint
    }

type private CreateContext = delegate of unit -> nativeint
type private FreeContext = delegate of nativeint -> unativeint
type private SetParameter = delegate of nativeint * int * int -> unativeint
type private Reset = delegate of nativeint * int -> unativeint
type private DecompressStream = delegate of nativeint * byref<ZstdBuffer> * byref<ZstdBuffer> -> unativeint
type private CompressStream = delegate of nativeint * byref<ZstdBuffer> * byref<ZstdBuffer> * int -> unativeint
type private SetSourceSize = delegate of nativeint * uint64 -> unativeint
type private Decompress = delegate of nativeint * unativeint * nativeint * unativeint -> unativeint
type private Bound = delegate of nativeint * unativeint -> uint64
type private ErrorName = delegate of unativeint -> nativeint
type private IsError = delegate of unativeint -> uint32

/// The Zstandard entry points of .NET 11's `libSystem.IO.Compression.Native`, which has the runtime's own Zstandard
/// linked into it. This test process runs on .NET 10, which has none.
[<RequireQualifiedAccess>]
module private HostZstd =
    let private library : Lazy<nativeint> =
        lazy
            let directory =
                FrameworkUnderTest.requireSharedFrameworkDirectoryOf EmulatedRuntime.Net11

            let extension = if OperatingSystem.IsMacOS () then "dylib" else "so"

            NativeLibrary.Load (Path.Combine (directory, $"libSystem.IO.Compression.Native.%s{extension}"))

    let private export<'signature when 'signature :> Delegate and 'signature : not null>
        (name : string)
        : Lazy<'signature>
        =
        lazy
            NativeLibrary.GetExport (library.Value, name)
            |> Marshal.GetDelegateForFunctionPointer<'signature>

    let private createCCtx = export<CreateContext> "ZSTD_createCCtx"
    let private freeCCtx = export<FreeContext> "ZSTD_freeCCtx"
    let private setCParameter = export<SetParameter> "ZSTD_CCtx_setParameter"
    let private setSourceSize = export<SetSourceSize> "ZSTD_CCtx_setPledgedSrcSize"
    let private compressStream = export<CompressStream> "ZSTD_compressStream2"
    let private createDCtx = export<CreateContext> "ZSTD_createDCtx"
    let private freeDCtx = export<FreeContext> "ZSTD_freeDCtx"
    let setParameter = export<SetParameter> "ZSTD_DCtx_setParameter"
    let reset = export<Reset> "ZSTD_DCtx_reset"
    let decompressStream = export<DecompressStream> "ZSTD_decompressStream"
    let private decompress' = export<Decompress> "ZSTD_decompress"
    let private bound' = export<Bound> "ZSTD_decompressBound"
    let private errorName' = export<ErrorName> "ZSTD_getErrorName"
    let private isError' = export<IsError> "ZSTD_isError"

    let withPinned (data : byte[]) (f : nativeint -> 'a) : 'a =
        let pinned = GCHandle.Alloc (data, GCHandleType.Pinned)

        try
            f (pinned.AddrOfPinnedObject ())
        finally
            pinned.Free ()

    let isError (result : uint64) : bool =
        isError'.Value.Invoke (unativeint<uint64> result) <> 0u

    let errorName (result : uint64) : string =
        errorName'.Value.Invoke (unativeint<uint64> result) |> Marshal.PtrToStringUTF8

    let withDecoder (f : nativeint -> 'a) : 'a =
        let context = createDCtx.Value.Invoke ()

        try
            f context
        finally
            freeDCtx.Value.Invoke context |> shouldEqual 0un

    let decompress (data : byte[]) (output : byte[] option) : uint64 =
        withPinned
            data
            (fun input ->
                let run (address : nativeint) (size : int) : uint64 =
                    decompress'.Value.Invoke (address, unativeint<int> size, input, unativeint<int> data.Length)
                    |> uint64<unativeint>

                match output with
                | None -> run 0n 0
                | Some output -> withPinned output (fun address -> run address output.Length)
            )

    let bound (data : byte[]) : uint64 =
        withPinned data (fun input -> bound'.Value.Invoke (input, unativeint<int> data.Length))

    /// The pieces compressed as one frame, each flushed.
    let compress (parameters : (int * int) list) (saysSize : bool) (pieces : byte[] list) : byte[] =
        let context = createCCtx.Value.Invoke ()

        let check (result : unativeint) : unit =
            if isError (uint64<unativeint> result) then
                failwith (errorName (uint64<unativeint> result))

        try
            for parameter, value in parameters do
                setCParameter.Value.Invoke (context, parameter, value) |> check

            if saysSize then
                setSourceSize.Value.Invoke (context, pieces |> Seq.sumBy (fun piece -> uint64<int> piece.Length))
                |> check

            let last = pieces.Length - 1

            [|
                for index, piece in List.indexed pieces do
                    let output = Array.zeroCreate<byte> (piece.Length + piece.Length / 100 + 5000)

                    withPinned
                        piece
                        (fun input ->
                            withPinned
                                output
                                (fun address ->
                                    let mutable source =
                                        {
                                            Address = input
                                            Size = unativeint<int> piece.Length
                                            Position = 0un
                                        }

                                    let mutable target =
                                        {
                                            Address = address
                                            Size = unativeint<int> output.Length
                                            Position = 0un
                                        }

                                    let left =
                                        compressStream.Value.Invoke (
                                            context,
                                            &target,
                                            &source,
                                            (if index = last then 2 else 1)
                                        )

                                    check left
                                    left |> shouldEqual 0un
                                    Array.truncate (int<unativeint> target.Position) output
                                )
                        )
            |]
            |> Array.concat
        finally
            freeCCtx.Value.Invoke context |> shouldEqual 0un

/// Writes bits to be read from the last to the first, as Zstandard reads its codes.
[<Sealed>]
type private BackwardBits () =
    let bytes = ResizeArray<byte> ()
    let mutable pending = 0UL
    let mutable count = 0

    /// Adds up to 32 bits that are to be read before all that have been added.
    member _.Add (value : int) (bits : int) : unit =
        pending <- pending ||| ((uint64<int> value &&& ((1UL <<< bits) - 1UL)) <<< count)
        count <- count + bits

        while count >= 8 do
            bytes.Add (byte<uint64> pending)
            pending <- pending >>> 8
            count <- count - 8

    /// The bytes, with the marker that says where the bits end.
    member _.ToArray () : byte[] =
        [| yield! bytes ; byte<uint64> (pending ||| (1UL <<< count)) |]

/// Writes the tables of finite state entropy codes (RFC 8878 section 4.1.1).
[<RequireQualifiedAccess>]
module private FseTable =
    /// `FSE_writeNCount`: the counts of a finite state entropy table, whose magnitudes make up `1 <<< log`.
    let write (log : int) (counts : int[]) : byte[] =
        let bits = ResizeArray<bool> ()

        let add (value : int) (size : int) : unit =
            for i in 0 .. size - 1 do
                bits.Add ((value >>> i) &&& 1 = 1)

        add (log - 5) 4
        let mutable remaining = (1 <<< log) + 1
        let mutable symbol = 0

        while remaining > 1 do
            let count = counts.[symbol]
            let width = Numerics.BitOperations.Log2 (uint32<int> remaining) + 1
            let threshold = 1 <<< (width - 1)
            let max = 2 * threshold - 1 - remaining
            remaining <- remaining - abs count
            let value = count + 1
            let value = if value >= threshold then value + max else value
            add value (if value < max then width - 1 else width)
            symbol <- symbol + 1

            if count = 0 then
                let start = symbol

                while counts.[symbol] = 0 do
                    symbol <- symbol + 1

                let zeros = symbol - start

                for _ in 1 .. zeros / 3 do
                    add 3 2

                add (zeros % 3) 2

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

    /// A random table of `1 <<< log` states, with symbols up to `maxSymbol`.
    let random (random : Random) (log : int) (maxSymbol : int) : byte[] =
        let table = Array.zeroCreate<int> (random.Next (2, maxSymbol + 2))
        table.[table.Length - 1] <- 1

        let used =
            Array.init (random.Next (1, 20)) (fun _ -> random.Next table.Length)
            |> Array.distinct

        for symbol in used do
            table.[symbol] <- 1

        for _ in 1 .. (1 <<< log) - Array.sum table do
            let symbol = used.[random.Next used.Length]
            table.[symbol] <- table.[symbol] + 1

        for symbol in 0 .. table.Length - 1 do
            if table.[symbol] = 1 && random.Next 2 = 0 then
                table.[symbol] <- -1

        write log table

/// Writes the weights that describe a Huffman code (RFC 8878 section 4.2.1).
[<RequireQualifiedAccess>]
module private HuffmanWeights =
    /// Each in four bits.
    let direct (weights : int[]) : byte[] =
        let padded = Array.append weights [| 0 |]

        Array.append
            [| byte<int> (127 + weights.Length) |]
            (Array.init ((weights.Length + 1) / 2) (fun i -> byte<int> ((padded.[2 * i] <<< 4) ||| padded.[2 * i + 1])))

    /// In a finite state entropy code, whose table is of `1 <<< log` states and may have symbols that are not used.
    let compressed (random : Random) (log : int) (weights : int[]) : byte[] option =
        let used = Array.distinct weights

        let table =
            Array.create (1 + max (Array.max weights) (if random.Next 2 = 0 then random.Next 30 else 0)) 0

        for weight in used do
            table.[weight] <- 1

        // The last must have a count, and it need not be used.
        table.[table.Length - 1] <- 1

        for _ in 1 .. (1 <<< log) - Array.sum table do
            let weight = used.[random.Next used.Length]
            table.[weight] <- table.[weight] + 1

        for symbol in 0 .. table.Length - 1 do
            if table.[symbol] = 1 && random.Next 2 = 0 then
                table.[symbol] <- -1

        let states = Fse.build log table
        let bits = BackwardBits ()

        // Two states take turns, and each is found from the one after it.
        let next = [| -1 ; -1 |]

        for index in weights.Length - 1 .. -1 .. 0 do
            let turn = index % 2

            let candidates =
                states
                |> Array.indexed
                |> Array.filter (fun (_, state) ->
                    state.Symbol = weights.[index]
                    && (next.[turn] = -1
                        || (state.Next <= next.[turn] && next.[turn] < state.Next + (1 <<< state.Bits)))
                )

            let number, state = candidates.[random.Next candidates.Length]

            if next.[turn] <> -1 then
                bits.Add (next.[turn] - state.Next) state.Bits

            next.[turn] <- number

        if weights.Length < 2 then
            None
        else

        bits.Add next.[1] log
        bits.Add next.[0] log
        let content = Array.append (FseTable.write log table) (bits.ToArray ())

        if content.Length > 127 then
            None
        else
            Some (Array.append [| byte<int> content.Length |] content)

    /// In one way or the other. Now and then the code that they describe is not one, or its table is too large.
    let write (random : Random) (weights : int[]) : byte[] =
        let isDirect = random.Next 2 = 0

        /// As large as it may be, or larger. There is room for no more than 15 in four bits, and in the other way for
        /// no more than 91.
        let large () : int =
            random.Next (11, (if isDirect then 16 else 92))

        let weights =
            match random.Next 60 with
            // Twice as many of each, so that no symbol has the longest code.
            | 0 -> weights |> Array.map (fun weight -> if weight = 0 then 0 else weight + 1)
            | 1 -> Array.create (random.Next (1, 100)) (large ())
            | 2 ->
                let which = random.Next weights.Length
                let instead = large ()
                weights |> Array.mapi (fun i weight -> if i = which then instead else weight)
            | _ -> weights

        let log =
            match random.Next 20 with
            | 0 -> 7
            | n -> 5 + n % 2

        if isDirect then
            direct weights
        else
            compressed random log weights |> Option.defaultWith (fun () -> direct weights)

/// Writes made-up frames, with blocks that a compressor never writes.
[<Sealed>]
type private FrameWriter (random : Random) =
    let littleEndian (value : int64) (size : int) : byte[] =
        Array.init size (fun i -> byte<int64> (value >>> (8 * i)))

    member _.Bytes (count : int) : byte[] =
        let data = Array.zeroCreate<byte> count
        random.NextBytes data
        data

    /// One block of `kind` (0 to 3), whose header says `size`.
    member _.Block (isLast : bool) (kind : int) (size : int) (content : byte[]) : byte[] =
        Array.append (littleEndian (int64<int> ((size <<< 3) ||| (kind <<< 1) ||| (if isLast then 1 else 0))) 3) content

    /// A frame's header, of which `window` is the byte for the size of its window, if it has one, and `content` the
    /// size of its content.
    member _.Header (window : byte option) (content : int64 option) (hasChecksum : bool) : byte[] =
        let isSingle = window.IsNone

        let code, field =
            match content with
            | None -> 0, [||]
            | Some size when size < 256L && isSingle -> 0, littleEndian size 1
            | Some size when size >= 256L && size < 65792L && random.Next 2 = 0 -> 1, littleEndian (size - 256L) 2
            | Some size when size < (1L <<< 32) && random.Next 3 <> 0 -> 2, littleEndian size 4
            | Some size -> 3, littleEndian size 8

        Array.concat
            [
                [| 0x28uy ; 0xB5uy ; 0x2Fuy ; 0xFDuy |]
                [|
                    byte<int> ((code <<< 6) ||| (if isSingle then 32 else 0) ||| (if hasChecksum then 4 else 0))
                |]
                Option.toArray window
                field
            ]

    member _.Skippable (content : byte[]) : byte[] =
        Array.concat
            [
                [| 0x50uy + byte<int> (random.Next 16) ; 0x2Auy ; 0x4Duy ; 0x18uy |]
                littleEndian (int64<int> content.Length) 4
                content
            ]

    /// A literals section that says there are `size`, and has `content`.
    member private _.LiteralsHeader (kind : int) (size : int) : byte[] =
        if size < 32 && random.Next 2 = 0 then
            [| byte<int> (kind ||| (size <<< 3)) |]
        elif size < 4096 && random.Next 4 <> 0 then
            littleEndian (int64<int> (kind ||| (1 <<< 2) ||| (size <<< 4))) 2
        else
            littleEndian (int64<int> (kind ||| (3 <<< 2) ||| (size <<< 4))) 3

    member this.RawLiterals (content : byte[]) : byte[] =
        Array.append (this.LiteralsHeader 0 content.Length) content

    member this.RepeatedLiterals (value : byte) (size : int) : byte[] =
        Array.append (this.LiteralsHeader 1 size) [| value |]

    /// Literals in a random Huffman code, and that code, to use again. `previous` is one to use again now. Now and then
    /// a stream ends a little early or late.
    member _.HuffmanLiterals (previous : (int * int)[] option) (size : int) : byte[] * (int * int)[] =
        let table, codes =
            match previous with
            | Some codes -> [||], codes
            | None ->
                // Half the time, the longest that a code may have, which only the slower decoders read.
                let longest = if random.Next 2 = 0 then 12 else random.Next (2, 12)
                let count = random.Next (2, min 129 ((1 <<< longest) + 1))
                let lengths = ResizeArray<int> [ 0 ]
                let isDeep = random.Next 2 = 0

                while lengths.Count < count do
                    let mutable i =
                        if isDeep then
                            lengths.Count - 1
                        else
                            random.Next lengths.Count

                    while lengths.[i] = longest do
                        i <- random.Next lengths.Count

                    lengths.[i] <- lengths.[i] + 1
                    lengths.Add lengths.[i]

                let deepest = Seq.max lengths
                let lengths = lengths.ToArray ()
                random.Shuffle lengths
                let weights = lengths |> Array.map (fun length -> deepest + 1 - length)
                let codes = Array.create<int * int> count (0, 0)
                let mutable next = 0

                for weight in 1..deepest do
                    for symbol in 0 .. count - 1 do
                        if weights.[symbol] = weight then
                            codes.[symbol] <- (next >>> (weight - 1)), lengths.[symbol]
                            next <- next + (1 <<< (weight - 1))

                // The last is not written, because it follows from the rest.
                HuffmanWeights.write random (Array.truncate (count - 1) weights), codes

        let stream (size : int) : byte[] =
            let bits = BackwardBits ()

            // Zstandard decodes these few with the careful loop, however much data there is.
            if size < 4 && random.Next 2 = 0 then
                bits.Add (random.Next ()) 31
                bits.Add (random.Next ()) 31

            // What is read last.
            match random.Next 60 with
            // Too much.
            | 0 -> bits.Add (random.Next 256) (random.Next 9)
            | 1 ->
                for _ in 1 .. random.Next (1, 12) do
                    bits.Add (random.Next 256) 8
            | _ -> ()

            let size =
                match random.Next 60 with
                | 0 -> size + 1
                | 1 -> max 0 (size - 1)
                | 2
                | 3 when size > 1 ->
                    // Only the first few bits of a symbol, which may not be the last that is wanted.
                    let code, length = codes.[random.Next codes.Length]
                    let known = random.Next length
                    bits.Add (code >>> (length - known)) known
                    size - random.Next (1, 3)
                | _ -> size

            for _ in 1..size do
                bits.Add <|| codes.[random.Next codes.Length]

            bits.ToArray ()

        let isSingle = size < 6 || (size < 1024 && random.Next 3 = 0)

        let streams =
            if isSingle then
                stream size
            else
                let segment = (size + 3) / 4

                let streams =
                    [|
                        stream segment
                        stream segment
                        stream segment
                        stream (size - 3 * segment)
                    |]

                Array.concat
                    [
                        yield!
                            streams
                            |> Seq.take 3
                            |> Seq.map (fun stream -> littleEndian (int64<int> stream.Length) 2)
                        yield! streams
                    ]

        let compressed = Array.append table streams
        let kind = if previous.IsSome then 3L else 2L
        let sizes = max size compressed.Length

        let header =
            let write (format : int64) (bits : int) (bytes : int) : byte[] =
                littleEndian
                    (kind
                     ||| (format <<< 2)
                     ||| (int64<int> size <<< 4)
                     ||| (int64<int> compressed.Length <<< (4 + bits)))
                    bytes

            if isSingle then write 0L 10 3
            elif sizes < 1024 && random.Next 4 <> 0 then write 1L 10 3
            elif sizes < 16384 && random.Next 4 <> 0 then write 2L 14 4
            else write 3L 18 5

        Array.append header compressed, codes

    member private _.SequenceCount (count : int) : byte[] =
        if count < 128 then
            [| byte<int> count |]
        elif count < 0x7F00 then
            [| byte<int> (128 + (count >>> 8)) ; byte<int> count |]
        else
            Array.append [| 255uy |] (littleEndian (int64<int> (count - 0x7F00)) 2)

    /// `count` sequences, which are all coded alike, by symbols that `literalLength`, `offset` and `matchLength` are,
    /// and differ in their extra bits, of which there are `bits` in each.
    member this.UniformSequences
        (count : int)
        (literalLength : int)
        (offset : int)
        (matchLength : int)
        (bits : int)
        : byte[]
        =
        let content = BackwardBits ()

        for _ in 1..count do
            let mutable left = bits

            while left > 0 do
                let some = min left 16
                content.Add (random.Next (1 <<< some)) some
                left <- left - some

        Array.concat
            [
                this.SequenceCount count
                [| 0b01010100uy |]
                [| byte<int> literalLength ; byte<int> offset ; byte<int> matchLength |]
                content.ToArray ()
            ]

    /// Sequences whose literal lengths and match lengths are random bits, in the default tables or in random ones, and
    /// whose offsets are all of the symbol `offset`, or now and then of any up to it. The bits may run out.
    member this.RandomLengths (count : int) (offset : int) (size : int) : byte[] =
        let table (maxLog : int) (maxSymbol : int) : int * byte[] =
            // Now and then too large, or with a symbol that there is not.
            let log =
                if random.Next 40 = 0 then
                    maxLog + 1
                else
                    random.Next (5, maxLog + 1)

            let maxSymbol =
                if random.Next 40 = 0 then
                    maxSymbol + 1
                else
                    random.Next (1, maxSymbol + 1)

            2, FseTable.random random log maxSymbol

        let defaultOr (maxSymbol : int) : int * byte[] =
            if random.Next 3 = 0 then 0, [||] else table 9 maxSymbol

        let literalLengthKind, literalLengths = defaultOr 35
        let matchLengthKind, matchLengths = defaultOr 52

        let offsetKind, offsets =
            if offset > 0 && random.Next 4 = 0 then
                table 8 offset
            else
                1, [| byte<int> offset |]

        Array.concat
            [
                this.SequenceCount count
                [|
                    byte<int> ((literalLengthKind <<< 6) ||| (offsetKind <<< 4) ||| (matchLengthKind <<< 2))
                |]
                literalLengths
                offsets
                matchLengths
                this.Bytes size
            ]

    /// Sequences of random bits, in the default tables or in those before.
    member this.RandomSequences (count : int) (size : int) : byte[] =
        Array.concat
            [
                this.SequenceCount count
                [| (if random.Next 4 = 0 then 0xFCuy else 0uy) |]
                this.Bytes size
            ]

/// What a call offers: how much input, of what there is, and how much room for output.
type private ZstdCall =
    {
        OfferedIn : int
        /// Or a negative number for an output that has no address.
        OfferedOut : int
    }

/// Something done to a decoder that may already have been used.
[<RequireQualifiedAccess>]
type private ZstdAction =
    | Decompress of ZstdCall
    /// Turn to another stream, without telling the decoder.
    | Offer of byte[]
    | Reset of ZstandardReset
    | SetMaxWindowLog of int

type private ZstdObserved =
    {
        Answer : uint64
        Consumed : int64
        Produced : int64
    }

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestZstandardDecoder =
    let private answer (result : Result<uint64, ZstandardError>) : uint64 =
        match result with
        | Ok answer -> answer
        | Error error -> ZstandardError.toResult error

    let private inputOf (data : byte[]) (offset : int) (size : int) : ZstandardInput =
        {
            Size = uint64<int> size
            Read =
                fun position count ->
                    if count <= 0 || position < 0L || position + int64<int> count > int64<int> size then
                        failwith $"asked for %d{count} bytes from %d{position} of %d{size}"

                    ImmutableArray.Create<byte> (data, offset + int<int64> position, count)
        }

    /// Whether `f` refuses because of what Zstandard might have overwritten.
    let private orRefusal (f : unit -> 'a) : 'a option =
        try
            Some (f ())
        with Failure message when message.StartsWith ("ZstandardDecoder: refusing", StringComparison.Ordinal) ->
            None

    /// Checks what `output`, that Zstandard wrote to, begins with.
    let private shouldBegin (output : byte[]) (expected : ImmutableArray<byte>) : unit =
        if not (expected.AsSpan().SequenceEqual (ReadOnlySpan<byte> (output, 0, expected.Length))) then
            Convert.ToHexString (expected.AsSpan ())
            |> shouldEqual (Convert.ToHexString (output, 0, expected.Length))

    /// Does the same to both decoders, and checks that each did the same. What each call did, up to one that is
    /// refused, and whether one was.
    let private compareActions (actions : ZstdAction list) : ZstdObserved list * bool =
        HostZstd.withDecoder (fun context ->
            let observed = ResizeArray<ZstdObserved> ()

            /// How both answer a change to the decoder.
            let change
                (expected : unativeint)
                (actual : Result<ZstandardDecoderState, ZstandardError>)
                (state : ZstandardDecoderState)
                : ZstandardDecoderState
                =
                actual
                |> Result.map (fun _ -> 0UL)
                |> answer
                |> shouldEqual (uint64<unativeint> expected)

                actual |> Result.defaultValue state

            let rec go
                (state : ZstandardDecoderState)
                (data : byte[])
                (offset : int)
                (actions : ZstdAction list)
                : bool
                =
                match actions with
                | [] -> false
                | ZstdAction.Offer data :: actions -> go state data 0 actions
                | ZstdAction.Reset what :: actions ->
                    let directive =
                        match what with
                        | ZstandardReset.Session -> 1
                        | ZstandardReset.Parameters -> 2
                        | ZstandardReset.SessionAndParameters -> 3

                    let state =
                        change
                            (HostZstd.reset.Value.Invoke (context, directive))
                            (ZstandardDecoder.reset what state)
                            state

                    go state data offset actions
                | ZstdAction.SetMaxWindowLog log :: actions ->
                    let state =
                        change
                            (HostZstd.setParameter.Value.Invoke (context, 100, log))
                            (ZstandardDecoder.setMaxWindowLog log state)
                            state

                    go state data offset actions
                | ZstdAction.Decompress call :: actions ->

                let offered = min call.OfferedIn (data.Length - offset)
                let room = max call.OfferedOut 0
                let output = Array.create<byte> room 0xEEuy

                let mutable source =
                    {
                        Address = 0n
                        Size = unativeint<int> offered
                        Position = 0un
                    }

                let mutable target =
                    {
                        Address = 0n
                        Size = unativeint<int> room
                        Position = 0un
                    }

                let expected =
                    HostZstd.withPinned
                        // Not empty, so that it has an address.
                        (Array.append (Array.sub data offset offered) [| 0uy |])
                        (fun input ->
                            HostZstd.withPinned
                                output
                                (fun pinned ->
                                    source.Address <- input
                                    target.Address <- (if call.OfferedOut < 0 then 0n else pinned)
                                    HostZstd.decompressStream.Value.Invoke (context, &target, &source)
                                )
                        )

                let outcome =
                    orRefusal (fun () ->
                        ZstandardDecoder.run
                            (inputOf data offset offered)
                            (call.OfferedOut < 0)
                            (uint64<int> room)
                            state
                    )

                match outcome with
                | None -> true
                | Some outcome ->

                let actual =
                    {
                        Answer = answer outcome.Answer
                        Consumed = outcome.Consumed
                        Produced = outcome.Produced
                    }

                actual
                |> shouldEqual
                    {
                        Answer = uint64<unativeint> expected
                        Consumed = int64<unativeint> source.Position
                        Produced = int64<unativeint> target.Position
                    }

                // A call that failed may have written more, which it does not say.
                if not (ZstandardError.isError actual.Answer) then
                    int64<int> outcome.Written.Length |> shouldEqual actual.Produced

                shouldBegin output outcome.Written
                observed.Add actual
                go outcome.State data (offset + int<int64> actual.Consumed) actions

            let isRefused = go ZstandardDecoder.start [||] 0 actions
            List.ofSeq observed, isRefused
        )

    /// Divides one stream into calls, each going on from where the last left the input.
    let private compare (data : byte[]) (calls : ZstdCall list) : ZstdObserved list * bool =
        ZstdAction.Offer data :: List.map ZstdAction.Decompress calls |> compareActions

    /// Checks that `ZSTD_decompress` does the same with each amount of room, and what it answers, unless it is refused.
    let private compareWhole (data : byte[]) (rooms : int list) : uint64 option list =
        ZstandardDecoder.bound (inputOf data 0 data.Length)
        |> shouldEqual (HostZstd.bound data)

        [
            for room in rooms do
                let output =
                    if room < 0 then
                        None
                    else
                        Some (Array.create<byte> room 0xEEuy)

                let expected = HostZstd.decompress data output

                let actual =
                    orRefusal (fun () ->
                        ZstandardDecoder.decompress
                            (inputOf data 0 data.Length)
                            output.IsNone
                            (uint64<int> (max room 0))
                    )

                match actual with
                | None -> None
                | Some (written, error) ->

                let result =
                    match error with
                    | None -> uint64<int> written.Length
                    | Some error -> ZstandardError.toResult error

                result |> shouldEqual expected

                match output with
                | None -> written.Length |> shouldEqual 0
                | Some output -> shouldBegin output written

                Some result
        ]

    let private whole : ZstdCall =
        {
            OfferedIn = Int32.MaxValue
            OfferedOut = 1 <<< 18
        }

    let private genCalls : Gen<ZstdCall list> =
        gen {
            let! inCeiling = Gen.elements [ 1 ; 5 ; 300 ; 20000 ; 200000 ]
            let! outCeiling = Gen.elements [ 1 ; 20 ; 5000 ; 200000 ]

            let genCall =
                gen {
                    let! offeredIn = Gen.choose (0, inCeiling)
                    let! offeredOut = Gen.choose (-1, outCeiling)

                    return
                        {
                            OfferedIn = offeredIn
                            OfferedOut = offeredOut
                        }
                }

            // Half the time, few enough to leave most of the stream to calls that offer everything.
            let! count = Gen.elements [ 0 ; 4 ; 40 ; 80 ]
            let! calls = Gen.listOfLength count genCall
            return calls @ List.replicate 6 whole
        }

    let private genRandom : Gen<Random> =
        Gen.choose (0, Int32.MaxValue) |> Gen.map Random

    /// Data that the compressor codes in each of its ways: as it is, as one byte repeated, in each kind of Huffman
    /// code, and as matches of every distance.
    let private makeData (random : Random) : byte[] =
        let length =
            match random.Next 8 with
            | n when n < 3 -> random.Next 60
            | n when n < 6 -> random.Next 5000
            | 6 -> random.Next (30000, 70000)
            | _ -> random.Next (130000, 300000)

        match random.Next 6 with
        | 0 ->
            let data = Array.zeroCreate<byte> length
            random.NextBytes data
            data
        | 1 ->
            let symbols = random.Next (2, 200)
            Array.init length (fun _ -> byte<int> (random.Next symbols))
        | 2 ->
            // Few of some symbols and many of others.
            Array.init length (fun _ -> byte<int> (random.Next (1 + random.Next 255)))
        | 3 ->
            let mutable value = 0uy

            Array.init
                length
                (fun _ ->
                    if random.Next 100 = 0 then
                        value <- byte<int> (random.Next 256)

                    value
                )
        | 4 -> Array.create length (byte<int> (random.Next 256))
        | _ ->
            let block = Array.zeroCreate<byte> (random.Next (1, 60000))
            random.NextBytes block

            Array.init
                length
                (fun i ->
                    if random.Next 50 = 0 then
                        byte<int> (random.Next 256)
                    else
                        block.[i % block.Length]
                )

    let private makeFrame (random : Random) : byte[] =
        let pieces = if random.Next 3 = 0 then random.Next (2, 5) else 1

        HostZstd.compress
            [
                100, [| -50 ; -1 ; 1 ; 2 ; 3 ; 5 ; 9 ; 13 ; 19 |].[random.Next 9]
                101, (if random.Next 2 = 0 then random.Next (10, 16) else 0)
                200, random.Next 2
                201, random.Next 2
            ]
            (random.Next 2 = 0)
            (List.init pieces (fun _ -> makeData random))

    /// A few frames, some of which are to be skipped, and now and then something after them.
    let private genStream : Gen<byte[]> =
        gen {
            let! random = genRandom
            let writer = FrameWriter random
            let count = if random.Next 3 = 0 then random.Next (2, 4) else 1

            return
                [|
                    for _ in 1..count do
                        if random.Next 6 = 0 then
                            yield writer.Skippable (writer.Bytes (random.Next 300))

                        yield makeFrame random

                    if random.Next 8 = 0 then
                        yield writer.Bytes (random.Next 12)
                |]
                |> Array.concat
        }

    let private isError (answer : uint64) : bool = ZstandardError.isError answer

    /// What a call answered, or, for one that decompresses whole frames, whether it output anything.
    let private nameOf (answer : uint64) : string =
        if isError answer then ZstandardError.describe answer
        elif answer = 0UL then "nothing"
        else "something"

    [<Test>]
    let ``valid frames are read as on the host, however they are divided`` () : unit =
        let property (cover : string -> unit) (stream : byte[], calls : ZstdCall list) : unit =
            let observed, isRefused = compare stream calls
            isRefused |> shouldEqual false

            if observed |> List.exists (fun call -> call.Answer = 0UL) then
                cover "ended"

            // The whole of the output fits, and it is not one frame decoded at once.
            if
                observed.Length > 1
                && observed |> List.sumBy (fun call -> call.Produced) > 100000L
            then
                cover "long"

            // The last byte was held back.
            if observed |> List.exists (fun call -> call.Answer = 1UL) then
                cover "held back"

            let size = observed |> List.sumBy (fun call -> int<int64> call.Produced)

            for result in compareWhole stream [ size ; size + 100 ; size + 400000 ; max 0 (size - 1) ; size / 2 ; -1 ] do
                match result with
                | Some result when not (isError result) -> cover "whole"
                | _ -> ()

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 250)
                (Arb.fromGen (Gen.zip genStream genCalls))
                property

        for label in [ "ended" ; "long" ; "held back" ; "whole" ] do
            coverage.Count label |> shouldBeGreaterThan 20

    [<Test>]
    let ``corrupted frames fail as on the host`` () : unit =
        let genCorrupted =
            gen {
                let! random = genRandom
                let corrupted = makeFrame random

                for _ in 0 .. random.Next 3 do
                    let index =
                        random.Next (
                            if random.Next 2 = 0 then
                                min 60 corrupted.Length
                            else
                                corrupted.Length
                        )

                    corrupted.[index] <- corrupted.[index] ^^^ (1uy <<< random.Next 8)

                return
                    if random.Next 5 = 0 then
                        Array.truncate (random.Next corrupted.Length) corrupted
                    else
                        corrupted
            }

        let property (cover : string -> unit) (stream : byte[], calls : ZstdCall list) : unit =
            let observed, _ = compare stream calls

            for call in observed do
                cover (nameOf call.Answer)

            for result in compareWhole stream [ 300000 ; 1000 ] do
                match result with
                | None -> cover "refused"
                | Some result -> cover (nameOf result)

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 1000)
                (Arb.fromGen (Gen.zip genCorrupted genCalls))
                property

        for error in
            [
                ZstandardError.PrefixUnknown
                ZstandardError.FrameParameterUnsupported
                ZstandardError.WindowTooLarge
                ZstandardError.CorruptionDetected
                ZstandardError.ChecksumWrong
                ZstandardError.DictionaryWrong
                ZstandardError.DestinationTooSmall
                ZstandardError.SourceSizeWrong
            ] do
            coverage.Count (ZstandardError.describe (ZstandardError.toResult error))
            |> shouldBeGreaterThan 0

    /// Frames of made-up blocks, most of them valid, whose codes no compressor would choose.
    let private genMadeUp : Gen<byte[]> =
        gen {
            let! random = genRandom
            let writer = FrameWriter random
            let blocks = random.Next (1, 6)
            let mutable codes = None

            let size () : int =
                match random.Next 6 with
                | 0 -> random.Next 10
                | 1
                | 2 -> random.Next 100
                | 3
                | 4 -> random.Next 3000
                | _ -> random.Next 131073

            let content =
                [|
                    for block in 1..blocks do
                        let isLast = block = blocks && random.Next 30 <> 0

                        match random.Next 8 with
                        | 0 ->
                            let content = writer.Bytes (size ())
                            yield writer.Block isLast 0 content.Length content
                        | 1 -> yield writer.Block isLast 1 (size ()) (writer.Bytes 1)
                        | _ ->
                            let size = size ()

                            let literals =
                                match random.Next 5 with
                                | 0 -> writer.RawLiterals (writer.Bytes size)
                                | 1 -> writer.RepeatedLiterals (byte<int> (random.Next 256)) size
                                | _ ->
                                    let previous = if random.Next 3 = 0 then codes else None
                                    let literals, now = writer.HuffmanLiterals previous size
                                    codes <- Some now
                                    literals

                            let sequences =
                                match random.Next 7 with
                                | 0
                                | 1 -> [| 0uy |]
                                | 2 -> writer.RandomSequences (random.Next (1, 200)) (random.Next (1, 100))
                                | 3 -> writer.RandomLengths (random.Next (1, 60)) (random.Next 5) (random.Next (1, 60))
                                | _ ->
                                    let count =
                                        if random.Next 10 = 0 then
                                            random.Next 40000
                                        else
                                            random.Next (1, 300)

                                    // Those codes that have few extra bits, or none.
                                    let literalLength = random.Next 18
                                    let offset = random.Next 6
                                    let matchLength = random.Next 34

                                    writer.UniformSequences
                                        count
                                        literalLength
                                        offset
                                        matchLength
                                        (offset
                                         + (if literalLength > 15 then 1 else 0)
                                         + (if matchLength > 31 then 1 else 0))

                            let content = Array.append literals sequences

                            // The tables may be cut short.
                            let content =
                                if random.Next 20 = 0 then
                                    Array.truncate (literals.Length + random.Next 12) content
                                else
                                    content

                            yield writer.Block isLast 2 content.Length content
                |]
                |> Array.concat

            let window =
                if random.Next 4 = 0 then
                    None
                else
                    Some (byte<int> ((random.Next 8 <<< 3) ||| random.Next 8))

            let said =
                if window.IsNone || random.Next 6 = 0 then
                    Some (int64<int> (random.Next 200000))
                else
                    None

            return Array.append (writer.Header window said false) content
        }

    [<Test>]
    let ``made-up blocks are read as on the host`` () : unit =
        let property (cover : string -> unit) (stream : byte[], calls : ZstdCall list) : unit =
            let observed, _ = compare stream calls

            for call in observed do
                cover (nameOf call.Answer)

            for result in compareWhole stream [ 1000000 ; 140000 ; 3000 ; 0 ; -1 ] do
                match result with
                | None -> cover "refused"
                | Some result ->
                    cover (nameOf result)

                    if not (isError result) && result > 10000UL then
                        cover "long"

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 1500)
                (Arb.fromGen (Gen.zip genMadeUp genCalls))
                property

        coverage.Count "long" |> shouldBeGreaterThan 20

    /// Zstandard begins again at the start of its buffer when it has almost filled it, and then a match may refer to
    /// what it had not yet written over. These frames have small windows, and matches from near and far.
    [<Test>]
    let ``matches from far back are read as on the host, or refused`` () : unit =
        let genFar =
            gen {
                let! random = genRandom
                let writer = FrameWriter random

                let blocks =
                    [|
                        // Enough to refer to.
                        for _ in 1..4 do
                            yield writer.Block false 0 1000 (writer.Bytes 1000)

                        for _ in 1 .. random.Next (3, 30) do
                            match random.Next 4 with
                            | 0 ->
                                let content = writer.Bytes (random.Next 1024)
                                yield writer.Block false 0 content.Length content
                            | _ ->
                                let offset =
                                    match random.Next 40 with
                                    | 0 -> 11
                                    | 1
                                    | 2 -> 10
                                    | _ -> random.Next 10

                                let count = random.Next (1, 6)

                                let content =
                                    Array.append
                                        (writer.RawLiterals (writer.Bytes (random.Next (200, 900))))
                                        (writer.UniformSequences count (random.Next 16) offset (random.Next 20) offset)

                                yield writer.Block false 2 content.Length content

                        yield writer.Block true 0 0 [||]
                    |]

                let header = writer.Header (Some (byte<int> (random.Next 3))) None false
                return Array.concat (header :: List.ofArray blocks)
            }

        let property (cover : string -> unit) (stream : byte[], calls : ZstdCall list) : unit =
            let observed, isRefused = compare stream calls

            if isRefused then
                cover "refused"
            elif observed |> List.exists (fun call -> isError call.Answer) then
                cover "failed"
            elif observed |> List.sumBy (fun call -> call.Produced) > 8000L then
                cover "long"

            // All of this frame's output is still there to refer to.
            compareWhole stream [ 100000 ] |> List.forall Option.isSome |> shouldEqual true

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 600)
                (Arb.fromGen (Gen.zip genFar genCalls))
                property

        for label in [ "refused" ; "failed" ; "long" ] do
            coverage.Count label |> shouldBeGreaterThan 20

    /// A block may say that it outputs more than it may. Decoding a whole frame at once, Zstandard lets it, if there is
    /// room, but when there are many literals it may have put some where the output then goes.
    [<Test>]
    let ``a block that is too long is read as on the host, or refused`` () : unit =
        let genLong =
            gen {
                let! random = genRandom
                let writer = FrameWriter random

                // Few enough that Zstandard keeps them apart from the output, or not.
                let isFew = random.Next 2 = 0

                // Few enough that they stay ahead of the output for a while, if each match is twice as long as they
                // are.
                let catchesUp = not isFew && random.Next 2 = 0

                let size =
                    if catchesUp then random.Next (115000, 131073)
                    elif isFew && random.Next 4 = 0 then 65536
                    elif isFew then random.Next (1, 65537)
                    elif random.Next 3 = 0 then random.Next (65536, 65539)
                    else random.Next (65536, 131073)

                let literals =
                    match random.Next 3 with
                    | 0 -> writer.RepeatedLiterals 7uy size
                    | 1 -> writer.RawLiterals (writer.Bytes size)
                    | _ -> fst (writer.HuffmanLiterals None size)

                let count = random.Next (1, 6)

                // Each symbol from 46 covers twice as many as the last, and 51 is for 32,771 bytes to 65,538.
                let matchLength = if isFew then 51 else random.Next (46, 52)

                let sequences =
                    if catchesUp then
                        // Each is of 512 literals to 1,023, and a match of 1,027 bytes to 2,050.
                        writer.UniformSequences (random.Next (50, 80)) 28 3 46 (3 + 9 + 10)
                    else
                        writer.UniformSequences count (random.Next 16) 3 matchLength (3 + matchLength - 36)

                let block = Array.append literals sequences

                let stream =
                    [
                        writer.Header (Some 0x38uy) None false
                        writer.Block false 0 100 (writer.Bytes 100)
                        writer.Block true 2 block.Length block
                    ]
                    |> Array.concat

                // With more room than this, it puts even a few of them after the output.
                let most = if isFew then 131136 + size else 300000
                let! rooms = Gen.listOfLength 6 (Gen.choose ((if isFew then most - 5000 else 130000), most))
                return stream, rooms
            }

        let property (cover : string -> unit) (stream : byte[], rooms : int list) : unit =
            compare stream [ whole ; whole ] |> ignore<ZstdObserved list * bool>

            for result in compareWhole stream rooms do
                match result with
                | None -> cover "refused"
                | Some result when isError result -> cover (nameOf result)
                | Some result when result > 131172UL -> cover "too long"
                | Some _ -> cover "fits"

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 300) (Arb.fromGen genLong) property

        for label in [ "refused" ; "Destination buffer is too small" ; "too long" ; "fits" ] do
            coverage.Count label |> shouldBeGreaterThan 20

    /// Codes of 1 to 12 bits. The two longest are of symbols 11 and 12, and the others each a 1 after some zeros.
    let private skewedCodes : (int * int)[] =
        Array.init
            13
            (fun symbol ->
                if symbol = 11 then 0, 12
                elif symbol = 12 then 1, 12
                else 1, symbol + 1
            )

    /// What a compressed block holds that is just `size` literals, in four streams of a code of which `weights` are all but
    /// the last.
    let private fourStreamsBlock (weights : int[]) (streams : byte[] list) (size : int) : byte[] =
        let compressed =
            Array.concat
                [
                    HuffmanWeights.direct weights
                    yield!
                        streams
                        |> Seq.take 3
                        |> Seq.map (fun stream -> [| byte<int> stream.Length ; byte<int> (stream.Length >>> 8) |])
                    yield! streams
                ]

        let header =
            2L
            ||| (3L <<< 2)
            ||| (int64<int> size <<< 4)
            ||| (int64<int> compressed.Length <<< 22)

        Array.concat
            [
                Array.init 5 (fun i -> byte<int64> (header >>> (8 * i)))
                compressed
                [| 0uy |]
            ]

    /// A frame of one such block.
    let private fourStreams (weights : int[]) (streams : byte[] list) (size : int) : byte[] =
        let writer = FrameWriter (Random 1)
        let block = fourStreamsBlock weights streams size
        Array.append (writer.Header (Some 0x38uy) None false) (writer.Block true 2 block.Length block)

    let private skewedWeights : int[] = Array.init 12 (fun symbol -> 12 - symbol)

    /// What decoding a frame at once answers, which may not be refused.
    let private wholeAnswer (frame : byte[]) (room : int) : uint64 =
        match compareWhole frame [ room ] with
        | [ Some result ] -> result
        | other -> failwith $"unexpectedly refused: %A{other}"

    /// Zstandard has a decoder for one symbol at a time and one for two, and picks the one that it expects to be
    /// faster. Only the second allows a bit too many at the end of a stream, which tells them apart.
    [<Test>]
    let ``the same Huffman decoder is chosen as on the host`` () : unit =
        /// Whether a block of `size` literals, in about `sixteenths` of that, is accepted.
        let isAccepted (sixteenths : int) (size : int) : bool =
            let segment = (size + 3) / 4

            let stream (size : int) (extra : int) : byte[] =
                let bits = BackwardBits ()

                // Another symbol 0, which is not wanted.
                for _ in 1..extra do
                    bits.Add <|| skewedCodes.[0]

                bits.Add <|| skewedCodes.[0]
                // The one before is so long that an entry of 12 bits cannot hold both.
                bits.Add <|| skewedCodes.[11]
                let mutable used = 13

                for i in 3..size do
                    // As near as can be to half as many bits a symbol as there are sixteenths.
                    let wanted = (sixteenths * i + 1) / 2 - used
                    let code, length = skewedCodes.[max 1 (min 12 wanted) - 1]
                    bits.Add code length
                    used <- used + length

                bits.ToArray ()

            let frame =
                fourStreams
                    skewedWeights
                    [
                        stream segment 0
                        stream segment 0
                        stream segment 0
                        stream (size - 3 * segment) 1
                    ]
                    size

            not (isError (wholeAnswer frame size))

        for sixteenths in 2..15 do
            let sizes =
                [ yield! seq { 300..80..12000 } ; yield! seq { 12000..1001..80000 } ]
                |> List.filter (isAccepted sixteenths)

            // For data that is compressed hardly at all, it always reads one at a time.
            if sixteenths < 14 then
                sizes.Length |> shouldBeGreaterThan 10

    /// The end of a stream, where there are no more bits, may look like the start of another symbol.
    [<Test>]
    let ``a few literals in the code of many are read as on the host`` () : unit =
        let random = Random 5
        let writer = FrameWriter random

        let stream (size : int) : byte[] =
            let bits = BackwardBits ()

            for _ in 1..size do
                bits.Add (random.Next 4) 2

            bits.ToArray ()

        // Four symbols of 2 bits each, in the table for two at a time.
        let many =
            fourStreamsBlock [| 1 ; 1 ; 1 |] (List.init 4 (fun _ -> stream 1000)) 4000

        for size in 1..60 do
            let few = stream size

            // One stream, in the code before.
            let header = 3 ||| (size <<< 4) ||| (few.Length <<< 14)

            let block =
                Array.concat [ Array.init 3 (fun i -> byte<int> (header >>> (8 * i))) ; few ; [| 0uy |] ]

            let frame =
                [
                    writer.Header (Some 0x38uy) None false
                    writer.Block false 2 many.Length many
                    writer.Block true 2 block.Length block
                ]
                |> Array.concat

            wholeAnswer frame 5000 |> shouldEqual (uint64<int> (4000 + size))

    /// No weight may be more than 12, but the bits can say as much as 91.
    [<Test>]
    let ``weights that are too large are refused as on the host`` () : unit =
        let random = Random 4
        let writer = FrameWriter random

        let isAccepted (description : byte[]) : bool =
            let compressed =
                Array.append description (writer.Bytes 4 |> Array.append [| 0uy ; 1uy |])

            // Six literals in one stream.
            let header = 2 ||| (6 <<< 4) ||| (compressed.Length <<< 14)

            let block =
                Array.concat
                    [
                        Array.init 3 (fun i -> byte<int> (header >>> (8 * i)))
                        compressed
                        [| 0uy |]
                    ]

            let frame =
                Array.append (writer.Header (Some 0x38uy) None false) (writer.Block true 2 block.Length block)

            not (isError (wholeAnswer frame 1000))

        for large in 11..91 do
            for weights in
                [
                    [| 2 ; large ; 1 |]
                    [| 1 ; large ; 1 |]
                    [| 2 ; 1 ; large ; large ; large ; large |]
                    Array.append [| 1 ; 1 |] (Array.create 60 large)
                ] do
                for _ in 1..20 do
                    let isAccepted =
                        HuffmanWeights.compressed random 5 weights |> Option.exists isAccepted

                    if large > 12 then
                        isAccepted |> shouldEqual false

    /// The decoder of two symbols at a time allows the last to run out of bits, but not those before it.
    [<Test>]
    let ``a stream that runs out of bits early is refused as on the host`` () : unit =
        let random = Random 2

        for _ in 1..2000 do
            let size = random.Next (4000, 4010)
            let segment = (size + 3) / 4

            let stream (size : int) (missing : int) : byte[] =
                let bits = BackwardBits ()
                let left = ref missing

                for _ in 1..size do
                    let code, length = skewedCodes.[random.Next 4]
                    let dropped = min left.Value length
                    left.Value <- left.Value - dropped
                    bits.Add (code >>> dropped) (length - dropped)

                bits.ToArray ()

            let frame =
                fourStreams
                    skewedWeights
                    [
                        stream segment 0
                        stream segment 0
                        stream segment 0
                        stream (size - 3 * segment) (random.Next 12)
                    ]
                    size

            wholeAnswer frame size |> ignore<uint64>

    /// The fast loop does not check where streams end, and is used unless a stream is of fewer than 8 bytes, or there
    /// are very few literals.
    [<Test>]
    let ``streams that are too long are accepted when they are on the host`` () : unit =
        // Four codes of 2 bits, or two of 1 bit, which become a table of 11 bits.
        let stream (symbols : int) (bytes : int) : byte[] =
            let bits = BackwardBits ()

            // One bit short, for the marker.
            for _ in 1 .. bytes * 8 - 1 - symbols * 2 do
                bits.Add 1 1

            for _ in 1..symbols do
                bits.Add 2 2

            let all = bits.ToArray ()
            all.Length |> shouldEqual bytes
            all

        let isAccepted (size : int) (bytes : int) : bool =
            let segment = (size + 3) / 4

            let frame =
                fourStreams
                    [| 1 ; 1 ; 1 |]
                    [
                        stream segment bytes
                        stream segment 30
                        stream segment 30
                        stream (size - 3 * segment) 30
                    ]
                    size

            not (isError (wholeAnswer frame size))

        [
            for bytes in [ 7 ; 8 ; 9 ] do
                isAccepted 40 bytes
        ]
        |> shouldEqual [ false ; true ; true ]

        [
            for size in 6..13 do
                isAccepted size 30
        ]
        |> shouldEqual [ false ; true ; true ; false ; true ; true ; true ; true ]

        // Too few for four streams at all.
        fourStreams [| 1 ; 1 ; 1 |] (List.replicate 4 (stream 1 2)) 5
        |> fun frame -> wholeAnswer frame 100
        |> nameOf
        |> shouldEqual (ZstandardError.describe (ZstandardError.toResult ZstandardError.LiteralsHeaderWrong))

    /// Zstandard keeps up to 64 KiB of literals in a buffer of their own, and then a block may output more than it
    /// should.
    [<Test>]
    let ``65,536 literals are kept apart from the output`` () : unit =
        let writer = FrameWriter (Random 1)

        [
            for size in 65535..65537 do
                let block =
                    // Each match is of 32,771 bytes to 65,538, and there is room for all of them.
                    Array.append (writer.RepeatedLiterals 1uy size) (writer.UniformSequences 2 1 0 51 15)

                Array.append (writer.Header (Some 0x38uy) None false) (writer.Block true 2 block.Length block)
                |> fun frame -> compareWhole frame [ 131136 + size ]
                |> List.map Option.isSome
        ]
        |> shouldEqual [ [ true ] ; [ true ] ; [ false ] ]

    /// With more than eight sequences and 16 MiB to refer to, it looks at whether the bits end where they should before
    /// it carries out the last eight.
    [<Test>]
    let ``eight sequences are not read ahead`` () : unit =
        let writer = FrameWriter (Random 1)

        [
            for count in 7..10 do
                // Of one literal and three bytes, with an offset of 8 MiB or more, and a bit too many in each.
                let block =
                    Array.append (writer.RawLiterals (writer.Bytes 10)) (writer.UniformSequences count 1 23 0 24)

                let frame =
                    Array.concat
                        [
                            yield writer.Header (Some 0x80uy) None false
                            yield! Array.replicate 129 (writer.Block false 1 131072 [| 1uy |])
                            yield writer.Block true 2 block.Length block
                        ]

                // Room for three sequences.
                wholeAnswer frame (129 * 131072 + 12) |> nameOf
        ]
        |> shouldEqual
            [
                "Destination buffer is too small"
                "Destination buffer is too small"
                "Data corruption detected"
                "Data corruption detected"
            ]

    /// Valid sequences in random tables, some of which are of more bits than Zstandard can read without looking at more
    /// of the input.
    [<Test>]
    let ``valid sequences in any tables are read as on the host`` () : unit =
        let random = Random 3
        let writer = FrameWriter random
        let mutable longest = 0
        let mutable decoded = 0

        for _ in 1..3000 do
            // The largest tables, whose last symbols are rare and come first, so that the most bits are read.
            let isExtreme = random.Next 3 = 0

            let table (field : SequenceField) (maxLog : int) (most : int) : int * byte[] * SequenceTable =
                let log = if isExtreme then maxLog else random.Next (5, maxLog + 1)
                // A few symbols, often the last, which have the most extra bits.
                let counts = Array.zeroCreate<int> (most + 1)
                counts.[most] <- 1

                for _ in 1 .. random.Next 12 do
                    counts.[random.Next counts.Length] <- 1

                let used =
                    counts
                    |> Seq.indexed
                    |> Seq.filter (fun (_, count) -> count > 0)
                    |> Seq.map fst
                    |> Seq.toArray

                let common =
                    if used.Length > 1 && (isExtreme || random.Next 2 = 0) then
                        Array.truncate (used.Length - 1) used
                    else
                        used

                for _ in 1 .. (1 <<< log) - used.Length do
                    let symbol = common.[random.Next common.Length]
                    counts.[symbol] <- counts.[symbol] + 1

                for symbol in used do
                    if counts.[symbol] = 1 && random.Next 2 = 0 then
                        counts.[symbol] <- -1

                2, FseTable.write log counts, SequenceField.table field.Bases field.ExtraBits log counts

            /// Half the time, as large as it can be.
            let upTo (symbol : int) : int =
                if random.Next 2 = 0 then
                    symbol
                else
                    random.Next (2, symbol)

            let literalLengthKind, literalLengths, literalLengthTable =
                table SequenceField.literalLengths 9 (upTo 33)

            // There are 128 KiB to refer to.
            let offsetKind, offsets, offsetTable = table SequenceField.offsets 8 (upTo 16)

            let matchLengthKind, matchLengths, matchLengthTable =
                table SequenceField.matchLengths 9 (upTo 52)

            // What is read, in the order that it is read.
            let read = ResizeArray<struct (int * int)> ()

            let take (bits : int) : int =
                let value = int<int64> (random.NextInt64 (1L <<< bits))
                read.Add (struct (value, bits))
                value

            let first (table : SequenceTable) : int =
                if not isExtreme then
                    take table.Log
                else
                    let state =
                        Seq.init table.States.Length id
                        |> Seq.maxBy (fun state -> table.States.[state].ExtraBits + table.States.[state].Bits)

                    read.Add (struct (state, table.Log))
                    state

            let mutable literalLengthState = first literalLengthTable
            let mutable offsetState = first offsetTable
            let mutable matchLengthState = first matchLengthTable
            let mutable literals = 0
            let mutable matches = 0
            let mutable count = 0
            let wanted = if random.Next 2 = 0 then 2 else random.Next (1, 20)
            let mutable isFull = false
            let mutable isValid = true
            let mutable mostBits = 0

            while not isFull do
                let literalLength = literalLengthTable.States.[literalLengthState]
                let offset = offsetTable.States.[offsetState]
                let matchLength = matchLengthTable.States.[matchLengthState]
                take offset.ExtraBits |> ignore<int>
                matches <- matches + int<uint32> matchLength.Base + take matchLength.ExtraBits
                literals <- literals + int<uint32> literalLength.Base + take literalLength.ExtraBits
                count <- count + 1

                // The first recent offset is 1, and one less than that is not valid.
                if offset.ExtraBits = 1 then
                    isValid <- false

                if count = wanted || literals > 65536 || matches > 131136 then
                    isFull <- true
                else
                    // All that is read between one sequence and the next.
                    let bits =
                        [ literalLength ; offset ; matchLength ]
                        |> List.sumBy (fun state -> state.ExtraBits + state.Bits)

                    mostBits <- max mostBits bits
                    literalLengthState <- literalLength.Next + take literalLength.Bits
                    matchLengthState <- matchLength.Next + take matchLength.Bits
                    offsetState <- offset.Next + take offset.Bits

            // Few enough literals that they are kept apart, and no more output than there may be.
            if literals <= 65536 && matches <= 131136 then
                let bits = BackwardBits ()

                for struct (value, size) in Seq.rev read do
                    bits.Add value size

                let block =
                    Array.concat
                        [
                            writer.RepeatedLiterals 7uy literals
                            [|
                                byte<int> count
                                byte<int> ((literalLengthKind <<< 6) ||| (offsetKind <<< 4) ||| (matchLengthKind <<< 2))
                            |]
                            literalLengths
                            offsets
                            matchLengths
                            bits.ToArray ()
                        ]

                let frame =
                    [
                        writer.Header (Some 0x38uy) None false
                        writer.Block false 0 131071 (writer.Bytes 131071)
                        writer.Block true 2 block.Length block
                    ]
                    |> Array.concat

                let answer = wholeAnswer frame (131071 + 131136 + literals)

                if isValid then
                    answer |> shouldEqual (uint64<int> (131071 + literals + matches))
                    longest <- max longest mostBits
                    decoded <- decoded + 1

        longest |> shouldBeGreaterThan 64
        decoded |> shouldBeGreaterThan 500

    /// With more than 16 MiB to refer to, Zstandard may read sequences ahead of the one that it is carrying out, and so
    /// notice one error before another.
    [<Test>]
    let ``a block after 16 MiB of output is read as on the host`` () : unit =
        let genAfterMuch =
            gen {
                let! random = genRandom
                let writer = FrameWriter random
                let before = Array.replicate 129 (writer.Block false 1 131072 [| 1uy |])
                // It reads eight ahead, if there are more than that.
                let count = random.Next (7, 12)
                let literals = writer.RawLiterals (writer.Bytes (random.Next (100, 200)))

                // Offsets of 8 MiB to 16 MiB, which are the long ones, or shorter. The bits may not end where they
                // should.
                let offset = if random.Next 6 = 0 then 22 else 23
                let bits = if random.Next 2 = 0 then offset else offset + 1

                let sequences, most =
                    if random.Next 2 = 0 then
                        writer.UniformSequences count (random.Next 14) offset (random.Next 20) bits, 500
                    else
                        writer.RandomLengths count offset (count * 7), 100000

                let block = Array.append literals sequences
                let header = writer.Header (Some 0x80uy) None false
                let! room = Gen.choose (0, most)

                return
                    Array.concat [ yield header ; yield! before ; yield writer.Block true 2 block.Length block ],
                    129 * 131072 + room
            }

        let property (cover : string -> unit) (stream : byte[], room : int) : unit =
            for result in compareWhole stream [ room ] do
                match result with
                | None -> cover "refused"
                | Some result -> cover (nameOf result)

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 120) (Arb.fromGen genAfterMuch) property

        for label in [ "Data corruption detected" ; "Destination buffer is too small" ; "something" ] do
            coverage.Count label |> shouldBeGreaterThan 5

    /// One decoder, for frames that end or are cut short, and that need buffers of very different sizes.
    [<Test>]
    let ``a decoder that is used again does as on the host`` () : unit =
        let genActions =
            gen {
                let! random = genRandom
                let writer = FrameWriter random

                let small () : byte[] =
                    let content = writer.Bytes (random.Next 300)

                    let said =
                        int64<int> (
                            if random.Next 4 = 0 then
                                random.Next 300
                            else
                                content.Length
                        )

                    Array.append (writer.Header None (Some said) false) (writer.Block true 0 content.Length content)

                // Enough small frames in a row that the decoder may give back the memory of a large one.
                let many () : byte[] =
                    Array.init (random.Next (120, 135)) (fun _ -> small ()) |> Array.concat

                return
                    [
                        for _ in 1 .. random.Next (1, 8) do
                            match random.Next 8 with
                            | 0 ->
                                match random.Next 3 with
                                | 0 -> ZstandardReset.Session
                                | 1 -> ZstandardReset.Parameters
                                | _ -> ZstandardReset.SessionAndParameters
                                |> ZstdAction.Reset
                            | 1 ->
                                ZstdAction.SetMaxWindowLog ([| 0 ; 9 ; 10 ; 12 ; 20 ; 31 ; 32 ; -1 |].[random.Next 8])
                            | _ ->
                                let stream =
                                    match random.Next 4 with
                                    | 0 -> many ()
                                    | 1 -> small ()
                                    | _ -> makeFrame random

                                ZstdAction.Offer stream

                                let isInParts = random.Next 3 <> 0

                                for _ in 1 .. random.Next (1, 150) do
                                    ZstdAction.Decompress
                                        {
                                            OfferedIn = (if isInParts then random.Next 200 else 300000)
                                            OfferedOut = (if isInParts then random.Next 200 else 300000)
                                        }
                    ]
            }

        let property (cover : string -> unit) (actions : ZstdAction list) : unit =
            let observed, isRefused = compareActions actions
            isRefused |> shouldEqual false

            for call in observed do
                cover (nameOf call.Answer)

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 100) (Arb.fromGen genActions) property

        for label in
            [
                "something"
                "nothing"
                "Frame requires too much memory for decoding"
                "Data corruption detected"
            ] do
            coverage.Count label |> shouldBeGreaterThan 20

    /// Zstandard begins again at the start of its buffer when there might not be room for another block. A match can
    /// tell whether it has.
    [<Test>]
    let ``the buffer begins again when it does on the host`` () : unit =
        let writer = FrameWriter (Random 1)

        [
            // A window of 1 KiB needs a buffer of 3,136 bytes, so there is room for one more block after 2,112.
            for size in 100..125 do
                let far =
                    Array.concat
                        [
                            writer.RawLiterals (writer.Bytes 10)
                            // One sequence, of no literals, an offset of 2,045 and up to 63 more, and 3 bytes.
                            [| 1uy ; 0b01010100uy ; 0uy ; 11uy ; 0uy |]
                            let bits = BackwardBits ()
                            bits.Add 40 11
                            bits.ToArray ()
                        ]

                let stream =
                    [
                        writer.Header (Some 0uy) None false
                        writer.Block false 0 1000 (writer.Bytes 1000)
                        writer.Block false 0 1000 (writer.Bytes 1000)
                        writer.Block false 0 size (writer.Bytes size)
                        writer.Block true 2 far.Length far
                    ]
                    |> Array.concat

                let _, isRefused = compare stream [ whole ; whole ]
                isRefused
        ]
        |> shouldEqual [ yield! List.replicate 13 false ; yield! List.replicate 13 true ]

    /// Decoding a whole frame at once, Zstandard looks at whether the output has an address before it looks at how many
    /// literals there are.
    [<Test>]
    let ``an output with no address is noticed when it is on the host`` () : unit =
        let writer = FrameWriter (Random 1)

        // It says that it has no content, but has 1,100 literals, where a block may be of no more than 1,024.
        let block = writer.RawLiterals (writer.Bytes 1100) |> Array.truncate 1024

        let frame =
            Array.append (writer.Header (Some 0uy) (Some 0L) false) (writer.Block true 2 block.Length block)

        [
            for room in [ -1 ; 0 ] do
                let observed, _ =
                    compare
                        frame
                        [
                            {
                                OfferedIn = Int32.MaxValue
                                OfferedOut = room
                            }
                        ]

                (List.exactlyOne observed).Answer |> nameOf
        ]
        |> shouldEqual [ "Destination buffer is too small" ; "Data corruption detected" ]

    /// Frames to be skipped, whose sizes are as large as can be or larger than what there is, and which may leave a
    /// larger buffer for the next.
    [<Test>]
    let ``frames to be skipped are skipped as on the host`` () : unit =
        let writer = FrameWriter (Random 1)

        let skipped (size : uint32) (content : int) : byte[] =
            Array.concat
                [
                    [| 0x50uy ; 0x2Auy ; 0x4Duy ; 0x18uy |]
                    BitConverter.GetBytes size
                    writer.Bytes content
                ]

        for size in
            [
                0u
                1u
                9u
                10u
                11u
                UInt32.MaxValue - 8u
                UInt32.MaxValue - 7u
                UInt32.MaxValue
            ] do
            for frame in [ skipped size 10 ; Array.truncate 7 (skipped size 10) ] do
                compareWhole frame [ 100 ; -1 ] |> List.forall Option.isSome |> shouldEqual true

                for offered in [ 3 ; 9 ; 100 ] do
                    compare
                        frame
                        (List.replicate
                            8
                            {
                                OfferedIn = offered
                                OfferedOut = 100
                            })
                    |> snd
                    |> shouldEqual false

        // It says that its content is 3 bytes, and outputs 90. It needs so little input at once that it keeps the
        // buffers of the frame before.
        let tooLong =
            Array.concat
                [
                    yield writer.Header None (Some 3L) false

                    for block in 1..30 do
                        yield writer.Block (block = 30) 0 3 (writer.Bytes 3)
                ]

        [
            for size in [ 2 ; 80 ; 2000 ] do
                let observed, _ =
                    compare
                        (Array.append (skipped (uint32<int> size) size) tooLong)
                        // Never the whole of the second frame.
                        (List.replicate
                            30
                            {
                                OfferedIn = 100
                                OfferedOut = 1000
                            })

                (observed |> List.find (fun call -> isError call.Answer)).Answer |> nameOf
        ]
        |> shouldEqual
            [
                "Destination buffer is too small"
                "Destination buffer is too small"
                "Data corruption detected"
            ]

    /// How large its buffer is decides which error a frame makes that outputs more than it says. Zstandard makes a
    /// buffer smaller once 128 frames in a row have needed much less.
    [<Test>]
    let ``a decoder keeps a large buffer for as long as the host does`` () : unit =
        let writer = FrameWriter (Random 1)

        let frame (window : byte option) (said : int64 option) : byte[] =
            [
                writer.Header window said false
                writer.Block false 0 100 (writer.Bytes 100)
                writer.Block true 0 100 (writer.Bytes 100)
            ]
            |> Array.concat

        let inTwo (stream : byte[]) : ZstdAction list =
            [
                ZstdAction.Offer stream

                for offered in [ 10 ; Int32.MaxValue ] do
                    ZstdAction.Decompress
                        {
                            OfferedIn = offered
                            OfferedOut = 1000
                        }
            ]

        [
            for small in 120..135 do
                let observed, _ =
                    [
                        yield! inTwo (frame (Some 0x50uy) None)

                        for _ in 1..small do
                            yield! inTwo (frame None (Some 200L))

                        yield! inTwo (frame None (Some 150L))
                    ]
                    |> compareActions

                (List.last observed).Answer |> nameOf
        ]
        |> List.distinct
        |> shouldEqual [ "Data corruption detected" ; "Destination buffer is too small" ]

        // Much less is a third: these frames need 400 bytes for both buffers.
        [
            for large in [ 599 ; 600 ] do
                let first =
                    Array.append
                        (writer.Header None (Some (int64<int> large)) false)
                        (writer.Block true 0 large (writer.Bytes large))

                let observed, _ =
                    [
                        yield! inTwo first

                        for _ in 1..127 do
                            yield! inTwo (frame None (Some 200L))

                        yield! inTwo (frame None (Some 150L))
                    ]
                    |> compareActions

                (List.last observed).Answer |> nameOf
        ]
        |> shouldEqual [ "Data corruption detected" ; "Destination buffer is too small" ]

    [<Test>]
    let ``every result has the name that the host gives it`` () : unit =
        for code in 0UL .. 200UL do
            for result in [ code ; 0UL - code ] do
                ZstandardError.describe result |> shouldEqual (HostZstd.errorName result)
                ZstandardError.isError result |> shouldEqual (HostZstd.isError result)
