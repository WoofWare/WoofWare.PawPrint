namespace WoofWare.PawPrint

open System
open System.Collections.Immutable
open System.Reflection
open System.Reflection.Metadata
open System.Runtime.CompilerServices
open Microsoft.Extensions.Logging

[<RequireQualifiedAccess>]
module IlMachineStateExecution =
    let isAssignableFrom
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (objToCast : ConcreteTypeHandle)
        (possibleTargetType : ConcreteTypeHandle)
        (state : IlMachineState)
        : IlMachineState * bool
        =
        IlMachineState.isConcreteTypeAssignableTo loggerFactory baseClassTypes state objToCast possibleTargetType

    /// `ConcreteVirtualDispatch.interfaceMapHandles` against the machine's type system.
    let interfaceMapHandles
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        (receiverType : ConcreteTypeHandle)
        : IlMachineState * ConcreteTypeHandle list
        =
        let typeSystem, result =
            ConcreteVirtualDispatch.interfaceMapHandles
                loggerFactory
                state.DotnetRuntimeDirs
                baseClassTypes
                state.TypeSystem
                receiverType

        state.WithTypeSystem typeSystem, BindingStop.bound result

    /// What a virtual or interface call runs on a receiver of a known type.
    [<RequireQualifiedAccess>]
    type ResolvedVirtualCall =
        /// This method, instantiated.
        | Runs of WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>
        /// Nothing overrides the method the call names, which for a `callvirt` means that method runs.
        | NotOverridden
        /// There is no method to run, and the call raises what `raiseDispatchFailure` does instead.
        | Fails of DispatchFailure

    /// What an instruction dispatched on, where dispatch found no method to run.
    [<RequireQualifiedAccess>]
    type DispatchSite =
        /// The class of its receiver: `callvirt`, or `ldvirtftn`.
        | Receiver
        /// The type a `constrained.` prefix names.
        | ConstrainedType

    /// Where a dispatch that found no method to run was made.
    [<RequireQualifiedAccess>]
    type DispatchOrigin =
        /// At the instruction the thread is positioned at, dispatching on this.
        | Instruction of DispatchSite
        /// In a method the instruction called that the runtime provides in place of IL, as it runs:
        /// a delegate's `Invoke`, an `UnsafeAccessor`, reflection's invocation of a method. The
        /// failure reaches the instruction as anything else that method raises does.
        | Callee

    /// Where an exception the runtime raises at the thread's current position comes from, which
    /// decides what `raiseRuntimeException` checks it against.
    [<RequireQualifiedAccess>]
    type RaiseOrigin =
        /// Performing the instruction the thread is positioned at faults, which `OpcodeFaults` must
        /// list for that instruction. `OpcodeFault.resolve` names the exception.
        | InstructionFault of OpcodeFault
        /// Resolving the token of the instruction the thread is positioned at fails in this
        /// category, which `OpcodeFaults` must list for that instruction, raising `exceptionType`,
        /// which must be one of those `ResolutionFault.typeNames` names for the category.
        | InstructionResolution of ResolutionFault * exceptionType : TypeInfo<GenericParamFromMetadata, TypeDefn>
        /// Something the instruction handed control to raises it, in place of running IL of its
        /// own or before it can run any: a native method, an intrinsic, a delegate's constructor or
        /// invocation, an array's accessor or constructor, an `UnsafeAccessor`, or a method that
        /// cannot be entered. `OpcodeFaults` says nothing of what a callee raises, so nothing
        /// checks it.
        | Callee of exceptionType : TypeInfo<GenericParamFromMetadata, TypeDefn>

    /// `ConcreteVirtualDispatch.tryResolveVirtualImplementation` against the machine's type system,
    /// with the method it finds instantiated. Refuses where the type system does not model the
    /// dispatch.
    let tryResolveVirtualImplementation
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (thread : ThreadId)
        (methodGenerics : ImmutableArray<ConcreteTypeHandle>)
        (methodToCall : WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>)
        (dispatchTypeHandle : ConcreteTypeHandle)
        (walkBaseTypes : bool)
        (state : IlMachineState)
        : IlMachineState * ResolvedVirtualCall
        =
        let typeSystem, result =
            ConcreteVirtualDispatch.tryResolveVirtualImplementation
                loggerFactory
                state.DotnetRuntimeDirs
                baseClassTypes
                methodGenerics
                methodToCall
                dispatchTypeHandle
                walkBaseTypes
                state.TypeSystem

        match BindingStop.bound result with
        | VirtualImplementation.Found implementation ->
            let typeSystem, implementationResult =
                MethodConcretisation.concretizeMethodWithAllGenerics
                    loggerFactory
                    state.DotnetRuntimeDirs
                    baseClassTypes
                    implementation.TypeGenerics
                    implementation.Definition
                    implementation.MethodGenerics
                    typeSystem

            let implementation, _ = BindingStop.bound implementationResult

            state.WithTypeSystem typeSystem, ResolvedVirtualCall.Runs implementation
        | VirtualImplementation.NotOverridden -> state.WithTypeSystem typeSystem, ResolvedVirtualCall.NotOverridden
        | VirtualImplementation.NotImplemented ->
            state.WithTypeSystem typeSystem, ResolvedVirtualCall.Fails (DispatchFailure.NotImplemented methodToCall)
        | VirtualImplementation.Reabstracted reabstraction ->
            state.WithTypeSystem typeSystem, ResolvedVirtualCall.Fails (DispatchFailure.Reabstracted reabstraction)
        | VirtualImplementation.Ambiguous candidates ->
            state.WithTypeSystem typeSystem, ResolvedVirtualCall.Fails (DispatchFailure.Ambiguous candidates)
        | VirtualImplementation.Unmodelled reason -> failwith reason

    /// How a call chooses the method it runs.
    [<RequireQualifiedAccess>]
    type CallDispatch =
        /// Run the named method.
        | Direct
        /// Run the implementation of the named virtual method that this receiver's runtime type
        /// selects. The receiver is the object the call passes as `this`. It is never null: a call
        /// site raises NullReferenceException for a null receiver before it dispatches. `origin`
        /// is where the dispatch is made, which raises what it fails with.
        | Virtual of receiver : ManagedHeapAddress * origin : DispatchOrigin

    /// The dispatch for a call site that dispatches on its receiver `this`: `Virtual` when
    /// `methodToCall` dispatches virtually, and `Direct` otherwise. The caller must already have
    /// raised NullReferenceException for a null receiver; `site` names the call site in the failure
    /// when it has not, or when `this` is not an object reference at all. `origin` is where the
    /// dispatch is made.
    let dispatchOnReceiver
        (origin : DispatchOrigin)
        (site : string)
        (methodToCall : WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>)
        (this : EvalStackValue)
        : CallDispatch
        =
        if not methodToCall.DispatchesVirtually then
            CallDispatch.Direct
        else

        match this with
        | EvalStackValue.ObjectRef receiver -> CallDispatch.Virtual (receiver, origin)
        | EvalStackValue.NullObjectRef ->
            failwith
                $"BUG: %s{site}: virtual dispatch of %O{methodToCall} reached a null receiver; the call site must raise NullReferenceException before dispatching"
        | other ->
            failwith
                $"%s{site}: virtual dispatch of %O{methodToCall} needs an object reference as its receiver, but `this` is %O{other}"

    /// What `callMethodWithCommitment` actually did, for callers that must distinguish the cases.
    ///
    /// Initialising the callee's declaring type is the callee's own prologue, which runs after
    /// this function has pushed its frame — so every call commits, and the only question is
    /// whether it committed by running or by raising.
    [<RequireQualifiedAccess>]
    type CallCommitment =
        /// The call happened: a frame was pushed for the callee, or an intrinsic serviced it
        /// inline.
        ///
        /// This says the *call* took effect, not that the calling instruction is finished.
        /// Whether that instruction re-executes is the caller's own choice, made through
        /// `advanceProgramCounterOfCaller`.
        | Committed
        /// The callee raised instead of running: an exception constructor is now the active frame
        /// and dispatch follows. The calling instruction will not re-execute, and its arguments
        /// have already been consumed.
        | Raised
        /// The call was refused in a way the guest cannot catch, and the process is going down.
        /// No frame was pushed and nothing else will run on any thread.
        ///
        /// Distinct from `Raised` because there is no handler search to follow and no state the
        /// caller could usefully continue from: every caller must propagate rather than carry on.
        | Aborted of FatalError

    /// What a call site does to the thread on the way into its callee: whether it is still in
    /// cooperative mode when the callee's prologue runs.
    ///
    /// Read from the call site's signature; PawPrint does not model GC mode. This is the property
    /// CoreCLR's reverse-P/Invoke prologue actually tests, and so the thing that decides whether
    /// entering a `[UnmanagedCallersOnly]` method is the legal native transition or a fatal one.
    ///
    /// Keyed on the call site rather than the callee because the same method admits both:
    /// `sourcesPure/UnmanagedCallersOnlyFunctionPointer.cs` and
    /// `sourcesImpure/UnmanagedCallersOnlyManagedCalli.cs` are exactly that pair.
    [<RequireQualifiedAccess>]
    type CallSiteTransition =
        /// The thread leaves cooperative mode before the callee runs. A `calli` through a
        /// `delegate* unmanaged&lt;...&gt;` does this when it does not suppress the transition, and
        /// so does the VM calling a CoreLib method itself (`UnmanagedCallersOnlyCaller`). This is
        /// the entry a `[UnmanagedCallersOnly]` method admits.
        | EntersPreemptive
        /// The thread is still cooperative when the callee's prologue runs. Every managed call site
        /// — `call`, `callvirt`, a delegate's `Invoke`, reflection — and *also* an unmanaged one
        /// carrying `CallConvSuppressGCTransition`, which is an unmanaged calling convention that
        /// nevertheless skips the transition.
        ///
        /// That last case is why this is not simply "is the calling convention managed": measured,
        /// real .NET refuses a `delegate* unmanaged[SuppressGCTransition]&lt;int, int&gt;` entry into
        /// such a method with the same fatal error it gives a managed one, because the caller never
        /// left cooperative mode for the callee's prologue to find it in.
        | StaysCooperative

    [<RequireQualifiedAccess>]
    module CallSiteTransition =
        /// The namespace every calling-convention modifier lives in; CoreCLR's
        /// `CMOD_CALLCONV_NAMESPACE`, and the first thing it compares (callconvbuilder.cpp).
        let private callConvNamespace = "System.Runtime.CompilerServices"

        /// Is this custom modifier `CallConvSuppressGCTransition`?
        ///
        /// `resolveTypeDefName` names a modifier the signature gives as a TypeDef, which needs the
        /// owning module's tables. CoreCLR resolves both forms —
        /// `GetNameOfTypeRefOrDef(pModule, tk, ...)` — and *ignores* a modifier it cannot name
        /// rather than failing, so `None` lands on the same "not this one" as an unrelated
        /// modifier. Erroring here instead would crash on a legal call that merely carries a
        /// modifier we do not recognise.
        ///
        /// Same accepted risk as the rest of PawPrint's well-known-type matching: this compares
        /// namespace and name without checking that the type resolves to corelib's.
        let private isSuppressGcTransition
            (resolveTypeDefName : ResolvedTypeIdentity -> (string * string) option)
            (modifier : TypeDefn)
            : bool
            =
            let named =
                match modifier with
                | TypeDefn.FromReference (typeRef, _) -> Some (typeRef.Namespace, typeRef.Name)
                | TypeDefn.FromDefinition (identity, _) -> resolveTypeDefName identity
                | _ -> None

            match named with
            | Some (ns, name) -> ns = callConvNamespace && name = "CallConvSuppressGCTransition"
            | None -> false

        /// The whole signature, not just its header: `delegate* unmanaged[SuppressGCTransition]<...>`
        /// carries the *same* `Unmanaged` header as a plain `delegate* unmanaged<...>` and differs
        /// only by a `modopt` on the return type (measured: `09 01 08 08` against
        /// `09 01 20 49 08 08`), so a classifier reading the header alone would call the two the
        /// same thing.
        ///
        /// This follows CoreCLR's own algorithm rather than an approximation of it, because each
        /// place the two could differ is a call PawPrint would refuse and .NET would run:
        ///
        ///  * only the `Unmanaged` (0x09) header consults modifiers at all. A legacy header names
        ///    its convention outright, and `getUnmanagedCallConv` (jitinterface.cpp) returns it
        ///    without ever calling `TryGetUnmanagedCallingConventionFromModOpt`;
        ///  * only *optional* modifiers count. The parser skips required ones outright
        ///    (`if (!fIsOptional) continue;`, callconvbuilder.cpp), so a
        ///    `modreq(CallConvSuppressGCTransition)` suppresses nothing.
        let ofCallSiteSignature
            (resolveTypeDefName : ResolvedTypeIdentity -> (string * string) option)
            (signature : TypeMethodSignature<TypeDefn>)
            : CallSiteTransition
            =
            match signature.Header.Get.CallingConvention with
            | SignatureCallingConvention.Default
            | SignatureCallingConvention.VarArgs -> CallSiteTransition.StaysCooperative
            | SignatureCallingConvention.CDecl
            | SignatureCallingConvention.StdCall
            | SignatureCallingConvention.ThisCall
            | SignatureCallingConvention.FastCall -> CallSiteTransition.EntersPreemptive
            | SignatureCallingConvention.Unmanaged ->
                // Only the outermost run of modifiers describes the call site; one nested inside
                // the return type (`int32 modopt(X)[]`) is about that type, not the transition.
                let rec suppresses (ty : TypeDefn) : bool =
                    match ty with
                    | TypeDefn.Modified modified ->
                        (not modified.IsRequired
                         && isSuppressGcTransition resolveTypeDefName modified.Modifier)
                        || suppresses modified.Unmodified
                    | _ -> false

                match signature.ReturnType with
                // An unmodified void return carries no modifiers to inspect. A *modified* one
                // lands in `Returns` even when what it modifies is void, which is where the walk
                // above finds it.
                | MethodReturnType.Void -> CallSiteTransition.EntersPreemptive
                | MethodReturnType.Returns returnType ->
                    if suppresses returnType then
                        CallSiteTransition.StaysCooperative
                    else
                        CallSiteTransition.EntersPreemptive
            | other ->
                failwith
                    $"call site declares calling convention %O{other}, which is not one ECMA-335 II.23.2.3 admits for a method signature; refusing to guess whether the thread leaves cooperative mode"

    /// The fatal error that entering <paramref name="method"/> raises, or `None` when the entry is
    /// legal.
    ///
    /// A `[UnmanagedCallersOnly]` method may be entered only from native code. CoreCLR compiles one
    /// with `CORJIT_FLAG_REVERSE_PINVOKE`, whose prologue performs a reverse-P/Invoke transition
    /// asserting *preemptive* GC mode; a thread that is still cooperative trips
    /// `ReversePInvokeBadTransition` (dllimportcallback.cpp) and the process goes down uncatchably.
    ///
    /// One-directional deliberately: a *transitioning* entry into a method that is not
    /// `[UnmanagedCallersOnly]` is undefined behaviour in real .NET rather than a diagnosed error,
    /// so there is no answer to be faithful to and none is invented.
    ///
    /// This is a rule about *entering a method*, not about calling one, which is why it lives here
    /// rather than inside `callMethodWithCommitment`: a frame the VM installs directly is entered
    /// without any call instruction. Every caller must apply it before anything the callee could
    /// observe — real .NET refuses the entry *without* running the declaring type's static
    /// constructor, which `sourcesImpure/UnmanagedCallersOnlyCctorNotRun.cs` pins.
    ///
    /// The places a method gets entered, and what each does with this:
    /// <list type="bullet">
    /// <item><c>callMethodWithCommitment</c>, which every call instruction, delegate dispatch and
    /// reflective invoke passes through — applies it. A thread's delegate arrives this way too: the
    /// worker's bottom frame is CoreLib's <c>Thread.StartCallback</c>, whose
    /// <c>StartHelper.RunWorker</c> invokes the delegate with an ordinary <c>callvirt</c>, and
    /// <c>sourcesImpure/UnmanagedCallersOnlyThreadStart.cs</c> is that route;</item>
    /// <item>the guest's entry point, installed by <c>Program</c> — does not. Roslyn refuses to
    /// attribute one (CS8899), so no guest compiled from C# can present the shape; an image handed
    /// to PawPrint directly could, and what CoreCLR does with it is unmeasured. See
    /// docs/divergences.md;</item>
    /// <item><c>AppContextSeed</c>, <c>Thread.StartInternal</c> and <c>SignalDispatch</c>, which
    /// build frames directly — do not, because none lets the guest choose the method: the first two
    /// name BCL methods, and a signal handler takes a <c>PosixSignalContext</c>, whose
    /// non-blittability makes the attribute illegal on it (CS8894).</item>
    /// </list>
    let unmanagedCallersOnlyRefusal
        (transition : CallSiteTransition)
        (method : WoofWare.PawPrint.MethodInfo<'a, 'b, 'c>)
        : FatalError option
        =
        match transition with
        | CallSiteTransition.EntersPreemptive -> None
        | CallSiteTransition.StaysCooperative ->
            if MethodInfo.isUnmanagedCallersOnly method then
                {
                    Code = FatalErrorCode.ExecutionEngine
                    // CoreCLR's own wording, extended with the method it refused: the guest cannot
                    // observe either way, and a run that ends this way should say what ended it.
                    Message =
                        Some
                            $"Invalid Program: attempted to call a UnmanagedCallersOnly method from managed code. (%s{MethodOwner.describe method.Owner}::%s{method.Name})"
                }
                |> Some
            else
                None

    /// What `OpcodeFaults` says the instruction this thread is positioned at may raise.
    ///
    /// Positioned at, not "has retired": the program counter advances only once an instruction has
    /// completed, so before that point this reads the instruction currently executing — which is
    /// the one whose faults are in question. A caller that has already advanced is asking about
    /// the wrong instruction.
    ///
    /// Fails if the thread is not executing IL at all. A native frame or a runtime-provided body
    /// has no `OpcodeFaults` entry, and silently answering `Unmodelled` for one would let a
    /// caller's check pass by accident rather than by being right.
    let faultsOfCurrentInstruction (currentThread : ThreadId) (state : IlMachineState) : OpcodeFaults =
        let methodState = state.ThreadState.[currentThread].MethodState

        match methodState.ExecutingMethod.Body with
        | MethodBody.Il instructions ->
            match instructions.Locations.TryGetValue methodState.IlOpIndex with
            | true, op -> OpcodeFaults.ofIlOp op
            | false, _ ->
                failwith
                    $"logic error: %s{MethodOwner.describe methodState.ExecutingMethod.Owner}::%s{methodState.ExecutingMethod.Name} is positioned at IL_%04X{methodState.IlOpIndex}, which is not an instruction offset in that body"
        | body ->
            failwith
                $"logic error: asked for the permitted faults of %s{MethodOwner.describe methodState.ExecutingMethod.Owner}::%s{methodState.ExecutingMethod.Name}, whose body is %O{body} rather than IL; only an instruction has an OpcodeFaults entry"

    /// What a frame running a method executes, as `frameBody` chooses it.
    type FrameBody =
        {
            /// The method as the frame holds it, with the body the frame executes: an IL body
            /// whenever the frame runs IL. Its locals are the frame's.
            Method : WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>
            /// The stub the frame runs in place of the method's own body.
            VmStub : VmStub option
            /// What the frame keeps of runtime async's calling convention.
            AsyncFrame : AsyncFrame option
        }

    /// What a frame for `method`, declared in `declaringAssy`, runs. `callMethodWithCommitment`
    /// builds every frame a guest's call reaches (by token, `calli`, delegate, reflection or an
    /// emitted stub) from this, after virtual dispatch and intrinsics; a path that loads a
    /// method's locals before the frame exists asks it which body's locals those are.
    ///
    /// A method's runtime-async IL (`MethodBody.AsyncIl`) is the frame's IL body only when `method`
    /// has the async calling convention. A method flagged `Async` and returning a promise type,
    /// named by its ordinary variant as a token, `ldftn`, delegate or reflection names it, runs the
    /// task-returning thunk instead. The async variant of a method with IL and no `Async` flag is an
    /// async version, which runs the method's own IL.
    let frameBody
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (declaringAssy : DumpedAssembly)
        (method : WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>)
        (state : IlMachineState)
        : IlMachineState * FrameBody
        =
        match method.Body with
        | MethodBody.MissingIl ->
            failwith
                $"TODO: calling %s{MethodOwner.describe method.Owner}::%s{method.Name}, an IL method whose row names no body; real .NET raises BadImageFormatException (COR_E_BADIMAGEFORMAT) from the callee when the JIT finds no IL, before anything of it runs"
        | MethodBody.AsyncIl instructions ->
            match
                RuntimeAsyncMethod.hasAsyncCallingConvention
                    loggerFactory
                    state.DotnetRuntimeDirs
                    baseClassTypes.Corelib
                    declaringAssy
                    method
                    state.TypeSystem._LoadedAssemblies
            with
            | assemblies, Ok hasAsyncConvention ->
                let state = state.WithTypeSystem (state.TypeSystem.WithLoadedAssemblies assemblies)

                if hasAsyncConvention then
                    let asyncFrame =
                        match method.TryVariant with
                        | Some MethodVariant.AsyncVariant ->
                            // The async variant of a method flagged `Async`, whose body is
                            // user-written.
                            AsyncFrame.SavesContexts AsyncContextHandling.AwaitingCapture
                        | Some MethodVariant.Ordinary
                        | None -> AsyncFrame.Transparent TailAwait.NotRequested

                    state,
                    {
                        Method = MethodInfo.setMethodVars (MethodBody.Il instructions) method.Signature method
                        VmStub = None
                        AsyncFrame = Some asyncFrame
                    }
                else
                    let facts = MethodInfo.requireMetadata "the task-returning thunk" method

                    let stub =
                        TaskReturningThunk.ofMethod baseClassTypes.Corelib declaringAssy.Methods.[facts.Handle]

                    state,
                    {
                        Method = MethodInfo.setMethodVars (MethodBody.Il stub.Body) method.Signature method
                        VmStub = Some stub
                        AsyncFrame = None
                    }
            // CoreCLR classified the method when it loaded the declaring type, which PawPrint has
            // loaded too.
            | _, Error failure ->
                failwith
                    $"calling %O{method}: classifying its return type needs a type PawPrint cannot bind, though it loaded the method's declaring type: %s{TypeBindingFailure.describe failure}"
        | MethodBody.Il _ ->
            match method.TryVariant with
            | Some MethodVariant.AsyncVariant ->
                // An async version, which runs the method's own IL (decision 17 of
                // docs/plans/2026-11-11-runtime-async.md).
                state,
                {
                    Method = method
                    VmStub = None
                    AsyncFrame = Some (AsyncFrame.AsyncVersion AsyncVersionStep.Running)
                }
            | Some MethodVariant.Ordinary
            | None ->
                state,
                {
                    Method = method
                    VmStub = None
                    AsyncFrame = None
                }
        | MethodBody.InternalCall
        | MethodBody.PInvoke
        | MethodBody.RuntimeProvided _
        | MethodBody.Abstract ->
            match method.TryVariant with
            | Some MethodVariant.AsyncVariant ->
                // `RuntimeAsyncMethod.asyncVariantOf` gives no variant of such a body but a
                // declaration's, which dispatch replaces before a frame is made.
                failwith
                    $"BUG: running %O{method}, the async variant of a method whose body is %O{method.Body}; an async variant runs IL"
            | Some MethodVariant.Ordinary
            | None ->
                state,
                {
                    Method = method
                    VmStub = None
                    AsyncFrame = None
                }

    /// What a call does once `callMethod` has offered it to PawPrint's own intrinsic
    /// implementations.
    [<RequireQualifiedAccess>]
    type private IntrinsicOutcome =
        /// An implementation handled the call.
        | Handled of IlMachineState * CallCommitment
        /// The call runs this method's body, from this state: the callee's own, or the one
        /// PawPrint puts in place of a body CoreCLR's JIT or VM replaces.
        | RunBody of
            IlMachineState *
            WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>

    /// Call `methodToCall` from the active frame of `thread`.
    ///
    /// `boundAwait` is `Some onSuspension` for a call that the caller's JIT compiles as an await,
    /// saying what the caller does if the callee suspends: the async variant that a matched await
    /// site or an async version's tail shape binds (`CallSiteBinding.BoundAwait`), or the
    /// `AsyncHelpers.TransparentAwait` of an async version's `ret`. An async version's call of
    /// either kind is the last thing its IL does: once it completes, the frame returns its result
    /// (`AsyncVersionStep.Returning`). Every other call passes `None`.
    let rec callMethodWithCommitment
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (wasInitialising : ConcreteTypeHandle option)
        (wasConstructing : ConstructionState)
        (dispatch : CallDispatch)
        (wasClassConstructor : bool)
        (advanceProgramCounterOfCaller : bool)
        (callSiteTransition : CallSiteTransition)
        (methodGenerics : ImmutableArray<ConcreteTypeHandle>)
        (methodToCall : WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>)
        (thread : ThreadId)
        (threadState : ThreadState)
        (callSiteIlOpIndexOverride : int option)
        (constructedObjectDisposition : ReturnValueDisposition)
        (exceptionEscape : ExceptionEscape)
        (boundAwait : OnSuspension option)
        (state : IlMachineState)
        : IlMachineState * CallCommitment
        =
        let logger = loggerFactory.CreateLogger "CallMethod"

        let activeMethodState = threadState.MethodState

        // Virtual/interface resolution runs before the `[Intrinsic]` classification below, so
        // that `intrinsic` describes the method we are actually about to execute, or why there is
        // none to run.
        let state, dispatched =
            match dispatch with
            | CallDispatch.Direct -> state, Ok methodToCall
            | CallDispatch.Virtual (receiver, origin) ->
                if not methodToCall.DispatchesVirtually then
                    failwith
                        $"BUG: virtual dispatch requested for %O{methodToCall}, which does not dispatch virtually; build the dispatch with `dispatchOnReceiver`"

                // The receiver the caller dispatches on must be the `this` it passes.
                match
                    activeMethodState.EvaluationStack
                    |> EvalStack.PeekNthFromTop (MethodInfo.arity methodToCall)
                with
                | Some (EvalStackValue.ObjectRef this) when this = receiver -> ()
                | this ->
                    failwith
                        $"BUG: virtual dispatch of %O{methodToCall} on receiver %O{receiver}, but `this`, %d{MethodInfo.arity methodToCall} slot(s) down the evaluation stack, is %O{this}"

                let state, resolved =
                    tryResolveVirtualImplementation
                        loggerFactory
                        baseClassTypes
                        thread
                        methodGenerics
                        methodToCall
                        (ManagedHeap.getObjectConcreteType receiver state.ManagedHeap)
                        true
                        state

                match resolved with
                | ResolvedVirtualCall.Runs implementation -> state, Ok implementation
                | ResolvedVirtualCall.NotOverridden -> state, Ok methodToCall
                | ResolvedVirtualCall.Fails failure -> state, Error (failure, origin)

        match dispatched with
        | Error (failure, origin) ->
            // The call consumes its receiver and arguments, and raises at the call site, which is
            // where exception dispatch must find the program counter. A delegate's invocation
            // reaches here with it already past the `callvirt Invoke`, and says where it was.
            let state =
                (state, [ 0 .. MethodInfo.arity methodToCall ])
                ||> List.fold (fun state _ -> IlMachineState.popEvalStack thread state |> snd)

            let state =
                match callSiteIlOpIndexOverride with
                | None -> state
                | Some callSite ->
                    IlMachineState.mapFrame
                        thread
                        state.ThreadState.[thread].ActiveMethodState
                        (MethodState.setProgramCounter callSite)
                        state

            let state, _ =
                raiseDispatchFailure loggerFactory baseClassTypes origin failure thread state

            state, CallCommitment.Raised
        | Ok methodToCall ->

        // Keyed on the call site, not on the target alone -- the target is perfectly legal to
        // enter. `sourcesPure/UnmanagedCallersOnlyFunctionPointer.cs` calls this very method
        // through a `delegate* unmanaged<int, int>` and must keep working, and
        // `sourcesImpure/UnmanagedCallersOnlyManagedCalli.cs` is the same method reached by a
        // *managed* `calli`, which must not. When `Marshal.GetDelegateForFunctionPointer` lands, a
        // delegate wrapping such a method's native pointer is likewise a host-initiated entry and
        // must be given a transitioning call site rather than arriving here as cooperative.
        //
        // Before the callee's class initialiser is armed, and before anything else the callee could
        // observe; see `unmanagedCallersOnlyRefusal`.
        match unmanagedCallersOnlyRefusal callSiteTransition methodToCall with
        | Some fatal -> state, CallCommitment.Aborted fatal
        | None ->

        let declaringAssy =
            match state.LoadedAssembly methodToCall.DeclaringAssemblyFullName with
            | Some assy -> assy
            | None ->
                failwith
                    $"CallMethod: declaring assembly for %O{methodToCall} is not loaded: %O{methodToCall.DeclaringAssemblyFullName}"

        // Whether the method about to run is a JIT intrinsic, as `IntrinsicBody.isIntrinsic` reads
        // it off that method and its declaring type: after virtual resolution, so that
        // `callvirt ICloneable::Clone()` is recognised as `Array::Clone`.
        //
        // A method the runtime synthesised is never an intrinsic, and there is no TypeDef row to
        // ask about one: CoreCLR never intrinsic-classifies synthesised code, and this also covers
        // the struct-marshal stub, whose owner is the type being *marshalled*.
        //
        // `[Intrinsic]` on an abstract method is a JIT inlining hint for the call site only: there
        // is no body to implement or to run. Virtual resolution has already run above, so this
        // matters only where it was skipped or found no implementation.
        //
        // An `[Intrinsic]` InternalCall or P/Invoke, such as `Math.Cos`, is implemented by its handler
        // in `NativeDispatch`, keyed by the native it is, and never by `Intrinsics.call`, so that the
        // keyed table is the one place a native is implemented.
        let intrinsic : (MethodDefinitionHandle * IntrinsicMethodKeys.IntrinsicMethodKey) option =
            match methodToCall with
            | MethodInfo.Synthesised _ -> None
            | MethodInfo.Metadata (_, facts, _) ->
                match methodToCall.Body with
                | MethodBody.Abstract
                | MethodBody.InternalCall
                | MethodBody.PInvoke -> None
                | MethodBody.Il _
                | MethodBody.AsyncIl _
                | MethodBody.MissingIl
                | MethodBody.RuntimeProvided _ ->
                    if IntrinsicBody.isIntrinsic declaringAssy facts.Handle then
                        Some (facts.Handle, Intrinsics.methodKey state methodToCall)
                    else
                        None

        let intrinsicKey : IntrinsicMethodKeys.IntrinsicMethodKey option =
            intrinsic |> Option.map snd

        // `static T Activator.CreateInstance<T>()` is marked `[Intrinsic]` because the JIT inlines it
        // to an allocate+ctor sequence. The managed IL bottoms out in InternalCalls
        // (`RuntimeType.CreateInstanceOfT`, `CallDefaultStructConstructor`) we don't model, so we
        // implement the high-level intrinsic semantics directly: for a value type T, push `default(T)`
        // (skipping any explicit parameterless struct ctor for now — see TODO); for a reference type T,
        // allocate the object and run its parameterless ctor by recursing through `callMethod`.
        // See https://github.com/dotnet/runtime/blob/7706f546bac1a99b3d891afe3591dc88c67f0cc4/src/libraries/System.Private.CoreLib/src/System/Activator.RuntimeType.cs#L137-L160
        // (`CreateInstanceOfT` and `CallDefaultStructConstructor` are RuntimeType.CoreCLR.cs#L4028 and #L4056.)
        //
        // Exception wrapping:
        //  - CoreCLR's `CreateInstanceOfT` wraps any exception thrown by the recursed ctor in a
        //    `TargetInvocationException`. We can't observe that in a separate Activator frame
        //    because we inline the intrinsic, so the recursive `callMethod` for the ctor sets
        //    `ExceptionEscape.WrapInTargetInvocation` on the ctor frame's `ReturnState`. Exception
        //    dispatch treats that as a boundary its first pass cannot see past — the wrap
        //    changes the exception's *type*, so outer frames must be searched against the wrapper
        //    — and its second pass, on reaching the ctor frame, pops it, synthesises a fresh
        //    `TargetInvocationException` with the original exception as `_innerException`, and
        //    starts a new search from the caller. A try/catch *inside* the ctor that handles the
        //    exception is unaffected, matching CoreCLR.
        //
        // Intentional divergence (see docs/divergences.md):
        //  - For `BeforeFieldInit` reference types, CoreCLR defers the type initializer past the
        //    Activator allocation/ctor pair. PawPrint's `newobj` (UnaryMetadataObjectOps.fs:240)
        //    runs cctor eagerly on every instance creation regardless of the flag, so this
        //    intrinsic follows the same convention. ECMA-335 II.10.5.3.2 permits eager schedules.
        let tryHandleActivatorCreateInstance () : (IlMachineState * CallCommitment) option =
            // A synthesised method has no key, and is not `Activator.CreateInstance` whatever else
            // it is.
            match intrinsicKey with
            | None -> None
            | Some intrinsicKey ->

            if
                AssemblyDefinitionName.isNamed "System.Private.CoreLib" intrinsicKey.DeclaringAssemblyFullName
                && intrinsicKey.DeclaringTypeFullName = "System.Activator"
                && intrinsicKey.MethodName = "CreateInstance"
                && List.isEmpty intrinsicKey.ParameterShapes
                && methodToCall.Generics.Length = 1
            then
                let tHandle = methodToCall.Generics.[0]

                // Determine whether T is a value type BEFORE running its cctor: CoreCLR's
                // `Activator.CreateInstance<T>()` for a value type without an explicit parameterless
                // ctor returns `default(T)` and does NOT trigger T's static constructor. We must not
                // observe cctor side effects on that path. The ref-type path picks up cctor naturally
                // via the recursive `callMethod` for the .ctor.
                let isValueType, typeDefOpt =
                    match tHandle with
                    | ConcreteTypeHandle.Byref _
                    | ConcreteTypeHandle.Pointer _
                    | ConcreteTypeHandle.FunctionPointer _ ->
                        failwith
                            $"Activator.CreateInstance<T>() requires T to satisfy `new()`, but T has handle %O{tHandle}"
                    | ConcreteTypeHandle.Continuation layout ->
                        ContinuationType.unasked "Activator.CreateInstance<T>()" layout
                    | ConcreteTypeHandle.OneDimArrayZero _
                    | ConcreteTypeHandle.Array _ ->
                        // Arrays are reference types but their construction is special; defer.
                        false, None
                    | ConcreteTypeHandle.Concrete _ ->
                        match IlMachineState.tryGetConcreteTypeInfo state tHandle with
                        | Some (_, typeInfo) ->
                            LoadedTypeInfo.isValueType baseClassTypes state.TypeSystem._LoadedAssemblies typeInfo,
                            Some typeInfo
                        | None ->
                            failwith
                                $"Activator.CreateInstance<T>(): concrete type handle %O{tHandle} has no TypeDef row"

                if isValueType then
                    match typeDefOpt with
                    | Some typeDef ->
                        let hasExplicitParameterlessCtor =
                            typeDef.Methods
                            |> List.exists (fun m -> m.Name = ".ctor" && not m.IsStatic && MethodInfo.arity m = 0)

                        if hasExplicitParameterlessCtor then
                            failwith
                                $"TODO: Activator.CreateInstance<T>() for value type %s{typeDef.Namespace}.%s{typeDef.Name} with an explicit parameterless ctor is not yet implemented (CoreCLR runs it via CallDefaultStructConstructor, including running the cctor)"
                    | None -> failwith "Activator.CreateInstance<T>(): value-type branch without typeDef"

                    let zero, state = IlMachineState.cliTypeZeroOfHandle state baseClassTypes tHandle

                    let state = state |> IlMachineState.pushToEvalStack zero thread

                    let state =
                        if advanceProgramCounterOfCaller then
                            IlMachineState.advanceProgramCounter thread state
                        else
                            state

                    // Serviced inline: the zero value is already on the caller's stack.
                    Some (state, CallCommitment.Committed)
                else

                match tHandle with
                | ConcreteTypeHandle.OneDimArrayZero _
                | ConcreteTypeHandle.Array _ ->
                    failwith $"TODO: Activator.CreateInstance<T>() for array type %O{tHandle} is not yet implemented"
                | _ -> ()

                let typeDef =
                    match typeDefOpt with
                    | Some typeDef -> typeDef
                    | None -> failwith "Activator.CreateInstance<T>(): reference-type branch without typeDef"

                // Validate T BEFORE running its cctor. CoreCLR rejects abstract types and types
                // without a public parameterless ctor in `RuntimeType.CreateInstanceOfT` /
                // ActivatorCache construction, before any class-init side effects are observable.
                // Running `ensureTypeInitialised` first would let a throwing `.cctor` mask the
                // `MissingMethodException` users actually expect — empirically verified against
                // .NET 10.
                if typeDef.TypeAttributes.HasFlag TypeAttributes.Abstract then
                    // CoreCLR's MissingMethodException carries the message
                    // "Cannot dynamically create an instance of type 'X'. Reason: Cannot create
                    // an abstract class." (verified against .NET 10).
                    failwith
                        $"TODO: Activator.CreateInstance<T>() should throw MissingMethodException because T = %s{typeDef.Namespace}.%s{typeDef.Name} is abstract"

                // CoreCLR's `CreateInstanceOfT` consults `ActivatorCache.CtorIsPublic` and throws
                // `MissingMethodException` if the parameterless ctor is non-public — see
                // RuntimeType.CoreCLR.cs:4034. Filter accordingly so an internal/private ctor is
                // not silently invoked.
                let isPublic (m : MethodInfo<_, _, _>) : bool = m.IsPublic

                let ctor =
                    typeDef.Methods
                    |> List.tryFind (fun m ->
                        m.Name = ".ctor" && not m.IsStatic && MethodInfo.arity m = 0 && isPublic m
                    )

                match ctor with
                | None ->
                    // CoreCLR throws MissingMethodException here. We don't yet have a host helper
                    // to raise that, so fail loudly with the precise condition.
                    let hasNonPublicParameterless =
                        typeDef.Methods
                        |> List.exists (fun m ->
                            m.Name = ".ctor" && not m.IsStatic && MethodInfo.arity m = 0 && not (isPublic m)
                        )

                    let reason =
                        if hasNonPublicParameterless then
                            "its parameterless instance constructor is non-public"
                        else
                            "it has no parameterless instance constructor"

                    failwith
                        $"TODO: Activator.CreateInstance<T>() should throw MissingMethodException because T = %s{typeDef.Namespace}.%s{typeDef.Name} %s{reason}"
                | Some ctor ->

                let ct =
                    AllConcreteTypes.lookup tHandle state.TypeSystem.ConcreteTypes
                    |> Option.defaultWith (fun () ->
                        failwith
                            $"Activator.CreateInstance<T>(): concrete type handle %O{tHandle} not found in AllConcreteTypes"
                    )

                // CoreCLR's `CreateInstanceOfT` catches *every* exception escaping the
                // cache.CallRefConstructor path — including a `TypeInitializationException`
                // raised by T's `.cctor` — and rethrows it wrapped in `TargetInvocationException`.
                // `ExceptionEscape.WrapInTargetInvocation` on T's ctor frame below is the whole
                // of that: T's initialisation happens in that frame's prologue, so a `.cctor`
                // failure — running for the first time or cached from an earlier one — unwinds
                // through the ctor frame and meets the wrap on its way out, and so does anything
                // the ctor body itself throws.
                let state, concretizedCtorResult =
                    ExecutionConcretization.concretizeMethodWithAllGenerics
                        loggerFactory
                        baseClassTypes
                        ct.Generics
                        ctor
                        ImmutableArray.Empty
                        state

                let concretizedCtor, declaringTypeHandle = BindingStop.bound concretizedCtorResult

                let state, fields =
                    IlMachineState.buildInstanceStorage loggerFactory baseClassTypes state declaringTypeHandle

                let allocatedAddr, state =
                    IlMachineState.allocateManagedObject declaringTypeHandle fields state

                let state =
                    state
                    |> IlMachineState.pushToEvalStack (CliType.ObjectRef (Some allocatedAddr)) thread

                let threadState = state.ThreadState.[thread]

                callMethod
                    loggerFactory
                    baseClassTypes
                    None
                    (ConstructionState.Constructing allocatedAddr)
                    CallDispatch.Direct
                    false
                    advanceProgramCounterOfCaller
                    concretizedCtor.Generics
                    concretizedCtor
                    thread
                    threadState
                    None
                    ReturnValueDisposition.PushToCaller
                    ExceptionEscape.WrapInTargetInvocation // mirror CreateInstanceOfT
                    state
                // T's ctor frame is pushed; the activator call itself is done.
                |> fun state -> Some (state, CallCommitment.Committed)
            else
                None

        // An intrinsic's result as the call's outcome, or `None` where the intrinsic declined.
        let handled (result : IntrinsicResult) : IntrinsicOutcome option =
            match result with
            | IntrinsicResult.Completed result -> Some (IntrinsicOutcome.Handled (result, CallCommitment.Committed))
            | IntrinsicResult.RaiseException (state, exnType, message) ->
                // The intrinsic described an exception rather than raising it, because it
                // cannot see `raiseRuntimeException` (compile order) and because raising it
                // here is what makes an *unhandled* one expressible: `raiseRuntimeException`
                // defers dispatch to the ctor's `Ret`, which can report
                // `ExecutionResult.UnhandledException`. The intrinsic has deliberately not
                // advanced the PC, so dispatch sees the faulting instruction's offset.
                // `WhatWeDid` is always `Executed` here — the ctor frame is now the active
                // frame, exactly as for an opcode-manufactured exception.
                raiseRuntimeException
                    loggerFactory
                    baseClassTypes
                    (RaiseOrigin.Callee exnType)
                    (message |> Option.toList |> List.map RuntimeExceptionField.Message)
                    thread
                    state
                |> fst
                |> fun state -> Some (IntrinsicOutcome.Handled (state, CallCommitment.Raised))
            | IntrinsicResult.Unrecognised -> None

        let outcome =
            match intrinsic with
            | None -> IntrinsicOutcome.RunBody (state, methodToCall)
            | Some (handle, key) ->
                match tryHandleActivatorCreateInstance () with
                | Some result -> IntrinsicOutcome.Handled result
                | None ->

                let performPrimitive (primitive : IntrinsicPrimitive) : IntrinsicOutcome =
                    match
                        Intrinsics.performPrimitive
                            loggerFactory
                            baseClassTypes
                            primitive
                            methodToCall
                            thread
                            advanceProgramCounterOfCaller
                            state
                        |> handled
                    with
                    | Some outcome -> outcome
                    | None -> failwith $"BUG: Intrinsics.performPrimitive did not perform %A{primitive}"

                // Decision 15 of docs/plans/2026-11-11-runtime-async.md: an async variant runs its
                // method's own IL, which PawPrint's implementations of the method do not.
                // `implementedBy` is only called on the refusal: describing a classification costs
                // far more than the call this checks.
                let refuseVariant (implementedBy : unit -> string) : unit =
                    match methodToCall.TryVariant with
                    | Some MethodVariant.AsyncVariant ->
                        failwith
                            $"TODO: calling %O{methodToCall}, the async variant of %s{Intrinsics.formatMethodKey key}, a JIT intrinsic that %s{implementedBy ()} rather than by running the variant's IL; CoreCLR runs the variant's own IL"
                    | Some MethodVariant.Ordinary
                    | None -> ()

                match
                    Intrinsics.call
                        loggerFactory
                        baseClassTypes
                        wasConstructing
                        methodToCall
                        thread
                        advanceProgramCounterOfCaller
                        state
                    |> handled
                with
                | Some outcome ->
                    refuseVariant (fun () -> "PawPrint implements itself")
                    outcome
                | None ->
                    // PawPrint has no implementation of its own, so the call gets what CoreCLR runs
                    // when its JIT does not expand the call: the method's IL, except that a
                    // placeholder's call to itself is what the JIT's expansion does on this run's
                    // CPU, and a VM-substituted body is the IL CoreCLR's VM runs instead. A
                    // runtime-provided body is already PawPrint's implementation of the method,
                    // through delegate or accessor dispatch, so the call proceeds to it as though
                    // unmarked. (An InternalCall or P/Invoke never gets here: `intrinsic` above
                    // sends it straight to `NativeDispatch`.)
                    //
                    // `StackShapeOfMethod` finds a substituted body through
                    // `IntrinsicBody.substitutedBody`, which decides as this does.
                    let classified = IntrinsicBody.classify declaringAssy handle

                    match classified with
                    | IntrinsicBody.OwnIl
                    | IntrinsicBody.NoIl -> ()
                    | IntrinsicBody.JitExpansion _
                    | IntrinsicBody.VmSubstitution
                    | IntrinsicBody.CallSiteExpansion
                    | IntrinsicBody.StructMarshalling _ ->
                        refuseVariant (fun () -> $"CoreCLR implements as %A{classified}")

                    match classified with
                    | IntrinsicBody.OwnIl
                    | IntrinsicBody.NoIl -> IntrinsicOutcome.RunBody (state, methodToCall)
                    | IntrinsicBody.JitExpansion expansion ->
                        // `gtIsRecursiveCall`: only the method's call to itself is must-expand. A
                        // call from anywhere else, a delegate's included, runs the method's IL,
                        // which reaches that call.
                        if not (MethodInfo.NominallyEqual activeMethodState.ExecutingMethod methodToCall) then
                            IntrinsicOutcome.RunBody (state, methodToCall)
                        else

                        match IntrinsicBody.expandSelfCall state.HardwareIntrinsics expansion with
                        | SelfCallExpansion.Constant value ->
                            if MethodInfo.arity methodToCall <> 0 || not methodToCall.IsStatic then
                                failwith
                                    $"%s{Intrinsics.formatMethodKey key}: a capability query must be a static method with no parameters"

                            let state = IlMachineState.pushToEvalStack (CliType.ofBool value) thread state

                            let state =
                                if advanceProgramCounterOfCaller then
                                    IlMachineState.advanceProgramCounter thread state
                                else
                                    state

                            IntrinsicOutcome.Handled (state, CallCommitment.Committed)
                        | SelfCallExpansion.ThrowPlatformNotSupported ->
                            if not methodToCall.IsStatic then
                                failwith
                                    $"%s{Intrinsics.formatMethodKey key}: a hardware instruction must be a static method"

                            let state =
                                (state, [ 1 .. MethodInfo.arity methodToCall ])
                                ||> List.fold (fun state _ -> IlMachineState.popEvalStack thread state |> snd)

                            let helper =
                                declaringAssy.Methods.[IntrinsicBody.platformNotSupportedHelper declaringAssy]

                            let state, helperResult =
                                ExecutionConcretization.concretizeMethodWithAllGenerics
                                    loggerFactory
                                    baseClassTypes
                                    ImmutableArray.Empty
                                    helper
                                    ImmutableArray.Empty
                                    state

                            let helper, _ = BindingStop.bound helperResult

                            // The helper throws, so its frame never returns to advance the caller.
                            callMethod
                                loggerFactory
                                baseClassTypes
                                None
                                ConstructionState.NotConstructing
                                CallDispatch.Direct
                                false
                                advanceProgramCounterOfCaller
                                helper.Generics
                                helper
                                thread
                                state.ThreadState.[thread]
                                None
                                ReturnValueDisposition.PushToCaller
                                ExceptionEscape.Propagate
                                state
                            |> fun state -> IntrinsicOutcome.Handled (state, CallCommitment.Committed)
                        | SelfCallExpansion.Primitive primitive -> performPrimitive primitive
                        | SelfCallExpansion.HardwareInstruction _
                        | SelfCallExpansion.Unrecognised as expanded ->
                            failwith
                                $"TODO: implement JIT intrinsic %s{Intrinsics.formatMethodKey key} in Intrinsics.call: its IL calls itself, which is CoreCLR's placeholder for a body its JIT must expand, and on this CPU that call is %A{expanded}"
                    | IntrinsicBody.StructMarshalling operation ->
                        let structType =
                            match List.ofSeq methodToCall.DeclaringTypeGenerics with
                            | [ structType ] -> structType
                            | generics ->
                                failwith
                                    $"%s{Intrinsics.formatMethodKey key}: StructureMarshaler<T> has one type argument, but this instantiation has %d{generics.Length}"

                        // `TryGenerateStructMarshallingMethod` keeps the method's own IL for a
                        // reference type, and for a value type that is blittable or an enum. An
                        // enum's value is its underlying integer, which is blittable.
                        if
                            IlMachineState.isReferenceTypeHandle
                                baseClassTypes
                                (Intrinsics.formatMethodKey key)
                                state
                                structType
                        then
                            IntrinsicOutcome.RunBody (state, methodToCall)
                        else

                        let zero, state = IlMachineState.cliTypeZeroOfHandle state baseClassTypes structType

                        match
                            Blittability.ofValue
                                state.TypeSystem.ConcreteTypes
                                state.TypeSystem._LoadedAssemblies
                                baseClassTypes
                                zero
                        with
                        | Blittability.Blittable
                        | Blittability.BlittableUncopyable -> IntrinsicOutcome.RunBody (state, methodToCall)
                        | Blittability.NotBlittable ->
                            // The VM's body performs `operation` on the struct field by field, and
                            // `StructMarshalStub.executeStubCall` runs it in the method's own frame.
                            let body =
                                MethodBody.RuntimeProvided (RuntimeBehaviour.StructureMarshalerBody operation)

                            IntrinsicOutcome.RunBody (
                                state,
                                MethodInfo.setMethodVars body methodToCall.Signature methodToCall
                            )
                    | IntrinsicBody.CallSiteExpansion when
                        key.DeclaringTypeFullName = "System.StubHelpers.StubHelpers"
                        && key.MethodName = "NextCallReturnAddress"
                        ->
                        // The JIT replaces the call with the address its method's next call returns
                        // to, and stops inlining into that method and tail-calling out of it
                        // (`compHasNextCallRetAddr`); PawPrint does neither in any method. CoreLib's
                        // reflection invoke stubs (`InvokerEmitUtil`) pop the address at once, and
                        // CoreCLR's own interpreter runs that pair as nothing. A native int 0 stands
                        // in for the address, which the `pop` this thread runs next discards unread;
                        // the `pop` stays a step of its own, since entering it may be a join that
                        // widens the slots beneath (`StackShapeOfMethod`).
                        let callSite =
                            match activeMethodState.ExecutingMethod.Body with
                            | MethodBody.Il instructions when advanceProgramCounterOfCaller ->
                                Some (
                                    instructions.Locations.[activeMethodState.IlOpIndex],
                                    MethodState.peekNextInstruction activeMethodState
                                )
                            | _ -> None

                        match callSite with
                        | Some (IlOp.UnaryMetadataToken (UnaryMetadataTokenIlOp.Call, _),
                                Some (IlOp.Nullary NullaryIlOp.Pop)) ->
                            let state =
                                state
                                |> IlMachineState.pushToEvalStack
                                    (CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L)))
                                    thread
                                |> IlMachineState.advanceProgramCounter thread

                            IntrinsicOutcome.Handled (state, CallCommitment.Committed)
                        | _ ->
                            failwith
                                $"%s{Intrinsics.formatMethodKey key}: CoreCLR's JIT replaces a call to this method with the address the calling method's next call returns to. PawPrint has no representation of a code address, so it runs only a `call` whose next instruction pops the address unread, as CoreLib's reflection invoke stubs do (`InvokerEmitUtil`); this call is not one (%s{MethodOwner.describe activeMethodState.ExecutingMethod.Owner}::%s{activeMethodState.ExecutingMethod.Name} at IL_%04X{activeMethodState.IlOpIndex}: %A{callSite})"
                    | IntrinsicBody.CallSiteExpansion when
                        key.DeclaringTypeFullName = "System.Runtime.CompilerServices.AsyncHelpers"
                        && key.MethodName = "AsyncCallContinuation"
                        ->
                        // The hidden continuation the caller's last runtime-async call returned, which
                        // the JIT reads from its return register (`GT_ASYNC_CONTINUATION`) and
                        // CoreCLR's interpreter from a side slot it clears as it reads
                        // (`INTOP_GET_CONTINUATION`).
                        match activeMethodState.AsyncFrame with
                        | Some _ ->
                            // CoreCLR's interpreter calls this bad code (compiler.cpp): a method with
                            // the async calling convention suspends on a continuation rather than
                            // reading it.
                            failwith
                                $"%s{Intrinsics.formatMethodKey key}: called from %O{activeMethodState.ExecutingMethod}, which has runtime async's calling convention; only code without it (the task-returning thunk, the resumption stub) reads a call's hidden continuation"
                        | None ->

                        let continuation = activeMethodState.AsyncCallContinuation

                        let state =
                            state
                            |> IlMachineState.mapFrame
                                thread
                                threadState.ActiveMethodState
                                (fun frame ->
                                    { frame with
                                        AsyncCallContinuation = None
                                    }
                                )
                            |> IlMachineState.pushToEvalStack (CliType.ObjectRef continuation) thread

                        let state =
                            if advanceProgramCounterOfCaller then
                                IlMachineState.advanceProgramCounter thread state
                            else
                                state

                        IntrinsicOutcome.Handled (state, CallCommitment.Committed)
                    | IntrinsicBody.CallSiteExpansion when
                        key.DeclaringTypeFullName = "System.Runtime.CompilerServices.RuntimeHelpers"
                        && key.MethodName = "IsRuntimeAsync"
                        ->
                        // `compIsAsync()` of the calling method (importercalls.cpp), which is whether
                        // it has runtime async's calling convention.
                        let state =
                            IlMachineState.pushToEvalStack
                                (CliType.ofBool activeMethodState.AsyncFrame.IsSome)
                                thread
                                state

                        let state =
                            if advanceProgramCounterOfCaller then
                                IlMachineState.advanceProgramCounter thread state
                            else
                                state

                        IntrinsicOutcome.Handled (state, CallCommitment.Committed)
                    | IntrinsicBody.CallSiteExpansion when
                        key.DeclaringTypeFullName = "System.Runtime.CompilerServices.AsyncHelpers"
                        && key.MethodName = "TailAwait"
                        ->
                        // The JIT marks the frame's next call with runtime async's calling convention
                        // a tail await (`m_nextAwaitIsTail`), and refuses the intrinsic in a body that
                        // saves contexts.
                        match activeMethodState.AsyncFrame with
                        | Some (AsyncFrame.Transparent TailAwait.NotRequested) ->
                            let state =
                                state
                                |> IlMachineState.mapFrame
                                    thread
                                    threadState.ActiveMethodState
                                    (fun frame ->
                                        { frame with
                                            AsyncFrame = Some (AsyncFrame.Transparent TailAwait.Requested)
                                        }
                                    )

                            let state =
                                if advanceProgramCounterOfCaller then
                                    IlMachineState.advanceProgramCounter thread state
                                else
                                    state

                            IntrinsicOutcome.Handled (state, CallCommitment.Committed)
                        | other ->
                            failwith
                                $"%s{Intrinsics.formatMethodKey key}: called from %O{activeMethodState.ExecutingMethod}, whose frame is %A{other}; CoreCLR's JIT admits it only in runtime async's own machinery, once before each call it tail-awaits (\"TailAwait is not supported in async methods that capture contexts\")"
                    | IntrinsicBody.CallSiteExpansion when
                        key.DeclaringTypeFullName = "System.Runtime.CompilerServices.AsyncHelpers"
                        && key.MethodName = "AsyncSuspend"
                        ->
                        // `GT_RETURN_SUSPEND`: the calling method returns at once, with the argument
                        // as its hidden continuation.
                        match activeMethodState.AsyncFrame with
                        | None ->
                            failwith
                                $"%s{Intrinsics.formatMethodKey key}: called from %O{activeMethodState.ExecutingMethod}, which has the ordinary calling convention and so has no hidden continuation to return"
                        | Some _ ->

                        match IlMachineState.popEvalStack thread state with
                        | EvalStackValue.ObjectRef continuation, state ->
                            leaveBySuspension loggerFactory baseClassTypes thread continuation state
                            |> IntrinsicOutcome.Handled
                        | other, _ ->
                            failwith
                                $"%s{Intrinsics.formatMethodKey key}: %O{activeMethodState.ExecutingMethod} suspends on %O{other}, which is not a continuation"
                    | IntrinsicBody.CallSiteExpansion ->
                        failwith
                            $"%s{Intrinsics.formatMethodKey key}: CoreCLR's JIT replaces every call to this method with code of its own, and its IL is not what runs. Only code the runtime generates (IL stubs, the async resumption stub) and runtime-async methods call it, and PawPrint models none of those replacements"
                    | IntrinsicBody.VmSubstitution ->
                        match VmSubstitution.unsafeStub declaringAssy handle with
                        | Some stub ->
                            methodToCall
                            |> MethodInfo.setMethodVars (MethodBody.Il stub) methodToCall.Signature
                            |> fun methodToCall -> IntrinsicOutcome.RunBody (state, methodToCall)
                        | None ->

                        // A substitution that depends on the method's instantiation, which the VM
                        // makes for the whole body, so it is performed at any call.
                        match Intrinsics.primitiveOf state methodToCall with
                        | Some primitive -> performPrimitive primitive
                        | None ->
                            failwith
                                $"TODO: implement JIT intrinsic %s{Intrinsics.formatMethodKey key} in Intrinsics.call: CoreCLR's VM substitutes its body, and the IL CoreLib ships in its place cannot return"

        match outcome with
        | IntrinsicOutcome.Handled (state, commitment) -> state, commitment
        | IntrinsicOutcome.RunBody (state, methodToCall) ->

        let state, body =
            frameBody loggerFactory baseClassTypes declaringAssy methodToCall state

        let methodToCall = body.Method

        // Decision 7 of docs/plans/2026-11-11-runtime-async.md: the caller reads the hidden
        // continuation of its last runtime-async call before it calls anything else.
        match activeMethodState.AsyncCallContinuation with
        | None -> ()
        | Some continuation ->
            failwith
                $"BUG: %O{activeMethodState.ExecutingMethod} is calling %O{methodToCall} while it holds the continuation %O{continuation} that a runtime-async call returned, which it has not read through AsyncHelpers.AsyncCallContinuation()"

        // Get zero values for all parameters.
        //
        // These are the coercion targets for the popped arguments below, and they are
        // deliberately derived from the `methodToCall` post-resolution — i.e. the body we are
        // about to execute, not the declaration named at the call site. The two
        // differ under `in`-variance: dispatching `IContravariant<string>::Set(string)` selects
        // a body declaring `Set(object)`, and the argument must be coerced to the body's
        // parameter type. `thisArgCoercionTarget` and `createNewFrame` below share that basis.
        let state, argZeroObjects =
            ((state, []), methodToCall.Signature.ParameterTypes)
            ||> List.fold (fun (state, zeros) tyHandle ->
                let zero, state = IlMachineState.cliTypeZeroOfHandle state baseClassTypes tyHandle
                state, zero :: zeros
            )

        let argZeroObjects = List.rev argZeroObjects

        // Helper to pop and coerce a single argument
        let popAndCoerceArg zeroType methodState =
            let value, newState = MethodState.popFromStack methodState
            EvalStackValue.toArgumentCoerced zeroType value, newState

        let thisArgCoercionTarget
            (methodToCall : WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>)
            : CliType
            =
            let declaringAssembly =
                state.LoadedAssembly (methodToCall.DeclaringAssemblyFullName) |> Option.get

            let declaringType =
                declaringAssembly.TypeDefs.[methodToCall.RequiredDeclaringType.Definition.Get]

            if LoadedTypeInfo.isValueType baseClassTypes state.TypeSystem._LoadedAssemblies declaringType then
                CliType.RuntimePointer (CliRuntimePointer.Managed ManagedPointerSource.Null)
            else
                CliType.ObjectRef None

        // Pop exactly the method's declared parameters, leaving no `this` slot in the
        // resulting `Arguments` array.
        let popDeclaredParametersOnly () =
            let args = ImmutableArray.CreateBuilder (MethodInfo.arity methodToCall)
            let mutable currentState = activeMethodState

            for i = MethodInfo.arity methodToCall - 1 downto 0 do
                let arg, newState = popAndCoerceArg argZeroObjects.[i] currentState
                args.Add arg
                currentState <- newState

            args.Reverse ()
            args.ToImmutable (), currentState

        // Collect arguments based on calling convention
        let args, afterPop =
            if methodToCall.IsStatic then
                popDeclaredParametersOnly ()
            else

            match wasConstructing with
            | ConstructionState.Constructing _ ->
                // Instance method: handle `this` pointer
                let argCount = MethodInfo.arity methodToCall
                let args = ImmutableArray.CreateBuilder (argCount + 1)
                let mutable currentState = activeMethodState
                let thisArgTarget = thisArgCoercionTarget methodToCall

                // Constructor: `this` is on top of stack, by our own odd little calling convention
                // where Newobj puts the object pointer on top
                let thisArg, newState = popAndCoerceArg thisArgTarget currentState

                currentState <- newState

                // Pop remaining args in reverse
                for i = argCount - 1 downto 0 do
                    let arg, newState = popAndCoerceArg argZeroObjects.[i] currentState
                    args.Add arg
                    currentState <- newState

                args.Add thisArg
                args.Reverse ()
                args.ToImmutable (), currentState
            | ConstructionState.NotConstructing ->
                // Instance method: handle `this` pointer
                let argCount = MethodInfo.arity methodToCall
                let args = ImmutableArray.CreateBuilder (argCount + 1)
                let mutable currentState = activeMethodState
                let thisArgTarget = thisArgCoercionTarget methodToCall

                // Regular instance method: args then `this`
                for i = argCount - 1 downto 0 do
                    let arg, newState = popAndCoerceArg argZeroObjects.[i] currentState
                    args.Add arg
                    currentState <- newState

                let thisArg, newState =
                    let rawThis, newState = MethodState.popFromStack currentState

                    let coerced =
                        match thisArgTarget, rawThis with
                        | CliType.RuntimePointer _, EvalStackValue.ObjectRef addr ->
                            // Boxed value type receiver: implicit unbox to managed pointer
                            // into the heap object's value data.
                            CliType.RuntimePointer (
                                CliRuntimePointer.Managed (
                                    ManagedPointerSource.Byref
                                        {
                                            Root = ByrefRoot.HeapValue addr
                                            Projections = []
                                        }
                                )
                            )
                        | _ -> EvalStackValue.toCliTypeCoerced thisArgTarget rawThis

                    coerced, newState

                args.Add thisArg
                currentState <- newState

                args.Reverse ()
                args.ToImmutable (), currentState

        // What the callee's leaving by suspension does to its caller (decision 18 of
        // docs/plans/2026-11-11-runtime-async.md), which this call decides.
        let onSuspension : OnSuspension option =
            match body.AsyncFrame, activeMethodState.AsyncFrame, boundAwait with
            | None, _, None -> None
            | None, _, Some _ ->
                failwith
                    $"BUG: %O{activeMethodState.ExecutingMethod} binds an await to %O{methodToCall}, which has the ordinary calling convention"
            | Some _, None, None -> Some OnSuspension.CallerTakesContinuation
            | Some _, Some (AsyncFrame.Transparent TailAwait.Requested), None -> Some OnSuspension.TailAwait
            | Some _, Some (AsyncFrame.Transparent TailAwait.NotRequested), None
            | Some _, Some (AsyncFrame.SavesContexts _), None ->
                Some (
                    OnSuspension.CallerSuspends (SuspendedCallFlags.Continues ContinuationContextHandling.NoPreference)
                )
            | Some _, Some (AsyncFrame.AsyncVersion _), None ->
                failwith
                    $"BUG: %O{activeMethodState.ExecutingMethod}, an async version, calls %O{methodToCall}, which has runtime async's calling convention, other than in a tail shape or at a ret, which are the only such calls its IL makes"
            | Some _,
              Some (AsyncFrame.SavesContexts _),
              Some (OnSuspension.CallerSuspends (SuspendedCallFlags.Continues _) as onSuspension)
            | Some _,
              Some (AsyncFrame.AsyncVersion AsyncVersionStep.Running),
              Some (OnSuspension.TailAwait as onSuspension)
            | Some _,
              Some (AsyncFrame.AsyncVersion AsyncVersionStep.Running),
              Some (OnSuspension.CallerSuspends (SuspendedCallFlags.Continues ContinuationContextHandling.NoPreference) as onSuspension)
            | Some _,
              Some (AsyncFrame.AsyncVersion AsyncVersionStep.Running),
              Some (OnSuspension.CallerSuspends SuspendedCallFlags.ValueTaskAdaptedToTask as onSuspension) ->
                Some onSuspension
            | Some _, caller, Some onSuspension ->
                failwith
                    $"BUG: %O{activeMethodState.ExecutingMethod}, whose frame is %A{caller}, binds an await to %O{methodToCall} that does %A{onSuspension} if it suspends, which no JIT gives such a frame"

        // Helper to create new frame with assembly loading
        let rec createNewFrame state =
            let returnInfo =
                Some
                    {
                        JumpTo = threadState.ActiveMethodState
                        WasInitialisingType = wasInitialising
                        Constructing = wasConstructing
                        CallSiteIlOpIndex = callSiteIlOpIndexOverride |> Option.defaultValue afterPop.IlOpIndex
                        ReturnValueDisposition = constructedObjectDisposition
                        ExceptionEscape = exceptionEscape
                        OnSuspension = onSuspension
                    }

            let state, localTypes =
                ExecutionConcretization.concretizeLocals loggerFactory baseClassTypes methodToCall state

            match
                MethodState.Empty
                    state.TypeSystem.ConcreteTypes
                    baseClassTypes
                    state.TypeSystem._LoadedAssemblies
                    declaringAssy
                    methodToCall
                    methodGenerics
                    localTypes
                    args
                    returnInfo
            with
            | Ok frame ->
                match frame.Synchronized, body.VmStub, body.AsyncFrame with
                // The async version of a synchronized method holds its monitor round its body as the
                // method does. Its `ret` releases the monitor before the wrapped `ret`'s call of
                // `AsyncHelpers.TransparentAwait` (`impWrapTopOfStackInAwait`, jit/importer.cpp), as
                // `NullaryIlOp`'s `ret` asks `SynchronizedMethodMonitor` before `AsyncVersionReturn`;
                // that call is a tail await, so no frame of the method resumes after it.
                | Some _, None, Some (AsyncFrame.AsyncVersion _) -> ()
                | Some _, Some _, _
                | Some _, _, Some _ ->
                    failwith
                        $"TODO: %s{MethodOwner.describe methodToCall.Owner}::%s{methodToCall.Name} is synchronized, but its frame runs a VM stub (%b{body.VmStub.IsSome}) or has runtime async's calling convention (%b{body.AsyncFrame.IsSome}); PawPrint holds a synchronized method's monitor only round a method's own IL body with the ordinary calling convention, and what CoreCLR does with the others is unmeasured"
                | _ -> ()

                // A frame made once its body's shape is analysed starts out knowing it. One made
                // before resolves it at its first instruction, which is when the body is analysed:
                // after any `.cctor` its prologue runs, and never if the prologue throws.
                let stackShape =
                    match methodToCall.Body with
                    | MethodBody.Il _ ->
                        match Map.tryFind (StackShapeKey.ofIlMethod methodToCall) state.StackShapes with
                        | Some shape -> FrameStackShape.Resolved shape
                        | None -> FrameStackShape.Unresolved
                    // A frame that runs no IL never asks.
                    | MethodBody.InternalCall
                    | MethodBody.PInvoke
                    | MethodBody.RuntimeProvided _
                    | MethodBody.Abstract -> FrameStackShape.Unresolved
                    | MethodBody.MissingIl ->
                        failwith
                            $"BUG: making a frame of %s{MethodOwner.describe methodToCall.Owner}::%s{methodToCall.Name} to run a missing IL body, which frameBody refuses"
                    | MethodBody.AsyncIl _ ->
                        failwith
                            $"BUG: making a frame of %s{MethodOwner.describe methodToCall.Owner}::%s{methodToCall.Name} to run runtime-async IL, which frameBody gives a frame only as an IL body"

                state,
                { frame with
                    VmStub = body.VmStub
                    AsyncFrame = body.AsyncFrame
                    StackShape = stackShape
                }
            | Error toLoad ->
                let state' =
                    (state, toLoad)
                    ||> List.fold (fun s (asmRef : WoofWare.PawPrint.AssemblyReference) ->
                        let s, _, _ =
                            IlMachineState.loadAssembly
                                loggerFactory
                                (state.LoadedAssembly methodToCall.DeclaringAssemblyFullName |> Option.get)
                                (fst asmRef.Handle)
                                s

                        s
                    )

                createNewFrame state'

        let state, newFrame = createNewFrame state

        // The callee's prologue. Recorded on the frame rather than run here, and asked *after*
        // virtual resolution, so it names the type whose method actually runs: measured on
        // .NET 10, `callvirt IFace::M` resolving to `Impl.M` never runs `IFace`'s own
        // initialiser. A `.cctor` reached from here therefore unwinds through this frame and its
        // `TypeInitializationException` names this method, which is what the CLR reports.
        //
        // Only the calls ECMA-335 II.10.5.3.1 names as triggers arm one: a static method, an
        // instance constructor, or any instance method of a value type. An instance method call on
        // a reference-type object that already exists is not a trigger, and the difference is
        // observable — measured on .NET 10, an instance published by a `.cctor` that then threw
        // still answers a virtual call, while constructing another of the same type throws
        // `TypeInitializationException`. Arming every metadata method fails the first;
        // arming only statics and constructors fails the value-type clause.
        //
        // A `.cctor` frame is exempt too: it *is* the initialisation, and asking again would see
        // its own type in progress. `loadClass` answers `NothingToDo` for that, so this is an
        // optimisation rather than a correctness guard — but it keeps the invariant "a frame with
        // a pending init has not started" true of every frame that has one.
        let newFrame =
            if wasClassConstructor then
                newFrame
            else

            // The synthesised arm comes first, and asks its question *without* looking the
            // declaring type up: a method minted by `Reflection.Emit` is owned by a class with
            // no TypeDef row, so running the lookup below first would crash on every
            // dynamic-method call.
            match methodToCall with
            | MethodInfo.Synthesised (_, kind) ->
                if SynthesisedMethod.initialisesDeclaringType kind then
                    // No synthesised kind answers `true` today. When one does, it will need a
                    // declaring type to initialise, and this is where to look it up — separately
                    // from the metadata arm, because "which type does this synthesised method
                    // initialise" is a question about its semantics rather than about its owner.
                    failwith
                        $"TODO: %s{MethodOwner.describe methodToCall.Owner}::%s{methodToCall.Name} is a synthesised method whose kind claims to initialise its declaring type, but no path yet resolves which type that is"
                else
                    newFrame
            | MethodInfo.Metadata _ ->

            let handle =
                match
                    AllConcreteTypes.findExistingConcreteType
                        state.TypeSystem.ConcreteTypes
                        methodToCall.RequiredDeclaringType.Identity
                        methodToCall.DeclaringTypeGenerics
                with
                | Some handle -> handle
                | None ->
                    failwith
                        $"calling %s{MethodOwner.describe methodToCall.Owner}::%s{methodToCall.Name}: the resolved method's declaring type is not registered in AllConcreteTypes, so its initialiser cannot be scheduled"

            let initialises =
                match methodToCall.Body with
                | MethodBody.RuntimeProvided (RuntimeBehaviour.UnsafeAccessor _)
                | MethodBody.RuntimeProvided (RuntimeBehaviour.UnsafeAccessorInvalidKind _) ->
                    // CoreCLR binds an accessor's target while compiling its stub, which is before
                    // the method's prologue, so a declaration that fails to bind raises without
                    // its declaring type having been initialised. `UnsafeAccessorDispatch.execute`
                    // therefore runs this frame's initialisation itself, after binding.
                    false
                | _ ->

                if methodToCall.IsStatic then
                    true
                elif methodToCall.Name = ".ctor" then
                    // Identified by name, as elsewhere in the codebase. `wasConstructing` would be
                    // the wrong question: a derived constructor chaining to `base..ctor()` is not
                    // constructing a fresh object and yet does trigger the base type's
                    // initialiser — measured on .NET 10, `new Derived()` runs `Derived..cctor` and
                    // then `Base..cctor`, the latter from that chained call's own prologue.
                    true
                else
                    // An instance method of a *value type* is a trigger in its own right, and the
                    // only instance-method shape where that is observable: a class instance
                    // implies its constructor chain ran, and construction is itself a trigger,
                    // whereas `default(S)` runs nothing.
                    // `DelegateToValueTypeInstanceMethodRunsCctor.cs` is the case.
                    AllConcreteTypes.tryIsValueType
                        baseClassTypes
                        state.TypeSystem._LoadedAssemblies
                        state.TypeSystem.ConcreteTypes
                        handle
                    |> Option.defaultValue false

            if initialises then
                newFrame |> MethodState.withPendingTypeInit handle
            else
                newFrame

        let oldFrame =
            if wasClassConstructor || not advanceProgramCounterOfCaller then
                afterPop
            else
                afterPop |> MethodState.advanceProgramCounter

        // The tail await a frame of runtime async's machinery asked for is its next call with runtime
        // async's calling convention, which this is, and whose frame records it. An async version's
        // only such call is the last thing it does, whose result it returns.
        let oldFrame =
            match onSuspension, oldFrame.AsyncFrame with
            | Some OnSuspension.TailAwait, Some (AsyncFrame.Transparent TailAwait.Requested) ->
                { oldFrame with
                    AsyncFrame = Some (AsyncFrame.Transparent TailAwait.NotRequested)
                }
            | Some _, Some (AsyncFrame.AsyncVersion AsyncVersionStep.Running) ->
                let dropsResult =
                    match oldFrame.ExecutingMethod.Signature.ReturnType, methodToCall.Signature.ReturnType with
                    | MethodReturnType.Void, MethodReturnType.Void -> false
                    | MethodReturnType.Void, MethodReturnType.Returns _ -> true
                    | MethodReturnType.Returns returned, MethodReturnType.Returns result when returned = result -> false
                    | returned, result ->
                        failwith
                            $"BUG: %O{oldFrame.ExecutingMethod}, an async version returning %O{returned}, returns what %O{methodToCall} returns, %O{result}"

                { oldFrame with
                    AsyncFrame = Some (AsyncFrame.AsyncVersion (AsyncVersionStep.Returning dropsResult))
                }
            | _ -> oldFrame

        let _, newThreadState =
            ThreadState.pushActiveFrameWithCaller oldFrame newFrame threadState

        // The callee's frame is now active and the caller's PC has been advanced (unless the
        // caller asked otherwise): the call has happened.
        { state with
            ThreadState = state.ThreadState |> Map.add thread newThreadState
        },
        CallCommitment.Committed

    /// `callMethodWithCommitment` for the callers that do not need to distinguish whether the call
    /// committed by running or by raising: in both cases the returned state already reflects what
    /// happened, so there is nothing left to decide.
    ///
    /// Only for a call site whose target cannot be *refused*. An abort has nowhere to go in this
    /// return type, so it is a loud failure rather than a silently dropped outcome; a call site
    /// that can name a refusable target must use `callMethodWithCommitment` and propagate
    /// `CallCommitment.Aborted`, as `call`, `callvirt` and `calli` do.
    and callMethod
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (wasInitialising : ConcreteTypeHandle option)
        (wasConstructing : ConstructionState)
        (dispatch : CallDispatch)
        (wasClassConstructor : bool)
        (advanceProgramCounterOfCaller : bool)
        (methodGenerics : ImmutableArray<ConcreteTypeHandle>)
        (methodToCall : WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>)
        (thread : ThreadId)
        (threadState : ThreadState)
        (callSiteIlOpIndexOverride : int option)
        (constructedObjectDisposition : ReturnValueDisposition)
        (exceptionEscape : ExceptionEscape)
        (state : IlMachineState)
        : IlMachineState
        =
        callMethodWithCommitment
            loggerFactory
            baseClassTypes
            wasInitialising
            wasConstructing
            dispatch
            wasClassConstructor
            advanceProgramCounterOfCaller
            // Every caller of this wrapper is interpreter-internal machinery entering a method the
            // ordinary managed way: a class constructor, a delegate's constructor, a helper the
            // interpreter itself decided to run. None of them leaves cooperative mode, so a target
            // carrying `[UnmanagedCallersOnly]` is refused here just as it would be at a `call` --
            // and the wrapper's own guard below then fails loudly, because such a caller has no way
            // to propagate the abort.
            CallSiteTransition.StaysCooperative
            methodGenerics
            methodToCall
            thread
            threadState
            callSiteIlOpIndexOverride
            constructedObjectDisposition
            exceptionEscape
            None
            state
        |> function
            | state, CallCommitment.Committed
            | state, CallCommitment.Raised -> state
            | _, CallCommitment.Aborted fatal ->
                // This wrapper's return type has nowhere to put an abort, and dropping one would
                // let the caller carry on against a state whose process has already died. Its
                // callers all name a constructor, a class initialiser, or a specific BCL method,
                // and no guest that compiles can point any of those at a `[UnmanagedCallersOnly]`
                // method: C# admits the attribute only on ordinary method declarations (CS0592
                // rejects it on a static constructor), and the BCL targets are ours to choose.
                //
                // So reaching here means metadata PawPrint has no answer for, not a wrong call-site
                // choice — and CoreCLR's behaviour when its *own* machinery enters such a method is
                // not something we have been able to measure. Refuse rather than guess; see
                // docs/divergences.md, "`[UnmanagedCallersOnly]` declarations and unmanaged call
                // sites are not validated".
                let message = fatal.Message |> Option.defaultValue "<no message>"

                failwith
                    $"a call made through `callMethod` aborted the process (%O{fatal.Code}: %s{message}). PawPrint cannot say what should happen here: this wrapper serves the interpreter's own entries — class initialisers, constructors, chosen BCL helpers — and it is unmeasured whether CoreCLR applies the reverse-P/Invoke transition to those at all. A guest cannot produce this; hand-authored metadata can"

    /// Call the static CoreLib method `typeNamespace.typeName::methodName` with `arguments` from
    /// the active frame of `thread`, whose program counter stays where it is, as CoreCLR's JIT calls
    /// a helper it puts into a method's code; `disposition` says what the frame does once the
    /// helper returns, and `escape` what happens to an exception escaping it. `purpose` says why
    /// the runtime calls it, for diagnostics.
    and private callRuntimeHelper
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (typeNamespace : string)
        (typeName : string)
        (methodName : string)
        (arguments : CliType list)
        (disposition : ReturnValueDisposition)
        (escape : ExceptionEscape)
        (purpose : string)
        (thread : ThreadId)
        (state : IlMachineState)
        : IlMachineState * CallCommitment
        =
        let helper =
            CorelibEntryPoint.findCorelibStaticMethod
                baseClassTypes
                typeNamespace
                typeName
                methodName
                (List.length arguments)
                purpose

        let state, concretized =
            ExecutionConcretization.concretizeMethodWithAllGenerics
                loggerFactory
                baseClassTypes
                ImmutableArray.Empty
                helper
                ImmutableArray.Empty
                state

        let concretized, _ = BindingStop.bound concretized

        let state =
            (state, arguments)
            ||> List.fold (fun state argument -> IlMachineState.pushToEvalStack argument thread state)

        match
            callMethodWithCommitment
                loggerFactory
                baseClassTypes
                None
                ConstructionState.NotConstructing
                CallDispatch.Direct
                false
                false
                CallSiteTransition.StaysCooperative
                concretized.Generics
                concretized
                thread
                state.ThreadState.[thread]
                None
                disposition
                escape
                None
                state
        with
        | state, CallCommitment.Committed -> state, CallCommitment.Committed
        | _, CallCommitment.Raised ->
            failwith
                $"TODO: calling %s{typeNamespace}.%s{typeName}::%s{methodName} to %s{purpose} raised before it ran; what CoreCLR raises then is not modelled"
        | state, CallCommitment.Aborted fatal -> state, CallCommitment.Aborted fatal

    /// Call the static `AsyncHelpers.methodName` with `arguments` from the active frame of
    /// `thread`, a runtime-async frame whose program counter stays where it is, as CoreCLR's JIT
    /// calls the helpers it names for a frame's contexts and suspension (`getAsyncInfo`); `step` is
    /// what the frame does once the helper returns.
    and callAsyncHelper
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (methodName : string)
        (arguments : CliType list)
        (step : AsyncContextStep)
        (thread : ThreadId)
        (state : IlMachineState)
        : IlMachineState * CallCommitment
        =
        callRuntimeHelper
            loggerFactory
            baseClassTypes
            "System.Runtime.CompilerServices"
            "AsyncHelpers"
            methodName
            arguments
            (ReturnValueDisposition.ResumeAsyncContexts step)
            ExceptionEscape.AsyncContextHelper
            "save, restore and suspend a runtime-async body's contexts as CoreCLR's JIT does"
            thread
            state

    /// Call the static `Monitor.methodName`, one of `SynchronizedMethodHelpers.onRuntime`, with
    /// the monitor `monitor` from the active frame of `thread`, a synchronized method's frame whose
    /// program counter stays where it is, as CoreCLR's JIT calls its monitor helpers for a
    /// synchronized method (`fgCreateMonitorTree`); `step` is what the frame does once the helper
    /// returns.
    and callMonitorHelper
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (methodName : string)
        (monitor : SynchronizedMonitor)
        (step : SynchronizedMethodStep)
        (thread : ThreadId)
        (state : IlMachineState)
        : IlMachineState * CallCommitment
        =
        callRuntimeHelper
            loggerFactory
            baseClassTypes
            "System.Threading"
            "Monitor"
            methodName
            [
                CliType.ObjectRef (Some monitor.Lock)
                CliType.RuntimePointer (CliRuntimePointer.Managed monitor.LockTaken.Pointer)
            ]
            (ReturnValueDisposition.ResumeSynchronizedMethod step)
            ExceptionEscape.SynchronizedMethodHelper
            "take and release a synchronized method's monitor as CoreCLR's JIT does"
            thread
            state

    /// The active frame of `thread`, which has runtime async's calling convention, returns
    /// `continuation` as its hidden continuation: it suspends, runs no handler, and pushes no value
    /// (`GT_RETURN_SUSPEND`). What that does to its caller, the call that made the frame decided
    /// (`MethodReturnState.OnSuspension`): a frame of the ordinary convention reads the continuation
    /// through `AsyncHelpers.AsyncCallContinuation()` and gets a zero for the call's formal result;
    /// a frame of the async convention that made the call a tail await returns the same continuation
    /// in turn; any other suspends itself (`beginSuspension`); and CoreLib's dispatcher, if it
    /// resumed the frame, gets the continuation from its `calli`.
    and leaveBySuspension
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (thread : ThreadId)
        (continuation : ManagedHeapAddress)
        (state : IlMachineState)
        : IlMachineState * CallCommitment
        =
        let threadState = state.ThreadState.[thread]
        let leaving = threadState.MethodState

        match leaving.AsyncFrame with
        | None -> failwith $"BUG: %O{leaving.ExecutingMethod} is suspending, but it has the ordinary calling convention"
        // `AsyncHelpers.TailAwait()` marks the frame's next call with runtime async's calling
        // convention, which consumes the mark.
        | Some (AsyncFrame.Transparent TailAwait.Requested) ->
            failwith
                $"BUG: %O{leaving.ExecutingMethod} is suspending after AsyncHelpers.TailAwait(), but has made no call with runtime async's calling convention since"
        // An async version suspends only at the call that ends its IL.
        | Some (AsyncFrame.AsyncVersion AsyncVersionStep.Running) ->
            failwith
                $"BUG: %O{leaving.ExecutingMethod}, an async version, is suspending, but has made no call in a tail shape or at a ret"
        | Some (AsyncFrame.Transparent TailAwait.NotRequested)
        | Some (AsyncFrame.SavesContexts _)
        | Some (AsyncFrame.AsyncVersion (AsyncVersionStep.Returning _)) -> ()

        let returnState =
            match leaving.ReturnState with
            | Some returnState -> returnState
            | None ->
                failwith
                    $"BUG: %O{leaving.ExecutingMethod} is suspending at the bottom of its thread, where nothing could read its continuation"

        match returnState.WasInitialisingType, returnState.Constructing, returnState.ExceptionEscape with
        | None, ConstructionState.NotConstructing, ExceptionEscape.Propagate -> ()
        | initialising, constructing, escape ->
            failwith
                $"BUG: %O{leaving.ExecutingMethod} is suspending, but its frame was entered as no call with runtime async's calling convention is (initialising %O{initialising}, %O{constructing}, %O{escape})"

        let threadState = threadState |> ThreadState.popActiveFrameTo returnState.JumpTo

        let state =
            { state with
                ThreadState = state.ThreadState |> Map.add thread threadState
            }

        let callerId = returnState.JumpTo
        let caller = threadState.MethodState

        match returnState.OnSuspension, returnState.ReturnValueDisposition with
        | Some OnSuspension.CallerTakesContinuation, ReturnValueDisposition.ResumedAsync _ ->
            IlMachineState.pushToEvalStack (CliType.ObjectRef (Some continuation)) thread state,
            CallCommitment.Committed
        | Some OnSuspension.CallerTakesContinuation, ReturnValueDisposition.PushToCaller ->
            if caller.AsyncFrame.IsSome then
                failwith
                    $"BUG: %O{leaving.ExecutingMethod} is suspending to %O{caller.ExecutingMethod} as to a caller that takes its continuation, but the caller has runtime async's calling convention"

            let state =
                IlMachineState.mapFrame
                    thread
                    callerId
                    (fun frame ->
                        { frame with
                            AsyncCallContinuation = Some continuation
                        }
                    )
                    state

            // The call's formal result is undefined once it has suspended.
            let state =
                match leaving.ExecutingMethod.Signature.ReturnType with
                | MethodReturnType.Void -> state
                | MethodReturnType.Returns ty ->
                    let zero, state = IlMachineState.cliTypeZeroOfHandle state baseClassTypes ty
                    IlMachineState.pushToEvalStack zero thread state

            state, CallCommitment.Committed
        | Some OnSuspension.TailAwait, ReturnValueDisposition.PushToCaller ->
            leaveBySuspension loggerFactory baseClassTypes thread continuation state
        | Some (OnSuspension.CallerSuspends flags), ReturnValueDisposition.PushToCaller ->
            beginSuspension
                loggerFactory
                baseClassTypes
                thread
                returnState.CallSiteIlOpIndex
                leaving.ExecutingMethod.Signature.ReturnType
                flags
                continuation
                state
        | None, _ ->
            failwith
                $"BUG: %O{leaving.ExecutingMethod} is suspending, but its frame was made without saying what its caller does if it suspends"
        | Some onSuspension, disposition ->
            failwith
                $"BUG: %O{leaving.ExecutingMethod} is suspending, its caller doing %A{onSuspension}, but wanting its product as %A{disposition}, which no call with runtime async's calling convention does"

    /// The active frame of `thread`, a runtime-async frame whose call at `callSite`, which returns
    /// `awaited`, has just suspended with `calleeContinuation`, suspends too
    /// (`AsyncTransformation::CreateSuspension`): it makes a continuation of its own, with an
    /// exception slot if the call lies in a `try` region and with the flags `flags` give, links
    /// it after the callee's, and calls the CoreLib helper that captures the thread's
    /// `ExecutionContext` into it (and, for a frame that saves contexts, puts back the ones the frame
    /// found on entry). Once that returns, `completeSuspension` saves the frame and leaves.
    and beginSuspension
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (thread : ThreadId)
        (callSite : int)
        (awaited : MethodReturnType<ConcreteTypeHandle>)
        (flags : SuspendedCallFlags)
        (calleeContinuation : ManagedHeapAddress)
        (state : IlMachineState)
        : IlMachineState * CallCommitment
        =
        let frame = state.ThreadState.[thread].MethodState
        let method = frame.ExecutingMethod

        // Roslyn moves an await out of a handler, and neither CoreCLR's JIT nor its interpreter
        // can suspend in one, so no IL CoreCLR runs suspends here.
        match AsyncSuspension.handlersAround method callSite with
        | [] -> ()
        | (start, finish) :: _ ->
            failwith
                $"TODO: %O{method} suspends at its await at IL_%04X{callSite}, which lies in a filter or handler (IL_%04X{start} to IL_%04X{finish}); CoreCLR cannot suspend there, and PawPrint refuses to"

        match frame.AsyncFrame, flags with
        | Some (AsyncFrame.SavesContexts (AsyncContextHandling.Captured _)), SuspendedCallFlags.Continues _
        | Some (AsyncFrame.Transparent _), SuspendedCallFlags.Continues ContinuationContextHandling.NoPreference
        | Some (AsyncFrame.AsyncVersion (AsyncVersionStep.Returning _)),
          SuspendedCallFlags.Continues ContinuationContextHandling.NoPreference
        | Some (AsyncFrame.AsyncVersion (AsyncVersionStep.Returning _)), SuspendedCallFlags.ValueTaskAdaptedToTask -> ()
        | other, flags ->
            failwith
                $"BUG: %O{method} is suspending at IL_%04X{callSite}, its continuation flagged %O{flags}, but its frame is %A{other}"

        let layout =
            AsyncSuspension.layoutAwaiting
                (not (AsyncSuspension.tryRegionsAround method callSite).IsEmpty)
                flags
                awaited

        let continuation, state =
            AsyncSuspension.allocateContinuation loggerFactory baseClassTypes layout state

        let resumeInfo, state = AsyncSuspension.allocateResumeInfo method callSite state

        let state =
            state
            |> AsyncSuspension.initialiseContinuation continuation layout flags resumeInfo callSite
            |> AsyncSuspension.link calleeContinuation continuation

        let suspension : PendingSuspension =
            {
                Continuation = continuation
                Layout = layout
                ResumeInfo = resumeInfo
                CallSite = callSite
            }

        match frame.AsyncFrame with
        | Some (AsyncFrame.SavesContexts (AsyncContextHandling.Captured contexts)) ->
            let pointer (pointer : ManagedPointerSource) : CliType =
                CliType.RuntimePointer (CliRuntimePointer.Managed pointer)

            // Each helper captures the thread's `ExecutionContext` into the continuation and puts
            // back the contexts the frame found on entry (`GetSuspensionContextHelper`).
            let finishContextHandling =
                [
                    pointer (AsyncSuspension.slotPointer continuation ContinuationSlot.ExecutionContext)
                    CliType.ofBool contexts.Resumed
                    CliType.ObjectRef contexts.ExecutionContext
                    CliType.ObjectRef contexts.SynchronizationContext
                ]

            let helper, args, state =
                match flags with
                | SuspendedCallFlags.Continues ContinuationContextHandling.ContinueOnCapturedContext ->
                    // `FinishSuspensionWithContinuationContext(ref continuationContext, ref flags,
                    // ref execCtx, resumed, previousExecCtx, previousSyncCtx)` also records where the
                    // continuation continues: the thread's `SynchronizationContext` or
                    // `TaskScheduler`, in the slot, with the flag that says which.
                    let flagsPointer, state =
                        AsyncSuspension.flagsPointer loggerFactory baseClassTypes continuation state

                    let args =
                        pointer (AsyncSuspension.slotPointer continuation ContinuationSlot.ContinuationContext)
                        :: pointer flagsPointer
                        :: finishContextHandling

                    "FinishSuspensionWithContinuationContext", args, state
                | SuspendedCallFlags.Continues ContinuationContextHandling.NoPreference
                | SuspendedCallFlags.Continues ContinuationContextHandling.ContinueOnThreadPool
                | SuspendedCallFlags.ValueTaskAdaptedToTask ->
                    // `FinishSuspensionNoContinuationContext(ref execCtx, resumed, previousExecCtx,
                    // previousSyncCtx)`.
                    "FinishSuspensionNoContinuationContext", finishContextHandling, state

            callAsyncHelper
                loggerFactory
                baseClassTypes
                helper
                args
                (AsyncContextStep.AfterFinishSuspension suspension)
                thread
                state
        | Some (AsyncFrame.Transparent _)
        | Some (AsyncFrame.AsyncVersion _) ->
            // A method of runtime async's own machinery or an async version saves no contexts, so
            // its suspension captures the `ExecutionContext` itself, from a call of
            // `CaptureExecutionContext()` (`FinishContextHandlingAndSuspension`). CoreLib's only such
            // await of its own machinery is `AwaitTaskWithRareOptions`'s, of `UnsafeAwaitAwaiter`,
            // reached by an await of a task configured with `ConfigureAwaitOptions.SuppressThrowing`;
            // an async version suspends so at a tail shape whose call is not a tail await.
            callAsyncHelper
                loggerFactory
                baseClassTypes
                "CaptureExecutionContext"
                []
                (AsyncContextStep.AfterCaptureExecutionContext suspension)
                thread
                state
        | other -> failwith $"BUG: %O{method} is suspending at IL_%04X{callSite}, but its frame is %A{other}"

    /// The active frame of `thread`, which has made `suspension` for itself and finished its
    /// contexts' handling, leaves for `IlMachineState.SuspendedAsyncFrames`, as a suspension keeps
    /// it (`AsyncSuspension.suspendedFrame`), and returns its continuation.
    and completeSuspension
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (thread : ThreadId)
        (suspension : PendingSuspension)
        (state : IlMachineState)
        : IlMachineState * CallCommitment
        =
        let frame, state =
            AsyncSuspension.suspendedFrame baseClassTypes state.ThreadState.[thread].MethodState state

        let state =
            { state with
                Threading =
                    { state.Threading with
                        SuspendedAsyncFrames =
                            SuspendedFrames.suspend
                                suspension.Continuation
                                {
                                    Frame = frame
                                    Layout = suspension.Layout
                                    ResumeInfo = suspension.ResumeInfo
                                    CallSite = suspension.CallSite
                                }
                                state.SuspendedAsyncFrames
                    }
            }

        leaveBySuspension loggerFactory baseClassTypes thread suspension.Continuation state

    and loadClass
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (ty : ConcreteTypeHandle)
        (currentThread : ThreadId)
        (state : IlMachineState)
        : StateLoadResult
        =
        let logger = loggerFactory.CreateLogger "LoadClass"

        match TypeInitTable.tryGet ty state.TypeInitTable with
        | Some TypeInitState.Initialized ->
            // Type already initialized; nothing to do
            StateLoadResult.NothingToDo state
        | Some (TypeInitState.Failed (tieAddr, tieType)) ->
            // The .cctor previously threw. Per ECMA-335, subsequent access should throw
            // TypeInitializationException. We rethrow the *same* cached instance to match
            // CLR identity semantics (ReferenceEquals across repeated accesses), clearing
            // whatever trace its previous raise left as CoreCLR's `DoRunClassInitThrowing` does.
            let state =
                ExceptionDispatching.clearStackTraceForThrow baseClassTypes tieAddr state

            match
                ExceptionDispatching.throwExceptionObject
                    loggerFactory
                    baseClassTypes
                    state
                    currentThread
                    (TraceHeadOrigin.RuntimeRaise RuntimeRaiseSite.TypeInitializerFailedEarlier)
                    tieAddr
                    tieType
            with
            | ExceptionDispatchResult.Dispatched state -> StateLoadResult.ThrowingTypeInitializationException state
            | ExceptionDispatchResult.ExceptionUnhandled (state, exn) ->
                StateLoadResult.UnhandledTypeInitializationException (state, exn)
        | Some (TypeInitState.InProgress tid) when tid = currentThread ->
            // We're already initializing this type on this thread; just proceed with the initialisation, no extra
            // class loading required.
            StateLoadResult.NothingToDo state
        | Some (TypeInitState.InProgress blocker) ->
            if ThreadState.classInitWaitChainReaches currentThread blocker state.ThreadState then
                // `blocker` is (transitively) waiting for a type whose initialisation this thread
                // owns, so parking here would deadlock. ECMA-335 II.10.5.3.3 step 2.2.2: proceed
                // and see the type as `blocker` has left it so far, exactly as for the
                // same-thread re-entry above.
                StateLoadResult.NothingToDo state
            else
                // Another thread owns this type's .cctor lock. Surface the blocker so the caller
                // can translate to `WhatWeDid.BlockedOnClassInit blocker`; the scheduler then
                // parks this thread until `blocker` makes progress or its cctor fails. We
                // deliberately do not touch `state` (no WithTypeBeginInit, no PC advance): on
                // wake-up the caller retries the same opcode and re-enters loadClass to observe
                // the new TypeInitTable entry.
                StateLoadResult.Blocked (state, blocker)
        | None ->
            // We have work to do!

            // Look up the concrete type from the handle
            let concreteType =
                match AllConcreteTypes.lookup ty state.TypeSystem.ConcreteTypes with
                | Some ct -> ct
                | None -> failwith $"ConcreteTypeHandle {ty} not found in ConcreteTypes mapping"

            let sourceAssembly =
                state.LoadedAssembly concreteType.AssemblyFullName |> Option.get

            let typeDef =
                match sourceAssembly.TypeDefs.TryGetValue concreteType.Definition.Get with
                | false, _ ->
                    failwith
                        $"Failed to find type definition {concreteType.Definition.Get} in {concreteType.AssemblyFullName}"
                | true, v -> v

            logger.LogDebug ("Resolving type {TypeDefNamespace}.{TypeDefName}", typeDef.Namespace, typeDef.Name)

            // The CLR does not eagerly run base type initializers before the current type's .cctor.
            // Base types get initialized later when their own constructors or static members are touched.
            // TODO: also need to initialise any prerequisites that the CLI genuinely requires here;
            // if so, do them *before* WithTypeBeginInit, otherwise a suspended prerequisite causes
            // retries to see "in-progress" and skip this type's own .cctor.
            let state = state.WithTypeBeginInit currentThread ty

            // Find the class constructor (.cctor) if it exists
            let cctor =
                typeDef.Methods
                |> List.tryFind (fun method -> method.Name = ".cctor" && method.IsStatic && MethodInfo.arity method = 0)

            match cctor with
            | Some cctorMethod ->
                // Call the class constructor! We concretize manually and call `callMethod` directly,
                // because we're already in the middle of loading this class.
                let currentThreadState = state.ThreadState.[currentThread]

                // Convert the method's type generics from TypeDefn to ConcreteTypeHandle
                let cctorMethodWithTypeGenerics =
                    cctorMethod
                    |> MethodInfo.mapTypeGenerics (fun (par, _) -> concreteType.Generics.[par.SequenceNumber])

                // Convert method generics (should be empty for cctor)
                let cctorMethodWithMethodGenerics =
                    cctorMethodWithTypeGenerics
                    |> MethodInfo.mapMethodGenerics (fun _ -> failwith "cctor cannot be generic")

                // Convert method signature from TypeDefn to ConcreteTypeHandle using concretization
                let state, convertedSignature =
                    cctorMethodWithMethodGenerics.Signature
                    |> IlMachineState.concretizeMethodSignature
                        loggerFactory
                        baseClassTypes
                        state
                        concreteType.AssemblyFullName
                        concreteType.Generics
                        // no method generics for cctor
                        ImmutableArray.Empty


                let fullyConvertedMethod =
                    MethodInfo.setMethodVars
                        cctorMethodWithMethodGenerics.Body
                        convertedSignature
                        cctorMethodWithMethodGenerics

                callMethod
                    loggerFactory
                    baseClassTypes
                    (Some ty)
                    ConstructionState.NotConstructing
                    CallDispatch.Direct
                    true
                    false
                    // constructor is surely not generic
                    ImmutableArray.Empty
                    fullyConvertedMethod
                    currentThread
                    currentThreadState
                    None
                    ReturnValueDisposition.PushToCaller
                    ExceptionEscape.Propagate
                    state
                |> FirstLoadThis
            | None ->
                // No constructor, just continue.
                // Mark the type as initialized.
                let state = state.WithTypeEndInit currentThread ty

                NothingToDo state

    and ensureTypeInitialised
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (thread : ThreadId)
        (ty : ConcreteTypeHandle)
        (state : IlMachineState)
        : IlMachineState * WhatWeDid
        =
        match loadClass loggerFactory baseClassTypes ty thread state with
        | StateLoadResult.NothingToDo state -> state, WhatWeDid.Executed
        | StateLoadResult.FirstLoadThis state -> state, WhatWeDid.SuspendedForClassInit
        | StateLoadResult.ThrowingTypeInitializationException state ->
            state, WhatWeDid.ThrowingTypeInitializationException
        | StateLoadResult.UnhandledTypeInitializationException (state, exn) -> state, WhatWeDid.UnhandledException exn
        | StateLoadResult.Blocked (state, blockedBy) -> state, WhatWeDid.BlockedOnClassInit blockedBy

    /// `raiseRuntimeException` once it has checked `origin`: raise `exceptionTypeInfo`, unchecked.
    and private raiseUncheckedRuntimeException
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (exceptionTypeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (fields : RuntimeExceptionField list)
        (currentThread : ThreadId)
        (state : IlMachineState)
        : IlMachineState * WhatWeDid
        =
        // This is part of the `callMethod` recursion group only because it needs to call
        // `callMethod` to run the ctor, and `callMethod` needs to call it to service
        // `IntrinsicResult.RaiseException`.
        //
        // Allocate the zero-initialised exception with _HResult pre-set.  This deliberately
        // bypasses ensureTypeInitialised: opcode-manufactured exceptions are produced by the
        // runtime rather than by guest `newobj` class-initialisation semantics.
        let addr, _exnHandle, state =
            ExceptionDispatching.allocateRuntimeException loggerFactory baseClassTypes exceptionTypeInfo state

        constructRuntimeException
            loggerFactory
            baseClassTypes
            exceptionTypeInfo
            (fun method -> MethodInfo.arity method = 0)
            "parameterless"
            addr
            []
            (RuntimeExceptionMaking.Raised fields)
            currentThread
            state

    /// Run the constructor of an exception the runtime itself is making, on the already-allocated
    /// `addr`, and return to the dispatch loop; when it returns, `making` says what happens to the
    /// object before it is dispatched (see `RuntimeExceptionMaking`). `isConstructor` picks the
    /// constructor, which `description` names for a failure to find exactly one, and `arguments`
    /// are what it is passed after `this`.
    and private constructRuntimeException
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (exceptionTypeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        (isConstructor :
            WoofWare.PawPrint.MethodInfo<GenericParamFromMetadata, GenericParamFromMetadata, TypeDefn> -> bool)
        (description : string)
        (addr : ManagedHeapAddress)
        (arguments : CliType list)
        (making : RuntimeExceptionMaking)
        (currentThread : ThreadId)
        (state : IlMachineState)
        : IlMachineState * WhatWeDid
        =
        let assy =
            state.TypeSystem._LoadedAssemblies.ByDefinitionName exceptionTypeInfo.AssemblyFullName

        let typeDef = assy.TypeDefs.[exceptionTypeInfo.Identity.TypeDefinition.Get]

        if not typeDef.Generics.IsEmpty then
            failwith
                $"raiseRuntimeException: expected non-generic exception type, but %s{exceptionTypeInfo.Namespace}.%s{exceptionTypeInfo.Name} has %i{typeDef.Generics.Length} generic parameter(s)"

        let ctor =
            match
                typeDef.Methods
                |> List.filter (fun method -> method.Name = ".ctor" && not method.IsStatic && isConstructor method)
            with
            | [ ctor ] -> ctor
            | found ->
                failwith
                    $"raiseRuntimeException: expected one %s{description} .ctor on %s{exceptionTypeInfo.Namespace}.%s{exceptionTypeInfo.Name}, found %d{found.Length}"
            // The type has no generic parameters (guarded above), so any GenericParamFromMetadata
            // in the ctor's type-generic positions is unreachable. Map them to TypeDefn to satisfy
            // concretizeMethodForExecution's signature.
            |> MethodInfo.mapTypeGenerics (fun _ ->
                failwith<TypeDefn> "raiseRuntimeException: exception type was unexpectedly generic"
            )

        // Push the ctor's arguments, then the allocated object ref as `this` on top of them: a
        // constructing call takes `this` from the top of the stack, as `newobj` leaves it.
        let state =
            (state, arguments)
            ||> List.fold (fun state argument -> IlMachineState.pushToEvalStack argument currentThread state)
            |> IlMachineState.pushToEvalStack (CliType.ObjectRef (Some addr)) currentThread

        // Call the ctor, marking the return state so that returnStackFrame dispatches
        // the exception instead of pushing the object onto the caller's eval stack.
        // Do NOT advance the caller's PC: when the ctor returns and exception dispatch
        // begins, handler lookup and the stack-trace frame must see the faulting
        // instruction's PC, not the next instruction.  (Same class of bug as call-site
        // vs resumed-PC for cross-frame unwinding, which CallSiteIlOpIndex solves.)
        let state, concretizedCtorResult =
            ExecutionConcretization.concretizeMethodForExecution
                loggerFactory
                baseClassTypes
                currentThread
                ctor
                None
                None
                state

        let concretizedCtor, ctorDeclaringTypeHandle =
            BindingStop.bound concretizedCtorResult

        let threadState = state.ThreadState.[currentThread]

        let escape =
            match making with
            | RuntimeExceptionMaking.Raised _ -> ExceptionEscape.Propagate
            | RuntimeExceptionMaking.WrappedNonException -> ExceptionEscape.RaisedAgainFromCaller

        let state =
            callMethod
                loggerFactory
                baseClassTypes
                None
                (ConstructionState.Constructing addr) // weAreConstructingObj
                CallDispatch.Direct
                false // wasClassConstructor
                false // do NOT advance caller PC — dispatch needs the faulting instruction's offset
                concretizedCtor.Generics
                concretizedCtor
                currentThread
                threadState
                None
                (ReturnValueDisposition.DispatchAsException making)
                escape
                state

        // Discharge the ctor frame's prologue without running it, holding the allocation's
        // bypass of class initialisation. `callMethod` arms a type-initialisation check on every
        // metadata callee it pushes, which for this one would run the exception type's own
        // `.cctor` — guest code, in the middle of manufacturing a runtime exception, able to
        // replace it with a `TypeInitializationException`.
        //
        // Latent as it stands: no exception type this path manufactures has a `.cctor` in the
        // CoreLib we resolve. CoreCLR reaches these through `EEException::CreateThrowable`
        // and `WrapNonCompliantException` rather than through a JIT'd prologue.
        //
        // Checked rather than assumed, because clearing the flag off the wrong frame would
        // silently let a `.cctor` run somewhere else instead: the frame `callMethod` just
        // pushed must be active, and must be awaiting this very exception type.
        let threadState = state.ThreadState.[currentThread]
        let ctorFrameId = threadState.ActiveMethodState

        match threadState.MethodState.PendingTypeInit with
        | Some pending when pending = ctorDeclaringTypeHandle ->
            state
            |> IlMachineState.mapFrame currentThread ctorFrameId MethodState.clearPendingTypeInit,
            WhatWeDid.Executed
        | other ->
            failwith
                $"logic error: manufacturing %s{exceptionTypeInfo.Namespace}.%s{exceptionTypeInfo.Name} pushed a constructor frame whose pending type initialisation is %O{other}, not the exception's own type %O{ctorDeclaringTypeHandle}; the class-initialisation bypass cannot be applied to it"

    /// A `throw` has thrown `thrown`, which is not an exception: wrap it as CoreCLR's
    /// `WrapNonCompliantException` (excep.cpp) does, in a `RuntimeWrappedException` made by its
    /// `(object)` constructor, and dispatch the wrapper from the `throw` in the object's place. The
    /// `throw`'s program counter is not advanced.
    ///
    /// If the constructor raises, what it raised is dispatched instead. On .NET 10 the runtime
    /// runs the constructor itself and raises that again from the `throw`, continuing its trace
    /// (`ExceptionEscape.RaisedAgainFromCaller`). On .NET 11 it runs the constructor inside the
    /// CoreLib helper `Exception.CreateRuntimeWrappedException`, and first preserves the trace of
    /// what that caught (`resumeVmRaise`), so the `throw`'s raise begins a fresh one.
    and wrapNonException
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (thrown : ManagedHeapAddress)
        (currentThread : ThreadId)
        (state : IlMachineState)
        : ExecutionResult
        =
        // CoreCLR records the wrapper's type before it allocates, so even a wrap whose
        // constructor raises teaches the runtime which type to unwrap.
        let state =
            { state with
                Globals =
                    { state.Globals with
                        HasWrappedNonException = true
                    }
            }

        match EmulatedRuntime.ofCoreLib baseClassTypes.Corelib with
        | EmulatedRuntime.Net10 ->
            let wrapperType =
                baseClassTypes.Corelib.TryGetTopLevelTypeDef "System.Runtime.CompilerServices" "RuntimeWrappedException"
                |> Option.defaultWith (fun () ->
                    failwith
                        $"%s{baseClassTypes.Corelib.DefinitionFullName} defines no System.Runtime.CompilerServices.RuntimeWrappedException, in which the runtime wraps a thrown object that is not an exception"
                )

            // `AllocateObject`: zero-initialised, with no class initialisation; the constructor sets
            // `_HResult` and `_message` itself.
            let addr, _wrapperHandle, state =
                ExceptionDispatching.allocateUnconstructed loggerFactory baseClassTypes wrapperType state

            constructRuntimeException
                loggerFactory
                baseClassTypes
                wrapperType
                (fun method -> method.Signature.ParameterTypes = [ TypeDefn.PrimitiveType PrimitiveType.Object ])
                "(object)"
                addr
                [ CliType.ObjectRef (Some thrown) ]
                RuntimeExceptionMaking.WrappedNonException
                currentThread
                state
            |> ExecutionResult.stepped
        | EmulatedRuntime.Net11 ->
            // The VM's protected locals: the thrown object, the wrapper, and the implied
            // `Exception*` slot `UnmanagedCallersOnlyCaller::InvokeThrowing` appends.
            let thrownCell, pool =
                NativeReferenceCell.allocate (Some thrown) (IlMachineState.getNativeMemoryPool state)

            let result, pool = NativeReferenceCell.allocate None pool
            let raised, pool = NativeReferenceCell.allocate None pool
            let state = IlMachineState.setNativeMemoryPool pool state

            callVmExceptionHelper
                loggerFactory
                baseClassTypes
                "CreateRuntimeWrappedException"
                "WrapNonCompliantException"
                [ thrownCell ; result ; raised ]
                (VmRaiseStep.AfterCreate (thrownCell, result, raised))
                currentThread
                state

    /// Call the static `[UnmanagedCallersOnly]` helper `methodName` of `System.Exception`, as .NET
    /// 11's `runtimeCaller` does on the way to raising an exception from the active frame, passing a
    /// pointer to each of `arguments`; `step` is what the runtime does once it returns.
    and private callVmExceptionHelper
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (methodName : string)
        (runtimeCaller : string)
        (arguments : NativeReferenceCell list)
        (step : VmRaiseStep)
        (currentThread : ThreadId)
        (state : IlMachineState)
        : ExecutionResult
        =
        let helper =
            CorelibEntryPoint.findCorelibStaticMethod
                baseClassTypes
                "System"
                "Exception"
                methodName
                (List.length arguments)
                $"raise an exception as .NET 11's %s{runtimeCaller} does"

        let state, concretizedResult =
            ExecutionConcretization.concretizeMethodWithTypeGenerics
                loggerFactory
                baseClassTypes
                ImmutableArray.Empty
                helper
                None
                baseClassTypes.Corelib.DefinitionFullName
                ImmutableArray.Empty
                state

        let concretized, _declaringType = BindingStop.bound concretizedResult

        let state =
            (state, arguments)
            ||> List.fold (fun state cell ->
                IlMachineState.pushToEvalStack
                    (CliType.RuntimePointer (CliRuntimePointer.Managed cell.Pointer))
                    currentThread
                    state
            )

        // The VM calls an `[UnmanagedCallersOnly]` method from native code
        // (`UnmanagedCallersOnlyCaller`), which is the transition such a method admits. The
        // raising frame's instruction is not finished, so its program counter stays where it is:
        // the exception the runtime settles on is dispatched from it.
        let state, commitment =
            callMethodWithCommitment
                loggerFactory
                baseClassTypes
                None
                ConstructionState.NotConstructing
                CallDispatch.Direct
                false
                false
                CallSiteTransition.EntersPreemptive
                concretized.Generics
                concretized
                currentThread
                state.ThreadState.[currentThread]
                None
                (ReturnValueDisposition.ResumeVmRaise step)
                (ExceptionEscape.UnhandledAtNativeCaller runtimeCaller)
                None
                state

        match commitment with
        | CallCommitment.Committed -> ExecutionResult.stepped (state, WhatWeDid.Executed)
        | CallCommitment.Raised ->
            failwith
                $"TODO: calling System.Exception.%s{methodName}, which .NET 11's %s{runtimeCaller} calls on the way to raising an exception, raised before it ran; what CoreCLR raises then is not modelled"
        | CallCommitment.Aborted fatal -> ExecutionResult.Aborted (state, currentThread, fatal)

    /// Do what .NET 11's runtime does next once the helper whose frame carried `step` has returned
    /// to the frame the runtime is raising from, which is active: dispatch the exception the runtime
    /// has settled on, or call `Exception.InternalPreserveStackTrace` on the one it is about to
    /// raise.
    ///
    /// Each exception a helper caught is raised through `COMPlusThrow`, which first preserves its
    /// trace (`ExceptionPreserveStackTrace`), and raises instead whatever preserving it raised,
    /// preserving that in turn. That recursion is on the native stack, which real .NET 11
    /// overflows if every preserve raises; PawPrint follows a bounded number of re-raises and then
    /// refuses.
    and resumeVmRaise
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (step : VmRaiseStep)
        (currentThread : ThreadId)
        (state : IlMachineState)
        : ExecutionResult
        =
        let read (cell : NativeReferenceCell) : ManagedHeapAddress option =
            NativeReferenceCell.read cell (IlMachineState.getNativeMemoryPool state)

        let free (cells : NativeReferenceCell list) (state : IlMachineState) : IlMachineState =
            (IlMachineState.getNativeMemoryPool state, cells)
            ||> List.fold (fun pool cell -> NativeReferenceCell.free cell pool)
            |> fun pool -> IlMachineState.setNativeMemoryPool pool state

        match step with
        | VmRaiseStep.AfterCreate (thrown, result, raised) ->
            match read raised, read result with
            | None, Some wrapper ->
                state
                |> free [ thrown ; result ; raised ]
                |> raiseFromVmSite loggerFactory baseClassTypes VmRaiseSite.NonExceptionThrow wrapper currentThread
            | None, None ->
                failwith
                    "logic error: Exception.CreateRuntimeWrappedException returned having stored neither a wrapper nor an exception, though its body stores one or the other"
            | Some caught, None ->
                state
                |> free [ thrown ; result ; raised ]
                |> preserveForVmRaise loggerFactory baseClassTypes VmRaiseSite.NonExceptionThrow caught 0 currentThread
            | Some caught, Some wrapper ->
                failwith
                    $"logic error: Exception.CreateRuntimeWrappedException stored both a wrapper (%O{wrapper}) and an exception (%O{caught}), though it stores the wrapper only once the constructor has returned"
        | VmRaiseStep.AfterPreserve (site, candidate, preserved, raised, reraises) ->
            match read raised with
            | None ->
                state
                |> free [ preserved ; raised ]
                |> raiseFromVmSite loggerFactory baseClassTypes site candidate currentThread
            | Some caught ->
                state
                |> free [ preserved ; raised ]
                |> preserveForVmRaise loggerFactory baseClassTypes site caught (reraises + 1) currentThread

    /// Dispatch `exceptionAddr` from the active frame, as .NET 11's runtime raises the exception it
    /// settled on from `site`.
    and private raiseFromVmSite
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (site : VmRaiseSite)
        (exceptionAddr : ManagedHeapAddress)
        (currentThread : ThreadId)
        (state : IlMachineState)
        : ExecutionResult
        =
        let origin =
            match site with
            // `IL_Throw` dispatches what `WrapNonCompliantException` left in `*ppThrowable` from the
            // `throw`, so the method that threw is the first frame of the trace that raise begins.
            | VmRaiseSite.NonExceptionThrow -> TraceHeadOrigin.IlThrow
            | VmRaiseSite.NativeFrame -> TraceHeadOrigin.RuntimeRaise RuntimeRaiseSite.ThrownAgainByVm

        let exceptionType =
            ManagedHeap.getObjectConcreteType exceptionAddr state.ManagedHeap

        match
            ExceptionDispatching.throwExceptionObject
                loggerFactory
                baseClassTypes
                state
                currentThread
                origin
                exceptionAddr
                exceptionType
        with
        | ExceptionDispatchResult.Dispatched state -> ExecutionResult.stepped (state, WhatWeDid.Executed)
        | ExceptionDispatchResult.ExceptionUnhandled (state, exn) ->
            ExecutionResult.UnhandledException (state, currentThread, exn)

    /// Call `Exception.InternalPreserveStackTrace` on `candidate`, which .NET 11's runtime is about
    /// to raise from `site`; `reraises` is how many preserves before it raised.
    and private preserveForVmRaise
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (site : VmRaiseSite)
        (candidate : ManagedHeapAddress)
        (reraises : int)
        (currentThread : ThreadId)
        (state : IlMachineState)
        : ExecutionResult
        =
        let reraiseBound = 16

        if reraises > reraiseBound then
            failwith
                $"TODO: Exception.InternalPreserveStackTrace raised more than %d{reraiseBound} times running, each time on the exception the call before it raised, while .NET 11's runtime was raising an exception (%A{site}). Real .NET 11 raises each of them through COMPlusThrow, which preserves it in turn on the native stack, until a preserve raises nothing or the stack overflows and the process aborts; PawPrint follows %d{reraiseBound} and then refuses rather than model the overflow."

        // `preserved` holds `candidate`; CoreCLR passes the address of its own copy, which no
        // guest can tell apart.
        let preserved, pool =
            NativeReferenceCell.allocate (Some candidate) (IlMachineState.getNativeMemoryPool state)

        let raised, pool = NativeReferenceCell.allocate None pool

        callVmExceptionHelper
            loggerFactory
            baseClassTypes
            "InternalPreserveStackTrace"
            "ExceptionPreserveStackTrace"
            [ preserved ; raised ]
            (VmRaiseStep.AfterPreserve (site, candidate, preserved, raised, reraises))
            currentThread
            (IlMachineState.setNativeMemoryPool pool state)

    /// What the active native frame's runtime code does throwing `exceptionAddr`, an exception
    /// object it already holds, as `COMPlusThrow(OBJECTREF)` does (`NativeHandlerResult.ThrowExisting`).
    /// On .NET 11 `RealCOMPlusThrow` first preserves its trace, unless it is not an exception
    /// (`ExceptionPreserveStackTrace`), and raises instead whatever preserving it raised.
    and throwExistingFromNativeFrame
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (exceptionAddr : ManagedHeapAddress)
        (currentThread : ThreadId)
        (state : IlMachineState)
        : ExecutionResult
        =
        match EmulatedRuntime.ofCoreLib baseClassTypes.Corelib with
        | EmulatedRuntime.Net10 ->
            // .NET 10's `RealCOMPlusThrow` preserves through a plain managed call, whose raise
            // escapes in place; no .NET 10 native handler throws an object it holds.
            failwith
                $"TODO: a .NET 10 native method threw the exception object %O{exceptionAddr} it held; .NET 10's COMPlusThrow preserves its trace through a plain call of Exception.InternalPreserveStackTrace, which is not modelled because no .NET 10 handler needs it"
        | EmulatedRuntime.Net11 ->
            let exceptionType =
                ManagedHeap.getObjectConcreteType exceptionAddr state.ManagedHeap

            let exceptionHandle =
                AllConcreteTypes.getRequiredNonGenericHandle state.TypeSystem.ConcreteTypes baseClassTypes.Exception

            let state, isException =
                isAssignableFrom loggerFactory baseClassTypes exceptionType exceptionHandle state

            if not isException then
                // `ExceptionPreserveStackTrace` skips an object that is not an exception, and so
                // does nothing a guest could see; but none of the runtime's callers hands one here.
                failwith
                    $"logic error: a native method threw %O{exceptionAddr}, of type %O{exceptionType}, which is not an exception; the runtime throws only exceptions an [UnmanagedCallersOnly] helper caught"

            // `ExceptionPreserveStackTrace` also skips the runtime's preallocated exceptions, which
            // PawPrint does not make.
            preserveForVmRaise loggerFactory baseClassTypes VmRaiseSite.NativeFrame exceptionAddr 0 currentThread state

    /// Synthesise an exception from inside the runtime itself (the host emulating the CLR),
    /// as opposed to a `throw` opcode executed by guest IL. Allocates the exception without
    /// running the exception type's .cctor, pushes its default instance constructor frame,
    /// and returns to the dispatch loop. When the ctor completes (Ret), returnStackFrame
    /// will signal DispatchException so the Ret handler can dispatch the exception.
    ///
    /// Use this for opcode-manufactured exceptions like `NullReferenceException` from a null
    /// dereference or `InvalidCastException` from a failed `castclass`. Do NOT use it for
    /// dispatching exceptions that the guest itself constructs and throws via `newobj` + `throw`
    /// — those go through `ExceptionDispatching.throwExceptionObject` and the cctor will already
    /// have run during the guest's `newobj`.
    ///
    /// All current call sites pass a non-generic BCL exception type from `BaseClassTypes`. The
    /// cctor-skip is safe for those (their cctors are trivial or empty); it would not be safe
    /// for an arbitrary guest-defined exception type, which is why this entry point is
    /// reserved for runtime use.
    ///
    /// This is a runtime boundary, not guest `newobj` semantics. It mirrors the CLR's
    /// EEException::CreateThrowable path: allocate the object directly, call the default
    /// instance ctor, then overwrite HResult.
    /// See: https://github.com/dotnet/dotnet/blob/10060d128e3f470e77265f8490f5e4f72dae738e/src/runtime/src/coreclr/vm/clrex.cpp#L972-L1019
    ///
    /// `fields` are written once the ctor has run, for the cases where the CLR would have used
    /// a constructor overload taking them: a message, or a `TypeLoadException`'s type and
    /// assembly names. Most callers want none: the CLR throws the great majority of these
    /// with no argument.
    ///
    /// `origin` says where the exception comes from, and this checks the raise against it. For an
    /// instruction's own fault or a failure resolving its token, the thread must be positioned at
    /// that instruction, and `OpcodeFaults` must list the fault or the resolution category for it;
    /// a resolution failure's exception must also be one the category names. An instruction that
    /// raises something its table entry does not list means one of the two is wrong, and which one
    /// is not something this can decide, so it says so and stops. That check is what makes the
    /// table something an analyser may believe rather than a second, unpoliced description of the
    /// same behaviour.
    ///
    /// The instruction is read from the thread's own frame rather than passed in, so a site cannot
    /// name one opcode while executing another. The program counter is not advanced at a raise
    /// site — exception dispatch keys the handler search and the stack trace on the faulting
    /// instruction's offset — so what it reads is the instruction that faulted.
    and raiseRuntimeException
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (origin : RaiseOrigin)
        (fields : RuntimeExceptionField list)
        (currentThread : ThreadId)
        (state : IlMachineState)
        : IlMachineState * WhatWeDid
        =
        let where () : string =
            let methodState = state.ThreadState.[currentThread].MethodState

            $"%s{MethodOwner.describe methodState.ExecutingMethod.Owner}::%s{methodState.ExecutingMethod.Name} at IL_%04X{methodState.IlOpIndex}"

        let exceptionType =
            match origin with
            | RaiseOrigin.InstructionFault fault ->
                let permitted = faultsOfCurrentInstruction currentThread state

                if not (OpcodeFaults.mayRaise fault permitted) then
                    failwith
                        $"logic error: %s{where ()} raised %O{fault}, but OpcodeFaults says that instruction raises %O{permitted}. Either the interpreter is raising the wrong exception here, or the table is missing an entry; both are bugs and only a human can say which."

                OpcodeFault.resolve baseClassTypes fault
            | RaiseOrigin.InstructionResolution (category, exceptionType) ->
                let permitted = faultsOfCurrentInstruction currentThread state
                let name = $"%s{exceptionType.Namespace}.%s{exceptionType.Name}"

                if not (OpcodeFaults.mayFailResolving category permitted) then
                    failwith
                        $"logic error: %s{where ()} failed resolving its token as %O{category}, raising %s{name}, but OpcodeFaults says that instruction's resolution fails only as %O{permitted}. Either the interpreter is raising a callee's failure as the instruction's, or the table is missing an entry; both are bugs and only a human can say which."

                if not (List.contains name (ResolutionFault.typeNames category)) then
                    failwith
                        $"logic error: %s{where ()} failed resolving its token as %O{category}, raising %s{name}, which is not one of the exceptions that category names (%A{ResolutionFault.typeNames category}). Either the interpreter has the category or the exception wrong, or the category's list is missing it; both are bugs and only a human can say which."

                exceptionType
            | RaiseOrigin.Callee exceptionType -> exceptionType

        raiseUncheckedRuntimeException loggerFactory baseClassTypes exceptionType fields currentThread state

    /// Raise what CoreCLR raises where a dispatch made at `origin` found `failure` in place of a
    /// method to run, with the parameterless constructor's message, where CoreCLR's
    /// (`IDS_CLASSLOAD_METHOD_NOT_IMPLEMENTED`, `IDS_CLASSLOAD_AMBIGUOUS_OVERRIDE`) names the
    /// method, interface, receiver type and its assembly.
    ///
    /// For an instruction, the thread must be positioned at it, and this refuses unless
    /// `OpcodeFaults` says resolving it can fail by dispatching on that site, as
    /// `raiseRuntimeException` refuses any instruction raise the table does not list.
    and raiseDispatchFailure
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (origin : DispatchOrigin)
        (failure : DispatchFailure)
        (currentThread : ThreadId)
        (state : IlMachineState)
        : IlMachineState * WhatWeDid
        =
        let exceptionType = DispatchFailure.exceptionType baseClassTypes failure

        let origin =
            match origin with
            | DispatchOrigin.Instruction DispatchSite.Receiver ->
                RaiseOrigin.InstructionResolution (ResolutionFault.DispatchOnReceiver, exceptionType)
            | DispatchOrigin.Instruction DispatchSite.ConstrainedType ->
                RaiseOrigin.InstructionResolution (ResolutionFault.DispatchOnConstrainedType, exceptionType)
            // What the frame making the call is says nothing here: a delegate's invocation pops the
            // delegate's own frame before it dispatches, leaving whichever called `Invoke`.
            | DispatchOrigin.Callee -> RaiseOrigin.Callee exceptionType

        raiseRuntimeException loggerFactory baseClassTypes origin [] currentThread state

    /// Result of the ECMA-335 III.4.x runtime array-store variance gate.
    [<RequireQualifiedAccess>]
    type ArrayStoreVarianceCheck =
        /// The store may proceed. The state may have been updated as a side effect of
        /// the assignability walk (which may concretize additional metadata), so the
        /// caller must use the state carried here, not its pre-check state.
        | Allowed of state : IlMachineState
        /// The store was rejected as covariance-incompatible. The caller must raise
        /// `ArrayTypeMismatchException` and return without advancing PC: exception dispatch needs
        /// the faulting instruction's offset.
        ///
        /// The raise is the *caller's* to make, not this check's, because the callers are not
        /// alike. `stelem` and `stelem.ref` are instructions, so their fault is raised as
        /// `RaiseOrigin.InstructionFault` and checked against `OpcodeFaults`; the runtime-synthesized
        /// `T[<rank>]::Set` is a callee reached from a plain `call`, about which the table says
        /// nothing, so its fault must not be. A helper raising on both their behalves would have to
        /// choose one route for both.
        | Refused of state : IlMachineState

    /// ECMA-335 III.4.x runtime-assignment-compatibility gate for `stelem` /
    /// runtime-synthesized `T[<rank>]::Set`. For reference-typed array elements, the
    /// value's runtime type must be assignment-compatible with the array's stored
    /// element type; otherwise raise `ArrayTypeMismatchException`. Null is always
    /// storable. Value-typed-element arrays bypass the gate: there is no covariance
    /// for value types, the verifier rejects mismatching value-store opcodes at
    /// load time, and primitive coercion is handled by `EvalStackValue.toCliTypeCoerced`.
    let checkArrayStoreVariance
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (currentThread : ThreadId)
        (arrayAddress : ManagedHeapAddress)
        (value : EvalStackValue)
        (state : IlMachineState)
        : ArrayStoreVarianceCheck
        =
        let arrayObj =
            match ManagedHeap.tryGetArrayShape arrayAddress state.ManagedHeap with
            | Some v -> v
            | None ->
                failwith
                    $"checkArrayStoreVariance: no array allocation at %O{arrayAddress}; helper called with a non-array heap address"

        let storedElement =
            match arrayObj.ConcreteType with
            | ConcreteTypeHandle.OneDimArrayZero elt -> elt
            | ConcreteTypeHandle.Array (elt, _) -> elt
            | other ->
                failwith
                    $"checkArrayStoreVariance: array allocation at %O{arrayAddress} has non-array ConcreteType %O{other}"

        let storedElementIsReference =
            IlMachineState.isReferenceTypeHandle baseClassTypes "checkArrayStoreVariance" state storedElement

        if not storedElementIsReference then
            // Value-type element store: variance does not apply. Numeric coercion
            // happens in toCliTypeCoerced; the verifier guards value-type identity.
            ArrayStoreVarianceCheck.Allowed state
        else

        match value with
        | EvalStackValue.NullObjectRef ->
            // Null is always storable into a reference-typed array slot.
            ArrayStoreVarianceCheck.Allowed state
        | EvalStackValue.ObjectRef addr ->
            let valueRuntimeType = ManagedHeap.getObjectConcreteType addr state.ManagedHeap

            let state, isAssignable =
                IlMachineState.isConcreteTypeAssignableTo
                    loggerFactory
                    baseClassTypes
                    state
                    valueRuntimeType
                    storedElement

            if isAssignable then
                ArrayStoreVarianceCheck.Allowed state
            else
                ArrayStoreVarianceCheck.Refused state
        | EvalStackValue.ManagedPointer _
        | EvalStackValue.Int32 _
        | EvalStackValue.Int64 _
        | EvalStackValue.NativeInt _
        | EvalStackValue.Float _
        | EvalStackValue.UserDefinedValueType _ ->
            // Reference-typed-element arrays only accept ObjectRef / NullObjectRef stack
            // values. The verifier rejects other shapes at load time, so reaching this
            // arm means either the verifier was skipped or the interpreter produced a
            // value of the wrong shape. Surface the gap explicitly rather than letting
            // the store silently mis-coerce.
            failwith
                $"TODO: array-store variance check for reference-typed-element array with stack value form %O{value}; expected ObjectRef or NullObjectRef"
