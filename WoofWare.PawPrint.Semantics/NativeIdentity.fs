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
    /// An `InternalCall` declared outside CoreLib, which CoreCLR refuses to bind:
    /// `ECall::GetFCallImpl` (`vm/ecall.cpp`) throws `SecurityException`.
    | InternalCallOutsideCoreLib
    /// An `InternalCall` of CoreLib's declared on a nested type. No supported CoreLib declares one.
    | InternalCallOnNestedType
    /// An `InternalCall` of CoreLib's declared on a generic type. No supported CoreLib declares one.
    | InternalCallOnGenericType
    /// An `InternalCall` of CoreLib's that is a generic method. No supported CoreLib declares one.
    | GenericInternalCall
    /// An `InternalCall` of CoreLib's whose type declares another `InternalCall` of the same name,
    /// and which is not a constructor of `System.String`. CoreCLR binds each to the first entry of
    /// that name in the type's table, which a name alone does not say. No supported CoreLib
    /// declares one.
    | InternalCallNameShared
    /// Flagged `InternalCall` and with an import as well. CoreCLR binds it as a P/Invoke
    /// (`MethodTableBuilder`, `vm/methodtablebuilder.cpp`, asks `PInvoke::HasNAT_LAttribute` first),
    /// but `MethodBody` reads it as an `InternalCall`, so a name given here would disagree with every
    /// reader of `MethodBody`. No compiler emits one, and no supported framework declares one.
    | InternalCallWithImport
    /// A P/Invoke that is a generic method or is declared on a generic type, which CoreCLR refuses to
    /// load (`BFA_BAD_PLACE_FOR_GENERIC_METHOD`, `vm/methodtablebuilder.cpp`).
    | GenericPInvoke
    /// Flagged `UnmanagedExport` as well as `PinvokeImpl`, which CoreCLR does not bind as a P/Invoke
    /// (`IsReallyMdPinvokeImpl`, `vm/class.h`).
    | UnmanagedExport

[<RequireQualifiedAccess>]
module NativeIdentity =

    let private corelib : string = "System.Private.CoreLib"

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

        match definition.Body, definition.TryNativeImport with
        // `vm/dllimport.cpp` marks a P/Invoke a QCall only when CoreLib declares it, and compares the
        // library's name with `strcmp`.
        | MethodBody.PInvoke, Some _ when
            definition.Signature.GenericParameterCount <> 0
            || not declaringType.Generics.IsEmpty
            ->
            Error UnnamedNative.GenericPInvoke
        | MethodBody.PInvoke, Some _ when
            definition.TryMetadata
            |> Option.exists (fun facts ->
                facts.MethodAttributes.HasFlag System.Reflection.MethodAttributes.UnmanagedExport
            )
            ->
            Error UnnamedNative.UnmanagedExport
        | MethodBody.PInvoke, Some import ->
            if inCoreLib && import.ModuleName = "QCall" then
                Ok (NativeIdentity.CoreLib (TabulatedNative.QCall import.EntryPointName))
            else
                Ok (NativeIdentity.PInvoke (import.ModuleName, import.EntryPointName))
        | MethodBody.PInvoke, None ->
            failwith
                $"BUG: %s{declaringType.Name}::%s{definition.Name} is a P/Invoke with no import, which reading the image should have refused"
        | MethodBody.InternalCall, Some _ -> Error UnnamedNative.InternalCallWithImport
        | MethodBody.InternalCall, None ->
            if not inCoreLib then
                Error UnnamedNative.InternalCallOutsideCoreLib
            elif declaringType.IsNested then
                Error UnnamedNative.InternalCallOnNestedType
            elif not declaringType.Generics.IsEmpty then
                Error UnnamedNative.InternalCallOnGenericType
            elif definition.Signature.GenericParameterCount <> 0 then
                Error UnnamedNative.GenericInternalCall
            elif
                declaringType.Namespace = "System"
                && declaringType.Name = "String"
                && definition.Name = ".ctor"
                && not definition.IsStatic
            then
                Ok NativeIdentity.StringConstructor
            else
                // A method with an import is bound as a P/Invoke, not by `vm/ecalllist.h`, even when
                // it is flagged `InternalCall` too.
                let sharesName =
                    declaringType.Methods
                    |> List.filter (fun candidate ->
                        candidate.Name = definition.Name
                        && candidate.TryNativeImport.IsNone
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
        | MethodBody.Il _, _
        | MethodBody.AsyncIl _, _
        | MethodBody.Abstract, _
        | MethodBody.MissingIl, _
        | MethodBody.RuntimeProvided _, _ ->
            failwith
                $"BUG: NativeIdentity.ofMethod was given %s{declaringType.Name}::%s{definition.Name}, which is neither an InternalCall nor a P/Invoke"
