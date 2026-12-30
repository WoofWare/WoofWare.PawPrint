namespace WoofWare.PawPrint

open System.Collections.Generic
open System.Collections.Immutable
open System.Reflection.Metadata
open Microsoft.Extensions.Logging

[<RequireQualifiedAccess>]
module NativeSignature =
    /// Classify a `void*` COR signature pointer argument as null or as a pointer over a PE byte
    /// range, rejecting anything else.
    let private corSigPeByteRange (operation : string) (sigArg : CliType) : PeByteRangePointer option =
        // Two spellings of each case are listed on purpose. `CliType.unwrapPrimitiveLikeDeep` unwraps
        // primitive-like value-type wrappers but does *not* canonicalise
        // `Numeric (NativeInt (ManagedPointer p))` into `RuntimePointer (Managed p)`, so the two are
        // the same pointer in different encodings and a classifier that lists one of them throws on
        // the other. The live route today — `ConstArray.m_constArray` (an `IntPtr` field) through
        // `MdFieldInfo.FieldType` — produces only the `RuntimePointer` spelling; the `NativeInt` arm
        // is a guard, matching how `requireNullCorSig` below lists every spelling of a null pointer.
        // Recognising only one encoding of an argument can pass every unit test and still throw at
        // runtime (see `nullFieldHandleSpellings` in `TestNativeSignature.fs`).
        match CliType.unwrapPrimitiveLikeDeep sigArg with
        | CliType.RuntimePointer (CliRuntimePointer.Verbatim 0L)
        | CliType.RuntimePointer (CliRuntimePointer.Managed ManagedPointerSource.Null)
        | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L)) -> None
        | CliType.RuntimePointer (CliRuntimePointer.Managed (ManagedPointerSource.Byref {
                                                                                            Root = ByrefRoot.PeByteRange peByteRange
                                                                                            Projections = _
                                                                                        }))
        | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.ManagedPointer {
                                                                                        Root = ByrefRoot.PeByteRange peByteRange
                                                                                        Projections = _
                                                                                    })) -> Some peByteRange
        | other ->
            failwith
                $"%s{operation}: expected a null COR signature pointer or a managed pointer over a PE byte range, got %O{other}"

    /// Resolve a Signature `_sig` argument to the owning assembly plus the
    /// COR signature `BlobHandle` it points at. PawPrint installs `_sig` as a
    /// managed byref over a field's or a method's PE-metadata signature blob
    /// (see `fillFieldSignature` / `fillMethodSignature`); this helper unwraps
    /// that byref. Callers that only need the raw bytes can use
    /// `resolveSignatureBlob`; callers that need to seek with a `BlobReader`
    /// (e.g. token-aware parsers) acquire a fresh reader from the returned
    /// handle.
    let private resolveSignatureBlobHandle
        (operation : string)
        (state : IlMachineState)
        (sigArg : CliType)
        : DumpedAssembly * BlobHandle
        =
        let peByteRange =
            corSigPeByteRange operation sigArg
            |> Option.defaultWith (fun () -> failwith $"%s{operation}: COR signature pointer was null")

        let assembly () : DumpedAssembly =
            state.LoadedAssembly peByteRange.AssemblyFullName
            |> Option.defaultWith (fun () ->
                failwith $"%s{operation}: signature blob references unloaded assembly %s{peByteRange.AssemblyFullName}"
            )

        match peByteRange.Source with
        | PeByteRangePointerSource.FieldSignatureBlob field ->
            let assembly = assembly ()
            let mdReader = assembly.PeReader.GetMetadataReader ()
            let fieldDef = mdReader.GetFieldDefinition field.Get
            assembly, fieldDef.Signature
        | PeByteRangePointerSource.MethodSignatureBlob method ->
            let assembly = assembly ()
            let mdReader = assembly.PeReader.GetMetadataReader ()
            let methodDef = mdReader.GetMethodDefinition method.Get
            assembly, methodDef.Signature
        | PeByteRangePointerSource.PropertySignatureBlob property ->
            let assembly = assembly ()
            let mdReader = assembly.PeReader.GetMetadataReader ()
            let propertyDef = mdReader.GetPropertyDefinition property.Get
            assembly, propertyDef.Signature
        | PeByteRangePointerSource.FieldRva _
        | PeByteRangePointerSource.ManagedResource _
        | PeByteRangePointerSource.BlobHeap ->
            failwith $"%s{operation}: signature `_sig` byref points at non-signature PE byte range %O{peByteRange}"

    /// Resolve a Signature `_sig` argument to the COR signature blob bytes it
    /// points at.
    let private resolveSignatureBlob (operation : string) (state : IlMachineState) (sigArg : CliType) : byte[] =
        // Built on top of `resolveSignatureBlobHandle`.
        let assembly, blobHandle = resolveSignatureBlobHandle operation state sigArg
        let mdReader = assembly.PeReader.GetMetadataReader ()
        mdReader.GetBlobBytes blobHandle

    let private setSignatureField
        (state : IlMachineState)
        (signatureAddr : ManagedHeapAddress)
        (fieldName : string)
        (value : CliType)
        : IlMachineState
        =
        let signatureObj = ManagedHeap.get signatureAddr state.ManagedHeap

        let field =
            IlMachineState.requiredOwnInstanceFieldId state signatureObj.ConcreteType fieldName

        let signatureObj = AllocatedNonArrayObject.SetFieldById field value signatureObj

        { state with
            ManagedHeap = ManagedHeap.set signatureAddr signatureObj state.ManagedHeap
        }

    let private requireNullCorSig (operation : string) (pCorSig : CliType) (cCorSig : CliType) : unit =
        match corSigPeByteRange operation pCorSig with
        | None -> ()
        | Some peByteRange ->
            // CoreCLR overwrites the caller's blob with the handle's own signature when a handle is
            // supplied, so a caller passing both is not a shape any managed constructor produces.
            failwith
                $"%s{operation}: a handle-backed signature was given a non-null pCorSig (%O{peByteRange}); no managed Signature constructor passes both"

        let cCorSig = NativeCall.int32Argument operation cCorSig

        if cCorSig <> 0 then
            failwith $"%s{operation}: a handle-backed signature was given cCorSig %d{cCorSig}, expected 0"

    /// Stop the run if `target`, the type a signature of an open type spells, is or contains a type
    /// CoreCLR's class loader refuses, for which reading the signature is a `TypeLoadException`: an instantiation
    /// with an argument no instantiation admits (`List&lt;T*&gt;`), one whose arguments break its
    /// definition's constraints, or a byref or pointer to a byref. No compiler emits one, except by
    /// compiling against a different version of the assembly that declares the type.
    ///
    /// An array over an open value type too large for an array element is not refused: PawPrint cannot
    /// size one, and refusing every open value type would refuse `Dictionary&lt;,&gt;`'s own fields.
    let internal refuseUnloadable
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (state : IlMachineState)
        (target : RuntimeTypeHandleTarget)
        : IlMachineState
        =
        // One target can stand in several positions, at every level, so each is examined once.
        let visited = HashSet<RuntimeTypeHandleTarget> HashIdentity.Reference

        let checkInstantiation
            (state : IlMachineState)
            (definition : ResolvedTypeIdentity)
            (arguments : RuntimeTypeHandleTarget list)
            : IlMachineState
            =
            match NativeRuntimeTypeHelpers.malformedInstantiationArgument baseClassTypes state arguments with
            | Some (index, malformed) ->
                failwith
                    $"TODO: %s{operation}: a signature instantiates %O{definition} with a %O{malformed} as argument %i{index}, where CoreCLR throws TypeLoadException; that exception is not raised in the guest"
            | None ->

            let typeInfo =
                (state.TypeSystem._LoadedAssemblies.ByDefinitionName definition.AssemblyFullName)
                    .TypeDefs.[definition.TypeDefinition.Get]

            match
                NativeRuntimeTypeHelpers.validateConstraints loggerFactory baseClassTypes state typeInfo arguments
            with
            | state, None -> state
            | _, Some violation ->
                failwith
                    $"TODO: %s{operation}: a signature instantiates %s{typeInfo.Namespace}.%s{typeInfo.Name} with an argument that violates the constraints of its type parameter '%s{violation.Parameter.Name}', where CoreCLR throws TypeLoadException; that exception is not raised in the guest"

        // A closed type was checked when it was concretised, except for its constraints.
        let visitedClosed = HashSet<ConcreteTypeHandle> ()

        let rec checkClosed (state : IlMachineState) (handle : ConcreteTypeHandle) : IlMachineState =
            if not (visitedClosed.Add handle) then
                state
            else

            match handle with
            | ConcreteTypeHandle.Byref element
            | ConcreteTypeHandle.Pointer element
            | ConcreteTypeHandle.OneDimArrayZero element
            | ConcreteTypeHandle.Array (element, _) -> checkClosed state element
            | ConcreteTypeHandle.FunctionPointer signature ->
                let state = List.fold checkClosed state signature.ParameterTypes

                match signature.ReturnType with
                | MethodReturnType.Void -> state
                | MethodReturnType.Returns returned -> checkClosed state returned
            | ConcreteTypeHandle.Continuation _ -> state
            | ConcreteTypeHandle.Concrete _ ->
                let typeSystem, verdict =
                    ConstraintSatisfaction.classConstraints
                        loggerFactory
                        state.DotnetRuntimeDirs
                        baseClassTypes
                        state.TypeSystem
                        handle

                let state = state.WithTypeSystem typeSystem

                let describe () : string =
                    AllConcreteTypes.describe state.TypeSystem._LoadedAssemblies state.TypeSystem.ConcreteTypes handle

                match BindingStop.bound verdict with
                | ConstraintVerdict.Satisfied -> ()
                | ConstraintVerdict.Violated violation ->
                    failwith
                        $"TODO: %s{operation}: a signature spells %s{describe ()}, whose argument %i{violation.Parameter} violates the constraints of its type parameter, where CoreCLR throws TypeLoadException; that exception is not raised in the guest"
                | ConstraintVerdict.Undecided (parameter, _) ->
                    failwith
                        $"TODO: %s{operation}: a signature spells %s{describe ()}, whose argument %i{parameter} is abstract and constrained to an interface with abstract static methods; CoreCLR also asks whether the argument implements them, which PawPrint does not model"

                match AllConcreteTypes.lookup handle state.TypeSystem.ConcreteTypes with
                | Some concrete -> Seq.fold checkClosed state concrete.Generics
                | None -> failwith $"BUG: %s{operation}: %O{handle} is not registered"

        let rec go (state : IlMachineState) (target : RuntimeTypeHandleTarget) : IlMachineState =
            if not (visited.Add target) then
                state
            else

            let state =
                match target with
                | RuntimeTypeHandleTarget.Closed handle -> checkClosed state handle
                | RuntimeTypeHandleTarget.OpenConstructed (definition, arguments) ->
                    checkInstantiation state definition arguments
                | RuntimeTypeHandleTarget.Composite ((CompositeShape.Byref | CompositeShape.Pointer) as shape, element) when
                    RuntimeTypeHandleTarget.isByref element
                    ->
                    failwith
                        $"TODO: %s{operation}: a signature spells a %O{shape} to a byref, where CoreCLR throws TypeLoadException; that exception is not raised in the guest"
                | _ -> state

            List.fold go state target.Parts

        go state target

    /// The `RuntimeType` reflection hands back for `fieldInfo`'s type, as a field of `declaringType`.
    let private runtimeTypeOfFieldSignature
        (ctx : NativeCallContext)
        (operation : string)
        (assembly : DumpedAssembly)
        (fieldInfo : FieldInfo<GenericParamFromMetadata, TypeDefn>)
        (declaringType : RuntimeTypeHandleTarget)
        (state : IlMachineState)
        : ManagedHeapAddress * IlMachineState
        =
        let state, fieldType =
            ReflectedFieldType.ofField
                ctx.LoggerFactory
                ctx.BaseClassTypes
                operation
                state
                assembly
                fieldInfo
                declaringType

        let state =
            match declaringType with
            | RuntimeTypeHandleTarget.Closed _ -> state
            | _ -> refuseUnloadable ctx.LoggerFactory ctx.BaseClassTypes operation state fieldType

        IlMachineState.getOrAllocateType ctx.LoggerFactory ctx.BaseClassTypes fieldType state

    /// The type in whose context a `Signature` resolves its blob when no method handle is
    /// involved: CoreCLR builds the `SigTypeContext` from `_declaringType`
    /// (`SigTypeContext::InitTypeContext(declType)`, runtimehandles.cpp), *not* from the definition
    /// that owns the blob — so a literal on `Foo&lt;int&gt;` sees `int` for `VAR 0`.
    let private declaringTypeOfSignature
        (operation : string)
        (state : IlMachineState)
        (signatureObj : AllocatedNonArrayObject)
        : RuntimeTypeHandleTarget
        =
        let declaringTypeFieldId =
            IlMachineState.requiredOwnInstanceFieldId state signatureObj.ConcreteType "_declaringType"

        let declaringTypeAddr =
            match AllocatedNonArrayObject.DereferenceFieldById declaringTypeFieldId signatureObj with
            | CliType.ObjectRef (Some addr) -> addr
            | CliType.ObjectRef None ->
                // CoreCLR asserts `!declType.IsNull()`: every managed constructor sets
                // `_declaringType` before calling in.
                failwith
                    $"%s{operation}: Signature._declaringType was null; the field-backed slice always carries a declaring RuntimeType"
            | other ->
                failwith $"%s{operation}: expected RuntimeType ObjectRef in Signature._declaringType, got %O{other}"

        let declaringTypeObj = ManagedHeap.get declaringTypeAddr state.ManagedHeap

        let handleFieldId =
            IlMachineState.requiredOwnInstanceFieldId state declaringTypeObj.ConcreteType "m_handle"

        match
            AllocatedNonArrayObject.DereferenceFieldById handleFieldId declaringTypeObj
            |> CliType.unwrapPrimitiveLike
        with
        | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.TypeHandlePtr target)) -> target
        | other -> failwith $"%s{operation}: expected TypeHandlePtr in RuntimeType.m_handle, got %O{other}"

    let private runtimeTypeForField
        (ctx : NativeCallContext)
        (operation : string)
        (signatureAddr : ManagedHeapAddress)
        (fieldHandle : FieldHandle)
        (state : IlMachineState)
        : ManagedHeapAddress * IlMachineState
        =
        let assembly, fieldInfo = FieldRvaData.fieldForHandle operation fieldHandle state

        // Not the handle's own declaring type, which may be a canonical form that does not say what
        // the field's `!i` denotes.
        let declaringType =
            ManagedHeap.get signatureAddr state.ManagedHeap
            |> declaringTypeOfSignature operation state

        runtimeTypeOfFieldSignature ctx operation assembly fieldInfo declaringType state

    /// Populate the Signature object's `_returnTypeORfieldType`, `_sig` and `_csig`
    /// for the field-backed path. The constructor caller supplies `_declaringType`
    /// directly, so this helper only needs to fill in the runtime-derived fields.
    /// `_sig` is set to a managed byref over the field's COR signature blob bytes
    /// in the assembly metadata, and `_csig` to the blob length, mirroring CoreCLR's
    /// `pFieldDesc->GetSig(&_sig, &_csig)`. Returns the updated machine state.
    ///
    /// The calling-convention field is deliberately left alone. CoreCLR's FIELD arm
    /// (`Signature_Init`, runtimehandles.cpp) is `msig.NextArgNormalized(); SetReturnType(...)` —
    /// only the `else` branch, for method-shaped blobs, calls `SetCallingConvention`. A
    /// field-backed `Signature` therefore keeps the zero its freshly-allocated object was born
    /// with, and the handle-backed and raw-blob paths (which share CoreCLR's common tail) agree.
    let private fillFieldSignature
        (ctx : NativeCallContext)
        (operation : string)
        (signatureAddr : ManagedHeapAddress)
        (fieldHandle : FieldHandle)
        (returnTypeFieldName : string)
        (sigFieldName : string)
        (csigFieldName : string)
        (state : IlMachineState)
        : IlMachineState
        =
        let fieldTypeAddr, state =
            runtimeTypeForField ctx operation signatureAddr fieldHandle state

        let state =
            setSignatureField state signatureAddr returnTypeFieldName (CliType.ObjectRef (Some fieldTypeAddr))

        let assembly, _fieldInfo = FieldRvaData.fieldForHandle operation fieldHandle state

        let peByteRange =
            IlMachineState.peByteRangeForFieldSignatureBlob assembly (fieldHandle.GetFieldDefinitionHandle().Get)

        let state, sigPointer =
            IlMachineState.peByteRangePointer ctx.LoggerFactory ctx.BaseClassTypes peByteRange state

        let state =
            setSignatureField
                state
                signatureAddr
                sigFieldName
                (CliType.RuntimePointer (CliRuntimePointer.Managed sigPointer))

        let state =
            setSignatureField
                state
                signatureAddr
                csigFieldName
                (CliType.Numeric (CliNumericType.Int32 peByteRange.Size))

        state

    /// Populate a Signature built from a raw COR signature blob pointer with no field or method
    /// handle — CoreCLR's `Signature_Init` with `pMethodDesc == NULL && pFieldDesc == NULL`, which
    /// the `new Signature(void*, int, RuntimeType)` constructor produces. `MdFieldInfo.FieldType` is
    /// the only reachable caller: a literal field has no `FieldDesc`, so it is reflected over from
    /// metadata tokens alone.
    ///
    /// A reflected field type cannot disagree with the one the machine uses: the field's type is
    /// derived from the same source the interpreter binds field access against, and (for instance)
    /// an enum-typed field reports the enum, not its underlying type.
    let private fillRawFieldBlobSignature
        (ctx : NativeCallContext)
        (operation : string)
        (signatureAddr : ManagedHeapAddress)
        (peByteRange : PeByteRangePointer)
        (pCorSig : CliType)
        (cCorSig : int)
        (returnTypeFieldName : string)
        (sigFieldName : string)
        (csigFieldName : string)
        (state : IlMachineState)
        : IlMachineState
        =
        let fieldHandle =
            match peByteRange.Source with
            | PeByteRangePointerSource.FieldSignatureBlob field -> field.Get
            | other ->
                // A method-signature blob cannot arrive here: every managed `Signature` constructor
                // that has a method passes the *handle*, and CoreCLR overwrites the blob from it.
                // A *property*-signature blob could — `RuntimePropertyInfo.Signature` uses the
                // handle-less constructor, and `MetadataImport.GetPropertyProps` mints such blobs —
                // but PROPERTY signatures are not yet parsed (see `resolveSignatureBlobHandle`).
                failwith
                    $"TODO: %s{operation} on a raw %O{other} blob is not implemented; only FieldDef signature blobs reach the handle-less constructor today"

        // CoreCLR trusts the caller's cCorSig, but every caller derives it from the same
        // `ConstArray` whose pointer this is, so a disagreement means a PawPrint bug rather than a
        // malformed image. `Signature_GetCustomModifiersAtOffset` already refuses a `_csig` that
        // does not match its blob; agreeing here keeps the two from disagreeing about one Signature.
        if cCorSig <> peByteRange.Size then
            failwith
                $"%s{operation}: cCorSig %d{cCorSig} does not match the %d{peByteRange.Size}-byte signature blob it points at (%O{peByteRange})"

        let assembly =
            state.LoadedAssembly peByteRange.AssemblyFullName
            |> Option.defaultWith (fun () ->
                failwith $"%s{operation}: signature blob references unloaded assembly %s{peByteRange.AssemblyFullName}"
            )

        let mutable fieldInfo =
            Unchecked.defaultof<FieldInfo<GenericParamFromMetadata, TypeDefn>>

        if not (assembly.Fields.TryGetValue (fieldHandle, &fieldInfo)) then
            failwith $"%s{operation}: FieldDef %O{fieldHandle} was not present in %s{peByteRange.AssemblyFullName}"

        let signatureObj = ManagedHeap.get signatureAddr state.ManagedHeap

        // CoreCLR skips the whole type-derivation block when `_returnTypeORfieldType` is already
        // set, which serves the `DynamicMethod` constructor's pre-filled Signature. PawPrint
        // declares dynamic code unsupported, so that shape cannot arrive; refuse it rather than
        // silently overwrite what a caller had put there.
        let returnTypeFieldId =
            IlMachineState.requiredOwnInstanceFieldId state signatureObj.ConcreteType returnTypeFieldName

        match AllocatedNonArrayObject.DereferenceFieldById returnTypeFieldId signatureObj with
        | CliType.ObjectRef None -> ()
        | already ->
            failwith
                $"%s{operation}: Signature.%s{returnTypeFieldName} was already %O{already}; CoreCLR's pre-filled path serves DynamicMethod, which PawPrint does not support"

        let declaringType = declaringTypeOfSignature operation state signatureObj

        // The blob is not re-parsed. `pCorSig` carries its own provenance — it is the pointer
        // `MetadataImport.GetSigOfFieldDef` handed back, a PE byte range naming the FieldDef — so the
        // field's type comes from the `FieldInfo.Signature` PawPrint already parsed, read in the
        // context of `_declaringType`. That is the same source the interpreter binds field access
        // against, so a reflected field type cannot disagree with the one the machine uses; a second,
        // byte-level decoder could. CoreCLR reaches the same answer by a different route:
        // `MetaSig::NextArgNormalized` computes a *normalised* element type but the FIELD arm discards
        // it, taking the type from `GetLastTypeHandleThrowing()` on the raw signature position, so
        // (for instance) an enum-typed field reports the enum, not its underlying type.
        let fieldTypeAddr, state =
            runtimeTypeOfFieldSignature ctx operation assembly fieldInfo declaringType state

        let state =
            setSignatureField state signatureAddr returnTypeFieldName (CliType.ObjectRef (Some fieldTypeAddr))

        // `_sig` and `_csig` are the caller's own arguments, verbatim, as CoreCLR assigns them. That
        // keeps the blob's provenance intact for the later byte-level readers
        // (`GetParameterOffsetInternal`, `Signature_GetCustomModifiersAtOffset`).
        let state = setSignatureField state signatureAddr sigFieldName pCorSig

        setSignatureField state signatureAddr csigFieldName (CliType.Numeric (CliNumericType.Int32 cCorSig))

    /// ECMA II.23.2.3 calling-convention low nibble values that a *method* signature can carry.
    let private callingConventionVarArg : int = 0x5

    /// The managed `CallingConventions` bits CoreCLR's `SignatureNative::SetCallingConvention`
    /// (runtimehandles.h:455) derives from the raw ECMA calling-convention byte. Note that this
    /// is a translation, not the raw byte: `CallingConventions.Standard` is 0x1 while
    /// `IMAGE_CEE_CS_CALLCONV_DEFAULT` is 0x0.
    let private callConvStandard : int = 0x1
    let private callConvVarArgs : int = 0x2
    let private callConvHasThis : int = 0x20
    let private callConvExplicitThis : int = 0x40

    let private managedCallingConventionOfHeader (operation : string) (header : SignatureHeader) : int =
        // CoreCLR dispatches on the blob's own calling convention, not on which handle it was
        // given, so a FIELD-shaped blob reached from a method handle would take the *field* arm
        // there. No MethodDef or Property row can carry one; assert rather than silently reporting
        // Standard.
        //
        // Property is admitted alongside Method because CoreCLR's non-FIELD branch is what a
        // PROPERTY blob takes, and `SetCallingConvention` reads only the VARARG / HASTHIS /
        // EXPLICITTHIS bits — none of which distinguish the two.
        match header.Kind with
        | SignatureKind.Method
        | SignatureKind.Property -> ()
        | other ->
            failwith
                $"%s{operation}: signature blob has signature kind %O{other}, not Method or Property; only those reach the calling-convention translation"

        let baseBits =
            if int header.CallingConvention = callingConventionVarArg then
                callConvVarArgs
            else
                callConvStandard

        let withThis =
            if header.IsInstance then
                baseBits ||| callConvHasThis
            else
                baseBits

        if header.HasExplicitThis then
            withThis ||| callConvExplicitThis
        else
            withThis

    /// What a custom modifier's `!i`, or its `!!i`, is read as: the runtime types the signature's
    /// context supplies, or, where the context supplies its own variables, why a modifier naming
    /// one is refused. A modifier naming no variable of that kind needs neither.
    [<RequireQualifiedAccess>]
    type private ModifierArguments =
        | Supplied of ImmutableArray<ConcreteTypeHandle>
        | Open of refusal : string

    /// Populate the Signature object's `_returnTypeORfieldType`, `_arguments`, `_sig`, `_csig`,
    /// `_pMethod` and calling-convention fields for the method-backed path, mirroring CoreCLR's
    /// `Signature_Init` (runtimehandles.cpp:1585) when `pMethodDesc != NULL`. `_declaringType` is
    /// supplied by the managed constructor, so this helper only fills the runtime-derived fields.
    ///
    /// A method's reflected parameter types cannot disagree with the types the interpreter binds
    /// calls against. `_sig`/`_csig` still point at the blob, because the byte-level readers
    /// (`GetParameterOffsetInternal`, `Signature_GetCustomModifiersAtOffset`,
    /// `Signature_AreEqual`) work from the bytes.
    let private fillMethodSignature
        (ctx : NativeCallContext)
        (operation : string)
        (signatureAddr : ManagedHeapAddress)
        (methodHandleArg : CliType)
        (state : IlMachineState)
        : IlMachineState
        =
        let context =
            NativeRuntimeMethodHandle.resolveMetadataIdentityFromArg operation state methodHandleArg
            |> ReflectedMethodContext.ofIdentity operation state

        let assembly = context.Assembly
        let methodInfo = context.Method
        let identity = context.Identity
        let environment = ReflectedMethodContext.environment operation context

        // The types come from PawPrint's already-parsed `MethodInfo.Signature` rather than from a
        // second parse of the COR blob, which is what makes the reflected parameter types agree
        // with the types the interpreter binds calls against.
        //
        // One path for every combination of the two axes. The walk decides per element whether it
        // closes -- which it must, because a single signature can hold both `List<!0>` (closed
        // under an instantiated declaring type) and `!!0` (still a variable).
        let resolve (state : IlMachineState) (defn : TypeDefn) : IlMachineState * RuntimeTypeHandleTarget =
            ReflectedTypeTarget.reflectedTypeTarget
                ctx.LoggerFactory
                ctx.BaseClassTypes
                operation
                $"the signature of %s{methodInfo.Name}"
                assembly
                environment
                state
                defn

        // CoreCLR takes the return type from `msig.GetRetTypeHandleThrowing()`, which for a void
        // return is `System.Void`'s TypeHandle rather than a null one.
        let state, returnTypeTarget =
            match methodInfo.Signature.ReturnType with
            | MethodReturnType.Void ->
                let state, _, voidHandle =
                    NativeRuntimeTypeHelpers.concretizeNonGenericCorelibType
                        ctx.LoggerFactory
                        ctx.BaseClassTypes
                        state
                        "System"
                        "Void"

                state, RuntimeTypeHandleTarget.Closed voidHandle
            | MethodReturnType.Returns ret -> resolve state ret

        let returnTypeAddr, state =
            IlMachineState.getOrAllocateType ctx.LoggerFactory ctx.BaseClassTypes returnTypeTarget state

        let state =
            setSignatureField state signatureAddr "_returnTypeORfieldType" (CliType.ObjectRef (Some returnTypeAddr))

        let state =
            setSignatureField
                state
                signatureAddr
                "_managedCallingConventionAndArgIteratorFlags"
                (CliType.Numeric (
                    CliNumericType.Int32 (managedCallingConventionOfHeader operation methodInfo.Signature.Header.Get)
                ))

        // CoreCLR allocates the `_arguments` array unconditionally -- `AllocateSzArray(arrayHandle,
        // nArgs)` with nArgs possibly 0 -- and the managed `Signature.Arguments` getter asserts it
        // is non-null, so a nullary method must still get an empty array rather than null.
        let state, _, runtimeTypeElementHandle =
            NativeRuntimeTypeHelpers.concretizeNonGenericCorelibType
                ctx.LoggerFactory
                ctx.BaseClassTypes
                state
                "System"
                "RuntimeType"

        // CoreCLR sizes `_arguments` with `msig.NumFixedArgs()`, i.e. the parameters before any
        // VARARG sentinel. A MethodDef signature never carries a sentinel -- only a call site's
        // MemberRef does -- so the two counts coincide here; assert it rather than assume it,
        // because if they ever diverge we would silently publish the optional parameters as fixed.
        let parameterTypes = methodInfo.Signature.ParameterTypes

        if List.length parameterTypes <> methodInfo.Signature.RequiredParameterCount then
            failwith
                $"%s{operation}: method %s{methodInfo.Name} has %d{List.length parameterTypes} parameter types but %d{methodInfo.Signature.RequiredParameterCount} required parameters; a MethodDef signature was not expected to carry a VARARG sentinel"

        let arrayAddr, state =
            IlMachineState.allocateArray
                (ConcreteTypeHandle.OneDimArrayZero runtimeTypeElementHandle)
                (fun () -> CliType.ObjectRef None)
                (List.length parameterTypes)
                state

        let state =
            ((state, 0), parameterTypes)
            ||> List.fold (fun (state, index) parameterType ->
                let state, parameterTarget = resolve state parameterType

                let addr, state =
                    IlMachineState.getOrAllocateType ctx.LoggerFactory ctx.BaseClassTypes parameterTarget state

                let state =
                    IlMachineState.setArrayValue arrayAddr (CliType.ObjectRef (Some addr)) index state

                state, index + 1
            )
            |> fst

        let state =
            setSignatureField state signatureAddr "_arguments" (CliType.ObjectRef (Some arrayAddr))

        let peByteRange =
            IlMachineState.peByteRangeForMethodSignatureBlob assembly (identity.GetMethodDefinitionHandle().Get)

        let state, sigPointer =
            IlMachineState.peByteRangePointer ctx.LoggerFactory ctx.BaseClassTypes peByteRange state

        let state =
            setSignatureField state signatureAddr "_sig" (CliType.RuntimePointer (CliRuntimePointer.Managed sigPointer))

        let state =
            setSignatureField state signatureAddr "_csig" (CliType.Numeric (CliNumericType.Int32 peByteRange.Size))

        setSignatureField state signatureAddr "_pMethod" methodHandleArg

    /// Populate a method-backed `Signature` for one of an array type's synthesised methods, which
    /// CoreCLR's `Signature_Init` reads from the signature `ArrayClass::GenerateArrayAccessorCallSig`
    /// (vm/array.cpp:69) wrote when it built the array's MethodTable: its formal `!0` read as the
    /// array's element type, every index or length an `int32`.
    ///
    /// `_sig` is left null and `_csig` zero, where CoreCLR's point at that generated blob: PawPrint
    /// keeps no blob for these methods, only the decoded signature. The byte-level readers
    /// (`GetParameterOffsetInternal`, `Signature_GetCustomModifiersAtOffset`) therefore refuse such a
    /// `Signature`; the generated blob has no custom modifiers for them to find.
    let private fillArrayMethodSignature
        (ctx : NativeCallContext)
        (signatureAddr : ManagedHeapAddress)
        (methodHandleArg : CliType)
        (arrayMethod : ArrayMethodIdentity)
        (state : IlMachineState)
        : IlMachineState
        =
        let operation = "Signature_Init"

        let state, _, int32Handle =
            NativeRuntimeTypeHelpers.concretizeNonGenericCorelibType
                ctx.LoggerFactory
                ctx.BaseClassTypes
                state
                "System"
                "Int32"

        let signature =
            ArrayAccessor.signatureOn int32Handle (arrayMethod.GetArrayType ()) (arrayMethod.GetAccessor ())

        // As for a metadata method: a void return is `System.Void`'s type, not null.
        let state, returnTypeHandle =
            match signature.ReturnType with
            | MethodReturnType.Void ->
                let state, _, voidHandle =
                    NativeRuntimeTypeHelpers.concretizeNonGenericCorelibType
                        ctx.LoggerFactory
                        ctx.BaseClassTypes
                        state
                        "System"
                        "Void"

                state, voidHandle
            | MethodReturnType.Returns ret -> state, ret

        let returnTypeAddr, state =
            IlMachineState.getOrAllocateType
                ctx.LoggerFactory
                ctx.BaseClassTypes
                (RuntimeTypeHandleTarget.Closed returnTypeHandle)
                state

        let state =
            setSignatureField state signatureAddr "_returnTypeORfieldType" (CliType.ObjectRef (Some returnTypeAddr))

        let state =
            setSignatureField
                state
                signatureAddr
                "_managedCallingConventionAndArgIteratorFlags"
                (CliType.Numeric (
                    CliNumericType.Int32 (managedCallingConventionOfHeader operation signature.Header.Get)
                ))

        let state, _, runtimeTypeElementHandle =
            NativeRuntimeTypeHelpers.concretizeNonGenericCorelibType
                ctx.LoggerFactory
                ctx.BaseClassTypes
                state
                "System"
                "RuntimeType"

        let arrayAddr, state =
            IlMachineState.allocateArray
                (ConcreteTypeHandle.OneDimArrayZero runtimeTypeElementHandle)
                (fun () -> CliType.ObjectRef None)
                signature.ParameterTypes.Length
                state

        let state =
            ((state, 0), signature.ParameterTypes)
            ||> List.fold (fun (state, index) parameterType ->
                let addr, state =
                    IlMachineState.getOrAllocateType
                        ctx.LoggerFactory
                        ctx.BaseClassTypes
                        (RuntimeTypeHandleTarget.Closed parameterType)
                        state

                IlMachineState.setArrayValue arrayAddr (CliType.ObjectRef (Some addr)) index state, index + 1
            )
            |> fst

        let state =
            setSignatureField state signatureAddr "_arguments" (CliType.ObjectRef (Some arrayAddr))

        let state =
            setSignatureField state signatureAddr "_sig" (CliType.RuntimePointer (CliRuntimePointer.Verbatim 0L))

        let state =
            setSignatureField state signatureAddr "_csig" (CliType.Numeric (CliNumericType.Int32 0))

        setSignatureField state signatureAddr "_pMethod" methodHandleArg

    /// Populate a Signature built from a raw PropertySig blob (ECMA-335 II.23.2.5), which is what
    /// `RuntimePropertyInfo.Signature` produces: it uses the handle-less
    /// `new Signature(void*, int, RuntimeType)` constructor, passing the blob
    /// `MetadataImport.GetPropertyProps` handed back.
    ///
    /// CoreCLR reaches this through `Signature_Init`'s non-FIELD branch, so the property's type
    /// lands in `_returnTypeORfieldType` and its index parameters in `_arguments`, exactly as a
    /// method's return and parameter types would.
    let private fillPropertyBlobSignature
        (ctx : NativeCallContext)
        (operation : string)
        (signatureAddr : ManagedHeapAddress)
        (peByteRange : PeByteRangePointer)
        (pCorSig : CliType)
        (cCorSig : int)
        (propertyHandle : PropertyDefinitionHandle)
        (state : IlMachineState)
        : IlMachineState
        =
        let assembly =
            state.LoadedAssembly peByteRange.AssemblyFullName
            |> Option.defaultWith (fun () ->
                failwith $"%s{operation}: signature blob references unloaded assembly %s{peByteRange.AssemblyFullName}"
            )

        // As on the field path: every caller derives `cCorSig` from the same `ConstArray` whose
        // pointer this is, so a disagreement is a PawPrint bug rather than a malformed image.
        if cCorSig <> peByteRange.Size then
            failwith
                $"%s{operation}: cCorSig %d{cCorSig} does not match the %d{peByteRange.Size}-byte signature blob it points at (%O{peByteRange})"

        let signatureObj = ManagedHeap.get signatureAddr state.ManagedHeap

        // CoreCLR skips the type-derivation block entirely when `_returnTypeORfieldType` is already
        // set, which serves the `DynamicMethod` constructor's pre-filled Signature. PawPrint
        // declares dynamic code unsupported, so refuse that shape rather than overwrite it.
        let returnTypeFieldId =
            IlMachineState.requiredOwnInstanceFieldId state signatureObj.ConcreteType "_returnTypeORfieldType"

        match AllocatedNonArrayObject.DereferenceFieldById returnTypeFieldId signatureObj with
        | CliType.ObjectRef None -> ()
        | already ->
            failwith
                $"%s{operation}: Signature._returnTypeORfieldType was already %O{already}; CoreCLR's pre-filled path serves DynamicMethod, which PawPrint does not support"

        // `SigTypeContext::InitTypeContext(declType, &typeContext)` (runtimehandles.cpp:1647): the
        // declaring type's class instantiation, and no method instantiation at all.
        let mdReader = assembly.PeReader.GetMetadataReader ()

        let declaringContext =
            declaringTypeOfSignature operation state signatureObj
            |> DeclaringTypeContext.ofTarget operation state

        let environment =
            // The type's arguments are what the signature's `!i` will be read as, so the definition they
            // instantiate has to be the one that declares this Property row.
            let definition = DeclaringTypeContext.definition declaringContext

            let declaresProperty =
                definition.AssemblyFullName = assembly.DefinitionFullName
                && (mdReader.GetTypeDefinition definition.TypeDefinition.Get).GetProperties ()
                   |> Seq.contains propertyHandle

            if not declaresProperty then
                failwith
                    $"%s{operation}: Signature._declaringType is an instantiation of %O{definition}, which does not declare the property %O{propertyHandle} of %s{assembly.DefinitionFullName}"

            DeclaringTypeContext.environment
                assembly.TypeDefs.[definition.TypeDefinition.Get].Generics.Length
                declaringContext

        let decoded =
            PropertySignatureDecoding.decode
                assembly.ThisAssemblyDefinition
                mdReader
                (mdReader.GetPropertyDefinition propertyHandle).Signature

        // Custom modifiers need no stripping here: the walk drops them, because runtime type identity
        // follows the unmodified type. So a `ref readonly int` property reports `Int32&`, as
        // `MetaSig`'s type handles do.
        let resolve (state : IlMachineState) (defn : TypeDefn) : IlMachineState * RuntimeTypeHandleTarget =
            ReflectedTypeTarget.reflectedTypeTarget
                ctx.LoggerFactory
                ctx.BaseClassTypes
                operation
                $"the signature of property %O{propertyHandle}"
                assembly
                environment
                state
                defn
            |> fun (state, target) ->
                match declaringContext with
                | DeclaringTypeContext.Instantiation _ -> state, target
                | DeclaringTypeContext.Definition _
                | DeclaringTypeContext.OpenConstruction _ ->
                    refuseUnloadable ctx.LoggerFactory ctx.BaseClassTypes operation state target, target

        let state, propertyType = resolve state decoded.ReturnType

        let propertyTypeAddr, state =
            IlMachineState.getOrAllocateType ctx.LoggerFactory ctx.BaseClassTypes propertyType state

        let state =
            setSignatureField state signatureAddr "_returnTypeORfieldType" (CliType.ObjectRef (Some propertyTypeAddr))

        let state =
            setSignatureField
                state
                signatureAddr
                "_managedCallingConventionAndArgIteratorFlags"
                (CliType.Numeric (CliNumericType.Int32 (managedCallingConventionOfHeader operation decoded.Header)))

        // A PropertySig admits no VARARG calling convention and so no sentinel, which is why
        // `NumFixedArgs` and the declared parameter count coincide. Assert it rather than assume:
        // if they ever diverged we would publish optional parameters as fixed.
        if decoded.ParameterTypes.Length <> decoded.RequiredParameterCount then
            failwith
                $"%s{operation}: PropertySig for %O{propertyHandle} has %d{decoded.ParameterTypes.Length} parameter types but %d{decoded.RequiredParameterCount} required parameters; a PropertySig was not expected to carry a VARARG sentinel"

        let state, _, runtimeTypeElementHandle =
            NativeRuntimeTypeHelpers.concretizeNonGenericCorelibType
                ctx.LoggerFactory
                ctx.BaseClassTypes
                state
                "System"
                "RuntimeType"

        // Allocated unconditionally, as CoreCLR's `AllocateSzArray(arrayHandle, nArgs)` is: the
        // managed `Signature.Arguments` getter asserts non-null, so a non-indexer property must
        // still get an empty array rather than null.
        let arrayAddr, state =
            IlMachineState.allocateArray
                (ConcreteTypeHandle.OneDimArrayZero runtimeTypeElementHandle)
                (fun () -> CliType.ObjectRef None)
                decoded.ParameterTypes.Length
                state

        let state =
            ((state, 0), decoded.ParameterTypes)
            ||> Seq.fold (fun (state, index) parameterType ->
                let state, target = resolve state parameterType

                let addr, state =
                    IlMachineState.getOrAllocateType ctx.LoggerFactory ctx.BaseClassTypes target state

                IlMachineState.setArrayValue arrayAddr (CliType.ObjectRef (Some addr)) index state, index + 1
            )
            |> fst

        let state =
            setSignatureField state signatureAddr "_arguments" (CliType.ObjectRef (Some arrayAddr))

        // `_sig` and `_csig` are the caller's own arguments verbatim, as CoreCLR assigns them, so
        // the blob's provenance survives for the byte-level readers.
        let state = setSignatureField state signatureAddr "_sig" pCorSig

        setSignatureField state signatureAddr "_csig" (CliType.Numeric (CliNumericType.Int32 cCorSig))

    /// One side of `Signature_AreEqual`: the assembly owning the blob, and the blob decoded.
    ///
    /// `EqualsSig` is this QCall's only caller in the BCL, and it always passes two property
    /// signatures, so a Field- or Method-provenance blob is refused rather than guessed at.
    let private decodeSignatureOperand
        (operation : string)
        (state : IlMachineState)
        (side : string)
        (sigArg : CliType)
        (cSigArg : CliType)
        : DumpedAssembly * MethodSignature<TypeDefn>
        =
        let peByteRange =
            corSigPeByteRange operation sigArg
            |> Option.defaultWith (fun () ->
                failwith
                    $"%s{operation}: the %s{side} COR signature pointer was null; `Signature._sig` is populated by Signature_Init and is never null by the time two signatures are compared"
            )

        let cSig = NativeCall.int32Argument operation cSigArg

        if cSig <> peByteRange.Size then
            failwith
                $"%s{operation}: the %s{side} cSig %d{cSig} does not match the %d{peByteRange.Size}-byte signature blob it points at (%O{peByteRange})"

        let assembly =
            state.LoadedAssembly peByteRange.AssemblyFullName
            |> Option.defaultWith (fun () ->
                failwith
                    $"%s{operation}: the %s{side} signature blob references unloaded assembly %s{peByteRange.AssemblyFullName}"
            )

        let metadataReader = assembly.PeReader.GetMetadataReader ()

        match peByteRange.Source with
        | PeByteRangePointerSource.PropertySignatureBlob property ->
            let propertyDef = metadataReader.GetPropertyDefinition property.Get

            assembly,
            PropertySignatureDecoding.decode assembly.ThisAssemblyDefinition metadataReader propertyDef.Signature
        | other ->
            failwith
                $"TODO: %s{operation} on a %s{side} signature whose blob is %O{other}; `RuntimePropertyInfo.EqualsSig` is the only BCL caller and it compares two PropertySig blobs"

    let private areEqual (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer (ConcreteVoid state.TypeSystem.ConcreteTypes)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices",
                                                        "QCallTypeHandle",
                                                        leftHandleGenerics)
            ConcretePointer (ConcreteVoid state.TypeSystem.ConcreteTypes)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices",
                                                        "QCallTypeHandle",
                                                        rightHandleGenerics) ],
          MethodReturnType.Returns (CorelibType state.TypeSystem.ConcreteTypes ("", "BOOL", boolGenerics)) when
            leftHandleGenerics.IsEmpty
            && rightHandleGenerics.IsEmpty
            && boolGenerics.IsEmpty
            ->
            let operation = "Signature_AreEqual"

            if instruction.Arguments.Length <> 6 then
                failwith $"%s{operation}: expected six native arguments, got %d{instruction.Arguments.Length}"

            // The two QCallTypeHandle arguments are deliberately unread. CoreCLR passes each
            // signature's `_declaringType` only to reach `GetModule()` for token resolution, and
            // never as a `Substitution` — both of those are null. PawPrint's byte range already
            // names its owning assembly, so the declaring types carry nothing extra. Reading them
            // as generic arguments would rebuild exactly the substitution CoreCLR is refusing to
            // do, making a type parameter compare equal to whatever an instantiation supplies.

            let leftAssembly, left =
                decodeSignatureOperand operation state "first" instruction.Arguments.[0] instruction.Arguments.[1]

            let rightAssembly, right =
                decodeSignatureOperand operation state "second" instruction.Arguments.[3] instruction.Arguments.[4]

            let leftBytes = resolveSignatureBlob operation state instruction.Arguments.[0]
            let rightBytes = resolveSignatureBlob operation state instruction.Arguments.[3]

            let assemblies, areEqual =
                match
                    SignatureComparison.signaturesAreEqual
                        ctx.LoggerFactory
                        state.DotnetRuntimeDirs
                        operation
                        state.TypeSystem._LoadedAssemblies
                        leftAssembly
                        leftBytes
                        left
                        rightAssembly
                        rightBytes
                        right
                with
                | assemblies, Ok areEqual -> assemblies, areEqual
                | _, Error failure -> failwith (TypeBindingFailure.describe failure)

            let state = state.WithTypeSystem (state.TypeSystem.WithLoadedAssemblies assemblies)

            // Interop.BOOL is int32-backed, with FALSE = 0 and TRUE = 1.
            let state =
                IlMachineState.pushToEvalStack
                    (CliType.Numeric (CliNumericType.Int32 (if areEqual then 1 else 0)))
                    ctx.Thread
                    state

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "BOOL (void*, int, QCallTypeHandle, void*, int, QCallTypeHandle)"

    let private init (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices",
                                                        "ObjectHandleOnStack",
                                                        objectHandleGenerics)
            ConcretePointer (ConcreteVoid state.TypeSystem.ConcreteTypes)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            CorelibType state.TypeSystem.ConcreteTypes ("System", "RuntimeFieldHandleInternal", fieldHandleGenerics)
            CorelibType state.TypeSystem.ConcreteTypes ("System", "RuntimeMethodHandleInternal", methodHandleGenerics) ],
          MethodReturnType.Void when
            objectHandleGenerics.IsEmpty
            && fieldHandleGenerics.IsEmpty
            && methodHandleGenerics.IsEmpty
            ->
            // The managed constructor sets `_declaringType` before this call, so only the
            // runtime-derived fields are populated here.
            let operation = "Signature_Init"

            if instruction.Arguments.Length <> 5 then
                failwith $"%s{operation}: expected five native arguments, got %d{instruction.Arguments.Length}"

            let signaturePtr =
                NativeCall.objectHandleOnStackTarget operation state "_this" instruction.Arguments.[0]

            // ObjectHandleOnStack carries a managed byref to a slot that holds an object
            // reference; use the object-aware reader rather than the byte-view variant
            // (which rejects object references as not byte-addressable).
            let signatureValue =
                IlMachineState.readManagedByref
                    ctx.BaseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed signaturePtr)

            let signatureAddr =
                match signatureValue with
                | CliType.ObjectRef (Some addr) -> addr
                | CliType.ObjectRef None ->
                    failwith $"%s{operation}: ObjectHandleOnStack pointed to a null Signature reference"
                | other -> failwith $"%s{operation}: expected ObjectRef in ObjectHandleOnStack, got %O{other}"

            // CoreCLR's precedence is `if (pMethodDesc != NULL) ... else if (pFieldDesc != NULL)`,
            // then a caller-supplied raw blob. PawPrint classifies the inputs explicitly instead,
            // and refuses both-non-null: no managed `Signature` constructor passes both, so a value
            // arriving that way would be a PawPrint bug, and silently preferring one would hide it.
            let methodHandle =
                MethodHandleResolution.methodHandleIdOfRuntimeMethodHandleInternal operation instruction.Arguments.[4]

            let fieldHandle =
                NativeRuntimeFieldHandle.fieldHandleOfRuntimeFieldHandleInternal
                    operation
                    state
                    instruction.Arguments.[3]

            let state =
                match methodHandle, fieldHandle with
                | Some _, Some fieldHandle ->
                    failwith
                        $"%s{operation}: got both a field handle and a method handle (field %O{fieldHandle}, methodHandle=%O{instruction.Arguments.[4]}); no managed Signature constructor supplies both"
                | Some _, None ->
                    // CoreCLR overwrites the caller's blob from the handle, so a handle-backed call
                    // must not also carry one.
                    requireNullCorSig operation instruction.Arguments.[1] instruction.Arguments.[2]

                    match
                        MethodHandleResolution.resolveMethodHandleFromArg operation state instruction.Arguments.[4]
                    with
                    | MethodHandle.FromArray arrayMethod ->
                        fillArrayMethodSignature ctx signatureAddr instruction.Arguments.[4] arrayMethod state
                    | MethodHandle.FromMetadata _
                    | MethodHandle.FromDynamic _ ->
                        fillMethodSignature ctx operation signatureAddr instruction.Arguments.[4] state
                | None, Some fieldHandle ->
                    requireNullCorSig operation instruction.Arguments.[1] instruction.Arguments.[2]

                    fillFieldSignature
                        ctx
                        operation
                        signatureAddr
                        fieldHandle
                        "_returnTypeORfieldType"
                        "_sig"
                        "_csig"
                        state
                | None, None ->
                    // Handle-less: the blob itself is the input. This is
                    // `new Signature(void*, int, RuntimeType)`, whose callers are
                    // `MdFieldInfo.FieldType` and `RuntimePropertyInfo.Signature`. CoreCLR then
                    // dispatches on the blob's own calling convention; PawPrint dispatches on the
                    // byte range's provenance, which says the same thing and says it without
                    // re-reading the bytes.
                    match corSigPeByteRange operation instruction.Arguments.[1] with
                    | Some peByteRange ->
                        let cCorSig = NativeCall.int32Argument operation instruction.Arguments.[2]

                        match peByteRange.Source with
                        | PeByteRangePointerSource.PropertySignatureBlob property ->
                            fillPropertyBlobSignature
                                ctx
                                operation
                                signatureAddr
                                peByteRange
                                instruction.Arguments.[1]
                                cCorSig
                                property.Get
                                state
                        | _ ->
                            // Every other provenance is rejected inside this helper, which names
                            // the ones it accepts.
                            fillRawFieldBlobSignature
                                ctx
                                operation
                                signatureAddr
                                peByteRange
                                instruction.Arguments.[1]
                                cCorSig
                                "_returnTypeORfieldType"
                                "_sig"
                                "_csig"
                                state
                    | None ->
                        // CoreCLR asserts `pCorSig != NULL && cCorSig > 0` once both handles are
                        // null, so there is nothing left to derive a signature from.
                        failwith
                            $"%s{operation}: no field handle, no method handle, and a null pCorSig (cCorSig=%O{instruction.Arguments.[2]}); there is nothing to build a signature from"

            NativeHandlerResult.completed state
        | _ ->
            NativeCall.refuseDeclaration
                ctx
                "void (ObjectHandleOnStack, void*, int, RuntimeFieldHandleInternal, RuntimeMethodHandleInternal)"

    let private getCustomModifiersAtOffset (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices",
                                                        "ObjectHandleOnStack",
                                                        sigObjGenerics)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            CorelibType state.TypeSystem.ConcreteTypes ("", "BOOL", boolGenerics)
            CorelibType state.TypeSystem.ConcreteTypes ("System.Runtime.CompilerServices",
                                                        "ObjectHandleOnStack",
                                                        resultGenerics) ],
          MethodReturnType.Void when sigObjGenerics.IsEmpty && boolGenerics.IsEmpty && resultGenerics.IsEmpty ->
            // CoreCLR's Signature_GetCustomModifiersAtOffset (runtimehandles.cpp:1461)
            // walks the field/method signature blob from `offset`, collecting
            // CMOD_REQD / CMOD_OPT prefixes whose `required` flag matches the caller's
            // request, resolves each TypeDefOrRefOrSpec token under the Signature's
            // type context, allocates a fresh `Type[]` of exactly cMods entries, and
            // writes it back through the `result` ObjectHandleOnStack. The managed
            // caller `Signature.GetCustomModifiersAtOffset` asserts the result is
            // non-null even when cMods = 0, so we always allocate.
            //
            // The type context follows `SignatureNative::GetTypeContext`
            // (runtimehandles.h:388): when `_pMethod` is non-null it is the method's
            // context (declaring-class instantiation plus method instantiation), and
            // only otherwise is it the declaring type's alone. Both shapes of `_sig`
            // reach here -- `Signature_Init` populates it for field-backed and
            // method-backed signatures alike.
            let operation = "Signature.GetCustomModifiersAtOffset"

            if instruction.Arguments.Length <> 4 then
                failwith $"%s{operation}: expected four native arguments, got %d{instruction.Arguments.Length}"

            let sigObjPtr =
                NativeCall.objectHandleOnStackTarget operation state "sigObj" instruction.Arguments.[0]

            let offset = NativeCall.int32Argument operation instruction.Arguments.[1]
            let requiredFlag = NativeCall.int32Argument operation instruction.Arguments.[2]
            let fRequired = requiredFlag <> 0

            let resultPtr =
                NativeCall.objectHandleOnStackTarget operation state "result" instruction.Arguments.[3]

            let signatureValue =
                IlMachineState.readManagedByref
                    ctx.BaseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed sigObjPtr)

            let signatureAddr =
                match signatureValue with
                | CliType.ObjectRef (Some addr) -> addr
                | CliType.ObjectRef None ->
                    failwith $"%s{operation}: ObjectHandleOnStack pointed to a null Signature reference"
                | other -> failwith $"%s{operation}: expected ObjectRef in ObjectHandleOnStack, got %O{other}"

            let signatureObj = ManagedHeap.get signatureAddr state.ManagedHeap

            let sigFieldId =
                IlMachineState.requiredOwnInstanceFieldId state signatureObj.ConcreteType "_sig"

            let sigCliValue =
                AllocatedNonArrayObject.DereferenceFieldById sigFieldId signatureObj

            let csigFieldId =
                IlMachineState.requiredOwnInstanceFieldId state signatureObj.ConcreteType "_csig"

            let csig =
                match
                    AllocatedNonArrayObject.DereferenceFieldById csigFieldId signatureObj
                    |> CliType.unwrapPrimitiveLikeDeep
                with
                | CliType.Numeric (CliNumericType.Int32 v) -> v
                | other -> failwith $"%s{operation}: expected Int32 in Signature._csig, got %O{other}"

            let pMethodFieldId =
                IlMachineState.requiredOwnInstanceFieldId state signatureObj.ConcreteType "_pMethod"

            let pMethod =
                AllocatedNonArrayObject.DereferenceFieldById pMethodFieldId signatureObj

            // A modifier is resolved and concretised below, which wants runtime types for each
            // variable it names. A definition or an open construction supplies variables instead,
            // which ConcreteTypeHandle cannot name; but only a modifier spelled as a TypeSpec can
            // name one, so the rest resolve without them.
            let typeArgumentsOf (describeOwner : string) (declaringType : DeclaringTypeContext) : ModifierArguments =
                match declaringType with
                | DeclaringTypeContext.Instantiation (_, typeGenerics) -> ModifierArguments.Supplied typeGenerics
                | DeclaringTypeContext.Definition definition ->
                    ModifierArguments.Open
                        $"%s{describeOwner}'s declaring type is the open generic definition %O{definition}, which supplies its own variables"
                | DeclaringTypeContext.OpenConstruction (definition, arguments) ->
                    // The arguments are counted rather than named: they can share structure, and
                    // naming them would visit each shared part once per occurrence.
                    ModifierArguments.Open
                        $"%s{describeOwner}'s declaring type is an open construction of %O{definition} over %d{arguments.Length} argument(s), and an open argument is not a runtime type"

            let typeArguments, methodArguments =
                match MethodHandleResolution.methodHandleIdOfRuntimeMethodHandleInternal operation pMethod with
                | Some _ ->
                    let context =
                        NativeRuntimeMethodHandle.resolveMetadataIdentityFromArg operation state pMethod
                        |> ReflectedMethodContext.ofIdentity operation state

                    let methodInfo = context.Method

                    let methodArguments =
                        match context.MethodGenerics with
                        | MethodGenericContext.Instantiation methodGenerics -> ModifierArguments.Supplied methodGenerics
                        | MethodGenericContext.Definition when methodInfo.Generics.IsEmpty ->
                            // The method declares no variables, so the empty substitution is the
                            // whole truth.
                            ModifierArguments.Supplied ImmutableArray.Empty
                        | MethodGenericContext.Definition ->
                            ModifierArguments.Open
                                $"the method is the generic method definition %s{methodInfo.Name}, whose typical instantiation supplies the method's own variables"

                    typeArgumentsOf $"method %s{methodInfo.Name}" context.DeclaringType, methodArguments
                | None ->
                    declaringTypeOfSignature operation state signatureObj
                    |> DeclaringTypeContext.ofTarget operation state
                    |> typeArgumentsOf "the signature",
                    ModifierArguments.Supplied ImmutableArray.Empty

            let assembly, blobHandle = resolveSignatureBlobHandle operation state sigCliValue
            let blob = assembly.PeReader.GetMetadataReader().GetBlobContent blobHandle

            if blob.Length <> csig then
                failwith
                    $"%s{operation}: Signature._csig %d{csig} does not match the actual blob length %d{blob.Length}"

            if offset < 0 || offset > csig then
                failwith $"%s{operation}: offset %d{offset} is out of range for blob of length %d{csig}"

            let modifierTokens =
                match SignatureCustomModifiers.at NativeRuntimeTypeHelpers.nativeIntSize blob offset fRequired with
                | CustomModifiersAtOffset.BadSignature ->
                    failwith
                        $"TODO: %s{operation}: the custom modifiers at offset %d{offset} of the %d{csig}-byte signature run off its end or hold a malformed compressed integer, and CoreCLR throws from IfFailThrow; raise that exception in the guest"
                | CustomModifiersAtOffset.Modifiers modifiers ->
                    modifiers
                    |> List.map (fun modifier ->
                        match modifier with
                        | CustomModifierType.Token token ->
                            match token &&& 0xFF000000 with
                            | 0x02000000
                            | 0x01000000
                            | 0x1B000000 -> MetadataToken.ofInt token
                            | _ ->
                                failwith
                                    $"TODO: %s{operation}: a custom modifier at offset %d{offset} names the token 0x%08X{token}, which is no TypeDef, TypeRef or TypeSpec; CoreCLR's loader throws on it, and that exception is not raised in the guest"
                        | CustomModifierType.RuntimeTypeHandle _ ->
                            // Only a runtime writes ELEMENT_TYPE_CMOD_INTERNAL, as a pointer to its
                            // own TypeHandle, and nothing in PawPrint gives such a pointer meaning.
                            failwith
                                $"TODO: %s{operation}: a matching ELEMENT_TYPE_CMOD_INTERNAL (0x22) modifier at offset %d{offset} carries a runtime TypeHandle pointer, which PawPrint does not model"
                    )

            let state, _, typeElementHandle =
                NativeRuntimeTypeHelpers.concretizeNonGenericCorelibType
                    ctx.LoggerFactory
                    ctx.BaseClassTypes
                    state
                    "System"
                    "Type"

            let arrayAddr, state =
                IlMachineState.allocateArray
                    (ConcreteTypeHandle.OneDimArrayZero typeElementHandle)
                    (fun () -> CliType.ObjectRef None)
                    modifierTokens.Length
                    state

            // `SignatureCustomModifiers.at` lists the modifiers in the order of CoreCLR's array.
            let state =
                ((state, 0), modifierTokens)
                ||> List.fold (fun (state, index) token ->
                    let state, typeDefnResult =
                        IlMachineState.resolveTypeMetadataToken
                            ctx.LoggerFactory
                            ctx.BaseClassTypes
                            state
                            assembly
                            token

                    let typeDefn, resolvedAssy =
                        TokenBindingStop.typeToken assembly token typeDefnResult

                    let argumentsFor
                        (arguments : ModifierArguments)
                        (mentioned : bool)
                        (kind : string)
                        : ImmutableArray<ConcreteTypeHandle>
                        =
                        match arguments with
                        | ModifierArguments.Supplied generics -> generics
                        | ModifierArguments.Open _ when not mentioned -> ImmutableArray.Empty
                        | ModifierArguments.Open refusal ->
                            failwith
                                $"TODO: %s{operation}: the custom modifier %O{typeDefn} names a generic %s{kind} parameter, and %s{refusal}, which ConcreteTypeHandle cannot name"

                    let state, concreteHandle =
                        IlMachineState.concretizeType
                            ctx.LoggerFactory
                            ctx.BaseClassTypes
                            state
                            resolvedAssy.DefinitionFullName
                            (argumentsFor typeArguments (TypeDefn.mentionsGenericTypeParameter typeDefn) "type")
                            (argumentsFor methodArguments (TypeDefn.mentionsGenericMethodParameter typeDefn) "method")
                            typeDefn

                    let runtimeTypeAddr, state =
                        IlMachineState.getOrAllocateType
                            ctx.LoggerFactory
                            ctx.BaseClassTypes
                            (RuntimeTypeHandleTarget.Closed concreteHandle)
                            state

                    let state =
                        IlMachineState.setArrayValue arrayAddr (CliType.ObjectRef (Some runtimeTypeAddr)) index state

                    state, index + 1
                )
                |> fst

            let state =
                IlMachineState.writeManagedByrefWithBase
                    ctx.BaseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed resultPtr)
                    (CliType.ObjectRef (Some arrayAddr))

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "void (ObjectHandleOnStack, int, BOOL, ObjectHandleOnStack)"

    let private getParameterOffsetInternal (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer (ConcreteVoid state.TypeSystem.ConcreteTypes)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            // Static InternalCall: `int GetParameterOffsetInternal(void* sig, int csig, int parameterIndex)`.
            // CoreCLR's `SignatureNative::GetParameterOffsetInternal` returns the parameter's byte
            // offset, or META_E_BAD_SIGNATURE for a blob its walk cannot read, which the managed
            // `Signature.GetParameterOffset` throws through `Marshal.ThrowExceptionForHR`.
            let operation = "Signature.GetParameterOffsetInternal"

            if instruction.Arguments.Length <> 3 then
                failwith $"%s{operation}: expected three arguments, got %d{instruction.Arguments.Length}"

            let csig = NativeCall.int32Argument operation instruction.Arguments.[1]
            let parameterIndex = NativeCall.int32Argument operation instruction.Arguments.[2]

            if csig <= 0 then
                failwith
                    $"%s{operation}: csig must be positive, got %d{csig}; a Signature of an array type's synthesised method carries no blob under PawPrint (see fillArrayMethodSignature)"

            let bytes = resolveSignatureBlob operation state instruction.Arguments.[0]

            if bytes.Length <> csig then
                failwith $"%s{operation}: csig %d{csig} does not match the actual blob length %d{bytes.Length}"

            let offset =
                match
                    SignatureParameterOffset.find
                        NativeRuntimeTypeHelpers.nativeIntSize
                        (ImmutableArray.Create<byte> bytes)
                        parameterIndex
                with
                | ParameterOffset.Offset offset -> offset
                | ParameterOffset.BadSignature -> SignatureParameterOffset.metaEBadSignature
                | ParameterOffset.ParameterIndexOutOfRange (index, greatest) ->
                    // CoreCLR asserts against this, and a release build walks on past the last
                    // parameter. CoreLib asks only for the return and the parameters it lists.
                    failwith
                        $"%s{operation}: parameter index %d{index} is outside 0..%d{greatest} for the signature of %d{csig} bytes; CoreCLR asserts against this"

            let state =
                IlMachineState.pushToEvalStack (CliType.Numeric (CliNumericType.Int32 offset)) ctx.Thread state

            NativeHandlerResult.completed state
        | _ -> NativeCall.refuseDeclaration ctx "int (void*, int, int)"

    /// `System.Signature`'s natives, keyed by the native each implements.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.CoreLib (TabulatedNative.QCall "Signature_AreEqual"), areEqual
            NativeIdentity.CoreLib (TabulatedNative.QCall "Signature_Init"), init
            NativeIdentity.CoreLib (TabulatedNative.QCall "Signature_GetCustomModifiersAtOffset"),
            getCustomModifiersAtOffset
            NativeIdentity.CoreLib (TabulatedNative.FCall ("System.Signature", "GetParameterOffsetInternal")),
            getParameterOffsetInternal
        ]
