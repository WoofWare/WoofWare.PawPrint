namespace WoofWare.PawPrint

open System
open System.Collections.Immutable
open System.Numerics

/// The parts of ASN.1's Distinguished Encoding Rules (X.690) that public and private keys are written in.
[<RequireQualifiedAccess>]
module Der =
    [<Literal>]
    let IntegerTag = 0x02uy

    [<Literal>]
    let BitStringTag = 0x03uy

    [<Literal>]
    let OctetStringTag = 0x04uy

    [<Literal>]
    let NullTag = 0x05uy

    [<Literal>]
    let SequenceTag = 0x30uy

    /// The value whose identifier octet is `tag` and whose contents are `contents`.
    let value (tag : byte) (contents : ImmutableArray<byte>) : ImmutableArray<byte> =
        let length =
            if contents.Length < 0x80 then
                [| byte<int> contents.Length |]
            else
                let digits =
                    BigInteger(contents.Length).ToByteArray (isUnsigned = true, isBigEndian = true)

                Array.append [| 0x80uy ||| byte<int> digits.Length |] digits

        let output =
            ImmutableArray.CreateBuilder<byte> (1 + length.Length + contents.Length)

        output.Add tag
        output.AddRange length
        output.AddRange contents
        output.MoveToImmutable ()

    let integer (i : BigInteger) : ImmutableArray<byte> =
        i.ToByteArray (isUnsigned = false, isBigEndian = true)
        |> ImmutableArray.CreateRange
        |> value IntegerTag

    let sequence (values : ImmutableArray<byte> list) : ImmutableArray<byte> =
        value SequenceTag (ImmutableArray.CreateRange (Seq.concat values))

    /// A BIT STRING of whole octets.
    let bitString (octets : ImmutableArray<byte>) : ImmutableArray<byte> =
        value BitStringTag (octets.Insert (0, 0uy))

    /// The contents of the value that `bytes` starts with, and what follows it. `None` if that is not a
    /// whole value with the identifier octet `tag`.
    ///
    /// This also reads some lengths that DER does not allow, so a caller that must have DER writes what it
    /// read and compares.
    let tryRead (tag : byte) (bytes : ReadOnlyMemory<byte>) : (ReadOnlyMemory<byte> * ReadOnlyMemory<byte>) option =
        let span = bytes.Span

        if span.Length < 2 || span.[0] <> tag then
            None
        else

        let header, length =
            if span.[1] < 0x80uy then
                2, Some (int<byte> span.[1])
            else

            let digits = int<byte> (span.[1] &&& 0x7Fuy)

            if digits = 0 || span.Length < 2 + digits then
                2, None
            else

            let length =
                BigInteger (span.Slice (2, digits), isUnsigned = true, isBigEndian = true)

            2 + digits,
            (if length > BigInteger span.Length then
                 None
             else
                 Some (int<BigInteger> length))

        match length with
        | Some length when length <= span.Length - header ->
            Some (bytes.Slice (header, length), bytes.Slice (header + length))
        | Some _
        | None -> None

    /// As `tryRead`, for an INTEGER.
    let tryReadInteger (bytes : ReadOnlyMemory<byte>) : (BigInteger * ReadOnlyMemory<byte>) option =
        match tryRead IntegerTag bytes with
        | Some (contents, rest) when not contents.IsEmpty ->
            Some (BigInteger (contents.Span, isUnsigned = false, isBigEndian = true), rest)
        | Some _
        | None -> None
