namespace WoofWare.PawPrint

open System.Collections.Immutable

/// CRC-32/ISO-HDLC, the checksum of gzip (RFC 1952 section 8) and zip: polynomial 0x04C11DB7,
/// bit-reflected, with the register complemented on the way in and on the way out.
[<RequireQualifiedAccess>]
module Crc32 =
    /// The polynomial, bit-reflected.
    let private polynomial : uint32 = 0xEDB88320u

    /// `table.[b]` is the register after shifting the eight bits of `b` through a register that
    /// held only them.
    let private table : ImmutableArray<uint32> =
        Seq.init
            256
            (fun index ->
                let mutable register = uint32<int> index

                for _ = 1 to 8 do
                    register <-
                        if register &&& 1u = 0u then
                            register >>> 1
                        else
                            (register >>> 1) ^^^ polynomial

                register
            )
        |> ImmutableArray.CreateRange

    /// The checksum of some data followed by `bytes`, given `crc`, the checksum of the data alone.
    /// The checksum of no data at all is 0.
    let update (bytes : ImmutableArray<byte>) (crc : uint32) : uint32 =
        let mutable register = ~~~crc

        for i = 0 to bytes.Length - 1 do
            register <-
                table.[int<uint32> ((register ^^^ uint32<byte> bytes.[i]) &&& 0xFFu)]
                ^^^ (register >>> 8)

        ~~~register
