namespace WoofWare.PawPrint

open System.Reflection.Metadata

/// Which of CoreLib's two float-to-integer conversions a method is.
[<RequireQualifiedAccess>]
type FloatToIntegerConversion =
    /// `ConvertToInteger<T>`, which saturates.
    | Saturating
    /// `ConvertToIntegerNative<T>`, which gives the architecture's answer.
    | Native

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

    /// Whether the JIT's replacement of a direct call to `site` converts an operand of width
    /// `operand` as the call does, which converts it to the parameter's width first: an operand of
    /// that width does, and so does a float32 into `double`'s `ConvertToInteger`, whose replacement
    /// converts the float32 itself, which is exactly its widening. (x64's replacement of `double`'s
    /// `ConvertToIntegerNative` may read a float32 as a double's register, so that is not one.)
    let convertsAsCalled (site : FloatConversionCallSite) (operand : FloatWidth) : bool =
        match site.Parameter, operand, site.Conversion with
        | FloatWidth.Single, FloatWidth.Single, _
        | FloatWidth.Double, FloatWidth.Double, _ -> true
        | FloatWidth.Double, FloatWidth.Single, FloatToIntegerConversion.Saturating -> true
        | FloatWidth.Double, FloatWidth.Single, FloatToIntegerConversion.Native
        | FloatWidth.Single, FloatWidth.Double, _ -> false
