namespace WoofWare.PawPrint

open Microsoft.Extensions.Logging

/// The type reflection reports for a field (`FieldInfo.FieldType`).
[<RequireQualifiedAccess>]
module ReflectedFieldType =

    /// The type of `field`, spelled in `assembly`, as a field of `declaringType`: each `!i` its
    /// signature mentions is that type's `i`th argument, or, for a generic definition, the
    /// definition's own `i`th variable. `declaringType` must be the type which declares the field,
    /// closed or open; any other type stops the run.
    ///
    /// An open result has the limits `ReflectedTypeTarget.instantiateTargets` states: CoreCLR refuses
    /// some instantiations that are answered here.
    let ofField
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (state : IlMachineState)
        (assembly : DumpedAssembly)
        (field : FieldInfo<GenericParamFromMetadata, TypeDefn>)
        (declaringType : RuntimeTypeHandleTarget)
        : IlMachineState * RuntimeTypeHandleTarget
        =
        let context = DeclaringTypeContext.ofTarget operation state declaringType
        let declaredGenerics = field.DeclaringType.Generics.Length

        DeclaringTypeContext.requireDeclares
            operation
            $"field %s{field.Name}"
            (Some field.DeclaringType.Identity)
            declaredGenerics
            context

        ReflectedTypeTarget.reflectedTypeTarget
            loggerFactory
            baseClassTypes
            operation
            $"the signature of field %s{field.Name}"
            assembly
            (DeclaringTypeContext.environment declaredGenerics context)
            state
            field.Signature
