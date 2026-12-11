namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Numerics
open System.Runtime.InteropServices
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFloatToInteger =

    let private propertyConfig : Config = Config.QuickThrowOnFailure.WithMaxTest 20000

    /// Every double the conversions treat specially, and its neighbours: each target's
    /// bounds (and the bounds of the targets whose result a small conversion wraps),
    /// half-integers either side of them, zeroes, infinities and NaNs of both signs.
    let private boundaryDoubles : float list =
        let powers =
            [ 0 ; 7 ; 8 ; 15 ; 16 ; 31 ; 32 ; 52 ; 53 ; 63 ; 64 ]
            |> List.map (fun k -> Math.Pow (2.0, float k))

        let around (b : float) : float list =
            [
                b
                b - 1.0
                b + 1.0
                b - 0.5
                b + 0.5
                Math.BitDecrement b
                Math.BitIncrement b
            ]

        let magnitudes = powers |> List.collect around

        [
            yield! magnitudes
            yield! magnitudes |> List.map (fun x -> -x)
            0.0
            -0.0
            0.5
            -0.5
            Double.Epsilon
            -Double.Epsilon
            Double.MaxValue
            Double.MinValue
            Double.PositiveInfinity
            Double.NegativeInfinity
            BitConverter.UInt64BitsToDouble 0x7FF8000000000000UL
            BitConverter.UInt64BitsToDouble 0xFFF8000000000000UL
            BitConverter.UInt64BitsToDouble 0x7FF0000000000001UL
            BitConverter.UInt64BitsToDouble 0xFFF0000000000001UL
        ]

    /// Doubles whose magnitude is spread evenly over the exponents at which the integer
    /// targets' ranges end, so that out-of-range, in-range and straddling values all occur
    /// often. A uniform bit pattern would almost always be far out of every range.
    let private genNearRange : Gen<float> =
        gen {
            let! exponent = Gen.choose (-2, 66)
            let! fraction = Gen.choose64 (0L, 0xF_FFFF_FFFF_FFFFL)
            let! negative = Gen.elements [ false ; true ]

            let magnitude =
                BitConverter.UInt64BitsToDouble ((uint64 (exponent + 1023) <<< 52) ||| uint64 fraction)

            return if negative then -magnitude else magnitude
        }

    let private genDouble : Gen<float> =
        Gen.frequency
            [
                3, genNearRange
                1, Gen.elements boundaryDoubles
                1,
                Gen.choose64 (Int64.MinValue, Int64.MaxValue)
                |> Gen.map BitConverter.Int64BitsToDouble
            ]

    let private genSingle : Gen<float32> =
        Gen.frequency
            [
                3, genNearRange |> Gen.map float32
                1, Gen.elements boundaryDoubles |> Gen.map float32
                1,
                Gen.choose (Int32.MinValue, Int32.MaxValue)
                |> Gen.map BitConverter.Int32BitsToSingle
            ]

    /// CoreCLR's rule for an unchecked conversion to a target of at least 32 bits, stated
    /// directly rather than executed: NaN is 0, and anything else is truncated toward zero
    /// and then clamped into the target's range.
    let private saturate (lower : BigInteger) (upper : BigInteger) (x : float) : BigInteger =
        if Double.IsNaN x then
            BigInteger.Zero
        elif Double.IsPositiveInfinity x then
            upper
        elif Double.IsNegativeInfinity x then
            lower
        else
            BigInteger.Min (upper, BigInteger.Max (lower, BigInteger (Math.Truncate x)))

    let private reference64 (x : float) : int64 =
        saturate (BigInteger Int64.MinValue) (BigInteger Int64.MaxValue) x |> int64

    let private referenceU64 (x : float) : uint64 =
        saturate BigInteger.Zero (BigInteger UInt64.MaxValue) x |> uint64

    let private reference32 (x : float) : int32 =
        saturate (BigInteger Int32.MinValue) (BigInteger Int32.MaxValue) x |> int32

    let private referenceU32 (x : float) : uint32 =
        saturate BigInteger.Zero (BigInteger UInt32.MaxValue) x |> uint32

    /// The low bits of the int32 conversion, as `NarrowFloatConversion.LowBitsOfSaturatedInt32`
    /// states for a target narrower than 32 bits.
    let private lowBits (bits : int) (x : float) : BigInteger =
        let modulus = BigInteger.One <<< bits
        let r = BigInteger.Remainder (BigInteger (reference32 x), modulus)
        if r.Sign < 0 then r + modulus else r

    let private signed (bits : int) (unsigned : BigInteger) : BigInteger =
        if unsigned >= (BigInteger.One <<< (bits - 1)) then
            unsigned - (BigInteger.One <<< bits)
        else
            unsigned

    /// A conversion to a target of `bits` bits narrower than 32, stated directly for each rule.
    let private referenceNarrow (rule : NarrowFloatConversion) (bits : int) (isSigned : bool) (x : float) : BigInteger =
        match rule with
        | NarrowFloatConversion.LowBitsOfSaturatedInt32 ->
            if isSigned then
                lowBits bits x |> signed bits
            else
                lowBits bits x
        | NarrowFloatConversion.Saturates ->
            if isSigned then
                saturate (-(BigInteger.One <<< (bits - 1))) ((BigInteger.One <<< (bits - 1)) - BigInteger.One) x
            else
                saturate BigInteger.Zero ((BigInteger.One <<< bits) - BigInteger.One) x

    /// `ConvertToInteger<result>` of `x` as the JIT expands a direct call on a runtime whose narrow
    /// conversions follow `narrow`: its unchecked conversion to `result`, where the native integers
    /// are 64 bits wide.
    let referenceConvertToInteger
        (narrow : NarrowFloatConversion)
        (result : PrimitiveInteger)
        (x : float)
        : BigInteger
        =
        match result with
        | PrimitiveInteger.SByte -> referenceNarrow narrow 8 true x
        | PrimitiveInteger.Byte -> referenceNarrow narrow 8 false x
        | PrimitiveInteger.Int16 -> referenceNarrow narrow 16 true x
        | PrimitiveInteger.UInt16
        | PrimitiveInteger.Char -> referenceNarrow narrow 16 false x
        | PrimitiveInteger.Int32 -> BigInteger (reference32 x)
        | PrimitiveInteger.UInt32 -> BigInteger (referenceU32 x)
        | PrimitiveInteger.Int64
        | PrimitiveInteger.IntPtr -> BigInteger (reference64 x)
        | PrimitiveInteger.UInt64
        | PrimitiveInteger.UIntPtr -> BigInteger (referenceU64 x)

    /// Both rules, for a fixture that checks each.
    let rules : TestCaseData list =
        [
            NarrowFloatConversion.LowBitsOfSaturatedInt32
            NarrowFloatConversion.Saturates
        ]
        |> List.map (fun rule -> TestCaseData(rule).SetArgDisplayNames (string<NarrowFloatConversion> rule))

    /// The rule of the test host's own runtime, whose `conv.*` the host columns below execute.
    let private hostRule : NarrowFloatConversion =
        match EmulatedRuntime.ofCoreLibMajor (typeof<obj>.Assembly.GetName().Version.Major) with
        | Some runtime -> NarrowFloatConversion.ofRuntime runtime
        | None -> failwith $"The test host's CoreLib %s{typeof<obj>.Assembly.FullName} is no supported runtime's"

    /// Every conversion the interpreter offers, as (name, implementation, reference, host), with
    /// the narrow targets converting by `rule`. The host column is the test host's own `conv.*`,
    /// which on .NET 9 and later is CoreCLR's saturating rule on every platform for a target of
    /// 32 bits or more, and `hostRule` for a narrower one, and so a third, independent opinion
    /// where `rule` is `hostRule`.
    let private conversions
        (rule : NarrowFloatConversion)
        : (string * (float -> Int128) * (float -> Int128) * (float -> Int128)) list
        =
        [
            "int64",
            (fun x -> Int128.op_Implicit (FloatToInteger.toInt64 x)),
            (fun x -> Int128.op_Implicit (reference64 x)),
            (fun x -> Int128.op_Implicit (int64 x))
            "uint64",
            (fun x -> Int128.op_Implicit (FloatToInteger.toUInt64 x)),
            (fun x -> Int128.op_Implicit (referenceU64 x)),
            (fun x -> Int128.op_Implicit (uint64 x))
            "int32",
            (fun x -> Int128.op_Implicit (FloatToInteger.toInt32 x)),
            (fun x -> Int128.op_Implicit (reference32 x)),
            (fun x -> Int128.op_Implicit (int32 x))
            "uint32",
            (fun x -> Int128.op_Implicit (FloatToInteger.toUInt32 x)),
            (fun x -> Int128.op_Implicit (referenceU32 x)),
            (fun x -> Int128.op_Implicit (uint32 x))
            "int16",
            (fun x -> Int128.op_Implicit (FloatToInteger.toInt16 rule x)),
            (fun x -> Int128.op_Implicit (int16 (referenceNarrow rule 16 true x))),
            (fun x -> Int128.op_Implicit (int16 x))
            "uint16",
            (fun x -> Int128.op_Implicit (FloatToInteger.toUInt16 rule x)),
            (fun x -> Int128.op_Implicit (uint16 (referenceNarrow rule 16 false x))),
            (fun x -> Int128.op_Implicit (uint16 x))
            "int8",
            (fun x -> Int128.op_Implicit (FloatToInteger.toInt8 rule x)),
            (fun x -> Int128.op_Implicit (int8 (referenceNarrow rule 8 true x))),
            (fun x -> Int128.op_Implicit (int8 x))
            "uint8",
            (fun x -> Int128.op_Implicit (FloatToInteger.toUInt8 rule x)),
            (fun x -> Int128.op_Implicit (uint8 (referenceNarrow rule 8 false x))),
            (fun x -> Int128.op_Implicit (uint8 x))
        ]

    let private describe (x : float) : string =
        $"%.17g{x} (0x%016x{BitConverter.DoubleToUInt64Bits x})"

    [<TestCaseSource(nameof rules)>]
    let ``every conversion matches the stated rule`` (rule : NarrowFloatConversion) : unit =
        let property (x : float) : bool =
            for name, implementation, reference, _ in conversions rule do
                let actual = implementation x
                let expected = reference x

                if actual <> expected then
                    failwith $"%s{name} of %s{describe x}: got %O{actual}, expected %O{expected}"

            true

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genDouble) property)

    [<TestCaseSource(nameof rules)>]
    let ``every boundary value matches the stated rule`` (rule : NarrowFloatConversion) : unit =
        for x in boundaryDoubles do
            for name, implementation, reference, _ in conversions rule do
                let actual = implementation x
                let expected = reference x

                if actual <> expected then
                    failwith $"%s{name} of %s{describe x}: got %O{actual}, expected %O{expected}"

    /// This checks the statement of the host runtime's rule, not the implementation: if it fails,
    /// the reference above has misdescribed CoreCLR. It holds only on a host whose own conversions
    /// to 32 bits or more saturate, which every .NET 9+ host does and which the test project's
    /// target framework guarantees.
    [<Test>]
    let ``the stated rule is the test host's own conversion`` () : unit =
        let property (x : float) : bool =
            for name, _, reference, host in conversions hostRule do
                let actual = host x
                let expected = reference x

                if actual <> expected then
                    failwith $"host %s{name} of %s{describe x}: got %O{actual}, reference says %O{expected}"

            true

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genDouble) property)

    /// The interpreter converts a float32 by widening it to double first, which is exact.
    /// CoreCLR converts a float32 directly; this checks the two agree.
    [<Test>]
    let ``converting a float32 via its widening matches the host's direct float32 conversion`` () : unit =
        let property (x : float32) : bool =
            let wide = float x

            let pairs : (string * Int128 * Int128) list =
                [
                    "int64", Int128.op_Implicit (FloatToInteger.toInt64 wide), Int128.op_Implicit (int64 x)
                    "uint64", Int128.op_Implicit (FloatToInteger.toUInt64 wide), Int128.op_Implicit (uint64 x)
                    "int32", Int128.op_Implicit (FloatToInteger.toInt32 wide), Int128.op_Implicit (int32 x)
                    "uint32", Int128.op_Implicit (FloatToInteger.toUInt32 wide), Int128.op_Implicit (uint32 x)
                    "int16", Int128.op_Implicit (FloatToInteger.toInt16 hostRule wide), Int128.op_Implicit (int16 x)
                    "uint16", Int128.op_Implicit (FloatToInteger.toUInt16 hostRule wide), Int128.op_Implicit (uint16 x)
                    "int8", Int128.op_Implicit (FloatToInteger.toInt8 hostRule wide), Int128.op_Implicit (int8 x)
                    "uint8", Int128.op_Implicit (FloatToInteger.toUInt8 hostRule wide), Int128.op_Implicit (uint8 x)
                ]

            for name, actual, expected in pairs do
                if actual <> expected then
                    failwith
                        $"%s{name} of float32 %.9g{x} (0x%08x{BitConverter.SingleToUInt32Bits x}): got %O{actual}, host says %O{expected}"

            true

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSingle) property)

    let private wideBounds (result : WideInteger) : BigInteger * BigInteger =
        match result with
        | WideInteger.Int32 -> BigInteger Int32.MinValue, BigInteger Int32.MaxValue
        | WideInteger.UInt32 -> BigInteger.Zero, BigInteger UInt32.MaxValue
        | WideInteger.Int64 -> BigInteger Int64.MinValue, BigInteger Int64.MaxValue
        | WideInteger.UInt64 -> BigInteger.Zero, BigInteger UInt64.MaxValue

    /// The value `x` converts to as `result`, stated directly: the truncation toward zero where
    /// `result` holds it; otherwise, under `IntegerIndefinite`, the minimum of a signed `result`
    /// and the maximum of an unsigned one, and under `Saturates` the ordinary saturating cast.
    let private referenceWide (outOfRange : OutOfRangeConversion) (result : WideInteger) (x : float) : BigInteger =
        let lower, upper = wideBounds result

        match outOfRange with
        | OutOfRangeConversion.Saturates -> saturate lower upper x
        | OutOfRangeConversion.IntegerIndefinite ->
            let indefinite = if lower.IsZero then upper else lower

            if Double.IsNaN x || Double.IsInfinity x then
                indefinite
            else
                let truncated = BigInteger (Math.Truncate x)

                if truncated < lower || truncated > upper then
                    indefinite
                else
                    truncated

    /// The value `n` has as `bits` bits of two's complement, read as signed or not.
    let private twosComplementLowBits (bits : int) (signed : bool) (n : BigInteger) : BigInteger =
        let modulus = BigInteger.Pow (BigInteger 2, bits)
        let unsigned = ((n % modulus) + modulus) % modulus

        if signed && unsigned >= modulus / BigInteger 2 then
            unsigned - modulus
        else
            unsigned

    /// The value `ConvertToIntegerNative` gives for `x` by `rule`, stated directly.
    let referenceNative (rule : NativeFloatConversion) (x : float) : BigInteger =
        match rule with
        | NativeFloatConversion.Direct (outOfRange, result) -> referenceWide outOfRange result x
        | NativeFloatConversion.ThroughInt32 (outOfRange, result) ->
            let asInt32 = referenceWide outOfRange WideInteger.Int32 x

            match result with
            | SmallInteger.SByte -> twosComplementLowBits 8 true asInt32
            | SmallInteger.Byte -> twosComplementLowBits 8 false asInt32
            | SmallInteger.Int16 -> twosComplementLowBits 16 true asInt32
            | SmallInteger.UInt16 -> twosComplementLowBits 16 false asInt32

    /// The value `FloatToInteger.toIntegerNative` reports by its 64 bits.
    let private valueOfNative (rule : NativeFloatConversion) (bits : int64) : BigInteger =
        match rule with
        | NativeFloatConversion.Direct (_, WideInteger.UInt64) -> BigInteger (uint64 bits)
        | _ -> BigInteger bits

    let private everyNativeRule : NativeFloatConversion list =
        [
            for outOfRange in [ OutOfRangeConversion.IntegerIndefinite ; OutOfRangeConversion.Saturates ] do
                for result in
                    [
                        WideInteger.Int32
                        WideInteger.UInt32
                        WideInteger.Int64
                        WideInteger.UInt64
                    ] do
                    NativeFloatConversion.Direct (outOfRange, result)

                for result in
                    [
                        SmallInteger.SByte
                        SmallInteger.Byte
                        SmallInteger.Int16
                        SmallInteger.UInt16
                    ] do
                    NativeFloatConversion.ThroughInt32 (outOfRange, result)
        ]

    let nativeRules : TestCaseData list =
        everyNativeRule
        |> List.map (fun rule -> TestCaseData(rule).SetArgDisplayNames $"%A{rule}")

    [<TestCaseSource(nameof nativeRules)>]
    let ``the native conversion matches the stated rule`` (rule : NativeFloatConversion) : unit =
        let check (x : float) : unit =
            let actual = FloatToInteger.toIntegerNative rule x |> valueOfNative rule
            let expected = referenceNative rule x

            if actual <> expected then
                failwith $"%A{rule} native conversion of %s{describe x}: got %O{actual}, expected %O{expected}"

        for x in boundaryDoubles do
            check x

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen genDouble)
                (fun x ->
                    check x
                    true
                )
        )

    /// The architecture the test host's JIT compiles for.
    let private hostJitTarget : JitTarget =
        match RuntimeInformation.ProcessArchitecture with
        | Architecture.X64 -> JitTarget.X64
        | Architecture.Arm64 -> JitTarget.Arm64
        | other -> failwith $"the test host's architecture %O{other} is no JitTarget"

    /// The test host's CPU, as far as `NativeFloatConversion.ofJit` asks about it.
    let hostProfile : HardwareIntrinsicsProfile =
        {
            IsSupported =
                if System.Runtime.Intrinsics.X86.Avx512F.IsSupported then
                    Set.singleton
                        {
                            Namespace = "System.Runtime.Intrinsics.X86"
                            Path = [ "Avx512F" ]
                        }
                else
                    Set.empty
            IsHardwareAccelerated = Set.empty
        }

    /// The test host's runtime.
    let private hostRuntime : EmulatedRuntime =
        match EmulatedRuntime.ofCoreLibMajor (typeof<obj>.Assembly.GetName().Version.Major) with
        | Some runtime -> runtime
        | None -> failwith $"the test host's CoreLib %O{typeof<obj>.Assembly.GetName ()} is no EmulatedRuntime's"

    /// The test host's own `double.ConvertToIntegerNative<result>` of `x`.
    let private hostDoubleNative (result : PrimitiveInteger) (x : float) : BigInteger =
        match result with
        | PrimitiveInteger.SByte -> BigInteger (int (Double.ConvertToIntegerNative<sbyte> x))
        | PrimitiveInteger.Byte -> BigInteger (int (Double.ConvertToIntegerNative<byte> x))
        | PrimitiveInteger.Int16 -> BigInteger (int (Double.ConvertToIntegerNative<int16> x))
        | PrimitiveInteger.UInt16 -> BigInteger (int (Double.ConvertToIntegerNative<uint16> x))
        | PrimitiveInteger.Char -> BigInteger (int (Double.ConvertToIntegerNative<char> x))
        | PrimitiveInteger.Int32 -> BigInteger (Double.ConvertToIntegerNative<int32> x)
        | PrimitiveInteger.UInt32 -> BigInteger (Double.ConvertToIntegerNative<uint32> x)
        | PrimitiveInteger.Int64 -> BigInteger (Double.ConvertToIntegerNative<int64> x)
        | PrimitiveInteger.UInt64 -> BigInteger (Double.ConvertToIntegerNative<uint64> x)
        | PrimitiveInteger.IntPtr -> BigInteger (int64 (Double.ConvertToIntegerNative<nativeint> x))
        | PrimitiveInteger.UIntPtr -> BigInteger (uint64 (Double.ConvertToIntegerNative<unativeint> x))

    /// The test host's own `float.ConvertToIntegerNative<result>` of `x`.
    let private hostSingleNative (result : PrimitiveInteger) (x : float32) : BigInteger =
        match result with
        | PrimitiveInteger.SByte -> BigInteger (int (Single.ConvertToIntegerNative<sbyte> x))
        | PrimitiveInteger.Byte -> BigInteger (int (Single.ConvertToIntegerNative<byte> x))
        | PrimitiveInteger.Int16 -> BigInteger (int (Single.ConvertToIntegerNative<int16> x))
        | PrimitiveInteger.UInt16 -> BigInteger (int (Single.ConvertToIntegerNative<uint16> x))
        | PrimitiveInteger.Char -> BigInteger (int (Single.ConvertToIntegerNative<char> x))
        | PrimitiveInteger.Int32 -> BigInteger (Single.ConvertToIntegerNative<int32> x)
        | PrimitiveInteger.UInt32 -> BigInteger (Single.ConvertToIntegerNative<uint32> x)
        | PrimitiveInteger.Int64 -> BigInteger (Single.ConvertToIntegerNative<int64> x)
        | PrimitiveInteger.UInt64 -> BigInteger (Single.ConvertToIntegerNative<uint64> x)
        | PrimitiveInteger.IntPtr -> BigInteger (int64 (Single.ConvertToIntegerNative<nativeint> x))
        | PrimitiveInteger.UIntPtr -> BigInteger (uint64 (Single.ConvertToIntegerNative<unativeint> x))

    let private primitiveIntegers : TestCaseData list =
        PrimitiveInteger.all
        |> List.map (fun result -> TestCaseData(result).SetArgDisplayNames $"%A{result}")

    /// This checks the statement of the host's rule, not the implementation: if it fails,
    /// `referenceNative` or `NativeFloatConversion.ofJit` has misdescribed CoreCLR. Each host checks
    /// its own architecture's rule, and its own CPU's: the x64 rule is held to real .NET on a
    /// linux-x64 runner (with or without AVX-512, as it has it), and the Arm64 rule on an Apple
    /// Silicon one.
    [<TestCaseSource(nameof primitiveIntegers)>]
    let ``the stated native rule is the test host's own double ConvertToIntegerNative``
        (result : PrimitiveInteger)
        : unit
        =
        let rule = NativeFloatConversion.ofJit hostRuntime hostJitTarget hostProfile result

        let check (x : float) : unit =
            let actual = hostDoubleNative result x
            let expected = referenceNative rule x

            if actual <> expected then
                failwith
                    $"host (%A{hostJitTarget}) double.ConvertToIntegerNative<%A{result}> of %s{describe x}: got %O{actual}, reference (%A{rule}) says %O{expected}"

        for x in boundaryDoubles do
            check x

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen genDouble)
                (fun x ->
                    check x
                    true
                )
        )

    /// As for `double`: the interpreter converts a float32 by its widening to double, which is exact,
    /// and this checks that the host's own float32 conversion agrees.
    [<TestCaseSource(nameof primitiveIntegers)>]
    let ``the stated native rule is the test host's own float ConvertToIntegerNative``
        (result : PrimitiveInteger)
        : unit
        =
        let rule = NativeFloatConversion.ofJit hostRuntime hostJitTarget hostProfile result

        let check (x : float32) : unit =
            let actual = hostSingleNative result x
            let expected = referenceNative rule (float x)

            if actual <> expected then
                failwith
                    $"host (%A{hostJitTarget}) float.ConvertToIntegerNative<%A{result}> of float32 %.9g{x} (0x%08x{BitConverter.SingleToUInt32Bits x}): got %O{actual}, reference (%A{rule}) says %O{expected}"

        for x in boundaryDoubles do
            check (float32 x)

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen genSingle)
                (fun x ->
                    check x
                    true
                )
        )

    /// `toIntegerSaturating`'s result as the integer it is: a `UInt64` result's bits are unsigned.
    let private valueOfSaturating (result : PrimitiveInteger) (bits : int64) : BigInteger =
        match result with
        | PrimitiveInteger.UInt64
        | PrimitiveInteger.UIntPtr -> BigInteger (uint64 bits)
        | _ -> BigInteger bits

    let private saturatingRules : TestCaseData list =
        [
            for rule in
                [
                    NarrowFloatConversion.LowBitsOfSaturatedInt32
                    NarrowFloatConversion.Saturates
                ] do
                for result in PrimitiveInteger.all do
                    TestCaseData(rule, result).SetArgDisplayNames ($"%A{rule}", $"%A{result}")
        ]

    [<TestCaseSource(nameof saturatingRules)>]
    let ``ConvertToInteger's expansion matches the stated rule``
        (rule : NarrowFloatConversion)
        (result : PrimitiveInteger)
        : unit
        =
        let check (x : float) : unit =
            let actual =
                valueOfSaturating result (FloatToInteger.toIntegerSaturating rule result x)

            let expected = referenceConvertToInteger rule result x

            if actual <> expected then
                failwith
                    $"ConvertToInteger<%A{result}> by %A{rule} of %s{describe x}: got %O{actual}, reference says %O{expected}"

        for x in boundaryDoubles do
            check x

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen genDouble)
                (fun x ->
                    check x
                    true
                )
        )

    /// The test host's own direct `double.ConvertToInteger<result>` of `x`, which its JIT expands.
    let private hostDoubleSaturating (result : PrimitiveInteger) (x : float) : BigInteger =
        match result with
        | PrimitiveInteger.SByte -> BigInteger (int (Double.ConvertToInteger<sbyte> x))
        | PrimitiveInteger.Byte -> BigInteger (int (Double.ConvertToInteger<byte> x))
        | PrimitiveInteger.Int16 -> BigInteger (int (Double.ConvertToInteger<int16> x))
        | PrimitiveInteger.UInt16 -> BigInteger (int (Double.ConvertToInteger<uint16> x))
        | PrimitiveInteger.Char -> BigInteger (int (Double.ConvertToInteger<char> x))
        | PrimitiveInteger.Int32 -> BigInteger (Double.ConvertToInteger<int32> x)
        | PrimitiveInteger.UInt32 -> BigInteger (Double.ConvertToInteger<uint32> x)
        | PrimitiveInteger.Int64 -> BigInteger (Double.ConvertToInteger<int64> x)
        | PrimitiveInteger.UInt64 -> BigInteger (Double.ConvertToInteger<uint64> x)
        | PrimitiveInteger.IntPtr -> BigInteger (int64 (Double.ConvertToInteger<nativeint> x))
        | PrimitiveInteger.UIntPtr -> BigInteger (uint64 (Double.ConvertToInteger<unativeint> x))

    /// The test host's own direct `float.ConvertToInteger<result>` of `x`, which its JIT expands.
    let private hostSingleSaturating (result : PrimitiveInteger) (x : float32) : BigInteger =
        match result with
        | PrimitiveInteger.SByte -> BigInteger (int (Single.ConvertToInteger<sbyte> x))
        | PrimitiveInteger.Byte -> BigInteger (int (Single.ConvertToInteger<byte> x))
        | PrimitiveInteger.Int16 -> BigInteger (int (Single.ConvertToInteger<int16> x))
        | PrimitiveInteger.UInt16 -> BigInteger (int (Single.ConvertToInteger<uint16> x))
        | PrimitiveInteger.Char -> BigInteger (int (Single.ConvertToInteger<char> x))
        | PrimitiveInteger.Int32 -> BigInteger (Single.ConvertToInteger<int32> x)
        | PrimitiveInteger.UInt32 -> BigInteger (Single.ConvertToInteger<uint32> x)
        | PrimitiveInteger.Int64 -> BigInteger (Single.ConvertToInteger<int64> x)
        | PrimitiveInteger.UInt64 -> BigInteger (Single.ConvertToInteger<uint64> x)
        | PrimitiveInteger.IntPtr -> BigInteger (int64 (Single.ConvertToInteger<nativeint> x))
        | PrimitiveInteger.UIntPtr -> BigInteger (uint64 (Single.ConvertToInteger<unativeint> x))

    /// This checks the statement of the host runtime's rule, not the implementation: if it fails,
    /// `referenceConvertToInteger` or `NarrowFloatConversion.ofRuntime` has misdescribed what the
    /// JIT puts in place of a direct call.
    [<TestCaseSource(nameof primitiveIntegers)>]
    let ``the stated rule is the test host's own direct double ConvertToInteger`` (result : PrimitiveInteger) : unit =
        let check (x : float) : unit =
            let actual = hostDoubleSaturating result x
            let expected = referenceConvertToInteger hostRule result x

            if actual <> expected then
                failwith
                    $"host double.ConvertToInteger<%A{result}> of %s{describe x}: got %O{actual}, reference (%A{hostRule}) says %O{expected}"

        for x in boundaryDoubles do
            check x

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen genDouble)
                (fun x ->
                    check x
                    true
                )
        )

    /// As for `double`, of a float32's exact widening.
    [<TestCaseSource(nameof primitiveIntegers)>]
    let ``the stated rule is the test host's own direct float ConvertToInteger`` (result : PrimitiveInteger) : unit =
        let check (x : float32) : unit =
            let actual = hostSingleSaturating result x
            let expected = referenceConvertToInteger hostRule result (float x)

            if actual <> expected then
                failwith
                    $"host float.ConvertToInteger<%A{result}> of float32 %.9g{x} (0x%08x{BitConverter.SingleToUInt32Bits x}): got %O{actual}, reference (%A{hostRule}) says %O{expected}"

        for x in boundaryDoubles do
            check (float32 x)

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen genSingle)
                (fun x ->
                    check x
                    true
                )
        )

    let everyRuntime : TestCaseData list = FrameworkUnderTest.everyRuntime

    /// The body of `Compiler::fgMorphExpandCast` in `runtime`'s pinned jit/morph.cpp.
    let private fgMorphExpandCast (runtime : EmulatedRuntime) : string =
        let path =
            Path.Combine (FrameworkUnderTest.requireRuntimeSourceOf runtime, "src", "coreclr", "jit", "morph.cpp")

        let text = File.ReadAllText path
        let signature = "\nGenTree* Compiler::fgMorphExpandCast(GenTreeCast* tree)\n{"

        match text.IndexOf (signature, StringComparison.Ordinal) with
        | -1 -> failwith $"%s{path} defines no fgMorphExpandCast of the expected signature"
        | start ->
            match text.IndexOf ("\n}\n", start, StringComparison.Ordinal) with
            | -1 -> failwith $"%s{path}'s fgMorphExpandCast has no closing brace in the first column"
            | finish -> text.Substring (start, finish - start)

    /// On x64 and Arm64, the targets PawPrint describes, `fgMorphExpandCast` saturates an
    /// unchecked conversion to a narrow integer by clamping its source to the target's bounds
    /// (`smallMin` and `smallMax`) before converting it to int32; without that clamp, the
    /// conversion to int32 is narrowed by truncation alone.
    [<TestCaseSource(nameof everyRuntime)>]
    let ``each runtime's rule is what its JIT's fgMorphExpandCast does`` (runtime : EmulatedRuntime) : unit =
        let body = fgMorphExpandCast runtime

        let clamps =
            body.Contains ("gtNewDconNode(smallMin, srcType)", StringComparison.Ordinal)

        // The narrowing to int32 that both rules end in, so that a reshaped function fails here
        // rather than reading as the rule without a clamp.
        if
            not (
                body.Contains (
                    "oper = gtNewCastNodeL(TYP_INT, oper, /* fromUnsigned */ false, TYP_INT);",
                    StringComparison.Ordinal
                )
            )
        then
            failwith $"%A{runtime}'s fgMorphExpandCast no longer converts a narrow target's source to int32 as expected"

        let expected =
            if clamps then
                NarrowFloatConversion.Saturates
            else
                NarrowFloatConversion.LowBitsOfSaturatedInt32

        NarrowFloatConversion.ofRuntime runtime |> shouldEqual expected
