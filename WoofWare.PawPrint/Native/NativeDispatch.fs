namespace WoofWare.PawPrint

open System.Reflection

[<RequireQualifiedAccess>]
module NativeDispatch =
    // The native/extern boundary is the only runtime-specific surface PawPrint supplies (the managed
    // BCL is loaded from the guest's own assemblies), so a handler list IS "the native code for a
    // runtime".
    //
    // The handlers matched by name rather than keyed by `NativeIdentity`: those for natives that no
    // supported framework declares, which a guest reaches only through its own `DllImport` (libc's
    // `kill`, say). A native that a supported framework declares is keyed instead.
    let private sharedNativeHandlers : (NativeCallContext -> NativeHandlerResult option) list =
        [ NativeLibc.tryExecute ; NativeLibcSignalMask.tryExecute ]

    /// `entries` as a table keyed by identity. Throws, naming the identity, if two entries share one.
    let keyedTable<'handler> (entries : (NativeIdentity * 'handler) list) : Map<NativeIdentity, 'handler> =
        entries
        |> List.fold
            (fun table (identity, handler) ->
                if Map.containsKey identity table then
                    failwith $"NativeDispatch: %A{identity} is the key of more than one keyed handler"
                else
                    Map.add identity handler table
            )
            Map.empty

    // The keyed handlers both runtimes share. A QCall or InternalCall key that only one runtime's
    // CoreLib declares is never looked up on the other, since only CoreLib can declare one, so it is
    // an entry of this shared list, not a reason for a table of its own. A P/Invoke key can be
    // looked up on either runtime, by a guest's own `DllImport`, so its handler checks the runtime
    // where the two runtimes' libraries differ. A handler belongs to one runtime's table only where
    // the other runtime's framework declares none of its keys.
    let private sharedKeyedHandlers : (NativeIdentity * KeyedNativeHandler) list =
        NativeDebugger.handlers
        @ NativeMath.handlers
        @ NativeBuffer.handlers
        @ NativeLibcFile.handlers
        @ NativeLowLevelMonitor.handlers
        @ NativeGcFrameRegistration.handlers
        @ NativeEnvironment.handlers
        @ NativeLowLevelFutex.handlers
        @ NativeDependentHandle.handlers
        @ NativeGcHandle.handlers
        @ NativeRuntimeHelpers.handlers
        @ NativeString.handlers
        @ NativeException.handlers
        @ NativeGc.handlers
        @ NativeMarshal.handlers
        @ NativeDelegate.handlers
        @ NativeSignature.handlers
        @ NativeThreading.handlers
        @ NativeRuntimeFieldHandle.handlers
        @ NativeMetadataImport.handlers
        @ NativeRuntimeMethodHandle.handlers
        @ NativeRuntimeAssembly.handlers
        @ NativeRuntimeTypeBuilder.handlers
        @ NativeRuntimeType.handlers
        @ NativeRuntimeModuleBuilder.handlers
        @ NativeEventPipe.handlers
        @ NativeReflectionInvocation.handlers
        @ NativeModuleHandle.handlers
        @ NativeCustomAttribute.handlers
        @ NativeRuntimeModule.handlers
        @ NativeArray.handlers
        @ NativeClrConfig.handlers
        @ NativeEnum.handlers
        @ NativeAssemblyLoadContext.handlers
        @ NativeMetadataUpdater.handlers
        @ NativeMdUtf8String.handlers
        @ NativeStackTrace.handlers
        @ NativeRuntimeAssemblyBuilder.handlers
        @ NativeCastHelpers.handlers
        @ NativeValueType.handlers
        @ NativeEventSource.handlers
        @ NativeKernel32.handlers
        @ NativeWaitHandle.handlers
        @ NativeAsyncHelpers.handlers
        @ NativeCompression.handlers
        @ NativeZstandard.handlers
        @ NativeSystemNative.handlers
        @ NativeCryptoNative.handlers
        @ NativeObjc.handlers

    // .NET 11's OpenSSL shim has other entry points for elliptic curve keys (`NativeCryptoNative.net10Handlers` and
    // `net11Handlers`).
    //
    // .NET 10's `Monitor` enters and leaves through InternalCall fast paths (`NativeMonitor`), which
    // .NET 11 replaced with the managed thin lock in `ObjectHeader`, whose fat lock is
    // `NativeObjectHeader`'s.
    let private net10KeyedHandlers : Lazy<Map<NativeIdentity, KeyedNativeHandler>> =
        lazy (keyedTable (NativeMonitor.handlers @ NativeCryptoNative.net10Handlers @ sharedKeyedHandlers))

    let private net11KeyedHandlers : Lazy<Map<NativeIdentity, KeyedNativeHandler>> =
        lazy
            (keyedTable (
                NativeObjectHeader.handlers
                @ NativeCryptoNative.net11Handlers
                @ sharedKeyedHandlers
            ))

    /// The handlers `runtime` runs a native method with, keyed by the method's `NativeIdentity`.
    /// Throws if two of them share a key.
    let keyedHandlers (runtime : EmulatedRuntime) : Map<NativeIdentity, KeyedNativeHandler> =
        match runtime with
        | EmulatedRuntime.Net10 -> net10KeyedHandlers.Force ()
        | EmulatedRuntime.Net11 -> net11KeyedHandlers.Force ()

    /// The native handlers implementing `runtime`'s host contract that are matched by name rather
    /// than keyed by identity, tried in order.
    let private handlersFor (runtime : EmulatedRuntime) : (NativeCallContext -> NativeHandlerResult option) list =
        match runtime with
        | EmulatedRuntime.Net10
        | EmulatedRuntime.Net11 -> sharedNativeHandlers

    /// Run the native method `ctx` is executing with the handler `keyed` binds its `NativeIdentity`
    /// to, or, if `keyed` has none, with the first handler of `fallback` that implements it. `None`
    /// if neither has one.
    let internal tryExecuteWith
        (keyed : Map<NativeIdentity, KeyedNativeHandler>)
        (fallback : (NativeCallContext -> NativeHandlerResult option) list)
        (ctx : NativeCallContext)
        : NativeHandlerResult option
        =
        let identity =
            match ctx.Instruction.ExecutingMethod.TryMetadata with
            | Some facts -> NativeIdentity.ofMethod ctx.TargetAssembly facts.Handle
            | None ->
                failwith
                    $"BUG: NativeDispatch was given the synthesised method %s{ctx.Instruction.ExecutingMethod.Name}, which is no InternalCall or P/Invoke"

        let keyedHandler =
            match identity with
            | Ok identity -> Map.tryFind identity keyed
            // The fallback handlers match by name, so a method the identity cannot name is left
            // to them.
            | Error _ -> None

        match keyedHandler with
        | Some handler -> Some (handler ctx)
        | None -> fallback |> List.tryPick (fun handler -> handler ctx)

    /// Whether `ty`, a type in a P/Invoke's signature, is or contains one that is pinned or has a custom modifier.
    /// CoreCLR marshals by some of these, and a concrete type does not record them. What a function pointer
    /// passes is not looked at, because CoreCLR passes the pointer whatever that is.
    let rec private isAnnotated (ty : TypeDefn) : bool =
        match ty with
        | TypeDefn.Pinned _
        | TypeDefn.Modified _ -> true
        | TypeDefn.Array (element, _)
        | TypeDefn.OneDimensionalArrayLowerBoundZero element
        | TypeDefn.Pointer element
        | TypeDefn.Byref element -> isAnnotated element
        | TypeDefn.GenericInstantiation (generic, arguments) ->
            isAnnotated generic || arguments |> Seq.exists isAnnotated
        | TypeDefn.PrimitiveType _
        | TypeDefn.FromReference _
        | TypeDefn.FromDefinition _
        | TypeDefn.FunctionPointer _
        | TypeDefn.GenericTypeParameter _
        | TypeDefn.GenericMethodParameter _
        | TypeDefn.Void -> false

    /// What `method`, a P/Invoke of `assembly`, declares that PawPrint does not support. One description for each
    /// such thing; empty if there is none, and then CoreCLR accepts the declaration, and passes each argument, and
    /// returns the result, as its type alone says.
    ///
    /// Three things are not considered:
    ///
    /// * the types it passes, which are for a handler to check, but for those that need the runtime marshalling its
    ///   assembly disables;
    /// * whether CoreCLR loads the type that declares it, but for what it refuses there because a method is a
    ///   P/Invoke. So this answers of a P/Invoke of an enum, though CoreCLR loads no enum that has a method;
    /// * a `SetLastError` that CoreCLR accepts: `clearLastError` and `captureLastError` do what it asks.
    let internal unsupportedDeclaration
        (assembly : DumpedAssembly)
        (method : System.Reflection.Metadata.MethodDefinitionHandle)
        : string list
        =
        let info = assembly.Methods.[method]

        let facts, import =
            match info.TryMetadata, info.TryNativeImport with
            | Some facts, Some import -> facts, import
            | _ -> failwith $"BUG: %s{info.Name} was asked about as a P/Invoke, and is none"

        let target =
            match UnmanagedTarget.ofPInvoke assembly method with
            | UnmanagedTarget.FunctionPointer _ -> failwith "BUG: a P/Invoke was read as a function pointer"
            | UnmanagedTarget.PInvoke target -> target

        let convention = UnmanagedCallingConvention.ofPInvoke assembly method

        let refusesConvention =
            target.RefusesConventions
            || UnmanagedCallingConvention.refusesThiscallWithoutArguments convention info.Signature
            || match convention with
               | UnmanagedConventionRead.Reads (UnmanagedCallConvBase.Fastcall, _)
               | UnmanagedConventionRead.MultipleBases
               | UnmanagedConventionRead.Unreadable _
               | UnmanagedConventionRead.NullArray -> true
               | UnmanagedConventionRead.Reads (UnmanagedCallConvBase.Cdecl, _)
               | UnmanagedConventionRead.Reads (UnmanagedCallConvBase.Stdcall, _)
               | UnmanagedConventionRead.Reads (UnmanagedCallConvBase.Thiscall, _)
               | UnmanagedConventionRead.Reads (UnmanagedCallConvBase.Swift, _) -> false

        let isSwift =
            match convention with
            | UnmanagedConventionRead.Reads (UnmanagedCallConvBase.Swift, _) -> true
            | _ -> false

        let metadata =
            System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader assembly.PeReader

        let definition = metadata.GetMethodDefinition method
        let rva = definition.RelativeVirtualAddress

        // Whatever the attribute's arguments say.
        let hasAttribute (name : string) : bool =
            not (NamedAttribute.ofMethod name assembly method).IsEmpty

        // Each group of flags is compared with the values supported, rather than searched for those that are
        // not: CoreCLR refuses, or acts on, many combinations that no compiler writes.
        [
            let attributes =
                facts.MethodAttributes
                &&& ~~~(MethodAttributes.MemberAccessMask ||| MethodAttributes.HideBySig)

            if attributes <> (MethodAttributes.Static ||| MethodAttributes.PinvokeImpl) then
                yield $"its attributes are `%O{facts.MethodAttributes}`"

            // `PreserveSig = false`, `Synchronized` and a runtime-async method are among those this excludes.
            if facts.ImplAttributes <> MethodImplAttributes.PreserveSig then
                yield
                    $"its implementation flags are 0x%04x{int<MethodImplAttributes> facts.ImplAttributes}, and not `PreserveSig` alone"

            // Not generic, not an instance method, and of the default calling convention, so not taking a variable
            // argument list.
            let header = info.Signature.Header.Get.RawValue

            if header <> 0uy then
                yield $"its signature begins with the byte 0x%02x{header}, and not with 0"

            if info.Signature.RequiredParameterCount <> info.Signature.ParameterTypes.Length then
                yield "its signature has a sentinel, which begins the variable part of an argument list"

            let passed =
                match info.Signature.ReturnType with
                | MethodReturnType.Void -> info.Signature.ParameterTypes
                | MethodReturnType.Returns ty -> ty :: info.Signature.ParameterTypes

            if info.Signature.ParameterTypes |> List.contains TypeDefn.Void then
                yield "it has a parameter of type `void`"

            for ty in passed do
                if isAnnotated ty then
                    yield $"its signature has the type `%O{ty}`, which is pinned or modified"

            if not info.Generics.IsEmpty then
                yield "it has generic parameters"

            if not info.DeclaringTypeGenerics.IsEmpty then
                yield "its type is generic"

            // CoreCLR reads such a method's calling convention from its type (`GetCallingConvention_IgnoreErrors`).
            if
                MethodInfo.declaringTypeIsDelegate
                    metadata
                    (metadata.GetTypeDefinition (definition.GetDeclaringType ()))
            then
                yield "its type is a delegate"

            if rva <> 0 then
                yield $"its RVA is 0x%x{rva}, and not 0"

            // `CollateParamTokens`: CoreCLR refuses Param rows that are not each of the return value or of a
            // parameter there is, or that share one.
            let positions = facts.ParameterMarshalling |> List.map fst

            if List.distinct positions <> positions then
                yield "two of its Param rows are of one parameter"

            for position in positions do
                if position > info.Signature.ParameterTypes.Length then
                    yield $"it has a Param row for parameter %d{position}, which there is not"

            for handle in definition.GetParameters () do
                let parameter = metadata.GetParameter handle
                let position = int parameter.SequenceNumber
                let flags = parameter.Attributes

                let known =
                    ParameterAttributes.In
                    ||| ParameterAttributes.Out
                    ||| ParameterAttributes.Optional
                    ||| ParameterAttributes.HasDefault
                    ||| ParameterAttributes.HasFieldMarshal

                if flags &&& ~~~known <> ParameterAttributes.None then
                    yield
                        $"the flags of its Param row for parameter %d{position} are 0x%04x{int<ParameterAttributes> flags}"

                let hasDescriptor =
                    facts.ParameterMarshalling
                    |> List.exists (fun (described, marshal) ->
                        described = position && marshal <> ParameterMarshal.Absent
                    )

                if flags.HasFlag ParameterAttributes.HasFieldMarshal <> hasDescriptor then
                    yield
                        $"the flags of its Param row for parameter %d{position} disagree with the FieldMarshal table on whether it has a `MarshalAs`"

                // CoreCLR refuses this of some types, a string among them, and copies others back.
                let isByref =
                    position > 0
                    && match List.tryItem (position - 1) info.Signature.ParameterTypes with
                       | Some (TypeDefn.Byref _) -> true
                       | _ -> false

                if
                    target.RuntimeMarshalling
                    && flags.HasFlag ParameterAttributes.Out
                    && not isByref
                then
                    yield $"its parameter %d{position} is `Out`, and is not a byref"

            let knownImportAttributes =
                MethodImportAttributes.ExactSpelling
                ||| MethodImportAttributes.CharSetMask
                ||| MethodImportAttributes.BestFitMappingMask
                ||| MethodImportAttributes.ThrowOnUnmappableCharMask
                ||| MethodImportAttributes.SetLastError
                ||| MethodImportAttributes.CallingConventionMask

            if import.Attributes &&& ~~~knownImportAttributes <> MethodImportAttributes.None then
                yield $"its import's attributes are `%O{import.Attributes}`"

            // Without runtime marshalling, CoreCLR ignores a `MarshalAs`, and refuses `SetLastError`.
            if target.RuntimeMarshalling then
                for position, marshal in facts.ParameterMarshalling do
                    match marshal with
                    | ParameterMarshal.Absent -> ()
                    | ParameterMarshal.Present _ when position = 0 -> yield "its return value has a `MarshalAs`"
                    | ParameterMarshal.Present _ -> yield $"its parameter %d{position} has a `MarshalAs`"
            else
                if target.SetsLastError then
                    yield "it says `SetLastError = true`, and its assembly disables runtime marshalling"

                for ty in passed do
                    match UnmanagedCallersOnly.signatureTypeMarshalling assembly false ty with
                    | SignatureTypeMarshalling.Required
                    | SignatureTypeMarshalling.RequiredOnceLoaded _ ->
                        yield $"it passes the type `%O{ty}`, and its assembly disables runtime marshalling"
                    | SignatureTypeMarshalling.NotRequired
                    // What the value type holds is for a handler to check, like any other type.
                    | SignatureTypeMarshalling.DecidedByLayoutOnceLoaded _ -> ()

            if hasAttribute "System.Runtime.InteropServices.LCIDConversionAttribute" then
                yield "it has an `LCIDConversion`"

            if hasAttribute "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute" then
                yield "it is `UnmanagedCallersOnly`"

            if refusesConvention then
                yield "CoreCLR refuses its calling convention"

            // Swift passes and returns some types by rules of its own, and CoreCLR refuses others.
            if isSwift then
                yield "its calling convention is Swift's"
        ]

    // A handler is written for a signature, and pattern matches on it, but nothing in a signature
    // says how CoreCLR marshals the call.
    let private refuseUnsupportedDeclaration (ctx : NativeCallContext) : unit =
        let method = ctx.Instruction.ExecutingMethod

        match method.TryNativeImport, method.TryMetadata with
        // No framework assembly declares an unsupported P/Invoke, and most calls are of CoreLib's, so
        // these are not looked at.
        | Some import, Some facts when
            ctx.TargetAssembly.DefinitionFullName
            <> ctx.BaseClassTypes.Corelib.DefinitionFullName
            ->
            match unsupportedDeclaration ctx.TargetAssembly facts.Handle with
            | [] -> ()
            | reasons ->
                let reasons = String.concat "; " reasons

                failwith
                    $"%s{import.EntryPointName}: refusing the declaration %s{NativeCall.describeMethod ctx}, because %s{reasons}. PawPrint implements only P/Invokes whose arguments and result pass as their types alone say, and for this one real .NET may convert them, or refuse the call."
        | _ -> ()

    /// Run the native method `ctx` is executing, using the handlers of the runtime whose CoreLib
    /// the run loaded (`ctx.BaseClassTypes.Corelib`): the one keyed by the method's
    /// `NativeIdentity` if there is one, and otherwise the first that implements it of those
    /// matched by name. `None` if no handler implements it. Throws if the method is a P/Invoke outside
    /// CoreLib whose declaration CoreCLR might refuse, or might marshal other than as the types it passes say.
    ///
    /// A call a handler makes into `WoofWare.PosixKernel` that the library's model does not
    /// cover throws `UnmodelledException`; a handler that has more to say about it catches it
    /// itself (`KernelRefusal`), and this names the entry point for every other.
    let tryExecute (ctx : NativeCallContext) : NativeHandlerResult option =
        refuseUnsupportedDeclaration ctx

        try
            let runtime = EmulatedRuntime.ofCoreLib ctx.BaseClassTypes.Corelib
            tryExecuteWith (keyedHandlers runtime) (handlersFor runtime) ctx
        with :? WoofWare.PosixKernel.UnmodelledException as e ->
            let entryPoint =
                match ctx.Instruction.ExecutingMethod.TryNativeImport with
                | Some import -> import.EntryPointName
                | None -> ctx.Instruction.ExecutingMethod.Name

            KernelRefusal.fail entryPoint e

    let failUnimplemented (ctx : NativeCallContext) : NativeHandlerResult = NativeCall.failUnimplemented ctx

    let private declaresSetLastError (import : NativeMethodImport option) : bool =
        match import with
        | None -> false
        | Some import -> import.Attributes.HasFlag MethodImportAttributes.SetLastError

    /// The first of the three steps CoreCLR's forward P/Invoke stub performs around a call whose
    /// import declares `SetLastError = true`: the calling thread's system error is zeroed, so that
    /// what the call leaves behind is the call's own and not a predecessor's. A no-op for every
    /// other import, and for an `InternalCall`, which has no import to declare anything.
    ///
    /// Must run before the handler, not after it: `SystemNative_SetErrNo` writes the very slot this
    /// clears, and running the two in the wrong order would erase what the guest asked for.
    let clearLastError
        (import : NativeMethodImport option)
        (thread : ThreadId)
        (state : IlMachineState)
        : IlMachineState
        =
        if declaresSetLastError import then
            state.MapKernel (EmulatedKernel.withLastSystemError thread 0)
        else
            state

    /// The last of those three steps: the calling thread's system error is copied into its
    /// last-P/Invoke-error slot, which is the one `Marshal.GetLastPInvokeError` and CoreLib's
    /// `Interop.Sys.GetLastErrorInfo` read. A no-op for every other import.
    ///
    /// Belongs only on the outcomes that return to managed code. A handler that raised instead of
    /// performing the call has no error to report, and a handler that is to be re-entered has not
    /// finished producing one.
    let captureLastError
        (import : NativeMethodImport option)
        (thread : ThreadId)
        (state : IlMachineState)
        : IlMachineState
        =
        if declaresSetLastError import then
            // Reads the slot rather than being handed a value, exactly as `StubHelpers::SetLastError`
            // (marshalnative.cpp:311-319) does: on Unix the PAL's last error *is* errno, so whatever
            // the handler wrote there is what the real stub would have copied — including the Win32
            // codes some handlers legitimately put in it.
            let systemError = EmulatedKernel.lastSystemErrorFor thread state.Kernel
            state.MapKernel (EmulatedKernel.withLastPInvokeError thread systemError)
        else
            state
