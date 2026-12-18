namespace WoofWare.PawPrint

/// The `System.Math` and `System.MathF` FCalls that CoreCLR binds by name rather than as JIT intrinsics, so that a call
/// reaches them through `NativeDispatch` and not through `Intrinsics.call`. Their values come from `DeterministicMath`,
/// as the intrinsics' do, never from the host's C library.
[<RequireQualifiedAccess>]
module NativeMath =
    /// Store `value` through the pointer argument `pointer` of `operation`, as the C library's `*p = value` stores it.
    let private storeThrough
        (ctx : NativeCallContext)
        (operation : string)
        (argName : string)
        (pointer : CliType)
        (value : CliType)
        (state : IlMachineState)
        : IlMachineState
        =
        match NativeCall.managedPointerOfPointerArgument operation argName pointer with
        | ManagedPointerSource.Null ->
            // CoreLib passes the addresses of two locals; only a caller naming the private method itself can pass
            // null, and the C library would fault storing through it, which PawPrint does not model.
            failwith $"%s{operation}: `%s{argName}` is null, and the C library would fault storing through it"
        | location ->
            IlMachineState.writeIndirectPrimitiveStore
                ctx.BaseClassTypes
                state
                (ManagedPointerSource.requireAddressed location)
                value

    let tryExecute (ctx : NativeCallContext) : NativeHandlerResult option =
        let state = ctx.State
        let instruction = ctx.Instruction

        match
            ctx.TargetAssembly.Name.Name,
            ctx.TargetType.Namespace,
            ctx.TargetType.Name,
            instruction.ExecutingMethod.Name
        with
        | "System.Private.CoreLib", "System", "Math", "SinCos" ->
            // `private static extern unsafe void SinCos(double x, double* sin, double* cos)`, which the public
            // `Math.SinCos(double)` calls with the addresses of two locals, and which CoreCLR implements as the
            // platform C library's `sincos` (classlibnative/float/floatdouble.cpp in the pinned runtime source).
            let operation = "Math.SinCos(double, double*, double*)"

            match
                instruction.ExecutingMethod.Signature.ParameterTypes, instruction.ExecutingMethod.Signature.ReturnType
            with
            | [ ConcreteDouble state.TypeSystem.ConcreteTypes
                ConcretePointer (ConcreteDouble state.TypeSystem.ConcreteTypes)
                ConcretePointer (ConcreteDouble state.TypeSystem.ConcreteTypes) ],
              MethodReturnType.Void -> ()
            | _ -> failwith $"%s{operation}: unexpected signature %O{instruction.ExecutingMethod.Signature}"

            let x =
                match instruction.Arguments.[0] with
                | CliType.Numeric (CliNumericType.Float64 x) -> x
                | other -> failwith $"%s{operation}: expected a double argument, got %O{other}"

            let sine, cosine = DeterministicMath.sinCos x

            // In the order CoreCLR's own Windows build stores them: `*pSin = sin(x); *pCos = cos(x);`.
            state
            |> storeThrough
                ctx
                operation
                "sin"
                instruction.Arguments.[1]
                (CliType.Numeric (CliNumericType.Float64 sine))
            |> storeThrough
                ctx
                operation
                "cos"
                instruction.Arguments.[2]
                (CliType.Numeric (CliNumericType.Float64 cosine))
            |> NativeHandlerResult.completed
            |> Some
        | "System.Private.CoreLib", "System", "MathF", "SinCos" ->
            // `private static extern unsafe void SinCos(float x, float* sin, float* cos)`, as above, and the C library's
            // `sincosf` (classlibnative/float/floatsingle.cpp).
            let operation = "MathF.SinCos(float, float*, float*)"

            match
                instruction.ExecutingMethod.Signature.ParameterTypes, instruction.ExecutingMethod.Signature.ReturnType
            with
            | [ ConcreteSingle state.TypeSystem.ConcreteTypes
                ConcretePointer (ConcreteSingle state.TypeSystem.ConcreteTypes)
                ConcretePointer (ConcreteSingle state.TypeSystem.ConcreteTypes) ],
              MethodReturnType.Void -> ()
            | _ -> failwith $"%s{operation}: unexpected signature %O{instruction.ExecutingMethod.Signature}"

            let x =
                match instruction.Arguments.[0] with
                | CliType.Numeric (CliNumericType.Float32 x) -> x
                | other -> failwith $"%s{operation}: expected a float argument, got %O{other}"

            let sine, cosine = DeterministicMath.sinCosSingle x

            state
            |> storeThrough
                ctx
                operation
                "sin"
                instruction.Arguments.[1]
                (CliType.Numeric (CliNumericType.Float32 sine))
            |> storeThrough
                ctx
                operation
                "cos"
                instruction.Arguments.[2]
                (CliType.Numeric (CliNumericType.Float32 cosine))
            |> NativeHandlerResult.completed
            |> Some
        | _ -> None
