namespace WoofWare.PawPrint

open WoofWare.CorrectlyRoundedMath

/// The FCalls of `System.Math` and `System.MathF`. Their values come from WoofWare.CorrectlyRoundedMath's
/// `CorrectlyRounded`, never from the host's C library, whose functions are not correctly rounded everywhere and differ
/// between implementations in the last bit.
///
/// Most are `[Intrinsic]`: CoreCLR's JIT lowers a call to a hardware instruction where there is one, and otherwise to
/// the C library function of the same name (`Math.CoreCLR.cs` and `MathF.CoreCLR.cs` in the pinned runtime source).
/// A `MathF` function is its `Math` counterpart rounded once, straight to binary32, rather than by narrowing the
/// double result, which would round twice.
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
        match StorageLocation.rangeOverlap (resolve sinDestination) byteCount (resolve cosDestination) byteCount with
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

    /// `Math.SinCos(double, double*, double*)`, the FCall behind the public `Math.SinCos(double)`, which passes the
    /// addresses of two locals.
    let private mathSinCos (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        // CoreCLR implements it as the platform C library's `sincos` (classlibnative/float/floatdouble.cpp in the
        // pinned runtime source).
        let operation = "Math.SinCos(double, double*, double*)"

        match
            instruction.ExecutingMethod.Signature.ParameterTypes, instruction.ExecutingMethod.Signature.ReturnType
        with
        | [ ConcreteDouble state.TypeSystem.ConcreteTypes
            ConcretePointer (ConcreteDouble state.TypeSystem.ConcreteTypes)
            ConcretePointer (ConcreteDouble state.TypeSystem.ConcreteTypes) ],
          MethodReturnType.Void ->
            let x =
                match instruction.Arguments.[0] with
                | CliType.Numeric (CliNumericType.Float64 x) -> x
                | other -> failwith $"%s{operation}: expected a double argument, got %O{other}"

            let sine, cosine = CorrectlyRounded.sinCos x

            storeSinCos
                ctx
                operation
                8
                instruction.Arguments.[1]
                instruction.Arguments.[2]
                (CliType.Numeric (CliNumericType.Float64 sine))
                (CliType.Numeric (CliNumericType.Float64 cosine))
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (double, double*, double*)"

    /// `MathF.SinCos(float, float*, float*)`, the FCall behind the public `MathF.SinCos(float)`, which passes the
    /// addresses of two locals.
    let private mathFSinCos (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        // CoreCLR implements it as the platform C library's `sincosf` (classlibnative/float/floatsingle.cpp).
        let operation = "MathF.SinCos(float, float*, float*)"

        match
            instruction.ExecutingMethod.Signature.ParameterTypes, instruction.ExecutingMethod.Signature.ReturnType
        with
        | [ ConcreteSingle state.TypeSystem.ConcreteTypes
            ConcretePointer (ConcreteSingle state.TypeSystem.ConcreteTypes)
            ConcretePointer (ConcreteSingle state.TypeSystem.ConcreteTypes) ],
          MethodReturnType.Void ->
            let x =
                match instruction.Arguments.[0] with
                | CliType.Numeric (CliNumericType.Float32 x) -> x
                | other -> failwith $"%s{operation}: expected a float argument, got %O{other}"

            let sine, cosine = CorrectlyRounded.sinCosSingle x

            storeSinCos
                ctx
                operation
                4
                instruction.Arguments.[1]
                instruction.Arguments.[2]
                (CliType.Numeric (CliNumericType.Float32 sine))
                (CliType.Numeric (CliNumericType.Float32 cosine))
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (float, float*, float*)"

    /// Whether the executing method takes `arity` arguments of the float type `width` and returns one.
    let private takesAndReturns (width : FloatWidth) (arity : int) (ctx : NativeCallContext) : bool =
        let types = ctx.State.TypeSystem.ConcreteTypes
        let signature = ctx.Instruction.ExecutingMethod.Signature

        let isWidth (ty : ConcreteTypeHandle) : bool =
            match width, ty with
            | FloatWidth.Double, ConcreteDouble types -> true
            | FloatWidth.Single, ConcreteSingle types -> true
            | FloatWidth.Double, _
            | FloatWidth.Single, _ -> false

        signature.ParameterTypes.Length = arity
        && List.forall isWidth signature.ParameterTypes
        && match signature.ReturnType with
           | MethodReturnType.Returns ty -> isWidth ty
           | MethodReturnType.Void -> false

    /// The `double` argument at `index` of the call to `operation`.
    let private doubleArgument (operation : string) (ctx : NativeCallContext) (index : int) : float =
        match ctx.Instruction.Arguments.[index] with
        | CliType.Numeric (CliNumericType.Float64 x) -> x
        | other -> failwith $"%s{operation}: expected a double argument at index %d{index}, got %O{other}"

    /// The `float` argument at `index` of the call to `operation`.
    let private singleArgument (operation : string) (ctx : NativeCallContext) (index : int) : float32 =
        // The call narrowed the caller's value as a store to a float32 location does, keeping a signalling NaN's
        // bits, so this is the argument at its own width.
        match ctx.Instruction.Arguments.[index] with
        | CliType.Numeric (CliNumericType.Float32 x) -> x
        | other -> failwith $"%s{operation}: expected a float argument at index %d{index}, got %O{other}"

    let private returnDouble (result : float) (ctx : NativeCallContext) : NativeHandlerResult =
        ctx.State
        |> IlMachineState.pushToEvalStack (CliType.Numeric (CliNumericType.Float64 result)) ctx.Thread
        |> NativeHandlerResult.completed

    let private returnSingle (result : float32) (ctx : NativeCallContext) : NativeHandlerResult =
        ctx.State
        |> IlMachineState.pushToEvalStack (CliType.Numeric (CliNumericType.Float32 result)) ctx.Thread
        |> NativeHandlerResult.completed

    /// The `double (double)` FCall `operation`, computing `f`.
    let private unaryDouble (operation : string) (f : float -> float) (ctx : NativeCallContext) : NativeHandlerResult =
        if takesAndReturns FloatWidth.Double 1 ctx then
            returnDouble (f (doubleArgument operation ctx 0)) ctx
        else
            NativeCall.refuseDeclaration ctx "double (double)"

    /// The `float (float)` FCall `operation`, computing `f`.
    let private unarySingle
        (operation : string)
        (f : float32 -> float32)
        (ctx : NativeCallContext)
        : NativeHandlerResult
        =
        if takesAndReturns FloatWidth.Single 1 ctx then
            returnSingle (f (singleArgument operation ctx 0)) ctx
        else
            NativeCall.refuseDeclaration ctx "float (float)"

    /// The `double (double, double)` FCall `operation`, computing `f` of its arguments in order.
    let private binaryDouble
        (operation : string)
        (f : float -> float -> float)
        (ctx : NativeCallContext)
        : NativeHandlerResult
        =
        if takesAndReturns FloatWidth.Double 2 ctx then
            returnDouble (f (doubleArgument operation ctx 0) (doubleArgument operation ctx 1)) ctx
        else
            NativeCall.refuseDeclaration ctx "double (double, double)"

    /// The `float (float, float)` FCall `operation`, computing `f` of its arguments in order.
    let private binarySingle
        (operation : string)
        (f : float32 -> float32 -> float32)
        (ctx : NativeCallContext)
        : NativeHandlerResult
        =
        if takesAndReturns FloatWidth.Single 2 ctx then
            returnSingle (f (singleArgument operation ctx 0) (singleArgument operation ctx 1)) ctx
        else
            NativeCall.refuseDeclaration ctx "float (float, float)"

    /// `Math.FusedMultiplyAdd(double, double, double)`. Every route CoreCLR takes (Arm's `fmadd`, x86's `vfmadd`, the
    /// C library's `fma`) is correctly rounded, as IEEE 754 requires, so hosts disagree only about NaNs. A NaN operand
    /// is refused: real .NET returns a NaN there, but its sign depends on whether the JIT folded a negation of an
    /// operand into the call, which the operands' values do not show.
    let private mathFusedMultiplyAdd (ctx : NativeCallContext) : NativeHandlerResult =
        let operation = "Math.FusedMultiplyAdd"

        if takesAndReturns FloatWidth.Double 3 ctx then
            let x = doubleArgument operation ctx 0
            let y = doubleArgument operation ctx 1
            let z = doubleArgument operation ctx 2

            if System.Double.IsNaN x || System.Double.IsNaN y || System.Double.IsNaN z then
                failwith
                    $"Math.FusedMultiplyAdd refuses a NaN operand, at bits %016x{System.BitConverter.DoubleToUInt64Bits x}, %016x{System.BitConverter.DoubleToUInt64Bits y}, %016x{System.BitConverter.DoubleToUInt64Bits z}: the sign of the NaN real .NET returns depends on whether the JIT folded a negation into the call"

            returnDouble (CorrectlyRounded.fusedMultiplyAdd x y z) ctx
        else
            NativeCall.refuseDeclaration ctx "double (double, double, double)"

    /// `MathF.FusedMultiplyAdd(float, float, float)`, which refuses a NaN operand as `Math.FusedMultiplyAdd` does.
    let private mathFFusedMultiplyAdd (ctx : NativeCallContext) : NativeHandlerResult =
        let operation = "MathF.FusedMultiplyAdd"

        if takesAndReturns FloatWidth.Single 3 ctx then
            let x = singleArgument operation ctx 0
            let y = singleArgument operation ctx 1
            let z = singleArgument operation ctx 2

            if System.Single.IsNaN x || System.Single.IsNaN y || System.Single.IsNaN z then
                failwith
                    $"MathF.FusedMultiplyAdd refuses a NaN operand, at bits %08x{System.BitConverter.SingleToUInt32Bits x}, %08x{System.BitConverter.SingleToUInt32Bits y}, %08x{System.BitConverter.SingleToUInt32Bits z}: the sign of the NaN real .NET returns depends on whether the JIT folded a negation into the call"

            returnSingle (CorrectlyRounded.fusedMultiplyAddSingle x y z) ctx
        else
            NativeCall.refuseDeclaration ctx "float (float, float, float)"

    /// `System.Math`'s and `System.MathF`'s natives, keyed by the native each implements.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        let math (name : string) : NativeIdentity =
            NativeIdentity.CoreLib (TabulatedNative.FCall ("System.Math", name))

        let mathF (name : string) : NativeIdentity =
            NativeIdentity.CoreLib (TabulatedNative.FCall ("System.MathF", name))

        [
            math "SinCos", mathSinCos
            mathF "SinCos", mathFSinCos
            // `Math.Pow`, `Math.Cos` and `Math.Sin` are reached from ordinary guest code, and also from
            // `PortableThreadPool`'s hill-climbing controller, which bounds how many blocking thread-pool waits a guest
            // can perform (issue #755).
            math "Pow", binaryDouble "Math.Pow" CorrectlyRounded.pow
            mathF "Pow", binarySingle "MathF.Pow" CorrectlyRounded.powSingle
            math "Cos", unaryDouble "Math.Cos" CorrectlyRounded.cos
            mathF "Cos", unarySingle "MathF.Cos" CorrectlyRounded.cosSingle
            math "Sin", unaryDouble "Math.Sin" CorrectlyRounded.sin
            mathF "Sin", unarySingle "MathF.Sin" CorrectlyRounded.sinSingle
            // `Math.Log(double, double)` and `MathF.Log(float, float)` have IL bodies, which divide two calls to these.
            math "Log", unaryDouble "Math.Log" CorrectlyRounded.log
            mathF "Log", unarySingle "MathF.Log" CorrectlyRounded.logSingle
            // Not `Math.Log` divided by ln 10, whose quotient misses exact answers such as log10(1000) = 3.
            math "Log10", unaryDouble "Math.Log10" CorrectlyRounded.log10
            mathF "Log10", unarySingle "MathF.Log10" CorrectlyRounded.log10Single
            math "Tanh", unaryDouble "Math.Tanh" CorrectlyRounded.tanh
            mathF "Tanh", unarySingle "MathF.Tanh" CorrectlyRounded.tanhSingle
            math "Exp", unaryDouble "Math.Exp" CorrectlyRounded.exp
            mathF "Exp", unarySingle "MathF.Exp" CorrectlyRounded.expSingle
            math "Log2", unaryDouble "Math.Log2" CorrectlyRounded.log2
            mathF "Log2", unarySingle "MathF.Log2" CorrectlyRounded.log2Single
            math "Sinh", unaryDouble "Math.Sinh" CorrectlyRounded.sinh
            mathF "Sinh", unarySingle "MathF.Sinh" CorrectlyRounded.sinhSingle
            math "Cosh", unaryDouble "Math.Cosh" CorrectlyRounded.cosh
            mathF "Cosh", unarySingle "MathF.Cosh" CorrectlyRounded.coshSingle
            math "Tan", unaryDouble "Math.Tan" CorrectlyRounded.tan
            mathF "Tan", unarySingle "MathF.Tan" CorrectlyRounded.tanSingle
            math "Atan", unaryDouble "Math.Atan" CorrectlyRounded.atan
            mathF "Atan", unarySingle "MathF.Atan" CorrectlyRounded.atanSingle
            // `Atan2(y, x)`: the ordinate comes first.
            math "Atan2", binaryDouble "Math.Atan2" CorrectlyRounded.atan2
            mathF "Atan2", binarySingle "MathF.Atan2" CorrectlyRounded.atan2Single
            math "Asin", unaryDouble "Math.Asin" CorrectlyRounded.asin
            mathF "Asin", unarySingle "MathF.Asin" CorrectlyRounded.asinSingle
            math "Acos", unaryDouble "Math.Acos" CorrectlyRounded.acos
            mathF "Acos", unarySingle "MathF.Acos" CorrectlyRounded.acosSingle
            math "Asinh", unaryDouble "Math.Asinh" CorrectlyRounded.asinh
            mathF "Asinh", unarySingle "MathF.Asinh" CorrectlyRounded.asinhSingle
            math "Acosh", unaryDouble "Math.Acosh" CorrectlyRounded.acosh
            mathF "Acosh", unarySingle "MathF.Acosh" CorrectlyRounded.acoshSingle
            math "Atanh", unaryDouble "Math.Atanh" CorrectlyRounded.atanh
            mathF "Atanh", unarySingle "MathF.Atanh" CorrectlyRounded.atanhSingle
            // glibc's `cbrt` misses even exact cubes.
            math "Cbrt", unaryDouble "Math.Cbrt" CorrectlyRounded.cbrt
            mathF "Cbrt", unarySingle "MathF.Cbrt" CorrectlyRounded.cbrtSingle
            math "FusedMultiplyAdd", mathFusedMultiplyAdd
            mathF "FusedMultiplyAdd", mathFFusedMultiplyAdd
            // The JIT lowers these to hardware instructions (`sqrtsd`/`fsqrt`, `roundsd`/`frintp`/`frintm`), falling
            // back to the C library's `ceil` and `floor` without SSE4.2. Each is exact or, for `squareRoot`, required by
            // IEEE 754 to be correctly rounded, so every conforming route gives one answer: computing it in-tree keeps
            // that guarantee PawPrint's own, and gives the tests an exact oracle.
            math "Sqrt", unaryDouble "Math.Sqrt" CorrectlyRounded.sqrt
            mathF "Sqrt", unarySingle "MathF.Sqrt" CorrectlyRounded.sqrtSingle
            math "Ceiling", unaryDouble "Math.Ceiling" CorrectlyRounded.ceiling
            mathF "Ceiling", unarySingle "MathF.Ceiling" CorrectlyRounded.ceilingSingle
            math "Floor", unaryDouble "Math.Floor" CorrectlyRounded.floor
            mathF "Floor", unarySingle "MathF.Floor" CorrectlyRounded.floorSingle
        ]
