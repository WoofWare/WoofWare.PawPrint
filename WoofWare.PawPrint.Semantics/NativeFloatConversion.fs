namespace WoofWare.PawPrint

/// What CoreCLR's JIT makes of `double.ConvertToIntegerNative<int>` and
/// `float.ConvertToIntegerNative<int>` (`impPrimitiveNamedIntrinsic`, importercalls.cpp), whose
/// result ECMA-335 and the API leave to the architecture for a NaN or out-of-range source. A source
/// whose truncation toward zero `int` holds converts to that truncation under either rule.
///
/// Each case describes the `int` result only: the JIT converts to a narrower `T` through `int` and
/// then narrows that, so no case says what a narrower `T` gets for NaN or an out-of-range source.
[<RequireQualifiedAccess>]
type NativeFloatConversion =
    /// x64's truncating conversion instruction (`cvttsd2si` and its kin), which gives the "integer
    /// indefinite" value, `int.MinValue`, for NaN and for any source whose truncation `int` cannot
    /// hold. The JIT emits it for an `int` result whatever the instruction sets.
    | IntegerIndefinite
    /// The ordinary saturating cast: NaN converts to 0, and anything else is clamped into `int`'s
    /// range.
    | Saturates

[<RequireQualifiedAccess>]
module NativeFloatConversion =

    /// The rule for a conversion to `int` that `target`'s JIT follows.
    let ofJitTargetForInt32 (target : JitTarget) : NativeFloatConversion =
        match target with
        | JitTarget.X64 -> NativeFloatConversion.IntegerIndefinite
        | JitTarget.Arm64 -> NativeFloatConversion.Saturates
