namespace WoofWare.PawPrint

open System.Collections.Immutable

/// Adler-32, the checksum of the zlib format (RFC 1950 section 8.2).
[<RequireQualifiedAccess>]
module internal Adler32 =
    /// The largest prime below 65536.
    let private modulus : uint32 = 65521u

    /// The checksum of no data at all.
    [<Literal>]
    let Initial = 1u

    /// The checksum of some data followed by `bytes`, given `adler`, the checksum of the data alone.
    let update (bytes : ImmutableArray<byte>) (adler : uint32) : uint32 =
        let mutable a = adler &&& 0xFFFFu
        let mutable b = adler >>> 16

        for i = 0 to bytes.Length - 1 do
            a <- (a + uint32<byte> bytes.[i]) % modulus
            b <- (b + a) % modulus

        (b <<< 16) ||| a
