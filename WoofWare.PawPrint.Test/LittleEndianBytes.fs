namespace WoofWare.PawPrint.Test

open System

/// `BitConverter`'s byte conversions without its host byte order: always least significant byte
/// first, whatever the host's order. That is the order of every fixed-width field of a PE image and
/// of ECMA-335 metadata: headers, table columns, IL operands, and fixed-size custom-attribute and
/// constant values (spell it `LittleEndianBytes` there). It is not the encoding of a compressed
/// integer (II.23.2), such as a blob's length or a signature's parameter count. It is also the
/// guest's order on every platform PawPrint emulates (spell it `GuestBytes` there).
///
/// Every conversion shifts bytes itself rather than calling a library conversion, so that an expected
/// image shares no code with the interpreter's own.
type LittleEndianBytes =
    /// The low `width` bytes of `bits`, least significant first.
    static member OfBits (width : int, bits : int64) : byte[] =
        if width < 0 || width > 8 then
            invalidArg (nameof width) $"a width of %d{width} bytes does not fit in an int64"

        Array.init width (fun k -> byte ((bits >>> (8 * k)) &&& 0xFFL))

    /// The first `width` bytes of `bytes`, least significant first, as the low bits of an int64; the
    /// high bits are zero.
    static member ToBits (bytes : ReadOnlySpan<byte>, width : int) : int64 =
        if width < 0 || width > 8 then
            invalidArg (nameof width) $"a width of %d{width} bytes does not fit in an int64"

        if bytes.Length < width then
            invalidArg (nameof bytes) $"%d{bytes.Length} bytes are fewer than the %d{width} to read"

        let mutable bits = 0L

        for k in width - 1 .. -1 .. 0 do
            bits <- (bits <<< 8) ||| int64 bytes.[k]

        bits

    static member GetBytes (value : int16) : byte[] =
        LittleEndianBytes.OfBits (2, int64 value)

    static member GetBytes (value : uint16) : byte[] =
        LittleEndianBytes.OfBits (2, int64 value)

    static member GetBytes (value : char) : byte[] =
        LittleEndianBytes.OfBits (2, int64 value)

    static member GetBytes (value : int32) : byte[] =
        LittleEndianBytes.OfBits (4, int64 value)

    static member GetBytes (value : uint32) : byte[] =
        LittleEndianBytes.OfBits (4, int64 value)

    static member GetBytes (value : int64) : byte[] = LittleEndianBytes.OfBits (8, value)

    static member GetBytes (value : uint64) : byte[] =
        LittleEndianBytes.OfBits (8, int64 value)

    static member GetBytes (value : float32) : byte[] =
        LittleEndianBytes.OfBits (4, int64 (BitConverter.SingleToInt32Bits value))

    static member GetBytes (value : float) : byte[] =
        LittleEndianBytes.OfBits (8, BitConverter.DoubleToInt64Bits value)

    static member ToInt16 (bytes : ReadOnlySpan<byte>) : int16 =
        int16 (LittleEndianBytes.ToBits (bytes, 2))

    static member ToUInt16 (bytes : ReadOnlySpan<byte>) : uint16 =
        uint16 (LittleEndianBytes.ToBits (bytes, 2))

    static member ToChar (bytes : ReadOnlySpan<byte>) : char =
        char (LittleEndianBytes.ToBits (bytes, 2))

    static member ToInt32 (bytes : ReadOnlySpan<byte>) : int32 =
        int32 (LittleEndianBytes.ToBits (bytes, 4))

    static member ToUInt32 (bytes : ReadOnlySpan<byte>) : uint32 =
        uint32 (LittleEndianBytes.ToBits (bytes, 4))

    static member ToInt64 (bytes : ReadOnlySpan<byte>) : int64 = LittleEndianBytes.ToBits (bytes, 8)

    static member ToUInt64 (bytes : ReadOnlySpan<byte>) : uint64 =
        uint64 (LittleEndianBytes.ToBits (bytes, 8))

    static member ToSingle (bytes : ReadOnlySpan<byte>) : float32 =
        BitConverter.Int32BitsToSingle (LittleEndianBytes.ToInt32 bytes)

    static member ToDouble (bytes : ReadOnlySpan<byte>) : float =
        BitConverter.Int64BitsToDouble (LittleEndianBytes.ToInt64 bytes)

    static member ToInt16 (bytes : byte[], offset : int) : int16 =
        LittleEndianBytes.ToInt16 (ReadOnlySpan<byte> (bytes, offset, 2))

    static member ToUInt16 (bytes : byte[], offset : int) : uint16 =
        LittleEndianBytes.ToUInt16 (ReadOnlySpan<byte> (bytes, offset, 2))

    static member ToChar (bytes : byte[], offset : int) : char =
        LittleEndianBytes.ToChar (ReadOnlySpan<byte> (bytes, offset, 2))

    static member ToInt32 (bytes : byte[], offset : int) : int32 =
        LittleEndianBytes.ToInt32 (ReadOnlySpan<byte> (bytes, offset, 4))

    static member ToUInt32 (bytes : byte[], offset : int) : uint32 =
        LittleEndianBytes.ToUInt32 (ReadOnlySpan<byte> (bytes, offset, 4))

    static member ToInt64 (bytes : byte[], offset : int) : int64 =
        LittleEndianBytes.ToInt64 (ReadOnlySpan<byte> (bytes, offset, 8))

    static member ToUInt64 (bytes : byte[], offset : int) : uint64 =
        LittleEndianBytes.ToUInt64 (ReadOnlySpan<byte> (bytes, offset, 8))

    static member ToSingle (bytes : byte[], offset : int) : float32 =
        LittleEndianBytes.ToSingle (ReadOnlySpan<byte> (bytes, offset, 4))

    static member ToDouble (bytes : byte[], offset : int) : float =
        LittleEndianBytes.ToDouble (ReadOnlySpan<byte> (bytes, offset, 8))

/// The bytes the guest sees for a value: little-endian, because every platform PawPrint emulates is.
/// An expected image of guest memory or guest output is spelled with this rather than with
/// `BitConverter`, whose order is the host's.
type GuestBytes = LittleEndianBytes
