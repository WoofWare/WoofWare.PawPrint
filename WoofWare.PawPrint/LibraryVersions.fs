namespace WoofWare.PawPrint

// Each function that makes something for one of these to work on matches on it, with no wildcard. So a second case does not
// compile until each says what it does with it.

/// The library whose `deflate` and `inflate` to do as.
[<RequireQualifiedAccess>]
type ZlibVersion =
    /// zlib-ng 2.2.5, which .NET 10 and 11 have.
    | ZlibNg_2_2_5

/// The Brotli to do as.
[<RequireQualifiedAccess>]
type BrotliVersion =
    /// Brotli 1.1.0, which .NET 10 and 11 have.
    | Brotli_1_1_0

/// The Zstandard to do as.
[<RequireQualifiedAccess>]
type ZstandardVersion =
    /// Zstandard 1.5.7, which .NET 11 has.
    | Zstandard_1_5_7
