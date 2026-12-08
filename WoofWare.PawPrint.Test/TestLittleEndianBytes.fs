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

    /// For every `width`-byte image, whose value `BinaryPrimitives` reads as `read`: `encode` gives back
    /// the image, and `decode` reads the value at offset 0 and from inside a longer array. The image is
    /// drawn byte by byte, because FsCheck's integer generators are size-bounded and would leave the
    /// high bytes uniform, unable to tell those byte positions apart.
    let private check<'a when 'a : equality>
        (width : int)
        (read : byte[] -> 'a)
        (encode : 'a -> byte[])
        (decode : byte[] * int -> 'a)
        : unit
        =
        let genBytes (length : Gen<int>) : Gen<byte[]> =
            length
            |> Gen.bind (fun n -> ArbMap.defaults |> ArbMap.generate<byte> |> Gen.arrayOfLength n)

        let gen =
            gen {
                let! image = genBytes (Gen.constant width)
                let! prefix = genBytes (Gen.choose (0, 9))
                let! suffix = genBytes (Gen.choose (0, 9))
                return image, prefix, suffix
            }

        let property (image : byte[], prefix : byte[], suffix : byte[]) : bool =
            let value = read image
            let embedded = Array.concat [ prefix ; image ; suffix ]

            encode value = image
            && decode (image, 0) = value
            && decode (embedded, prefix.Length) = value

        Check.One (config, Prop.forAll (Arb.fromGen gen) property)

    [<Test>]
    let ``int16`` () : unit =
        check
            2
            (fun (bytes : byte[]) -> BinaryPrimitives.ReadInt16LittleEndian (ReadOnlySpan<byte> bytes))
            (fun (v : int16) -> LittleEndianBytes.GetBytes v)
            (fun (bytes : byte[], offset : int) -> LittleEndianBytes.ToInt16 (bytes, offset))

    [<Test>]
    let ``uint16`` () : unit =
        check
            2
            (fun (bytes : byte[]) -> BinaryPrimitives.ReadUInt16LittleEndian (ReadOnlySpan<byte> bytes))
            (fun (v : uint16) -> LittleEndianBytes.GetBytes v)
            (fun (bytes : byte[], offset : int) -> LittleEndianBytes.ToUInt16 (bytes, offset))

    [<Test>]
    let ``char`` () : unit =
        check
            2
            (fun (bytes : byte[]) ->
                Convert.ToChar (BinaryPrimitives.ReadUInt16LittleEndian (ReadOnlySpan<byte> bytes))
            )
            (fun (v : char) -> LittleEndianBytes.GetBytes v)
            (fun (bytes : byte[], offset : int) -> LittleEndianBytes.ToChar (bytes, offset))

    [<Test>]
    let ``int32`` () : unit =
        check
            4
            (fun (bytes : byte[]) -> BinaryPrimitives.ReadInt32LittleEndian (ReadOnlySpan<byte> bytes))
            (fun (v : int32) -> LittleEndianBytes.GetBytes v)
            (fun (bytes : byte[], offset : int) -> LittleEndianBytes.ToInt32 (bytes, offset))

    [<Test>]
    let ``uint32`` () : unit =
        check
            4
            (fun (bytes : byte[]) -> BinaryPrimitives.ReadUInt32LittleEndian (ReadOnlySpan<byte> bytes))
            (fun (v : uint32) -> LittleEndianBytes.GetBytes v)
            (fun (bytes : byte[], offset : int) -> LittleEndianBytes.ToUInt32 (bytes, offset))

    [<Test>]
    let ``int64`` () : unit =
        check
            8
            (fun (bytes : byte[]) -> BinaryPrimitives.ReadInt64LittleEndian (ReadOnlySpan<byte> bytes))
            (fun (v : int64) -> LittleEndianBytes.GetBytes v)
            (fun (bytes : byte[], offset : int) -> LittleEndianBytes.ToInt64 (bytes, offset))

    [<Test>]
    let ``uint64`` () : unit =
        check
            8
            (fun (bytes : byte[]) -> BinaryPrimitives.ReadUInt64LittleEndian (ReadOnlySpan<byte> bytes))
            (fun (v : uint64) -> LittleEndianBytes.GetBytes v)
            (fun (bytes : byte[], offset : int) -> LittleEndianBytes.ToUInt64 (bytes, offset))

    // Floats are compared by bit pattern, so that a NaN payload round-trips as itself.
    [<Test>]
    let ``float32`` () : unit =
        check
            4
            (fun (bytes : byte[]) -> BinaryPrimitives.ReadInt32LittleEndian (ReadOnlySpan<byte> bytes))
            (fun (bits : int32) -> LittleEndianBytes.GetBytes (BitConverter.Int32BitsToSingle bits))
            (fun (bytes : byte[], offset : int) ->
                BitConverter.SingleToInt32Bits (LittleEndianBytes.ToSingle (bytes, offset))
            )

    [<Test>]
    let ``float64`` () : unit =
        check
            8
            (fun (bytes : byte[]) -> BinaryPrimitives.ReadInt64LittleEndian (ReadOnlySpan<byte> bytes))
            (fun (bits : int64) -> LittleEndianBytes.GetBytes (BitConverter.Int64BitsToDouble bits))
            (fun (bytes : byte[], offset : int) ->
                BitConverter.DoubleToInt64Bits (LittleEndianBytes.ToDouble (bytes, offset))
            )
