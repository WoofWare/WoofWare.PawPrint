namespace WoofWare.PawPrint

/// What CoreCLR's JIT makes of `double.ConvertToIntegerNative<T>` and
/// `float.ConvertToIntegerNative<T>` (`impPrimitiveNamedIntrinsic`, importercalls.cpp), whose
/// result ECMA-335 and the API leave to the architecture for a NaN or out-of-range source. A source
/// whose truncation toward zero the target holds converts to that truncation under either rule.
[<RequireQualifiedAccess>]
type NativeFloatConversion =
    /// x64's truncating conversion instruction (`cvttsd2si` and its kin), which gives the "integer
    /// indefinite" value, the target's minimum, for NaN and for any source whose truncation the
    /// target cannot hold. The JIT emits it for a signed target whatever the instruction sets.
    | IntegerIndefinite
    /// The ordinary saturating cast: NaN converts to 0, and anything else is clamped into the
    /// target's range.
    | Saturates

[<RequireQualifiedAccess>]
module NativeFloatConversion =

    /// The rule for a conversion to `int` that `target`'s JIT follows.
    let ofJitTargetForInt32 (target : JitTarget) : NativeFloatConversion =
        match target with
        | JitTarget.X64 -> NativeFloatConversion.IntegerIndefinite
        | JitTarget.Arm64 -> NativeFloatConversion.Saturates
