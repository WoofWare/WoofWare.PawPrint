namespace WoofWare.PawPrint

open System.Reflection.Metadata

/// The native code that CoreCLR binds a method with no IL body to, named as CoreCLR binds it.
///
/// Methods bound to the same code share an identity: a P/Invoke of one entry point may be declared
/// by several assemblies, or twice by one assembly with different marshalling, and every
/// constructor of `System.String` is bound alike.
[<RequireQualifiedAccess>]
type NativeIdentity =
    /// One of CoreLib's FCalls or QCalls, which CoreCLR binds by name: an FCall by its declaring
    /// type's name and namespace and its own name, through `vm/ecalllist.h`; a QCall by its entry
    /// point, through `vm/qcallentrypoints.cpp`, without loading a library.
    | CoreLib of TabulatedNative
    /// An `InternalCall` constructor of CoreLib's `System.String`. `vm/ecalllist.h` binds each by its
    /// signature to a slot that `vm/ecall.cpp` fills with the static `String.Ctor` taking the same
    /// parameters (`StringConstructor.implementation`).
    | StringConstructor
    /// A P/Invoke that CoreCLR binds by loading a library: the library as the method's import names
    /// it, and the entry point. A P/Invoke of `QCall` declared outside CoreLib is one of these.
    | PInvoke of library : string * entryPoint : string

/// Why a method with no IL body has no `NativeIdentity`.
[<RequireQualifiedAccess>]
type UnnamedNative =
    /// An `InternalCall` declared outside CoreLib, which CoreCLR binds through no table:
    /// `ECall::GetFCallImpl` (`vm/ecall.cpp`) binds one on a delegate type to `Delegate`'s
    /// constructor helper, throws `PlatformNotSupportedException` for one on a `ComImport` class (on
    /// Unix), and throws `SecurityException` for any other.
    | InternalCallOutsideCoreLib
    /// An `InternalCall` of CoreLib's declared on a type whose direct base type is named
    /// `System.MulticastDelegate`. `ECall::GetFCallImpl` binds an `InternalCall` of a delegate type to
    /// `Delegate`'s constructor helper, not through `vm/ecalllist.h`. No supported CoreLib declares one.
    | InternalCallOnDelegate
    /// An `InternalCall` of CoreLib's declared on a type flagged `ComImport`. On Unix
    /// `ECall::GetFCallImpl` throws `PlatformNotSupportedException` for one on a `ComImport` class
    /// rather than bind it; one on a `ComImport` interface or value type is refused too, rather than
    /// told apart. No supported CoreLib declares one.
    | InternalCallOnComImport
    /// An `InternalCall` of CoreLib's declared on a nested type. No supported CoreLib declares one.
    | InternalCallOnNestedType
    /// An `InternalCall` of CoreLib's declared on a generic type. No supported CoreLib declares one.
    | InternalCallOnGenericType
    /// An `InternalCall` of CoreLib's whose declaring type's name contains a dot, so that the type's
    /// namespace and name joined do not say where one ends. `FindImplsIndexForClass`
    /// (`vm/ecall.cpp`) compares the two apart. No supported CoreLib declares one.
    | InternalCallOnDottedTypeName
    /// An `InternalCall` that is a generic method. CoreCLR binds it to nothing: it refuses to load
    /// the declaring type, in CoreLib too, since a generic method must be an instantiated
    /// `MethodDesc` (`BFA_GENERIC_METHODS_INST`, `vm/methodtablebuilder.cpp`). No supported CoreLib
    /// declares one.
    | GenericInternalCall
    /// An `InternalCall` of CoreLib's whose type declares another `InternalCall` of the same name,
    /// and which is not a constructor of `System.String`. CoreCLR binds each to the first entry of
    /// that name in the type's table, which a name alone does not say. No supported CoreLib
    /// declares one.
    | InternalCallNameShared
    /// A P/Invoke that is a generic method or is declared on a generic type, which its definition
    /// does not bind alone. CoreCLR refuses to load the type of a generic-method P/Invoke wherever it
    /// is declared (`BFA_GENERIC_METHODS_INST`), and a generic type declaring a P/Invoke outside
    /// CoreLib (`BFA_BAD_PLACE_FOR_GENERIC_METHOD`, `vm/methodtablebuilder.cpp`). In CoreLib, whether
    /// one importing from `QCall` is a QCall depends on each instantiation's loader module
    /// (`vm/dllimport.cpp`). No supported framework declares one.
    | GenericPInvoke

[<RequireQualifiedAccess>]
module NativeIdentity =

    let private corelib : string = "System.Private.CoreLib"

    /// Whether `typeInfo`'s direct base type is named `ns`.`name`. A base type that is a TypeRef is
    /// judged by the name it references, without resolving it.
    let private baseTypeIsNamed
        (assembly : DumpedAssembly)
        (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (ns : string)
        (name : string)
        : bool
        =
        match typeInfo.BaseType with
        | Some (BaseTypeInfo.TypeDef handle) ->
            let baseType = assembly.TypeDefs.[handle]
            baseType.Namespace = ns && baseType.Name = name
        | Some (BaseTypeInfo.TypeRef handle) ->
            let baseType = assembly.TypeRefs.[handle]
            baseType.Namespace = ns && baseType.Name = name
        | Some (BaseTypeInfo.TypeSpec _)
        | None -> false

    /// The native code that `method`, an `InternalCall` or P/Invoke of `assembly`, is bound to.
    /// Throws if `method` has an IL body or none of either kind.
    ///
    /// This models how CoreCLR binds a native, not how it validates the declaration. A P/Invoke that
    /// CoreCLR refuses to load or to call for a reason `UnnamedNative` does not name, such as one
    /// that is virtual or synchronized, is still named by its import.
    let ofMethod (assembly : DumpedAssembly) (method : MethodDefinitionHandle) : Result<NativeIdentity, UnnamedNative> =
        let definition = assembly.Methods.[method]

        let declaringType =
            assembly.TypeDefs.[definition.RequiredDeclaringType.Definition.Get]

        let inCoreLib = assembly.ThisAssemblyDefinition.Name.Name = corelib

        match definition.Body with
        | MethodBody.PInvoke ->
            let import =
                match definition.TryNativeImport with
                | Some import -> import
                | None ->
                    failwith
                        $"BUG: %s{declaringType.Name}::%s{definition.Name} is a P/Invoke with no import, which MethodBody.PInvoke rules out"

            if
                definition.Signature.GenericParameterCount <> 0
                || not declaringType.Generics.IsEmpty
            then
                Error UnnamedNative.GenericPInvoke
            // `vm/dllimport.cpp` marks a P/Invoke a QCall only when CoreLib declares it, and compares
            // the library's name with `strcmp`.
            elif inCoreLib && import.ModuleName = "QCall" then
                Ok (NativeIdentity.CoreLib (TabulatedNative.QCall import.EntryPointName))
            else
                Ok (NativeIdentity.PInvoke (import.ModuleName, import.EntryPointName))
        | MethodBody.InternalCall ->
            if not inCoreLib then
                Error UnnamedNative.InternalCallOutsideCoreLib
            elif baseTypeIsNamed assembly declaringType "System" "MulticastDelegate" then
                Error UnnamedNative.InternalCallOnDelegate
            elif declaringType.TypeAttributes.HasFlag System.Reflection.TypeAttributes.Import then
                Error UnnamedNative.InternalCallOnComImport
            elif declaringType.IsNested then
                Error UnnamedNative.InternalCallOnNestedType
            elif not declaringType.Generics.IsEmpty then
                Error UnnamedNative.InternalCallOnGenericType
            elif definition.Signature.GenericParameterCount <> 0 then
                Error UnnamedNative.GenericInternalCall
            elif declaringType.Name.Contains '.' then
                Error UnnamedNative.InternalCallOnDottedTypeName
            elif
                declaringType.Namespace = "System"
                && declaringType.Name = "String"
                && definition.Name = ".ctor"
                && not definition.IsStatic
            then
                Ok NativeIdentity.StringConstructor
            else
                let sharesName =
                    declaringType.Methods
                    |> List.filter (fun candidate ->
                        candidate.Name = definition.Name
                        && (
                            match candidate.Body with
                            | MethodBody.InternalCall -> true
                            | _ -> false
                        )
                    )
                    |> List.length
                    |> fun count -> count > 1

                if sharesName then
                    Error UnnamedNative.InternalCallNameShared
                else
                    let declaringTypeName = declaringType.Namespace + "." + declaringType.Name

                    if definition.IsStatic then
                        Ok (NativeIdentity.CoreLib (TabulatedNative.FCall (declaringTypeName, definition.Name)))
                    else
                        Ok (NativeIdentity.CoreLib (TabulatedNative.InstanceFCall (declaringTypeName, definition.Name)))
        | MethodBody.Il _
        | MethodBody.AsyncIl _
        | MethodBody.Abstract
        | MethodBody.MissingIl
        | MethodBody.RuntimeProvided _ ->
            failwith
                $"BUG: NativeIdentity.ofMethod was given %s{declaringType.Name}::%s{definition.Name}, which is neither an InternalCall nor a P/Invoke"
