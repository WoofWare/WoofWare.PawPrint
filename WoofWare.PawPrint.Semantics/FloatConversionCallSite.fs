namespace WoofWare.PawPrint

open System.Reflection.Metadata

/// Which of CoreLib's two float-to-integer conversions a method is.
[<RequireQualifiedAccess>]
type FloatToIntegerConversion =
    /// `ConvertToInteger<T>`, which saturates.
    | Saturating
    /// `ConvertToIntegerNative<T>`, which gives the architecture's answer.
    | Native

/// What CoreCLR's JIT puts in place of a direct call to a `FloatConversionCallSite` at a primitive
/// integer `T`.
[<RequireQualifiedAccess>]
type FloatConversionReplacement =
    /// `ConvertToInteger<T>`'s: the runtime's unchecked conversion to `T`, which converts to a narrow
    /// `T` by this rule.
    | Saturating of NarrowFloatConversion
    /// `ConvertToIntegerNative<T>`'s.
    | Native of NativeFloatConversion

/// `double` or `float`'s `ConvertToInteger<T>` or `ConvertToIntegerNative<T>`. At a primitive
/// integer `T`, CoreCLR's JIT replaces a direct `call` to one with a conversion of its operand, at
/// every optimisation level: `impIntrinsic` (importercalls.cpp) imports these primitive named
/// intrinsics before it decides whether to optimise. ReadyToRun code calls
/// `ConvertToIntegerNative` instead (`BlockNonDeterministicIntrinsics`), as does every indirect
/// call, which runs the method's IL. `ConvertToInteger`'s replacement is the runtime's unchecked
/// conversion to `T` (`conv.i1` … `conv.u8`, by `NarrowFloatConversion` for a narrow `T`), which
/// .NET 10's IL does not always give; `ConvertToIntegerNative`'s is `NativeFloatConversion`'s.
type FloatConversionCallSite =
    {
        /// The width of the method's one parameter.
        Parameter : FloatWidth
        Conversion : FloatToIntegerConversion
    }

[<RequireQualifiedAccess>]
module FloatConversionCallSite =

    /// The conversion `method` is, when it is one of `System.Double`'s or `System.Single`'s in
    /// `assembly`, a CoreLib, and carries `[Intrinsic]`. Recognition is by class, name and
    /// signature, so it holds for any CoreLib that keeps them.
    let recognise (assembly : DumpedAssembly) (method : MethodDefinitionHandle) : FloatConversionCallSite option =
        let definition = assembly.Methods.[method]

        let declaringType =
            assembly.TypeDefs.[definition.RequiredDeclaringType.Definition.Get]

        if
            assembly.ThisAssemblyDefinition.Name.Name <> "System.Private.CoreLib"
            || declaringType.IsNested
            || declaringType.Namespace <> "System"
            || not definition.IsStatic
            || definition.Signature.GenericParameterCount <> 1
            || definition.Signature.ReturnType
               <> MethodReturnType.Returns (TypeDefn.GenericMethodParameter 0)
            || not (IntrinsicBody.hasOwnIntrinsicAttribute assembly method)
        then
            None
        else

        let conversion =
            match definition.Name with
            | "ConvertToInteger" -> Some FloatToIntegerConversion.Saturating
            | "ConvertToIntegerNative" -> Some FloatToIntegerConversion.Native
            | _ -> None

        let parameter =
            match declaringType.Name, definition.Signature.ParameterTypes with
            | "Double", [ TypeDefn.PrimitiveType PrimitiveType.Double ] -> Some FloatWidth.Double
            | "Single", [ TypeDefn.PrimitiveType PrimitiveType.Single ] -> Some FloatWidth.Single
            | _ -> None

        match conversion, parameter with
        | Some conversion, Some parameter ->
            Some
                {
                    Parameter = parameter
                    Conversion = conversion
                }
        | _ -> None

    /// What `runtime`'s JIT puts in place of a direct call to `site` at `result`, compiling for
    /// `target` on a CPU `profile` describes.
    let replacement
        (runtime : EmulatedRuntime)
        (target : JitTarget)
        (profile : HardwareIntrinsicsProfile)
        (result : PrimitiveInteger)
        (site : FloatConversionCallSite)
        : FloatConversionReplacement
        =
        match site.Conversion with
        | FloatToIntegerConversion.Saturating ->
            FloatConversionReplacement.Saturating (NarrowFloatConversion.ofRuntime runtime)
        | FloatToIntegerConversion.Native ->
            FloatConversionReplacement.Native (NativeFloatConversion.ofJit runtime target profile result)

    /// Whether `replacement`, in place of a call whose parameter is `parameter` wide, converts an
    /// operand `operand` wide as the call does, which converts it to the parameter's width first.
    /// An operand of the parameter's width does. A float64 for a float32 parameter does not: the
    /// call rounds it to float32 and the replacement does not. A float32 for a float64 parameter
    /// does, as its widening is exact, under every replacement but x64's conversion instruction.
    let convertsAsCalled
        (parameter : FloatWidth)
        (replacement : FloatConversionReplacement)
        (operand : FloatWidth)
        : bool
        =
        match parameter, operand with
        | FloatWidth.Single, FloatWidth.Single
        | FloatWidth.Double, FloatWidth.Double -> true
        | FloatWidth.Single, FloatWidth.Double -> false
        | FloatWidth.Double, FloatWidth.Single ->
            // The ordinary cast, which every saturating conversion here is, converts the operand at
            // its own width. x64's conversion instruction, the only conversion here whose
            // out-of-range answer is the integer indefinite, is given the parameter's width, and
            // what it makes of a float32 in the register is not modelled.
            match replacement with
            | FloatConversionReplacement.Saturating _ -> true
            | FloatConversionReplacement.Native (NativeFloatConversion.Direct (OutOfRangeConversion.Saturates, _))
            | FloatConversionReplacement.Native (NativeFloatConversion.ThroughInt32 (OutOfRangeConversion.Saturates, _)) ->
                true
            | FloatConversionReplacement.Native (NativeFloatConversion.Direct (OutOfRangeConversion.IntegerIndefinite, _))
            | FloatConversionReplacement.Native (NativeFloatConversion.ThroughInt32 (OutOfRangeConversion.IntegerIndefinite,
                                                                                     _)) -> false
