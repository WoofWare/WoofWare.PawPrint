namespace WoofWare.PawPrint

/// The `size_t` that most of Zstandard's functions answer with, which is either a size or an error's number, negated.
[<RequireQualifiedAccess>]
module internal ZstandardResult =
    /// `ZSTD_ErrorCode`.
    let private code (error : ZstandardError) : int =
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

    /// The answer that reports `error`.
    let ofError (error : ZstandardError) : uint64 = 0UL - uint64<int> (code error)

    /// The answer of a function that gives a size if it succeeds.
    let ofResult (result : Result<uint64, ZstandardError>) : uint64 =
        match result with
        | Ok size -> size
        | Error error -> ofError error

    /// `ZSTD_isError`: whether an answer reports an error.
    let isError (result : uint64) : bool = result > 0UL - 120UL

    /// `ZSTD_getErrorName`, which answers for anything, error or not.
    let describe (result : uint64) : string =
        let code = if isError result then int<uint64> (0UL - result) else 0

        match code with
        | 0 -> "No error detected"
        | 1 -> "Error (generic)"
        | 10 -> "Unknown frame descriptor"
        | 12 -> "Version not supported"
        | 14 -> "Unsupported frame parameter"
        | 16 -> "Frame requires too much memory for decoding"
        | 20 -> "Data corruption detected"
        | 22 -> "Restored data doesn't match checksum"
        | 24 -> "Header of Literals' block doesn't respect format specification"
        | 30 -> "Dictionary is corrupted"
        | 32 -> "Dictionary mismatch"
        | 34 -> "Cannot create Dictionary from provided samples"
        | 40 -> "Unsupported parameter"
        | 41 -> "Unsupported combination of parameters"
        | 42 -> "Parameter is out of bound"
        | 44 -> "tableLog requires too much memory : unsupported"
        | 46 -> "Unsupported max Symbol Value : too large"
        | 48 -> "Specified maxSymbolValue is too small"
        | 49 -> "This mode cannot generate an uncompressed block"
        | 50 -> "pledged buffer stability condition is not respected"
        | 60 -> "Operation not authorized at current processing stage"
        | 62 -> "Context should be init first"
        | 64 -> "Allocation error : not enough memory"
        | 66 -> "workSpace buffer is not large enough"
        | 70 -> "Destination buffer is too small"
        | 72 -> "Src size is incorrect"
        | 74 -> "Operation on NULL destination buffer"
        | 80 -> "Operation made no progress over multiple calls, due to output buffer being full"
        | 82 -> "Operation made no progress over multiple calls, due to input being empty"
        | 100 -> "Frame index is too large"
        | 102 -> "An I/O error occurred when reading/seeking"
        | 104 -> "Destination buffer is wrong"
        | 105 -> "Source buffer is wrong"
        | 106 -> "Block-level external sequence producer returned an error code"
        | 107 -> "External sequences are not valid"
        | _ -> "Unspecified error code"
