namespace WoofWare.PawPrint

[<RequireQualifiedAccess>]
module NativeBuffer =
    let private checkedByteCount (operation : string) (count : int64) : int =
        if count < 0L then
            failwith $"%s{operation}: byte count %d{count} is negative"

        if count > int64 System.Int32.MaxValue then
            failwith $"%s{operation}: byte count %d{count} exceeds the interpreter Int32 byte-offset model"

        int count

    let private byteCountOfArgument (operation : string) (arg : CliType) : int =
        match CliType.unwrapPrimitiveLikeDeep arg with
        | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim count)) ->
            checkedByteCount operation count
        | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.SyntheticCrossArrayOffset count)) ->
            failwith
                $"%s{operation}: byte count came from synthetic cross-storage pointer subtraction %O{count}, which is not a valid UIntPtr length"
        | CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim count)) -> checkedByteCount operation count
        | CliType.Numeric (CliNumericType.Int64 (Int64Source.SyntheticCrossArrayOffset count)) ->
            failwith
                $"%s{operation}: byte count came from synthetic cross-storage pointer subtraction %O{count}, which is not a valid UIntPtr length"
        | CliType.Numeric (CliNumericType.Int32 count) -> checkedByteCount operation (int64 count)
        | other -> failwith $"%s{operation}: expected UIntPtr byte count, got %O{other}"

    /// `Buffer_MemMove`, the QCall behind `Buffer.MemmoveInternal(byte*, byte*, nuint)`: the C library's `memmove`.
    let private memMove (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction

        match
            instruction.ExecutingMethod.Signature.ParameterTypes, instruction.ExecutingMethod.Signature.ReturnType
        with
        | [ ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcreteUIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Void ->
            let operation = "Buffer_MemMove"

            if instruction.Arguments.Length <> 3 then
                failwith
                    $"%s{operation}: expected three native arguments after matching signature, got %d{instruction.Arguments.Length}"

            let dest =
                NativeCall.managedPointerOfPointerArgument operation "dest" instruction.Arguments.[0]

            let src =
                NativeCall.managedPointerOfPointerArgument operation "src" instruction.Arguments.[1]

            let byteCount = byteCountOfArgument operation instruction.Arguments.[2]

            let state =
                if byteCount = 0 then
                    state
                else
                    CellAwareMemOps.copy
                        ctx.BaseClassTypes
                        operation
                        CellAwareCopyPolicy.Memmove
                        state
                        dest
                        src
                        byteCount

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "void (byte*, byte*, nuint)"

    /// `Buffer.BulkMoveWithWriteBarrierInternal(ref byte, ref byte, nuint)`, the FCall that moves bytes which may hold
    /// object references, with CoreCLR's short-circuits for `dst == src` and `byteCount == 0` (comutilnative.cpp).
    let private bulkMoveWithWriteBarrier (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction

        match
            instruction.ExecutingMethod.Signature.ParameterTypes, instruction.ExecutingMethod.Signature.ReturnType
        with
        | [ ConcreteByref (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcreteByref (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcreteUIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Void ->
            let operation = "Buffer_BulkMoveWithWriteBarrierInternal"

            if instruction.Arguments.Length <> 3 then
                failwith
                    $"%s{operation}: expected three native arguments after matching signature, got %d{instruction.Arguments.Length}"

            let dest =
                NativeCall.managedPointerOfPointerArgument operation "dest" instruction.Arguments.[0]

            let src =
                NativeCall.managedPointerOfPointerArgument operation "src" instruction.Arguments.[1]

            let byteCount = byteCountOfArgument operation instruction.Arguments.[2]

            // CoreCLR's FCall short-circuits both `dst == src` and
            // `byteCount == 0` (see comutilnative.cpp). We honour both
            // explicitly: storage that contains object references is not
            // byte-addressable in PawPrint, so a self-copy of such storage
            // must not fall through to `CellAwareMemOps.copy` — the byte-walk
            // fallback would reject it.
            //
            // The actual move reuses the shared `CellAwareMemOps.copy` helper.
            // The BCL's primary callers (`Buffer.Memmove<T>` for `T` containing
            // references, `Array.Copy` of reference-typed arrays, the
            // reflection-cache growth path, etc.) hand in byrefs that land on
            // non-byte-addressable cells (object references, value types
            // containing object references); `CellAwareMemOps.copy` names the
            // cell each endpoint's cursor addresses — which may be a *field* of
            // the storage rather than the whole of it, as it is for one slot of
            // an `[InlineArray(N)]` — and moves it through `readManagedByref` /
            // `writeManagedByrefWithBase` so the dest cell's CLI shape and the
            // stored ObjectRef provenance are preserved.
            let state =
                if byteCount = 0 || dest = src then
                    state
                else
                    CellAwareMemOps.copy
                        ctx.BaseClassTypes
                        operation
                        CellAwareCopyPolicy.Memmove
                        state
                        dest
                        src
                        byteCount

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "void (ref byte, ref byte, nuint)"

    /// `System.Buffer`'s natives, keyed by the native each implements.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.CoreLib (TabulatedNative.QCall "Buffer_MemMove"), memMove
            NativeIdentity.CoreLib (TabulatedNative.FCall ("System.Buffer", "BulkMoveWithWriteBarrierInternal")),
            bulkMoveWithWriteBarrier
        ]
