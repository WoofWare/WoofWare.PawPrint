namespace WoofWare.PawPrint

open System
open System.Collections.Immutable

/// Bytes that a call is given to read, of which it reads only what it needs. Each function that takes one says what that is.
[<NoEquality ; NoComparison>]
type ByteSource =
    private
        {
            Size : uint64
            Reader : int64 -> int -> ImmutableArray<byte>
        }

    member this.Length : uint64 = this.Size

    /// The `count` bytes from `position` on. There must be that many, and at least one.
    member this.Read (position : int64) (count : int) : ImmutableArray<byte> =
        if
            position < 0L
            || count <= 0
            || uint64<int64> position + uint64<int> count > this.Size
        then
            invalidArg (nameof count) $"cannot read %d{count} bytes from %d{position} of %d{this.Size}"

        let bytes = this.Reader position count

        if bytes.Length <> count then
            failwith $"ByteSource: asked for %d{count} bytes from %d{position}, its reader gave %d{bytes.Length}"

        bytes

[<RequireQualifiedAccess>]
module ByteSource =
    /// `length` bytes, where `read position count` gives the `count` bytes from `position` on. It is asked only for bytes that
    /// there are, and for at least one.
    let create (length : uint64) (read : int64 -> int -> ImmutableArray<byte>) : ByteSource =
        {
            Size = length
            Reader = read
        }

    let ofImmutableArray (bytes : ImmutableArray<byte>) : ByteSource =
        create (uint64<int> bytes.Length) (fun position count -> bytes.Slice (int<int64> position, count))

    let empty : ByteSource = ofImmutableArray ImmutableArray.Empty

    /// The length, for zlib, which counts what a call is given in 32 bits. Throws if it does not fit.
    let internal length32 (source : ByteSource) : uint32 =
        if source.Size > uint64<uint32> UInt32.MaxValue then
            invalidArg (nameof source) $"zlib takes fewer than 2^32 bytes at a call, not %d{source.Size}"

        uint32<uint64> source.Size
