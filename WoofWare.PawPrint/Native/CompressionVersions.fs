namespace WoofWare.PawPrint

/// Which compression libraries each runtime's `libSystem.IO.Compression.Native` has linked into it, as
/// `src/native/external/*-version.txt` in its source says.
[<RequireQualifiedAccess>]
module internal CompressionVersions =
    let zlib (runtime : EmulatedRuntime) : ZlibVersion =
        match runtime with
        | EmulatedRuntime.Net10
        | EmulatedRuntime.Net11 -> ZlibVersion.ZlibNg_2_2_5

    let brotli (runtime : EmulatedRuntime) : BrotliVersion =
        match runtime with
        | EmulatedRuntime.Net10
        | EmulatedRuntime.Net11 -> BrotliVersion.Brotli_1_1_0

    /// `None` if it has none.
    let zstandard (runtime : EmulatedRuntime) : ZstandardVersion option =
        match runtime with
        | EmulatedRuntime.Net10 -> None
        | EmulatedRuntime.Net11 -> Some ZstandardVersion.Zstandard_1_5_7
