namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable
open System.Numerics

/// What the encodings of PKCS#1 (RFC 8017) are made with, for signatures and for encryption alike.
[<RequireQualifiedAccess>]
module internal RsaOctets =
    /// The number that `bytes` make, the greatest first.
    let toInteger (bytes : byte[]) : BigInteger =
        BigInteger (ReadOnlySpan<byte> bytes, isUnsigned = true, isBigEndian = true)

    /// `i` in `length` bytes, which it must fit in.
    let ofInteger (length : int) (i : BigInteger) : byte[] =
        let bytes = i.ToByteArray (isUnsigned = true, isBigEndian = true)
        Array.append (Array.zeroCreate (length - bytes.Length)) bytes

    /// The digest of `parts`, one after another.
    let digest (algorithm : DigestAlgorithm) (parts : byte[] list) : byte[] =
        (DigestState.fresh algorithm, parts)
        ||> List.fold (fun state part -> DigestState.update (ImmutableArray.CreateRange part) state)
        |> DigestState.digest
        |> Seq.toArray

    /// `bytes` exclusive-or'd with the output of MGF1 on `seed`.
    let mask (algorithm : DigestAlgorithm) (seed : byte[]) (bytes : byte[]) : byte[] =
        let digestSize = DigestAlgorithm.digestSize algorithm

        let stream =
            Array.init
                ((bytes.Length + digestSize - 1) / digestSize)
                (fun i ->
                    // The block's number, in four bytes with the greatest first.
                    let counter = Array.zeroCreate 4
                    BinaryPrimitives.WriteInt32BigEndian (Span<byte> counter, i)
                    digest algorithm [ seed ; counter ]
                )
            |> Array.concat

        Array.map2 (^^^) bytes (Array.truncate bytes.Length stream)
