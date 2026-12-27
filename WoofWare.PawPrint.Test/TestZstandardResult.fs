namespace WoofWare.PawPrint.Test

open FSharp.Reflection
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `ZstandardResult` against .NET 11's own Zstandard.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestZstandardResult =

    [<Test>]
    let ``every result has the name that the host gives it`` () : unit =
        for code in 0UL .. 200UL do
            for result in [ code ; 0UL - code ] do
                ZstandardResult.describe result |> shouldEqual (HostZstd.errorName result)
                ZstandardResult.isError result |> shouldEqual (HostZstd.isError result)

    /// The host names each error's number as Zstandard's documentation of `ZSTD_ErrorCode` would have it.
    [<Test>]
    let ``every error has its own number`` () : unit =
        let expected (error : ZstandardError) : string =
            match error with
            | ZstandardError.PrefixUnknown -> "Unknown frame descriptor"
            | ZstandardError.FrameParameterUnsupported -> "Unsupported frame parameter"
            | ZstandardError.WindowTooLarge -> "Frame requires too much memory for decoding"
            | ZstandardError.CorruptionDetected -> "Data corruption detected"
            | ZstandardError.ChecksumWrong -> "Restored data doesn't match checksum"
            | ZstandardError.LiteralsHeaderWrong -> "Header of Literals' block doesn't respect format specification"
            | ZstandardError.DictionaryCorrupted -> "Dictionary is corrupted"
            | ZstandardError.DictionaryWrong -> "Dictionary mismatch"
            | ZstandardError.ParameterUnsupported -> "Unsupported parameter"
            | ZstandardError.ParameterOutOfBound -> "Parameter is out of bound"
            | ZstandardError.StageWrong -> "Operation not authorized at current processing stage"
            | ZstandardError.DestinationTooSmall -> "Destination buffer is too small"
            | ZstandardError.SourceSizeWrong -> "Src size is incorrect"
            | ZstandardError.DestinationNull -> "Operation on NULL destination buffer"
            | ZstandardError.NoProgressDestinationFull ->
                "Operation made no progress over multiple calls, due to output buffer being full"
            | ZstandardError.NoProgressInputEmpty ->
                "Operation made no progress over multiple calls, due to input being empty"

        for case in FSharpType.GetUnionCases typeof<ZstandardError> do
            let error = FSharpValue.MakeUnion (case, [||]) :?> ZstandardError
            let result = ZstandardResult.ofResult (Error error)
            result |> shouldEqual (ZstandardResult.ofError error)
            HostZstd.isError result |> shouldEqual true
            HostZstd.errorName result |> shouldEqual (expected error)

        ZstandardResult.ofResult (Ok 7UL) |> shouldEqual 7UL
