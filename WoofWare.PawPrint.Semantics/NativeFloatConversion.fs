namespace WoofWare.PawPrint

/// An integer type that `double.ConvertToIntegerNative<T>` and `float.ConvertToIntegerNative<T>`
/// convert to by the JIT's own conversion: a primitive implementing `IBinaryInteger<T>`. CoreLib's
/// IL converts to any other `T` with `CreateSaturating`.
[<RequireQualifiedAccess>]
type PrimitiveInteger =
    | SByte
    | Byte
    | Int16
    | UInt16
    | Char
    | Int32
    | UInt32
    | Int64
    | UInt64
    | IntPtr
    | UIntPtr

[<RequireQualifiedAccess>]
module PrimitiveInteger =

    let all : PrimitiveInteger list =
        [
            PrimitiveInteger.SByte
            PrimitiveInteger.Byte
            PrimitiveInteger.Int16
            PrimitiveInteger.UInt16
            PrimitiveInteger.Char
            PrimitiveInteger.Int32
            PrimitiveInteger.UInt32
            PrimitiveInteger.Int64
            PrimitiveInteger.UInt64
            PrimitiveInteger.IntPtr
            PrimitiveInteger.UIntPtr
        ]

    /// `primitive` as an integer type, or `None` if it is not one.
    let ofPrimitiveType (primitive : PrimitiveType) : PrimitiveInteger option =
        match primitive with
        | PrimitiveType.SByte -> Some PrimitiveInteger.SByte
        | PrimitiveType.Byte -> Some PrimitiveInteger.Byte
        | PrimitiveType.Int16 -> Some PrimitiveInteger.Int16
        | PrimitiveType.UInt16 -> Some PrimitiveInteger.UInt16
        | PrimitiveType.Char -> Some PrimitiveInteger.Char
        | PrimitiveType.Int32 -> Some PrimitiveInteger.Int32
        | PrimitiveType.UInt32 -> Some PrimitiveInteger.UInt32
        | PrimitiveType.Int64 -> Some PrimitiveInteger.Int64
        | PrimitiveType.UInt64 -> Some PrimitiveInteger.UInt64
        | PrimitiveType.IntPtr -> Some PrimitiveInteger.IntPtr
        | PrimitiveType.UIntPtr -> Some PrimitiveInteger.UIntPtr
        | PrimitiveType.Boolean
        | PrimitiveType.Single
        | PrimitiveType.Double
        | PrimitiveType.String
        | PrimitiveType.TypedReference
        | PrimitiveType.Object -> None

/// An integer type of 32 or 64 bits, which a conversion produces directly.
[<RequireQualifiedAccess>]
type WideInteger =
    | Int32
    | UInt32
    | Int64
    | UInt64

/// An integer type narrower than 32 bits, which the JIT reaches through `int`.
[<RequireQualifiedAccess>]
type SmallInteger =
    | SByte
    | Byte
    | Int16
    | UInt16

/// What a float-to-integer conversion gives for NaN, or for a source whose truncation toward zero
/// its result type cannot hold. Any other source converts to that truncation.
[<RequireQualifiedAccess>]
type OutOfRangeConversion =
    /// x64's truncating conversion instructions (`cvttsd2si`, AVX-512's `vcvttsd2usi`, and their
    /// `float` forms), which give the "integer indefinite" value: the minimum of a signed result,
    /// and the maximum of an unsigned one.
    | IntegerIndefinite
    /// The ordinary cast: NaN converts to 0, and anything else is clamped into the result's range.
    | Saturates

/// What CoreCLR's JIT makes of `double.ConvertToIntegerNative<T>` and
/// `float.ConvertToIntegerNative<T>` (`impPrimitiveNamedIntrinsic`, importercalls.cpp), whose
/// result ECMA-335 and the API leave to the architecture for NaN or an out-of-range source. A
/// `float` source converts as its widening to `double`, which is exact.
[<RequireQualifiedAccess>]
type NativeFloatConversion =
    /// Truncates toward zero to `result`.
    | Direct of OutOfRangeConversion * result : WideInteger
    /// Truncates toward zero to `int`, then keeps as many of its low bits as `result` holds, as an
    /// unchecked narrowing does. So NaN converts to `0` under either rule, and `300.7` to a `byte`
    /// converts to `44`.
    | ThroughInt32 of OutOfRangeConversion * result : SmallInteger

[<RequireQualifiedAccess>]
module NativeFloatConversion =

    /// Whether `runtime`'s JIT, compiling for x64 on a CPU `profile` describes, may emit AVX-512
    /// instructions (`compOpportunisticallyDependsOn(InstructionSet_AVX512)`): true when `profile`
    /// supports a class whose instruction set the JIT names `AVX512`.
    let private mayUseAvx512 (runtime : EmulatedRuntime) (profile : HardwareIntrinsicsProfile) : bool =
        profile.IsSupported
        |> Set.exists (fun c ->
            HardwareInstruction.instructionSet runtime JitTarget.X64 c = Some (JitInstructionSet.Fixed "AVX512")
        )

    /// The conversion `runtime`'s JIT compiles `ConvertToIntegerNative<result>` to, for `target`, on a
    /// CPU `profile` describes. Both targets are 64-bit, so `nint` and `nuint` convert as `long` and
    /// `ulong`.
    let ofJit
        (runtime : EmulatedRuntime)
        (target : JitTarget)
        (profile : HardwareIntrinsicsProfile)
        (result : PrimitiveInteger)
        : NativeFloatConversion
        =
        // On x64 the JIT emits the conversion instruction for a signed `int` or `long` result, and for
        // every small one, which it converts to `int` first; for an unsigned `uint` or `ulong` it needs
        // AVX-512. Where it emits no instruction, it emits the ordinary cast, as it does on Arm64.
        let signed, unsigned =
            match target with
            | JitTarget.X64 ->
                let unsigned =
                    if mayUseAvx512 runtime profile then
                        OutOfRangeConversion.IntegerIndefinite
                    else
                        OutOfRangeConversion.Saturates

                OutOfRangeConversion.IntegerIndefinite, unsigned
            | JitTarget.Arm64 -> OutOfRangeConversion.Saturates, OutOfRangeConversion.Saturates

        match result with
        | PrimitiveInteger.SByte -> NativeFloatConversion.ThroughInt32 (signed, SmallInteger.SByte)
        | PrimitiveInteger.Byte -> NativeFloatConversion.ThroughInt32 (signed, SmallInteger.Byte)
        | PrimitiveInteger.Int16 -> NativeFloatConversion.ThroughInt32 (signed, SmallInteger.Int16)
        | PrimitiveInteger.UInt16
        | PrimitiveInteger.Char -> NativeFloatConversion.ThroughInt32 (signed, SmallInteger.UInt16)
        | PrimitiveInteger.Int32 -> NativeFloatConversion.Direct (signed, WideInteger.Int32)
        | PrimitiveInteger.UInt32 -> NativeFloatConversion.Direct (unsigned, WideInteger.UInt32)
        | PrimitiveInteger.Int64
        | PrimitiveInteger.IntPtr -> NativeFloatConversion.Direct (signed, WideInteger.Int64)
        | PrimitiveInteger.UInt64
        | PrimitiveInteger.UIntPtr -> NativeFloatConversion.Direct (unsigned, WideInteger.UInt64)
