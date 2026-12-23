namespace WoofWare.PawPrint

open WoofWare.PosixKernel

/// The Objective-C runtime's entry points (`/usr/lib/libobjc.dylib`), as macOS CoreLib's
/// `Interop.libobjc.GetOperatingSystemVersion` calls them for `Environment.OSVersion`:
/// `objc_getClass("NSProcessInfo")`, `sel_getUid` of `processInfo` and of
/// `operatingSystemVersion`, and `objc_msgSend` once with each. Every value handed out is an
/// `ObjcHandle`, and anything else is refused, since PawPrint has no Objective-C runtime to answer
/// it from.
[<RequireQualifiedAccess>]
module NativeObjc =
    [<Literal>]
    let private library = "/usr/lib/libobjc.dylib"

    let private pushHandle (handle : ObjcHandle) (ctx : NativeCallContext) : NativeHandlerResult =
        ctx.State
        |> IlMachineState.pushToEvalStack' (EvalStackValue.NativeInt (NativeIntSource.ObjcPtr handle)) ctx.Thread
        |> NativeHandlerResult.completed

    /// Refuses unless the emulated kernel is Darwin's. `libobjc.dylib` exists only on Apple
    /// platforms: a process on Linux fails to load it, and PawPrint does not model that failure.
    let private requireDarwin (operation : string) (ctx : NativeCallContext) : unit =
        match SimulatedUnixPlatform.flavour ctx.State.Kernel.UnixPlatform with
        | SimulatedUnixFlavour.Darwin -> ()
        | SimulatedUnixFlavour.Linux ->
            failwith
                $"%s{operation}: refusing a call into %s{library} on a %O{ctx.State.Kernel.UnixPlatform} kernel, which has no Objective-C runtime to load"

    /// The C string a `const char*` argument points at.
    let private nameArgument (operation : string) (ctx : NativeCallContext) : byte array =
        NativeCall.managedPointerOfPointerArgument operation "name" ctx.Instruction.Arguments.[0]
        |> NativeCall.readNullTerminatedBytes operation ctx.BaseClassTypes ctx.State

    /// The `ObjcHandle` an `id` or `SEL` argument holds.
    let private handleArgument (operation : string) (argName : string) (arg : CliType) : ObjcHandle =
        match CliType.unwrapPrimitiveLikeDeep arg with
        | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.ObjcPtr handle)) -> handle
        | other ->
            failwith
                $"%s{operation}: %s{argName} is %O{other}, which no libobjc entry point handed out; PawPrint has no Objective-C runtime to send it a message"

    /// `Class objc_getClass(const char* name)`. Foundation is loaded in every CoreCLR process on
    /// macOS, since `libcoreclr.dylib` links it, so `NSProcessInfo` is registered and the answer is
    /// not NULL.
    let private getClass (ctx : NativeCallContext) : NativeHandlerResult =
        requireDarwin "objc_getClass" ctx
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte) ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            match nameArgument "objc_getClass" ctx with
            | name when name = "NSProcessInfo"B -> pushHandle ObjcHandle.NSProcessInfoClass ctx
            | name ->
                failwith
                    $"objc_getClass: refusing to look up the class %A{name}: PawPrint models only NSProcessInfo, and cannot say which other classes the process's loaded images register"
        | _ -> NativeCall.refuseDeclaration ctx "nint (byte*)"

    /// `SEL sel_getUid(const char* name)`. The runtime registers a selector for any name, and
    /// returns the same one for the same name, so every name is answered.
    let private getUid (ctx : NativeCallContext) : NativeHandlerResult =
        requireDarwin "sel_getUid" ctx
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte) ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            let bytes = nameArgument "sel_getUid" ctx

            let name =
                try
                    System.Text.UTF8Encoding(false, true).GetString bytes
                with :? System.Text.DecoderFallbackException ->
                    failwith
                        $"sel_getUid: refusing the selector name %A{bytes}, which is not UTF-8: ObjcHandle names a selector by its text"

            pushHandle (ObjcHandle.Selector name) ctx
        | _ -> NativeCall.refuseDeclaration ctx "nint (byte*)"

    /// The three `NSInteger`s of an `NSOperatingSystemVersion`, in the struct type the method
    /// declares it returns, which must be three `nint` fields at offsets 0, 8 and 16 and nothing
    /// else.
    let private operatingSystemVersion
        (returnType : ConcreteTypeHandle)
        (version : MacOsProductVersion)
        (ctx : NativeCallContext)
        : NativeHandlerResult
        =
        let operation = "objc_msgSend(operatingSystemVersion)"

        let zeroed, state =
            IlMachineState.cliTypeZeroOfHandle ctx.State ctx.BaseClassTypes returnType

        let structure =
            match zeroed with
            | CliType.ValueType structure when CliType.sizeOf zeroed = 24 -> structure
            | other ->
                failwith
                    $"%s{operation}: the declared return type is %O{other}, not the 24-byte NSOperatingSystemVersion of three NSIntegers"

        let isNint (field : CliConcreteField) : bool =
            match field.Type with
            | ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr -> true
            | _ -> false

        // A field of another type (`long`, say) has the same layout, but the guest would then read
        // a value of that type, which PawPrint does not build here.
        match CliValueType.TryAllFields structure with
        | fields when
            List.length fields = 3
            && fields |> List.forall isNint
            && (fields |> List.map (fun field -> field.Offset) |> List.sort) = [ 0 ; 8 ; 16 ]
            ->
            ()
        | fields ->
            let described =
                fields
                |> List.map (fun field -> $"%O{field.Type} at %d{field.Offset}")
                |> String.concat ", "

            failwith
                $"%s{operation}: refusing the declared return type, whose fields are [%s{described}], not the three nint fields at offsets 0, 8 and 16 of NSOperatingSystemVersion"

        // CoreCLR returns a struct from a P/Invoke only if it can marshal it, and refuses an
        // auto-layout one (MarshalDirectiveException) or one whose field is marshalled as another
        // width (TypeLoadException) before making the call. A blittable struct of three nints is
        // copied as it is.
        let concreteTypes = state.TypeSystem.ConcreteTypes
        let assemblies = state.TypeSystem._LoadedAssemblies

        if
            CliValueType.IsAutoLayoutHandle concreteTypes assemblies returnType
            || not (Blittability.isBlittableStruct concreteTypes assemblies ctx.BaseClassTypes zeroed)
        then
            failwith
                $"%s{operation}: refusing the declared return type %O{returnType}, which is not a blittable struct with layout; real .NET refuses to marshal it, which PawPrint does not model"

        let setAt (offset : int) (value : uint32) (structure : CliValueType) : CliValueType =
            match CliValueType.FieldsAt offset structure with
            | [ field ] ->
                CliValueType.WithFieldSetById
                    field.Id
                    (CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim (int64 value))))
                    structure
            | found ->
                failwith
                    $"%s{operation}: the declared return type has %d{List.length found} fields at offset %d{offset}, not one NSInteger"

        let structure =
            structure
            |> setAt 0 version.MajorVersion
            |> setAt 8 version.MinorVersion
            |> setAt 16 version.PatchVersion

        state
        |> IlMachineState.pushToEvalStack (CliType.ValueType structure) ctx.Thread
        |> NativeHandlerResult.completed

    /// `id objc_msgSend(id self, SEL op, ...)`, for the two messages
    /// `GetOperatingSystemVersion` sends: `+[NSProcessInfo processInfo]`, returning an `id`, and
    /// `-[NSProcessInfo operatingSystemVersion]`, returning the struct.
    let private msgSend (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature
        let operation = "objc_msgSend"
        requireDarwin operation ctx

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr ],
          MethodReturnType.Returns returnType ->
            let receiver = handleArgument operation "self" ctx.Instruction.Arguments.[0]
            let selector = handleArgument operation "op" ctx.Instruction.Arguments.[1]

            match receiver, selector, returnType with
            | ObjcHandle.NSProcessInfoClass,
              ObjcHandle.Selector "processInfo",
              ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr ->
                pushHandle ObjcHandle.ProcessInfo ctx
            | ObjcHandle.ProcessInfo, ObjcHandle.Selector "operatingSystemVersion", returnType ->
                match UnixSystem.macOsProductVersion state.Kernel.System with
                | Some version -> operatingSystemVersion returnType version ctx
                | None ->
                    failwith
                        $"%s{operation}: refusing -[NSProcessInfo operatingSystemVersion] on a %O{state.Kernel.UnixPlatform} kernel, which has no macOS product version; a macOS CoreLib runs only on Darwin"
            | _ ->
                failwith
                    $"%s{operation}: refusing to send %O{selector} to %O{receiver} returning %O{returnType}: PawPrint models only +[NSProcessInfo processInfo] and -[NSProcessInfo operatingSystemVersion]"
        | _ -> NativeCall.refuseDeclaration ctx "(nint, nint) -> nint or NSOperatingSystemVersion"

    /// `libobjc`'s entry points, keyed by the native each implements.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.PInvoke (library, "objc_getClass"), getClass
            NativeIdentity.PInvoke (library, "sel_getUid"), getUid
            NativeIdentity.PInvoke (library, "objc_msgSend"), msgSend
        ]
