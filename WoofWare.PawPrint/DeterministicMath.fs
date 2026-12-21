namespace WoofWare.PawPrint

open System

/// How CoreCLR treats a NaN where a float changes width (`conv.r4`, `conv.r8`) and where a binary arithmetic opcode
/// delivers one, made independent of the host CPU: each is built from bits, so that a NaN's sign and payload do not
/// depend on how the host converts or computes it.
[<RequireQualifiedAccess>]
module DeterministicMath =

    /// `x` narrowed to float32 as CoreCLR narrows a double (`conv.r4`, or a store to a float32 location)
    /// on every target it supports: a number rounded to nearest, ties to even, and a NaN to the quiet
    /// float32 NaN with its sign and the top 22 bits of its payload. Built from bits rather than by
    /// conversion, so that a NaN's answer does not depend on how the host CPU narrows one.
    let internal narrowDouble (x : float) : float32 =
        if Double.IsNaN x then
            let bits = BitConverter.DoubleToUInt64Bits x
            let sign = uint32 (bits >>> 32) &&& 0x8000_0000u
            let payload = uint32 (bits >>> 29) &&& 0x003F_FFFFu
            BitConverter.UInt32BitsToSingle (sign ||| 0x7FC0_0000u ||| payload)
        else
            // IEEE 754 makes narrowing a number round to nearest, ties to even, on every host.
            float32 x

    /// `x` widened to double as CoreCLR widens a float32 (`conv.r8`, and the cast its JIT inserts where a
    /// float32 meets a double) on every target it supports: the same value when it is a number, and when
    /// it is a NaN the quiet double NaN with its sign and with its payload in the top bits of the
    /// double's. Built from bits rather than by conversion, so that a NaN's answer does not depend on how
    /// the host CPU widens one.
    let internal widenSingle (x : float32) : float =
        if Single.IsNaN x then
            let bits = uint64 (BitConverter.SingleToUInt32Bits x)
            let sign = (bits &&& 0x8000_0000UL) <<< 32
            let payload = (bits &&& 0x003F_FFFFUL) <<< 29
            BitConverter.UInt64BitsToDouble (sign ||| 0x7FF8_0000_0000_0000UL ||| payload)
        else
            // Every float32 number is a double, and IEEE 754 makes widening it exact.
            float x

    /// The NaN an operation generates from operands that are not NaN. IEEE 754 leaves the
    /// payload of a generated NaN to the implementation and real platforms differ — x86
    /// hardware produces the negative quiet NaN (which is what `Double.NaN` is), Arm the
    /// positive one — so a host-independent runtime has to pick. This is IEEE 754's own
    /// recommendation, and the one Arm produces.
    let private quietNaN : float = BitConverter.UInt64BitsToDouble 0x7FF8000000000000UL

    /// The NaN `x` with its quiet bit set, and its sign and payload otherwise kept. IEEE 754
    /// requires an operation given a *signaling* NaN to raise the invalid-operation exception
    /// and deliver a quiet one, and every platform delivers this one, so matching it costs
    /// nothing in determinism. Setting the quiet bit cannot turn a NaN into an infinity: the
    /// remaining payload bits are what made it a NaN, and they are untouched.
    let private quieted (x : float) : float =
        BitConverter.UInt64BitsToDouble (BitConverter.DoubleToUInt64Bits x ||| 0x0008000000000000UL)

    /// The NaN a binary float opcode (`add`, `sub`, `mul`, `div`, `rem`) delivers, made
    /// independent of the host CPU that computed `result`.
    ///
    /// A NaN operand is propagated with its sign and payload, quieted; every platform does
    /// that for a lone NaN operand. When both operands are NaN the first is chosen, which is
    /// what x64 hardware does for the operand order the IL states, and arm64 unless only the
    /// second is signalling; the JIT's freedom to commute the operands is what makes the real
    /// runtime's answer unspecified there. A NaN made from non-NaN operands (`0 / 0`,
    /// `inf - inf`, `0 * inf`, `x % 0`, `inf % x`) is `quietNaN`: x64 would deliver the
    /// negative one and arm64 the positive, so a recorded run would otherwise replay
    /// differently across hosts. A result that is not NaN is returned as it is.
    let binaryOpcodeNaN (a : float) (b : float) (result : float) : float =
        if not (Double.IsNaN result) then result
        elif Double.IsNaN a then quieted a
        elif Double.IsNaN b then quieted b
        else quietNaN

    /// `binaryOpcodeNaN` for an opcode whose operands are both float32, which the JIT computes
    /// in single precision: the same rule, with float32's quiet bit and positive quiet NaN.
    let binaryOpcodeNaN32 (a : float32) (b : float32) (result : float32) : float32 =
        let quieted32 (x : float32) : float32 =
            BitConverter.UInt32BitsToSingle (BitConverter.SingleToUInt32Bits x ||| 0x00400000u)

        if not (Single.IsNaN result) then result
        elif Single.IsNaN a then quieted32 a
        elif Single.IsNaN b then quieted32 b
        else BitConverter.UInt32BitsToSingle 0x7FC00000u
