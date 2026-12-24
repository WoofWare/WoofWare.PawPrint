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
type private CreateDictionary = delegate of nativeint * unativeint -> nativeint
type private CreateCompressionDictionary = delegate of nativeint * unativeint * int -> nativeint
type private RefDictionary = delegate of nativeint * nativeint -> unativeint
type private RefPrefix = delegate of nativeint * nativeint * unativeint -> unativeint

type private DecompressWith =
    delegate of nativeint * nativeint * unativeint * nativeint * unativeint * nativeint -> unativeint

type private Train = delegate of nativeint * unativeint * nativeint * nativeint * uint32 -> unativeint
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
    let private createDDict = export<CreateDictionary> "ZSTD_createDDict_byReference"
    let private freeDDict = export<FreeContext> "ZSTD_freeDDict"

    let private createCDict =
        export<CreateCompressionDictionary> "ZSTD_createCDict_byReference"

    let private freeCDict = export<FreeContext> "ZSTD_freeCDict"
    let refDDict = export<RefDictionary> "ZSTD_DCtx_refDDict"
    let refPrefix = export<RefPrefix> "ZSTD_DCtx_refPrefix"
    let private refCDict = export<RefDictionary> "ZSTD_CCtx_refCDict"
    let private refPrefixToCompress = export<RefPrefix> "ZSTD_CCtx_refPrefix"
    let decompressWith = export<DecompressWith> "ZSTD_decompress_usingDDict"
    let private train' = export<Train> "ZDICT_trainFromBuffer"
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

    /// The address of a dictionary at `address`, or 0 if Zstandard will not have it.
    let withDictionary (address : nativeint, size : int) (f : nativeint -> 'a) : 'a =
        let dictionary = createDDict.Value.Invoke (address, unativeint<int> size)

        try
            f dictionary
        finally
            freeDDict.Value.Invoke dictionary |> shouldEqual 0un

    /// The same, of a dictionary to compress with.
    let withCompressionDictionary (level : int) (address : nativeint, size : int) (f : nativeint -> 'a) : 'a =
        let dictionary = createCDict.Value.Invoke (address, unativeint<int> size, level)

        try
            f dictionary
        finally
            freeCDict.Value.Invoke dictionary |> shouldEqual 0un

    /// A dictionary of at most `size` bytes made from the samples, if one can be.
    let train (size : int) (samples : byte[] list) : byte[] option =
        let output = Array.zeroCreate<byte> size

        let sizes =
            samples
            |> Seq.collect (fun sample -> BitConverter.GetBytes (uint64<int> sample.Length))
            |> Seq.toArray

        let result =
            withPinned
                output
                (fun output ->
                    withPinned
                        (Array.concat samples)
                        (fun samples' ->
                            withPinned
                                sizes
                                (fun sizes ->
                                    train'.Value.Invoke (
                                        output,
                                        unativeint<int> size,
                                        samples',
                                        sizes,
                                        uint32<int> samples.Length
                                    )
                                )
                        )
                )

        if isError (uint64<unativeint> result) then
            None
        else
            Some (Array.truncate (int<unativeint> result) output)

    /// The pieces compressed as one frame, each flushed, once `prepare` has readied the encoder.
    let private compressAfter
        (prepare : nativeint -> unativeint)
        (parameters : (int * int) list)
        (saysSize : bool)
        (pieces : byte[] list)
        : byte[]
        =
        let context = createCCtx.Value.Invoke ()

        let check (result : unativeint) : unit =
            if isError (uint64<unativeint> result) then
                failwith (errorName (uint64<unativeint> result))

        try
            for parameter, value in parameters do
                setCParameter.Value.Invoke (context, parameter, value) |> check

            prepare context |> check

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

    let compress : (int * int) list -> bool -> byte[] list -> byte[] =
        compressAfter (fun _ -> 0un)

    /// As `compress`, where matches may refer to a dictionary, or to a prefix.
    let compressWith
        (isPrefix : bool)
        (level : int)
        (dictionary : byte[])
        (parameters : (int * int) list)
        (saysSize : bool)
        (pieces : byte[] list)
        : byte[]
        =
        withPinned
            dictionary
            (fun address ->
                if isPrefix then
                    compressAfter
                        (fun context ->
                            refPrefixToCompress.Value.Invoke (context, address, unativeint<int> dictionary.Length)
                        )
                        parameters
                        saysSize
                        pieces
                else

                withCompressionDictionary
                    level
                    (address, dictionary.Length)
                    (fun dictionary ->
                        dictionary |> shouldNotEqual 0n

                        compressAfter
                            (fun context -> refCDict.Value.Invoke (context, dictionary))
                            parameters
                            saysSize
                            pieces
                    )
            )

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
    member this.Header (window : byte option) (content : int64 option) (hasChecksum : bool) : byte[] =
        this.HeaderFor 0u window content hasChecksum

    /// The same, of a frame that needs the dictionary of this name, if it is not 0.
    member _.HeaderFor
        (dictionary : uint32)
        (window : byte option)
        (content : int64 option)
        (hasChecksum : bool)
        : byte[]
        =
        let isSingle = window.IsNone

        let idCode, id =
            if dictionary = 0u then
                0, [||]
            elif dictionary < 256u && random.Next 2 = 0 then
                1, littleEndian (int64<uint32> dictionary) 1
            elif dictionary < 65536u && random.Next 2 = 0 then
                2, littleEndian (int64<uint32> dictionary) 2
            else
                3, littleEndian (int64<uint32> dictionary) 4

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
                    byte<int> (
                        (code <<< 6)
                        ||| (if isSingle then 32 else 0)
                        ||| (if hasChecksum then 4 else 0)
                        ||| idCode
                    )
                |]
                Option.toArray window
                id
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

    /// What describes a random Huffman code, and the code: the bits of each symbol, and how many there are.
    member _.HuffmanCode () : byte[] * (int * int)[] =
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

    /// Literals in a random Huffman code, and that code, to use again. `previous` is one to use again now. Now and then
    /// a stream ends a little early or late.
    member this.HuffmanLiterals (previous : (int * int)[] option) (size : int) : byte[] * (int * int)[] =
        let table, codes =
            match previous with
            | Some codes -> [||], codes
            | None -> this.HuffmanCode ()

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

    /// A dictionary that begins with these tables, for offsets, match lengths and literal lengths, and these recent offsets.
    member _.DictionaryOf
        (id : uint32)
        (huffman : byte[])
        (tables : byte[] list)
        (recent : int list)
        (content : byte[])
        =
        Array.concat
            [
                yield [| 0x37uy ; 0xA4uy ; 0x30uy ; 0xECuy |]
                yield littleEndian (int64<uint32> id) 4
                yield huffman
                yield! tables
                for distance in recent do
                    yield littleEndian (int64<int> distance) 4
                yield content
            ]

    /// A dictionary that begins with random tables, and the Huffman code in them. Now and then one of them is too large.
    member this.Dictionary (id : uint32) (content : byte[]) : byte[] * (int * int)[] =
        let huffman, codes = this.HuffmanCode ()

        let table (maxLog : int) (maxSymbol : int) : byte[] =
            let log =
                if random.Next 60 = 0 then
                    maxLog + 1
                else
                    random.Next (5, maxLog + 1)

            FseTable.random random log (random.Next (1, maxSymbol + 1))

        let recent () : int =
            match random.Next 60 with
            | 0 -> 0
            | 1 -> content.Length + 1
            | _ -> random.Next (min 1 content.Length, content.Length + 1)

        let tables = [ table 8 31 ; table 9 52 ; table 9 35 ]
        this.DictionaryOf id huffman tables [ recent () ; recent () ; recent () ] content, codes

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
    /// Refer to one of the dictionaries, or to none.
    | SetDictionary of int option
    /// Refer to one of the dictionaries as a prefix, or to none.
    | SetPrefix of int option
    /// Decompress whole frames at once, with one of the dictionaries or none, and this much room, or a negative number
    /// for an output that has no address.
    | DecompressWhole of byte[] * dictionary : int option * room : int

type private ZstdObserved =
    {
        Answer : uint64
        Consumed : int64
        Produced : int64
    }

type private ZstdComparison =
    {
        /// What each call did, up to one that is refused.
        Observed : ZstdObserved list
        IsRefused : bool
        /// How often a match referred to a dictionary.
        DictionaryReads : int
        /// How many changes to the decoder were answered with an error.
        FailedChanges : int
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

    /// Does the same to both decoders, and checks that each did the same.
    let private compareWith (dictionaries : byte[] list) (actions : ZstdAction list) : ZstdComparison =
        let dictionaries = List.toArray dictionaries

        let run (addresses : (nativeint * nativeint)[]) (context : nativeint) : ZstdComparison =
            let observed = ResizeArray<ZstdObserved> ()
            let read = ref 0
            let failedChanges = ref 0

            let ours =
                dictionaries
                |> Array.map (fun content -> ZstandardDictionary.read (inputOf content 0 content.Length))

            for (_, host), ours in Array.zip addresses ours do
                (host <> 0n) |> shouldEqual ours.IsSome

            /// The dictionary to refer to, and the host's.
            let find (index : int option) : (nativeint * ZstandardDictionary option * byte[]) option =
                match index with
                | None -> Some (0n, None, [||])
                | Some index ->
                    ours.[index]
                    |> Option.map (fun dictionary -> snd addresses.[index], Some dictionary, dictionaries.[index])

            let contentOf (dictionary : byte[]) (position : int64) (count : int) : ImmutableArray<byte> =
                read.Value <- read.Value + 1
                (inputOf dictionary 0 dictionary.Length).Read position count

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

                if Result.isError actual then
                    failedChanges.Value <- failedChanges.Value + 1

                actual |> Result.defaultValue state

            // `dictionary` is what the decoder last came to refer to.
            let rec go
                (state : ZstandardDecoderState)
                (dictionary : byte[])
                (data : byte[])
                (offset : int)
                (actions : ZstdAction list)
                : bool
                =
                match actions with
                | [] -> false
                | ZstdAction.Offer data :: actions -> go state dictionary data 0 actions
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

                    go state dictionary data offset actions
                | ZstdAction.SetMaxWindowLog log :: actions ->
                    let state =
                        change
                            (HostZstd.setParameter.Value.Invoke (context, 100, log))
                            (ZstandardDecoder.setMaxWindowLog log state)
                            state

                    go state dictionary data offset actions
                | ZstdAction.SetDictionary index :: actions ->
                    match find index with
                    // One that is corrupted, so there is nothing to refer to.
                    | None -> go state dictionary data offset actions
                    | Some (host, ours, content) ->

                    let expected = HostZstd.refDDict.Value.Invoke (context, host)

                    let state = change expected (ZstandardDecoder.setDictionary ours state) state
                    go state (if expected = 0un then content else dictionary) data offset actions
                | ZstdAction.SetPrefix index :: actions ->
                    let address, content =
                        match index with
                        | None -> 0n, [||]
                        | Some index -> fst addresses.[index], dictionaries.[index]

                    let expected =
                        HostZstd.refPrefix.Value.Invoke (context, address, unativeint<int> content.Length)

                    let state =
                        change expected (ZstandardDecoder.setPrefix (uint64<int> content.Length) state) state

                    go state (if expected = 0un then content else dictionary) data offset actions
                | ZstdAction.DecompressWhole (frames, index, room) :: actions ->
                    match find index with
                    | None -> go state dictionary data offset actions
                    // Zstandard would write over what it knows of the other frame.
                    | Some _ when ZstandardDecoder.isWithinFrame state -> go state dictionary data offset actions
                    | Some (host, ours, content) ->

                    let output = Array.create<byte> (max room 0) 0xEEuy

                    let expected =
                        HostZstd.withPinned
                            frames
                            (fun input ->
                                HostZstd.withPinned
                                    output
                                    (fun address ->
                                        HostZstd.decompressWith.Value.Invoke (
                                            context,
                                            (if room < 0 then 0n else address),
                                            unativeint<int> output.Length,
                                            input,
                                            unativeint<int> frames.Length,
                                            host
                                        )
                                    )
                            )
                        |> uint64<unativeint>

                    let outcome =
                        orRefusal (fun () ->
                            ZstandardDecoder.decompressWith
                                ours
                                (contentOf content)
                                (inputOf frames 0 frames.Length)
                                (room < 0)
                                (uint64<int> output.Length)
                                state
                        )

                    match outcome with
                    | None -> true
                    | Some (written, error, state) ->

                    let actual =
                        {
                            Answer =
                                match error with
                                | None -> uint64<int> written.Length
                                | Some error -> ZstandardError.toResult error
                            Consumed = int64<int> frames.Length
                            Produced = int64<int> written.Length
                        }

                    actual.Answer |> shouldEqual expected
                    shouldBegin output written
                    observed.Add actual
                    go state dictionary data offset actions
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
                            (contentOf dictionary)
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
                go outcome.State dictionary data (offset + int<int64> actual.Consumed) actions

            let isRefused = go ZstandardDecoder.start [||] [||] 0 actions

            {
                Observed = List.ofSeq observed
                IsRefused = isRefused
                DictionaryReads = read.Value
                FailedChanges = failedChanges.Value
            }

        /// Keeps the dictionaries where they are, because Zstandard refers to them there.
        let rec withDictionaries (index : int) (addresses : (nativeint * nativeint) list) : ZstdComparison =
            if index = dictionaries.Length then
                HostZstd.withDecoder (run (Array.ofList (List.rev addresses)))
            else

            let dictionary = dictionaries.[index]

            HostZstd.withPinned
                dictionary
                (fun address ->
                    HostZstd.withDictionary
                        (address, dictionary.Length)
                        (fun host -> withDictionaries (index + 1) ((address, host) :: addresses))
                )

        withDictionaries 0 []

    /// The same, without dictionaries: what each call did, up to one that is refused, and whether one was.
    let private compareActions (actions : ZstdAction list) : ZstdObserved list * bool =
        let comparison = compareWith [] actions
        comparison.DictionaryReads |> shouldEqual 0
        comparison.Observed, comparison.IsRefused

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
    /// of the input. The tables are in the block, or in a dictionary.
    [<TestCase false>]
    [<TestCase true>]
    let ``valid sequences in any tables are read as on the host`` (hasDictionary : bool) : unit =
        let random = Random 3
        let writer = FrameWriter random
        let mutable longest = 0
        let mutable decoded = 0

        // A dictionary's tables come with content, which there must be enough of to refer to.
        let content = writer.Bytes 140000

        for _ in 1 .. (if hasDictionary then 1000 else 3000) do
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
                            if hasDictionary then
                                [| byte<int> count ; 0b11111100uy |]
                            else
                                [|
                                    byte<int> count
                                    byte<int> (
                                        (literalLengthKind <<< 6) ||| (offsetKind <<< 4) ||| (matchLengthKind <<< 2)
                                    )
                                |]

                                literalLengths
                                offsets
                                matchLengths
                            bits.ToArray ()
                        ]

                let before = if hasDictionary && random.Next 2 = 0 then 10 else 131071

                let frame =
                    [
                        writer.Header (Some 0x38uy) None false
                        writer.Block false 0 before (writer.Bytes before)
                        writer.Block true 2 block.Length block
                    ]
                    |> Array.concat

                let room = before + 131136 + literals

                let answer =
                    if not hasDictionary then
                        wholeAnswer frame room
                    else

                    let dictionary =
                        writer.DictionaryOf
                            0u
                            (HuffmanWeights.direct [| 1 |])
                            [ offsets ; matchLengths ; literalLengths ]
                            // Those that a frame without a dictionary begins with.
                            [ 1 ; 4 ; 8 ]
                            content

                    let comparison =
                        compareWith [ dictionary ] [ ZstdAction.DecompressWhole (frame, Some 0, room) ]

                    comparison.IsRefused |> shouldEqual false
                    comparison.Observed.Head.Answer

                if isValid then
                    answer |> shouldEqual (uint64<int> (before + literals + matches))
                    longest <- max longest mostBits
                    decoded <- decoded + 1

        longest |> shouldBeGreaterThan 64
        decoded |> shouldBeGreaterThan (if hasDictionary then 150 else 500)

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

    /// A few random bytes, or data that the compressor codes in one of its ways.
    let private makeContent (random : Random) : byte[] =
        let data = makeData random

        match random.Next 4 with
        | 0 -> Array.truncate (random.Next 20) data
        | 1 -> Array.truncate (random.Next 2000) data
        | _ -> data

    /// Data much of which is in `dictionary`.
    let private makeLike (random : Random) (dictionary : byte[]) : byte[] =
        [|
            for _ in 1 .. random.Next (1, 12) do
                if random.Next 3 = 0 then
                    yield! Array.truncate (random.Next 300) (makeData random)
                elif random.Next 3 = 0 then
                    // What is at the end is what a match can go on from into the output.
                    yield!
                        Array.sub dictionary (dictionary.Length - min dictionary.Length 40) (min dictionary.Length 40)
                else
                    let start = random.Next (dictionary.Length + 1)
                    yield! Array.sub dictionary start (min (random.Next 3000) (dictionary.Length - start))
        |]

    /// A dictionary made from random samples.
    let private makeTrained (random : Random) : byte[] option =
        let words =
            Array.init 200 (fun _ -> Array.init (random.Next (3, 12)) (fun _ -> byte<int> (random.Next 97 + 26)))

        let sample () : byte[] =
            Array.init (random.Next (5, 60)) (fun _ -> words.[min (random.Next 200) (random.Next 200)])
            |> Array.concat

        List.init 150 (fun _ -> sample ()) |> HostZstd.train (random.Next (300, 8000))

    [<Test>]
    let ``a dictionary is accepted when it is on the host`` () : unit =
        let genDictionary =
            gen {
                let! random = genRandom
                let writer = FrameWriter random

                let dictionary =
                    match random.Next 8 with
                    | 0 -> Array.truncate (random.Next 300) (makeContent random)
                    | 1 -> Array.append [| 0x37uy ; 0xA4uy ; 0x30uy ; 0xECuy |] (writer.Bytes (random.Next 200))
                    | 2 -> makeTrained random |> Option.defaultValue [||]
                    | _ -> fst (writer.Dictionary (uint32<int> (random.Next ())) (writer.Bytes (random.Next 40)))

                if random.Next 3 = 0 && dictionary.Length > 0 then
                    let index = random.Next (min 300 dictionary.Length)
                    dictionary.[index] <- dictionary.[index] ^^^ (1uy <<< random.Next 8)

                let dictionary =
                    if random.Next 3 = 0 then
                        Array.truncate (random.Next (dictionary.Length + 1)) dictionary
                    else
                        dictionary

                let! level = Gen.elements [ -5 ; 1 ; 3 ; 9 ; 19 ]
                return dictionary, level
            }

        let property (cover : string -> unit) (dictionary : byte[], level : int) : unit =
            let isAccepted =
                ZstandardDictionary.read (inputOf dictionary 0 dictionary.Length)
                |> Option.isSome

            HostZstd.withPinned
                dictionary
                (fun address ->
                    HostZstd.withDictionary (address, dictionary.Length) (fun host -> host <> 0n)
                    |> shouldEqual isAccepted

                    // `ZstandardDictionary.Create` makes this one too, and it reads the tables with other code.
                    HostZstd.withCompressionDictionary level (address, dictionary.Length) (fun host -> host <> 0n)
                    |> shouldEqual isAccepted
                )

            let hasTables =
                dictionary.Length >= 8
                && ReadOnlySpan<byte>(dictionary, 0, 4)
                    .SequenceEqual (ReadOnlySpan<byte> [| 0x37uy ; 0xA4uy ; 0x30uy ; 0xECuy |])

            cover (
                if not hasTables then "content"
                elif isAccepted then "tables"
                else "corrupted"
            )

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 1500) (Arb.fromGen genDictionary) property

        for label in [ "content" ; "tables" ; "corrupted" ] do
            coverage.Count label |> shouldBeGreaterThan 150

    [<Test>]
    let ``frames compressed with a dictionary are read as on the host`` () : unit =
        let genWithDictionary =
            gen {
                let! random = genRandom

                let dictionary =
                    match random.Next 3 with
                    | 0 -> makeTrained random |> Option.defaultWith (fun () -> makeContent random)
                    | _ -> makeContent random

                let isPrefix = random.Next 2 = 0

                let frame =
                    if dictionary.Length = 0 then
                        makeFrame random
                    else
                        HostZstd.compressWith
                            isPrefix
                            [| -5 ; 1 ; 3 ; 9 ; 19 |].[random.Next 5]
                            dictionary
                            [
                                100, [| -5 ; 1 ; 3 ; 9 ; 19 |].[random.Next 5]
                                101, (if random.Next 2 = 0 then random.Next (10, 16) else 0)
                                201, random.Next 2
                                // Whether the frame says which dictionary it needs.
                                202, random.Next 2
                            ]
                            (random.Next 2 = 0)
                            (List.init (random.Next (1, 4)) (fun _ -> makeLike random dictionary))

                // Now and then not the one that it needs, or none.
                let index =
                    match random.Next 6 with
                    | 0 -> None
                    | 1 -> Some 1
                    | _ -> Some 0

                let refer =
                    if isPrefix then
                        ZstdAction.SetPrefix index
                    else
                        ZstdAction.SetDictionary index

                return [ dictionary ; makeContent random ], refer, index, frame
            }

        let property
            (cover : string -> unit)
            ((dictionaries : byte[] list, refer : ZstdAction, index : int option, frame : byte[]), calls : ZstdCall list)
            : unit
            =
            let streamed =
                compareWith dictionaries (refer :: ZstdAction.Offer frame :: List.map ZstdAction.Decompress calls)

            let isWhole = streamed.Observed |> List.exists (fun call -> call.Answer = 0UL)

            if index = Some 0 && streamed.DictionaryReads > 0 && isWhole then
                cover "ended"

            for call in streamed.Observed do
                cover (nameOf call.Answer)

            let size = HostZstd.bound frame |> min 1000000UL |> int<uint64>

            let whole =
                compareWith
                    dictionaries
                    [
                        for room in [ size ; size / 3 ; -1 ] do
                            ZstdAction.DecompressWhole (frame, index, room)
                    ]

            if
                index = Some 0
                && whole.DictionaryReads > 0
                && not (isError whole.Observed.Head.Answer)
            then
                cover "whole"

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 300)
                (Arb.fromGen (Gen.zip genWithDictionary genCalls))
                property

        for label in [ "ended" ; "whole" ; "Data corruption detected" ; "Dictionary mismatch" ] do
            coverage.Count label |> shouldBeGreaterThan 5

    /// Frames of made-up blocks, which go on using the tables of a made-up dictionary, and whose matches begin in it.
    [<Test>]
    let ``made-up blocks after a dictionary are read as on the host`` () : unit =
        let genWithDictionary =
            gen {
                let! random = genRandom
                let writer = FrameWriter random
                let id = [| 0 ; 7 ; 300 ; 70000 |].[random.Next 4] |> uint32<int>
                let content = writer.Bytes (random.Next (if random.Next 2 = 0 then 40 else 70000))

                let dictionary, codes =
                    if random.Next 5 = 0 then
                        content, None
                    else
                        let dictionary, codes = writer.Dictionary id content
                        dictionary, Some codes

                let blocks = random.Next (1, 4)
                let mutable codes = codes

                let blocks =
                    [
                        for block in 1..blocks do
                            let size = random.Next (if random.Next 3 = 0 then 9000 else 200)

                            let literals =
                                match random.Next 5 with
                                | 0 -> writer.RawLiterals (writer.Bytes size)
                                | 1 -> writer.RepeatedLiterals 7uy size
                                | _ ->
                                    let previous = if random.Next 5 = 0 then None else codes
                                    let literals, now = writer.HuffmanLiterals previous size
                                    codes <- Some now
                                    literals

                            let sequences =
                                match random.Next 6 with
                                | 0 -> [| 0uy |]
                                | 1 -> writer.RandomSequences (random.Next (1, 12)) (random.Next (1, 40))
                                | _ ->
                                    // Offsets of up to 128 KiB, or the last ones again.
                                    let offset =
                                        if random.Next 3 = 0 then
                                            random.Next 2
                                        else
                                            random.Next (2, 17)

                                    writer.UniformSequences
                                        (random.Next (1, 20))
                                        (random.Next 6)
                                        offset
                                        (random.Next 45)
                                        (offset + random.Next 2)

                            let content = Array.append literals sequences
                            yield writer.Block (block = blocks) 2 content.Length content
                    ]

                let needed = if random.Next 12 = 0 then 9u else id

                let content =
                    if random.Next 6 = 0 then
                        Some (int64<int> (random.Next 20000))
                    else
                        None

                return
                    dictionary,
                    Array.concat (
                        writer.HeaderFor needed (Some (byte<int> (random.Next 48))) content false
                        :: blocks
                    )
            }

        let property (cover : string -> unit) ((dictionary : byte[], frame : byte[]), calls : ZstdCall list) : unit =
            let streamed =
                compareWith
                    [ dictionary ]
                    (ZstdAction.SetDictionary (Some 0)
                     :: ZstdAction.Offer frame
                     :: List.map ZstdAction.Decompress calls)

            for call in streamed.Observed do
                cover (nameOf call.Answer)

            if
                streamed.DictionaryReads > 0
                && streamed.Observed |> List.exists (fun call -> call.Answer = 0UL)
            then
                cover "ended"

            let whole =
                compareWith
                    [ dictionary ]
                    [
                        for room in [ 1000000 ; 3000 ; 0 ] do
                            ZstdAction.DecompressWhole (frame, Some 0, room)
                    ]

            for call in whole.Observed do
                cover (nameOf call.Answer)

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 800)
                (Arb.fromGen (Gen.zip genWithDictionary genCalls))
                property

        for label in
            [
                "ended"
                "Data corruption detected"
                "Dictionary mismatch"
                "Destination buffer is too small"
            ] do
            coverage.Count label |> shouldBeGreaterThan 20

    /// One decoder, that comes to refer to one thing and another, for frames that end, are cut short, are skipped or are
    /// corrupted.
    [<Test>]
    let ``a decoder that changes its dictionary does as on the host`` () : unit =
        let genActions =
            gen {
                let! random = genRandom
                let writer = FrameWriter random
                let content = writer.Bytes 3000

                let dictionaries =
                    [
                        content
                        fst (writer.Dictionary 7u (Array.truncate 500 content))
                        makeTrained random |> Option.defaultValue [||]
                    ]

                /// A frame, some of which need the dictionary `which`.
                let make (which : int) : byte[] =
                    match random.Next 8 with
                    | 0 -> writer.Skippable (writer.Bytes (random.Next 30))
                    | 1 -> makeFrame random
                    | 2 ->
                        // One block, of sequences that may not end where they should, so that it matters when Zstandard
                        // looks.
                        let block =
                            Array.append
                                (writer.RawLiterals (writer.Bytes 20))
                                (writer.UniformSequences (random.Next (1, 14)) 1 5 0 (5 + random.Next 2))

                        Array.append (writer.Header (Some 0uy) None false) (writer.Block true 2 block.Length block)
                    | _ when dictionaries.[which].Length = 0 -> makeFrame random
                    | n ->
                        HostZstd.withPinned
                            dictionaries.[which]
                            (fun address ->
                                HostZstd.withDictionary (address, dictionaries.[which].Length) (fun host -> host <> 0n)
                            )
                        |> fun isAccepted ->
                            if not isAccepted then
                                makeFrame random
                            else
                                HostZstd.compressWith
                                    (n = 3)
                                    3
                                    dictionaries.[which]
                                    [ 100, 3 ; 101, 10 ; 201, random.Next 2 ]
                                    (random.Next 2 = 0)
                                    [ makeLike random dictionaries.[which] ]

                let index () : int option =
                    match random.Next 4 with
                    | 3 -> None
                    | n -> Some n

                return
                    dictionaries,
                    [
                        for _ in 1 .. random.Next (3, 25) do
                            match random.Next 12 with
                            | 0
                            | 1 -> ZstdAction.SetDictionary (index ())
                            | 2
                            | 3 -> ZstdAction.SetPrefix (index ())
                            | 4 ->
                                match random.Next 3 with
                                | 0 -> ZstandardReset.Session
                                | 1 -> ZstandardReset.Parameters
                                | _ -> ZstandardReset.SessionAndParameters
                                |> ZstdAction.Reset
                            | 5
                            | 6 ->
                                let which = random.Next 3

                                ZstdAction.DecompressWhole (
                                    make which,
                                    (if random.Next 3 = 0 then index () else Some which),
                                    random.Next 40000
                                )
                            | _ ->
                                let which = random.Next 3

                                match random.Next 4 with
                                | 0 -> ZstdAction.SetDictionary (Some which)
                                | 1 -> ZstdAction.SetPrefix (Some which)
                                | _ -> ()

                                ZstdAction.Offer (make which)

                                if random.Next 3 = 0 then
                                    for _ in 1 .. random.Next 20 do
                                        ZstdAction.Decompress
                                            {
                                                OfferedIn = random.Next 400
                                                OfferedOut = random.Next 400
                                            }

                                if random.Next 4 <> 0 then
                                    ZstdAction.Decompress whole
                                    ZstdAction.Decompress whole

                                if random.Next 2 = 0 then
                                    ZstdAction.Reset ZstandardReset.Session
                    ]
            }

        let property (cover : string -> unit) (dictionaries : byte[] list, actions : ZstdAction list) : unit =
            let comparison = compareWith dictionaries actions

            if comparison.IsRefused then
                cover "refused"

            if comparison.DictionaryReads > 0 then
                cover "read"

            if comparison.FailedChanges > 0 then
                cover "failed change"

            for call in comparison.Observed do
                cover (nameOf call.Answer)

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 250) (Arb.fromGen genActions) property

        for label in
            [
                "read"
                "something"
                "nothing"
                "Data corruption detected"
                "Dictionary mismatch"
                "failed change"
            ] do
            coverage.Count label |> shouldBeGreaterThan 20

        // It should be rare.
        coverage.Count "refused" |> shouldBeSmallerThan 40

    /// Zstandard reads eight sequences ahead in the first compressed block after it turns to another dictionary, however
    /// many sequences there are. It then notices that a block is corrupted before it runs out of room.
    [<Test>]
    let ``sequences are read ahead when they are on the host`` () : unit =
        let writer = FrameWriter (Random 1)

        /// A frame with a block of `count` sequences, each of one literal and 3 bytes, and with a bit too many.
        let corrupted (count : int) : byte[] =
            let block =
                Array.append (writer.RawLiterals (writer.Bytes 12)) (writer.UniformSequences count 1 3 0 4)

            Array.concat
                [
                    writer.Header (Some 0uy) None false
                    // Something to refer to, if there is no dictionary.
                    writer.Block false 0 20 (writer.Bytes 20)
                    writer.Block true 2 block.Length block
                ]

        let sound =
            Array.append (writer.Header (Some 0uy) None false) (writer.Block true 0 5 [| 1uy .. 5uy |])

        /// What the corrupted frame answers, with room for three of its sequences, after `actions`.
        let after (count : int) (index : int option) (actions : ZstdAction list) : string =
            let comparison =
                compareWith
                    [ writer.Bytes 50 ; writer.Bytes 60 ; [||] ]
                    (actions @ [ ZstdAction.DecompressWhole (corrupted count, index, 32) ])

            if comparison.IsRefused then
                "refused"
            else
                nameOf (List.last comparison.Observed).Answer

        let once (index : int option) : ZstdAction =
            ZstdAction.DecompressWhole (corrupted 4, index, 32)

        let harmless (index : int option) : ZstdAction =
            ZstdAction.DecompressWhole (sound, index, 32)

        let first = Some 0
        let second = Some 1

        let stream (frame : byte[]) : ZstdAction list =
            [
                ZstdAction.SetDictionary first
                ZstdAction.Offer frame
                ZstdAction.Decompress whole
            ]

        // This is decoded at once, because it says how large it is.
        let sized =
            Array.append (writer.Header None (Some 5L) false) (writer.Block true 0 5 [| 1uy .. 5uy |])

        // This is more than the buffer holds, so what is before the output is then the output before that.
        let long =
            [
                yield writer.Header (Some 0uy) None false
                for _ in 1..6 do
                    yield writer.Block false 0 1000 (writer.Bytes 1000)
                yield writer.Block true 0 0 [||]
            ]
            |> Array.concat

        [
            after 4 None []
            after 4 first []
            after 11 first []
            after 12 first []
            // The dictionary is no longer new, though no compressed block has been read.
            after 4 first [ once first ]
            after 4 first [ harmless first ]
            // The frame between had none, and so the dictionary is new again.
            after 4 first [ once first ; harmless None ]
            // This has no dictionary, but no compressed block has been read since one that was new.
            after 4 None [ harmless first ]
            after 4 None [ harmless first ; once first ]
            after 4 None [ once first ]
            // Who knows where the two are?
            after 4 second [ once first ]
            after 3 second [ once first ]
            after 11 second [ once first ]
            after 12 second [ once first ]
            // Nor is it known whether one with no bytes is anywhere.
            after 4 (Some 2) []
            after 4 first (stream sized)
            after 4 first (stream sound)
            after 4 first (stream long)
        ]
        |> shouldEqual
            [
                "Destination buffer is too small"
                "Data corruption detected"
                "Data corruption detected"
                "Destination buffer is too small"
                "Destination buffer is too small"
                "Destination buffer is too small"
                "Data corruption detected"
                "Data corruption detected"
                "Destination buffer is too small"
                "Destination buffer is too small"
                "refused"
                "Data corruption detected"
                "refused"
                "Destination buffer is too small"
                "refused"
                "Destination buffer is too small"
                "Destination buffer is too small"
                "Data corruption detected"
            ]

    /// A prefix is for one frame, though it be one that is skipped or that fails, and neither a reset of the session nor
    /// anything before the frame's header is whole takes it away.
    [<Test>]
    let ``a prefix is for the next frame`` () : unit =
        let writer = FrameWriter (Random 1)
        let prefix = writer.Bytes 100

        // One sequence, of one literal, an offset of 50 and 3 bytes.
        let frame =
            let bits = BackwardBits ()
            bits.Add (53 - 32) 5

            let block =
                Array.concat
                    [
                        writer.RawLiterals [| 1uy |]
                        [| 1uy ; 0b01010100uy ; 1uy ; 5uy ; 0uy |]
                        bits.ToArray ()
                    ]

            Array.append (writer.Header (Some 0uy) None false) (writer.Block true 2 block.Length block)

        let decompress (stream : byte[]) : ZstdAction list =
            [ ZstdAction.Offer stream ; ZstdAction.Decompress whole ]

        let reset (what : ZstandardReset) : ZstdAction = ZstdAction.Reset what

        /// Whether the frame can be read after `actions`.
        let after (actions : ZstdAction list) : bool =
            let comparison = compareWith [ prefix ] (actions @ decompress frame)
            comparison.IsRefused |> shouldEqual false
            (List.last comparison.Observed).Answer = 0UL

        let given = ZstdAction.SetPrefix (Some 0)
        let dictionary = ZstdAction.SetDictionary (Some 0)

        [
            after []
            after [ given ]
            after (given :: decompress frame)
            after (dictionary :: decompress frame)
            after (given :: decompress (writer.Skippable [| 1uy |]))
            after (dictionary :: decompress (writer.Skippable [| 1uy |]))
            after (given :: decompress (Array.truncate 4 frame) @ [ reset ZstandardReset.Session ])
            after (given :: decompress (Array.truncate 6 frame) @ [ reset ZstandardReset.Session ])
            after (
                dictionary :: decompress (Array.truncate 6 frame)
                @ [ reset ZstandardReset.Session ]
            )
            after [ given ; reset ZstandardReset.Parameters ]
            after [ dictionary ; reset ZstandardReset.SessionAndParameters ]
            after [ dictionary ; ZstdAction.SetPrefix None ]
            after [ given ; ZstdAction.SetDictionary None ]
            after [ given ; ZstdAction.DecompressWhole (frame, Some 0, 100) ]
        ]
        |> shouldEqual
            [
                false
                true
                false
                true
                false
                true
                true
                false
                true
                false
                false
                false
                false
                true
            ]

    [<Test>]
    let ``every result has the name that the host gives it`` () : unit =
        for code in 0UL .. 200UL do
            for result in [ code ; 0UL - code ] do
                ZstandardError.describe result |> shouldEqual (HostZstd.errorName result)
                ZstandardError.isError result |> shouldEqual (HostZstd.isError result)
