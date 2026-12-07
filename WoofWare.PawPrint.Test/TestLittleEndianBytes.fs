namespace WoofWare.PawPrint.Test

open System
open System.Buffers.Binary
open FsCheck
open FsCheck.FSharp
open NUnit.Framework

/// `LittleEndianBytes`, the test project's spelling of guest and ECMA-335 byte images, agrees with
/// `BinaryPrimitives`' little-endian conversions, which are independent of the host's byte order.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestLittleEndianBytes =

    let private config : Config = Config.QuickThrowOnFailure.WithMaxTest 1000

    let private bytesOf (width : int) (write : byte[] -> unit) : byte[] =
        let buffer = Array.zeroCreate<byte> width
        write buffer
        buffer

    /// `encode` agrees with `write`, and `decode` inverts it, at offset 0 and inside a longer array.
    let private agrees<'a when 'a : equality>
        (width : int)
        (encode : 'a -> byte[])
        (write : byte[] -> 'a -> unit)
        (decode : byte[] * int -> 'a)
        (value : 'a)
        (prefix : byte[])
        (suffix : byte[])
        : bool
        =
        let bytes = encode value
        let embedded = Array.concat [ prefix ; bytes ; suffix ]

        bytes = bytesOf width (fun buffer -> write buffer value)
        && decode (bytes, 0) = value
        && decode (embedded, prefix.Length) = value

    let private check<'a when 'a : equality>
        (width : int)
        (encode : 'a -> byte[])
        (write : byte[] -> 'a -> unit)
        (decode : byte[] * int -> 'a)
        : unit
        =
        let gen =
            gen {
                let! value = ArbMap.defaults |> ArbMap.generate<'a>
                let! prefix = ArbMap.defaults |> ArbMap.generate<byte[]>
                let! suffix = ArbMap.defaults |> ArbMap.generate<byte[]>
                return value, prefix, suffix
            }

        Check.One (
            config,
            Prop.forAll
                (Arb.fromGen gen)
                (fun (value, prefix, suffix) -> agrees width encode write decode value prefix suffix)
        )

    [<Test>]
    let ``int16`` () : unit =
        check
            2
            (fun (v : int16) -> LittleEndianBytes.GetBytes v)
            (fun (s : byte[]) (v : int16) -> BinaryPrimitives.WriteInt16LittleEndian (Span<byte> s, v))
            (fun (bytes : byte[], offset : int) -> LittleEndianBytes.ToInt16 (bytes, offset))

    [<Test>]
    let ``uint16`` () : unit =
        check
            2
            (fun (v : uint16) -> LittleEndianBytes.GetBytes v)
            (fun (s : byte[]) (v : uint16) -> BinaryPrimitives.WriteUInt16LittleEndian (Span<byte> s, v))
            (fun (bytes : byte[], offset : int) -> LittleEndianBytes.ToUInt16 (bytes, offset))

    [<Test>]
    let ``char`` () : unit =
        check
            2
            (fun (v : char) -> LittleEndianBytes.GetBytes v)
            (fun (s : byte[]) (v : char) -> BinaryPrimitives.WriteUInt16LittleEndian (Span<byte> s, Convert.ToUInt16 v))
            (fun (bytes : byte[], offset : int) -> LittleEndianBytes.ToChar (bytes, offset))

    [<Test>]
    let ``int32`` () : unit =
        check
            4
            (fun (v : int32) -> LittleEndianBytes.GetBytes v)
            (fun (s : byte[]) (v : int32) -> BinaryPrimitives.WriteInt32LittleEndian (Span<byte> s, v))
            (fun (bytes : byte[], offset : int) -> LittleEndianBytes.ToInt32 (bytes, offset))

    [<Test>]
    let ``uint32`` () : unit =
        check
            4
            (fun (v : uint32) -> LittleEndianBytes.GetBytes v)
            (fun (s : byte[]) (v : uint32) -> BinaryPrimitives.WriteUInt32LittleEndian (Span<byte> s, v))
            (fun (bytes : byte[], offset : int) -> LittleEndianBytes.ToUInt32 (bytes, offset))

    [<Test>]
    let ``int64`` () : unit =
        check
            8
            (fun (v : int64) -> LittleEndianBytes.GetBytes v)
            (fun (s : byte[]) (v : int64) -> BinaryPrimitives.WriteInt64LittleEndian (Span<byte> s, v))
            (fun (bytes : byte[], offset : int) -> LittleEndianBytes.ToInt64 (bytes, offset))

    [<Test>]
    let ``uint64`` () : unit =
        check
            8
            (fun (v : uint64) -> LittleEndianBytes.GetBytes v)
            (fun (s : byte[]) (v : uint64) -> BinaryPrimitives.WriteUInt64LittleEndian (Span<byte> s, v))
            (fun (bytes : byte[], offset : int) -> LittleEndianBytes.ToUInt64 (bytes, offset))

    // Floats compare by bit pattern, so that a NaN payload round-trips as itself.
    [<Test>]
    let ``float32`` () : unit =
        check
            4
            (fun (bits : int32) -> LittleEndianBytes.GetBytes (BitConverter.Int32BitsToSingle bits))
            (fun (s : byte[]) (bits : int32) -> BinaryPrimitives.WriteInt32LittleEndian (Span<byte> s, bits))
            (fun (bytes : byte[], offset : int) ->
                BitConverter.SingleToInt32Bits (LittleEndianBytes.ToSingle (bytes, offset))
            )

    [<Test>]
    let ``float64`` () : unit =
        check
            8
            (fun (bits : int64) -> LittleEndianBytes.GetBytes (BitConverter.Int64BitsToDouble bits))
            (fun (s : byte[]) (bits : int64) -> BinaryPrimitives.WriteInt64LittleEndian (Span<byte> s, bits))
            (fun (bytes : byte[], offset : int) ->
                BitConverter.DoubleToInt64Bits (LittleEndianBytes.ToDouble (bytes, offset))
            )
