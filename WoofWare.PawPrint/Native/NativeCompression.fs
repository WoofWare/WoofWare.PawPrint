namespace WoofWare.PawPrint

/// `libSystem.IO.Compression.Native`, the shim `System.IO.Compression` calls: zlib's entry points
/// (`CompressionNative_*`, `pal_zlib.c`).
///
/// Unlike OpenSSL's, the library under this shim is a fact about the runtime rather than about the
/// machine: Microsoft's builds of it link the zlib-ng in the runtime's own source tree, which is
/// 2.2.5 in both supported runtimes.
[<RequireQualifiedAccess>]
module NativeCompression =
    [<Literal>]
    let private Library = "libSystem.IO.Compression.Native"

    let private crc32 (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `uint32_t CompressionNative_Crc32(uint32_t crc, uint8_t* buffer, int32_t len)`: zlib's
        // `crc32(crc, buffer, len)`. The shim's assertion that `buffer` is not null is compiled out
        // of a release build.
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32) ->
            let operation = "CompressionNative_Crc32"
            let crc = NativeCall.uint32Argument operation instruction.Arguments.[0]

            let buffer =
                NativeSystemNative.bufferPointerArgument operation "buffer" instruction.Arguments.[1]

            let len = NativeCall.int32Argument operation instruction.Arguments.[2]

            let answer =
                match buffer with
                // zlib answers a null buffer before it looks at anything else, and answers it with
                // the checksum of no data rather than with `crc`. CoreLib does pass one: an empty
                // span pins to null.
                | BufferPointer.RawAddress 0UL -> 0u
                | _ ->

                if len < 0 then
                    failwith
                        $"%s{operation}: len is %d{len}. The shim converts it to an unsigned length, so a real run would read %d{uint32<int> len} bytes from `buffer`, which runs out of any buffer the guest has. CoreLib passes a span's length, so this is a hand-rolled P/Invoke."
                elif len = 0 then
                    crc
                else
                    let storage = NativeSystemNative.requireUnscreenedStorage operation "buffer" buffer
                    let bytes = NativeSystemNative.readBytesThrough ctx operation storage len state
                    Crc32.update bytes crc

            state
            |> IlMachineState.pushToEvalStack (NativeCall.cliUInt32 answer) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "uint (uint, byte*, int)"

    /// The `libSystem.IO.Compression.Native` entry points this module implements, keyed by the
    /// native each implements.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        [ NativeIdentity.PInvoke (Library, "CompressionNative_Crc32"), crc32 ]
