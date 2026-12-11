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

/// How the method making a direct call was compiled, as far as the JIT's replacement of the call
/// goes.
[<RequireQualifiedAccess>]
type CallerCode =
    /// Compiled by the JIT at run time, whose replacement is the same at every tier.
    | Jitted
    /// Possibly precompiled ReadyToRun code, which keeps a `ConvertToIntegerNative` call
    /// (`BlockNonDeterministicIntrinsics`) until tiering rejits the caller, when the JIT replaces it.
    | MayRunReadyToRunCode

[<RequireQualifiedAccess>]
module CallerCode =

    /// How a non-generic method of an image with these headers was compiled. A method of a
    /// ReadyToRun image that has no precompiled code is JIT-compiled, but is classed with the image.
    let ofImage (headers : PEImageHeaders) : CallerCode =
        match headers.ReadyToRunHeader with
        | Some _ -> CallerCode.MayRunReadyToRunCode
        | None -> CallerCode.Jitted

    /// How `method` was compiled, where `declaringImage` is the headers of the image whose
    /// assembly `method` belongs to (a dynamic method's scope assembly).
    let ofMethod
        (declaringImage : PEImageHeaders)
        (method : MethodInfo<'typeGenerics, 'methodGenerics, 'methodVars>)
        : CallerCode
        =
        match method.SynthesisedKind with
        // Reflection.Emit's methods are always JIT-compiled; their scope assembly says nothing of
        // their code.
        | Some (SynthesisedMethod.DynamicMethod _) -> CallerCode.Jitted
        // An IL stub may be precompiled into an image other than its method's.
        | Some SynthesisedMethod.StructMarshalStub
        | Some SynthesisedMethod.MulticastDelegateInvokeStub -> CallerCode.MayRunReadyToRunCode
        | None ->
            // Another module's ReadyToRun image may carry code for a generic instantiation
            // (`MethodDesc::GetPrecompiledR2RCode`), whatever its defining image carries.
            if method.Generics.IsEmpty && method.DeclaringTypeGenerics.IsEmpty then
                ofImage declaringImage
            else
                CallerCode.MayRunReadyToRunCode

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

    /// Whether `replacement`, converting an operand `operand` wide as the stack holds it, gives what
    /// a direct call from `caller` to a method whose parameter is `parameter` wide gives, on every
    /// tier of the caller.
    let expansionHolds
        (caller : CallerCode)
        (parameter : FloatWidth)
        (replacement : FloatConversionReplacement)
        (operand : FloatWidth)
        : bool
        =
        // The ordinary cast, which every saturating conversion here is, converts the operand at its
        // own width. x64's conversion instruction, the only conversion here whose out-of-range
        // answer is the integer indefinite, is given the parameter's width, and what it makes of the
        // other width in the register is not modelled.
        let castsAtOperandWidth =
            match replacement with
            | FloatConversionReplacement.Saturating _ -> true
            | FloatConversionReplacement.Native (NativeFloatConversion.Direct (OutOfRangeConversion.Saturates, _))
            | FloatConversionReplacement.Native (NativeFloatConversion.ThroughInt32 (OutOfRangeConversion.Saturates, _)) ->
                true
            | FloatConversionReplacement.Native (NativeFloatConversion.Direct (OutOfRangeConversion.IntegerIndefinite, _))
            | FloatConversionReplacement.Native (NativeFloatConversion.ThroughInt32 (OutOfRangeConversion.IntegerIndefinite,
                                                                                     _)) -> false

        match parameter, operand with
        | FloatWidth.Single, FloatWidth.Single
        | FloatWidth.Double, FloatWidth.Double -> true
        // The call widens a float32 exactly, so where the replacement casts at the operand's width
        // the two agree, and a ReadyToRun caller's call agrees with its rejitted replacement.
        | FloatWidth.Double, FloatWidth.Single -> castsAtOperandWidth
        // The call rounds a float64 to float32, and the replacement does not, so a ReadyToRun
        // caller's `ConvertToIntegerNative` answers by the tier it runs at.
        | FloatWidth.Single, FloatWidth.Double ->
            match replacement, caller with
            | FloatConversionReplacement.Native _, CallerCode.MayRunReadyToRunCode -> false
            | FloatConversionReplacement.Saturating _, _
            | FloatConversionReplacement.Native _, CallerCode.Jitted -> castsAtOperandWidth
