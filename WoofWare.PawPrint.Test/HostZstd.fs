namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Runtime.InteropServices
open FsUnitTyped
open WoofWare.PawPrint

/// The Zstandard entry points of .NET 11's `libSystem.IO.Compression.Native`, which has the runtime's own Zstandard
/// linked into it. This test process runs on .NET 10, which has none.
[<RequireQualifiedAccess>]
module internal HostZstd =
    [<Struct ; StructLayout(LayoutKind.Sequential)>]
    type ZstdBuffer =
        {
            mutable Address : nativeint
            mutable Size : unativeint
            mutable Position : unativeint
        }

    type CreateContext = delegate of unit -> nativeint
    type FreeContext = delegate of nativeint -> unativeint
    type SetParameter = delegate of nativeint * int * int -> unativeint
    type Reset = delegate of nativeint * int -> unativeint
    type DecompressStream = delegate of nativeint * byref<ZstdBuffer> * byref<ZstdBuffer> -> unativeint
    type CompressStream = delegate of nativeint * byref<ZstdBuffer> * byref<ZstdBuffer> * int -> unativeint
    type SetSourceSize = delegate of nativeint * uint64 -> unativeint
    type Decompress = delegate of nativeint * unativeint * nativeint * unativeint -> unativeint
    type Bound = delegate of nativeint * unativeint -> uint64
    type CreateDictionary = delegate of nativeint * unativeint -> nativeint
    type CreateCompressionDictionary = delegate of nativeint * unativeint * int -> nativeint
    type RefDictionary = delegate of nativeint * nativeint -> unativeint
    type RefPrefix = delegate of nativeint * nativeint * unativeint -> unativeint

    type DecompressWith =
        delegate of nativeint * nativeint * unativeint * nativeint * unativeint * nativeint -> unativeint

    type Train = delegate of nativeint * unativeint * nativeint * nativeint * uint32 -> unativeint
    type ErrorName = delegate of unativeint -> nativeint
    type IsError = delegate of unativeint -> uint32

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

    let version : ZstandardVersion = ZstandardVersion.Zstandard_1_5_7

    /// The answer with which Zstandard reports `error`: the number of its `ZSTD_ErrorCode`, negated.
    let errorResult (error : ZstandardError) : uint64 =
        let code =
            match error with
            | ZstandardError.PrefixUnknown -> 10
            | ZstandardError.FrameParameterUnsupported -> 14
            | ZstandardError.WindowTooLarge -> 16
            | ZstandardError.CorruptionDetected -> 20
            | ZstandardError.ChecksumWrong -> 22
            | ZstandardError.LiteralsHeaderWrong -> 24
            | ZstandardError.DictionaryCorrupted -> 30
            | ZstandardError.DictionaryWrong -> 32
            | ZstandardError.ParameterUnsupported -> 40
            | ZstandardError.ParameterOutOfBound -> 42
            | ZstandardError.StageWrong -> 60
            | ZstandardError.DestinationTooSmall -> 70
            | ZstandardError.SourceSizeWrong -> 72
            | ZstandardError.DestinationNull -> 74
            | ZstandardError.NoProgressDestinationFull -> 80
            | ZstandardError.NoProgressInputEmpty -> 82

        0UL - uint64<int> code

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
