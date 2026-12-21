namespace WoofWare.PawPrint.Test

open System
open System.Numerics
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestDeterministicMath =

    let private propertyConfig : Config = Config.QuickThrowOnFailure.WithMaxTest 500

    /// The bit pattern of a float32 NaN of either sign, signalling or quiet, with its 23-bit payload drawn
    /// uniformly from the non-zero ones, so that every payload bit is as likely set as clear. (FsCheck's own
    /// `int` is bounded by the test size, and would leave the middle bits of a payload constant.)
    let private genSingleNaNBits : Gen<uint32> =
        gen {
            let! sign = Gen.elements [ 0u ; 0x8000_0000u ]
            let! payload = Gen.choose (1, 0x7F_FFFF)
            return sign ||| 0x7F80_0000u ||| uint32 payload
        }

    [<Test>]
    let ``widenSingle is exact on numbers and quiets a NaN keeping its sign and payload`` () : unit =
        // Over every float32 bit pattern: a number widens to the double of the same value, and a NaN to the
        // quiet double NaN with the same sign whose payload is the float32's, shifted to the top.
        let property (bits : uint32) : bool =
            let x = BitConverter.UInt32BitsToSingle bits
            let widened = BitConverter.DoubleToUInt64Bits (DeterministicMath.widenSingle x)

            if Single.IsNaN x then
                let sign = uint64 (bits >>> 31) <<< 63
                let payload = uint64 (bits &&& 0x003F_FFFFu) <<< 29
                widened = (sign ||| 0x7FF8_0000_0000_0000UL ||| payload)
            else
                widened = BitConverter.DoubleToUInt64Bits (float x)

        let anyBits = Gen.choose64 (0L, int64 UInt32.MaxValue) |> Gen.map uint32

        // Half the draws are NaNs, of either sign and either kind.
        Check.One (propertyConfig, Prop.forAll (Arb.fromGen (Gen.oneof [ anyBits ; genSingleNaNBits ])) property)

    /// Every double bit pattern, so NaNs of both signs, signalling and quiet, with payloads,
    /// arrive as operands at about the rate of any other exponent.
    let private genAnyDouble : Gen<float> =
        Gen.two (Gen.choose (Int32.MinValue, Int32.MaxValue))
        |> Gen.map (fun (hi, lo) -> BitConverter.Int64BitsToDouble ((int64 hi <<< 32) ||| int64 (uint32 lo)))

    /// Operands that make the host generate a NaN: infinities and zeros, mixed with NaNs.
    let private genNaNMaker : Gen<float> =
        Gen.elements
            [
                0.0
                -0.0
                Double.PositiveInfinity
                Double.NegativeInfinity
                1.0
                Double.NaN
                BitConverter.Int64BitsToDouble 0x7FF8000000001234L
                BitConverter.Int64BitsToDouble 0x7FF0000000001234L
            ]

    let private binaryOps : (string * (float -> float -> float)) list =
        [
            "add", (fun a b -> a + b)
            "sub", (fun a b -> a - b)
            "mul", (fun a b -> a * b)
            "div", (fun a b -> a / b)
            "rem", (fun a b -> a % b)
        ]

    [<Test>]
    let ``binaryOpcodeNaN leaves a non-NaN result alone and fixes every NaN result`` () : unit =
        let property (a : float, b : float) : unit =
            for name, op in binaryOps do
                let hostResult = op a b
                let actual = DeterministicMath.binaryOpcodeNaN a b hostResult
                let actualBits = BitConverter.DoubleToInt64Bits actual

                let expectedBits =
                    if not (Double.IsNaN hostResult) then
                        BitConverter.DoubleToInt64Bits hostResult
                    elif Double.IsNaN a then
                        BitConverter.DoubleToInt64Bits a ||| 0x0008000000000000L
                    elif Double.IsNaN b then
                        BitConverter.DoubleToInt64Bits b ||| 0x0008000000000000L
                    else
                        0x7FF8000000000000L

                if actualBits <> expectedBits then
                    failwith
                        $"%s{name} %016x{BitConverter.DoubleToInt64Bits a} %016x{BitConverter.DoubleToInt64Bits b}: got %016x{actualBits}, expected %016x{expectedBits}"

                // The rule never turns a NaN result into a number or a number into a NaN.
                Double.IsNaN actual |> shouldEqual (Double.IsNaN hostResult)

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen (
                    Gen.zip
                        (Gen.frequency [ 1, genAnyDouble ; 1, genNaNMaker ])
                        (Gen.frequency [ 1, genAnyDouble ; 1, genNaNMaker ])
                ))
                property
        )

    [<Test>]
    let ``a NaN generated from non-NaN operands is the positive quiet NaN`` () : unit =
        let canonical = 0x7FF8000000000000L
        let inf = Double.PositiveInfinity

        for a, b, result in
            [
                0.0, 0.0, 0.0 / 0.0
                inf, inf, inf - inf
                0.0, inf, 0.0 * inf
                1.0, 0.0, 1.0 % 0.0
                inf, 1.0, inf % 1.0
            ] do
            BitConverter.DoubleToInt64Bits (DeterministicMath.binaryOpcodeNaN a b result)
            |> shouldEqual canonical

    [<Test>]
    let ``the first NaN operand wins, quieted`` () : unit =
        let first = BitConverter.Int64BitsToDouble 0xFFF0000000000AAAL
        let second = BitConverter.Int64BitsToDouble 0x7FF8000000000BBBL

        BitConverter.DoubleToInt64Bits (DeterministicMath.binaryOpcodeNaN first second (first + second))
        |> shouldEqual 0xFFF8000000000AAAL

        BitConverter.DoubleToInt64Bits (DeterministicMath.binaryOpcodeNaN second first (second + first))
        |> shouldEqual 0x7FF8000000000BBBL

    /// Every float32 bit pattern, so NaNs of both signs, signalling and quiet, with payloads,
    /// arrive as operands at about the rate of any other exponent.
    let private genAnySingle : Gen<float32> =
        Gen.choose (Int32.MinValue, Int32.MaxValue)
        |> Gen.map BitConverter.Int32BitsToSingle

    /// Operands that make the host generate a float32 NaN: infinities and zeros, mixed with NaNs.
    let private genNaNMaker32 : Gen<float32> =
        Gen.elements
            [
                0.0f
                -0.0f
                Single.PositiveInfinity
                Single.NegativeInfinity
                1.0f
                Single.NaN
                BitConverter.Int32BitsToSingle 0x7FC01234
                BitConverter.Int32BitsToSingle 0x7F801234
            ]

    let private binaryOps32 : (string * (float32 -> float32 -> float32)) list =
        [
            "add", (fun a b -> a + b)
            "sub", (fun a b -> a - b)
            "mul", (fun a b -> a * b)
            "div", (fun a b -> a / b)
            "rem", (fun a b -> a % b)
        ]

    [<Test>]
    let ``binaryOpcodeNaN32 leaves a non-NaN result alone and fixes every NaN result`` () : unit =
        let property (a : float32, b : float32) : unit =
            for name, op in binaryOps32 do
                let hostResult = op a b
                let actual = DeterministicMath.binaryOpcodeNaN32 a b hostResult
                let actualBits = BitConverter.SingleToInt32Bits actual

                let expectedBits =
                    if not (Single.IsNaN hostResult) then
                        BitConverter.SingleToInt32Bits hostResult
                    elif Single.IsNaN a then
                        BitConverter.SingleToInt32Bits a ||| 0x00400000
                    elif Single.IsNaN b then
                        BitConverter.SingleToInt32Bits b ||| 0x00400000
                    else
                        0x7FC00000

                if actualBits <> expectedBits then
                    failwith
                        $"%s{name} %08x{BitConverter.SingleToInt32Bits a} %08x{BitConverter.SingleToInt32Bits b}: got %08x{actualBits}, expected %08x{expectedBits}"

                // The rule never turns a NaN result into a number or a number into a NaN.
                Single.IsNaN actual |> shouldEqual (Single.IsNaN hostResult)

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen (
                    Gen.zip
                        (Gen.frequency [ 1, genAnySingle ; 1, genNaNMaker32 ])
                        (Gen.frequency [ 1, genAnySingle ; 1, genNaNMaker32 ])
                ))
                property
        )

    [<Test>]
    let ``a float32 NaN generated from non-NaN operands is the positive quiet NaN`` () : unit =
        let inf = Single.PositiveInfinity

        for a, b, result in
            [
                0.0f, 0.0f, 0.0f / 0.0f
                inf, inf, inf - inf
                0.0f, inf, 0.0f * inf
                1.0f, 0.0f, 1.0f % 0.0f
                inf, 1.0f, inf % 1.0f
            ] do
            BitConverter.SingleToInt32Bits (DeterministicMath.binaryOpcodeNaN32 a b result)
            |> shouldEqual 0x7FC00000

    [<Test>]
    let ``the first float32 NaN operand wins, quieted`` () : unit =
        let first = BitConverter.Int32BitsToSingle (int 0xFF800AAAu)
        let second = BitConverter.Int32BitsToSingle 0x7FC00BBB

        BitConverter.SingleToInt32Bits (DeterministicMath.binaryOpcodeNaN32 first second (first + second))
        |> shouldEqual (int 0xFFC00AAAu)

        BitConverter.SingleToInt32Bits (DeterministicMath.binaryOpcodeNaN32 second first (second + first))
        |> shouldEqual 0x7FC00BBB

    /// A double NaN of either sign, signalling or quiet, its 52-bit payload drawn uniformly from the non-zero ones.
    let private genDoubleNaN : Gen<float> =
        gen {
            let! sign = Gen.elements [ 0UL ; 0x8000_0000_0000_0000UL ]
            let! hi = Gen.choose (0, 0xF_FFFF)
            let! lo = Gen.choose (Int32.MinValue, Int32.MaxValue)
            let payload = (uint64 hi <<< 32) ||| uint64 (uint32 lo)
            let payload = if payload = 0UL then 1UL else payload
            return BitConverter.UInt64BitsToDouble (sign ||| 0x7FF0_0000_0000_0000UL ||| payload)
        }

    [<Test>]
    let ``narrowDouble rounds a number to nearest and keeps a NaN's sign and top payload bits`` () : unit =
        // A number narrows as IEEE 754 rounds it, to nearest, ties to even; a NaN to the quiet float32 NaN with the
        // same sign whose payload is the top 22 bits of the double's.
        let property (x : float) : bool =
            let narrowed = BitConverter.SingleToUInt32Bits (DeterministicMath.narrowDouble x)

            if Double.IsNaN x then
                let bits = BitConverter.DoubleToUInt64Bits x
                let sign = uint32 (bits >>> 63) <<< 31
                let payload = uint32 (bits >>> 29) &&& 0x003F_FFFFu
                narrowed = (sign ||| 0x7FC0_0000u ||| payload)
            else
                narrowed = BitConverter.SingleToUInt32Bits (float32 x)

        // Half the draws are NaNs, of either sign and either kind, with payloads of every width.
        Check.One (
            propertyConfig,
            Prop.forAll (Arb.fromGen (Gen.frequency [ 1, genAnyDouble ; 1, genDoubleNaN ])) property
        )
