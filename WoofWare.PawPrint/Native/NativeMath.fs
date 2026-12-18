namespace WoofWare.PawPrint

/// The `System.Math` and `System.MathF` FCalls that CoreCLR binds by name rather than as JIT intrinsics, so that a call
/// reaches them through `NativeDispatch` and not through `Intrinsics.call`. Their values come from `DeterministicMath`,
/// as the intrinsics' do, never from the host's C library.
[<RequireQualifiedAccess>]
module NativeMath =
    /// The non-null destination that the pointer argument `argName` of `operation` names.
    let private destination (operation : string) (argName : string) (pointer : CliType) : AddressedByref =
        match NativeCall.managedPointerOfPointerArgument operation argName pointer with
        | ManagedPointerSource.Null ->
            // CoreLib passes the addresses of two locals; only a caller naming the private method itself can pass
            // null, and the C library would fault storing through it, which PawPrint does not model.
            failwith $"%s{operation}: `%s{argName}` is null, and the C library would fault storing through it"
        | location -> ManagedPointerSource.requireAddressed location

    /// Store `sine` and `cosine`, each `byteCount` bytes wide, through the pointer arguments `sin` and `cos` of
    /// `operation`, as the C library's `sincos` stores them. Refuses destinations that overlap in any byte, or that
    /// PawPrint cannot prove disjoint.
    let private storeSinCos
        (ctx : NativeCallContext)
        (operation : string)
        (byteCount : int)
        (sinPointer : CliType)
        (cosPointer : CliType)
        (sine : CliType)
        (cosine : CliType)
        : IlMachineState
        =
        let sinDestination = destination operation "sin" sinPointer
        let cosDestination = destination operation "cos" cosPointer

        let resolve (destination : AddressedByref) : StorageLocation.LocationResolution =
            StorageLocation.resolve ctx.BaseClassTypes ctx.State (ManagedPointerSource.Byref destination)

        // What overlapping destinations are left holding depends on the order in which the platform C library stores
        // the two results, and, where they overlap in part, on how the two stores interleave. Neither is something
        // PawPrint can state for every platform, so it answers only destinations it can prove disjoint, for which the
        // order is unobservable.
        match StorageLocation.rangeOverlap (resolve sinDestination) (resolve cosDestination) byteCount with
        | StorageLocation.RangeOverlap.Disjoint -> ()
        | StorageLocation.RangeOverlap.Overlapping (storage, sinOffset, cosOffset) ->
            failwith
                $"%s{operation}: refusing destinations `sin` and `cos` that overlap: they are the %d{byteCount}-byte ranges at offsets %d{sinOffset} and %d{cosOffset} of %O{storage}, and what the C library's `sincos` leaves there depends on the order in which it stores its two results, which PawPrint does not know for every platform"
        | StorageLocation.RangeOverlap.Undecidable sharedStorage ->
            failwith
                $"%s{operation}: refusing destinations `sin` and `cos` that PawPrint cannot prove disjoint: both lie in %A{sharedStorage}, but at least one has no flat byte offset to compare, and if they overlapped, what the C library's `sincos` left there would depend on the order in which it stores its two results. sin=%O{sinDestination}, cos=%O{cosDestination}"

        let state =
            IlMachineState.writeIndirectPrimitiveStore ctx.BaseClassTypes ctx.State sinDestination sine

        IlMachineState.writeIndirectPrimitiveStore ctx.BaseClassTypes state cosDestination cosine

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

            storeSinCos
                ctx
                operation
                8
                instruction.Arguments.[1]
                instruction.Arguments.[2]
                (CliType.Numeric (CliNumericType.Float64 sine))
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

            storeSinCos
                ctx
                operation
                4
                instruction.Arguments.[1]
                instruction.Arguments.[2]
                (CliType.Numeric (CliNumericType.Float32 sine))
                (CliType.Numeric (CliNumericType.Float32 cosine))
            |> NativeHandlerResult.completed
            |> Some
        | _ -> None
