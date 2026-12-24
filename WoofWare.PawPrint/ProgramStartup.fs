namespace WoofWare.PawPrint

open System.Collections.Immutable
open System.IO
open System.Reflection.Metadata
open Microsoft.Extensions.Logging

/// One program a driver (`MultiProgram.start`) launches as a process of its own on a
/// simulated machine: the image, and everything the host supplies that describes the
/// process. Each field means what the field of its name on `GuestConfig` or `HostConfig`
/// means, and every field but `OriginalPath` is part of the run's replay contract.
type ProgramLaunch =
    {
        /// The guest assembly's image, read once when the driver starts.
        Image : Stream
        /// Where the host read `Image` from, used only to find a sidecar PDB: see
        /// `Program.prepare`.
        OriginalPath : string option
        /// See `GuestConfig.Assemblies`.
        Assemblies : TrustedPlatformAssemblies
        /// How the program's process starts on the machine.
        Process : ProcessConfig
        /// See `GuestConfig.Argv`.
        Argv : string list
        /// See `GuestConfig.AssemblyPath`.
        AssemblyPath : string option
        /// See `GuestConfig.AppContext`.
        AppContext : AppContextProperties
        /// See `HostConfig.PctSeed`: how this program's own scheduler chooses among its
        /// threads.
        PctSeed : uint64 option
    }

/// A guest image read, with its entry point checked: what a program starts from.
type internal EntryImage =
    {
        Dumped : DumpedAssembly
        EntryPoint : MethodDefinitionHandle
        /// Whether `Main` takes a `string[]`; otherwise it takes nothing.
        TakesArguments : bool
        Returns : MainReturn
        /// The native runtime of the process that runs it: the one named by the CoreLib
        /// it binds (<see cref="AssemblyProbe.tryReadCoreLib"/>).
        NativeRuntime : NativeRuntimeMachine
    }

/// Starting one program: reading its image, and the phases of startup before `Main`, which a
/// driver (`MultiProgram`) then runs tick by tick as it runs `Main`.
[<RequireQualifiedAccess>]
module internal ProgramStartup =
    /// Read the guest assembly from `image`, to run in a process binding from `trustedAssemblies`,
    /// and check that CoreCLR would load it for execution (`ImageAdmission.refusal`) and that its
    /// entry point is one PawPrint can run: a non-generic `Main` taking nothing or a `string[]`,
    /// returning `void` or `int`. Fails loudly otherwise, and if no CoreLib of
    /// `trustedAssemblies` names a native runtime (`NativeRuntimePlatform.ofAssemblies`).
    ///
    /// Raises `UnsupportedRuntimeException` first if that CoreLib's `AssemblyVersion` major is not
    /// in `EmulatedRuntime.supported`.
    let read
        (loggerFactory : ILoggerFactory)
        (trustedAssemblies : TrustedPlatformAssemblies)
        (originalPath : string option)
        (image : Stream)
        : EntryImage
        =
        let native = NativeRuntimePlatform.ofAssemblies loggerFactory trustedAssemblies

        let dumped = Assembly.read loggerFactory originalPath image

        ImageAdmission.require
            native
            (originalPath
             |> Option.defaultValue $"the entry assembly %s{dumped.DefinitionFullName}")
            dumped

        let entryPoint =
            match dumped.MainMethod with
            | None -> failwith "No entry point in input DLL"
            | Some d -> d

        let mainMethodFromMetadata = dumped.Methods.[entryPoint]

        if mainMethodFromMetadata.Signature.GenericParameterCount > 0 then
            failwith "Refusing to execute generic main method"

        let mainTakesStringArrayArg =
            match mainMethodFromMetadata.Signature.ParameterTypes |> Seq.toList with
            | [] -> false
            | [ TypeDefn.OneDimensionalArrayLowerBoundZero (TypeDefn.PrimitiveType PrimitiveType.String) ] -> true
            | _ ->
                failwith
                    "Main method must take no parameters or a single string[]; other signatures not yet implemented"

        // CoreCLR's `ValidateMainMethod` reads the return column through
        // `MetaSig::GetReturnType`, which skips custom modifiers, so `void modreq(X) Main()` is a
        // `void Main` there. The decoded signature mirrors the blob and spells that as
        // `Returns (Modified ...)`, so the modifiers are looked through here before classifying.
        let mainReturn =
            match mainMethodFromMetadata.Signature.ReturnType with
            | MethodReturnType.Void -> MainReturn.Void
            | MethodReturnType.Returns returns ->
                match TypeDefn.stripCustomModifiers returns with
                | TypeDefn.Void -> MainReturn.Void
                | TypeDefn.PrimitiveType PrimitiveType.Int32 -> MainReturn.Int32
                | _ ->
                    // CoreCLR's `ValidateMainMethod` also admits a `uint32` return, which no C# or
                    // F# source can declare.
                    failwith $"Main method returns %O{returns}; only a void or int32 Main is supported"

        {
            Dumped = dumped
            EntryPoint = entryPoint
            TakesArguments = mainTakesStringArrayArg
            Returns = mainReturn
            NativeRuntime = native
        }

    /// Why CoreCLR, given `assemblies`, would run something other than the entry image `dumped`, or
    /// `None` if it would run that. The file `assemblies` names for the entry, if any, is read as it
    /// is now.
    let private entryRefusal (assemblies : TrustedPlatformAssemblies) (dumped : DumpedAssembly) : string option =
        if not (AssemblyBinding.isNeutralCulture (Some dumped.CultureName)) then
            // Bound through the satellite directories under the resource roots.
            Some
                $"the entry assembly %s{dumped.DefinitionFullName} has the culture %s{dumped.CultureName}, and PawPrint does not model how CoreCLR binds such an entry assembly"
        else

        // CoreCLR runs the file listed under the entry assembly's simple name in place of the image it
        // was given (measured on .NET 10 and 11).
        match TrustedPlatformAssemblies.tryFindIgnoringCase dumped.Name.Name assemblies with
        | None -> None
        | Some (_, path) ->

        let listed =
            try
                use file = File.OpenRead path
                Ok (System.Security.Cryptography.SHA256.HashData file)
            with
            | :? IOException
            | :? System.UnauthorizedAccessException as e -> Error e.Message

        match listed with
        | Ok hash when System.MemoryExtensions.SequenceEqual (System.ReadOnlySpan hash, dumped.ContentHash.AsSpan ()) ->
            None
        | Ok _ ->
            Some
                $"the trusted platform assemblies name %s{path} for the entry assembly's simple name, %s{dumped.Name.Name}, and CoreCLR would run that file instead of the entry image, which differs from it"
        | Error reason ->
            Some
                $"the trusted platform assemblies name %s{path} for the entry assembly's simple name, %s{dumped.Name.Name}, and CoreCLR would run that file instead of the entry image; it cannot be read to check that the two are the same (%s{reason})"

    /// The program `entry` starts, as `launch` describes it, in a process whose kernel is
    /// `kernel`: its entry thread holds the first call of startup, and its interpreter state
    /// the setup that needs no guest code.
    ///
    /// Raises `UnsupportedRuntimeException`, before any guest code runs, if the CoreLib the guest
    /// binds from `launch.Assemblies` has an `AssemblyVersion` major that is not in
    /// `EmulatedRuntime.supported`. The run then serves the runtime `EmulatedRuntime.ofCoreLib`
    /// reads from that CoreLib.
    ///
    /// Fails loudly, before any guest code runs, if `launch.Argv` or `launch.AssemblyPath`
    /// contains a NUL (`CommandLineArgsInit.validate`), if `launch.AppContext` sets
    /// `APP_PATHS` (`AppContextProperties.appPathsRefusal`), if `launch.AssemblyPath` is a
    /// path `AppContextProperties.baseDirectoryOf` refuses, if it is a path and
    /// `launch.AppContext` sets `APP_CONTEXT_BASE_DIRECTORY` too, or if CoreCLR would not run the
    /// entry image given `launch.Assemblies` (`entryRefusal`).
    ///
    /// `launch.PctSeed = Some s` selects the PCT scheduling policy seeded with `s`; `None` keeps
    /// the default round-robin policy. Applied before any cctor frame is pushed so the very first
    /// `chooseNext` decision is policy-correct.
    let start
        (loggerFactory : ILoggerFactory)
        (launch : ProgramLaunch)
        (entry : EntryImage)
        (kernel : EmulatedKernel)
        : RunningProgram
        =
        let logger = loggerFactory.CreateLogger "Program"
        let trustedAssemblies = launch.Assemblies
        let argv = launch.Argv
        let dumped = entry.Dumped
        let mainMethodFromMetadata = dumped.Methods.[entry.EntryPoint]
        let mainTakesStringArrayArg = entry.TakesArguments

        // How the guest sees itself named on its own command line. `OriginalPath` is
        // deliberately not consulted: that is where the *host* read the image from, used to
        // find a sidecar PDB, and it is not part of the replay contract — the test harness
        // passes a `.cs` source name there. `ScopeName` is the file name the compiler stamped
        // into the image, so a host that expresses no preference still gets a name that came
        // from the image rather than from the machine it is running on.
        let exePath : string = launch.AssemblyPath |> Option.defaultValue dumped.ScopeName

        // Refused before any guest code runs, rather than when the command line is installed:
        // the phase that installs it runs inside a tick, and this is the host's mistake, not
        // something the guest did.
        CommandLineArgsInit.validate exePath argv

        // Every seed of AppContext passes here, whether its properties came through
        // `RuntimeConfig.parse` or were built by hand, so this is where the refusal holds.
        match AppContextProperties.appPathsRefusal launch.AppContext with
        | None -> ()
        | Some reason ->
            failwith
                $"the launch's AppContext properties (GuestConfig.AppContext, or ProgramLaunch.AppContext under MultiProgram) cannot be seeded: %s{reason}"

        match entryRefusal trustedAssemblies dumped with
        | None -> ()
        | Some reason -> failwith reason

        // What hostpolicy populates before it reads any configured property. A host that names
        // no path is not a launch through hostfxr, so it gets nothing here.
        let hostPopulated : AppContextProperties =
            match launch.AssemblyPath with
            | None -> AppContextProperties.empty
            | Some assemblyPath ->
                match AppContextProperties.baseDirectoryOf assemblyPath with
                | Error reason ->
                    failwith
                        $"GuestConfig.AssemblyPath (ProgramLaunch.AssemblyPath under MultiProgram) cannot be launched: PawPrint derives the guest's %s{AppContextProperties.AppContextBaseDirectoryName} from it, as hostpolicy does from the app's path, and %s{reason}. Name the assembly by its absolute path, or name none."
                | Ok directory ->
                    if
                        AppContextProperties.toMap launch.AppContext
                        |> Map.containsKey AppContextProperties.AppContextBaseDirectoryName
                    then
                        failwith
                            $"GuestConfig.AppContext (ProgramLaunch.AppContext under MultiProgram) sets %s{AppContextProperties.AppContextBaseDirectoryName}, which PawPrint populates from GuestConfig.AssemblyPath, as hostpolicy does; a real host refuses the same collision as LibHostDuplicateProperty. Remove the property, or name no assembly path."

                    AppContextProperties.ofMap (
                        Map.ofList [ AppContextProperties.AppContextBaseDirectoryName, directory ]
                    )

        let state =
            IlMachineState.initial loggerFactory trustedAssemblies entry.NativeRuntime dumped
            |> fun s -> s.MapKernel (fun _ -> kernel)
            |> fun s ->
                match launch.PctSeed with
                | None -> s
                | Some seed -> IlMachineState.withPctSeed seed s

        // Find the core library by traversing the type hierarchy of the main method's declaring type
        // until we reach System.Object
        let rec handleBaseTypeInfo
            (state : IlMachineState)
            (baseTypeInfo : BaseTypeInfo)
            (currentAssembly : DumpedAssembly)
            (continueWithGeneric :
                IlMachineState
                    -> TypeInfo<GenericParamFromMetadata, TypeDefn>
                    -> DumpedAssembly
                    -> IlMachineState * BaseClassTypes<DumpedAssembly>)
            (continueWithResolved :
                IlMachineState
                    -> TypeInfo<TypeDefn, TypeDefn>
                    -> DumpedAssembly
                    -> IlMachineState * BaseClassTypes<DumpedAssembly>)
            : IlMachineState * BaseClassTypes<DumpedAssembly>
            =
            match baseTypeInfo with
            | BaseTypeInfo.TypeRef typeRefHandle ->
                // Look up the TypeRef from the handle
                let typeRef = currentAssembly.TypeRefs.[typeRefHandle]

                let rec go state =
                    // Resolve the type reference to find which assembly it's in
                    match
                        LoadedTypeResolution.resolveTypeRef
                            state.TypeSystem._LoadedAssemblies
                            currentAssembly
                            ImmutableArray.Empty
                            typeRef
                    with
                    | TypeResolutionResult.FirstLoadAssy assyRef ->
                        // Need to load this assembly first
                        let handle, definedIn = assyRef.Handle

                        let state, _, _ =
                            IlMachineState.loadAssembly
                                loggerFactory
                                state.TypeSystem._LoadedAssemblies.[definedIn]
                                handle
                                state

                        go state
                    | TypeResolutionResult.NotFound miss ->
                        failwithf
                            "Base type reference %s from %s does not resolve: %O"
                            typeRef.Name
                            currentAssembly.DefinitionFullName
                            miss
                    | TypeResolutionResult.Unmodelled unmodelled ->
                        failwithf
                            "Base type reference %s from %s does not resolve: %s"
                            typeRef.Name
                            currentAssembly.DefinitionFullName
                            unmodelled.Diagnostic
                    | TypeResolutionResult.Resolved (resolvedAssembly, _, resolvedType) ->
                        continueWithResolved state resolvedType resolvedAssembly

                go state
            | BaseTypeInfo.TypeDef typeDefHandle ->
                // Base type is in the same assembly
                let baseType = currentAssembly.TypeDefs.[typeDefHandle]
                continueWithGeneric state baseType currentAssembly
            | BaseTypeInfo.TypeSpec _ -> failwith "Type specs not yet supported in base type traversal"

        // Admission precedes `BaseClassTypes.ofCorelib`: a CoreLib from an unsupported major may lack a type
        // that `BaseClassTypes.ofCorelib` demands, and that failure would hide the reason the CoreLib is
        // unusable.
        let coreLibBaseTypes (corelib : DumpedAssembly) : BaseClassTypes<DumpedAssembly> =
            match EmulatedRuntime.classify corelib with
            | Error unsupported -> raise (UnsupportedRuntimeException unsupported)
            | Ok _ ->
                // The process's native runtime was read from the CoreLib the run binds, before
                // any image was admitted; the CoreLib the base types reach must be that one's.
                let found = NativeRuntimeMachine.ofCoreLib corelib

                if found <> entry.NativeRuntime then
                    let path = corelib.OriginalPath |> Option.defaultValue "read from no file"

                    failwith
                        $"the entry image's base types reach CoreLib %s{corelib.DefinitionFullName} (%s{path}), whose native runtime is %O{found}, but the CoreLib the trusted platform assemblies name is for %O{entry.NativeRuntime}"

                BaseClassTypes.ofCorelib corelib

        let rec findCoreLibraryAssemblyFromGeneric
            (state : IlMachineState)
            (currentType : TypeInfo<GenericParamFromMetadata, TypeDefn>)
            (currentAssembly : DumpedAssembly)
            =
            match currentType.BaseType with
            | None ->
                // We've reached the root (System.Object), so this assembly contains the core library
                state, coreLibBaseTypes currentAssembly
            | Some baseTypeInfo ->
                handleBaseTypeInfo
                    state
                    baseTypeInfo
                    currentAssembly
                    findCoreLibraryAssemblyFromGeneric
                    findCoreLibraryAssemblyFromResolved

        and findCoreLibraryAssemblyFromResolved
            (state : IlMachineState)
            (currentType : TypeInfo<TypeDefn, TypeDefn>)
            (currentAssembly : DumpedAssembly)
            =
            match currentType.BaseType with
            | None ->
                // We've reached the root (System.Object), so this assembly contains the core library
                state, coreLibBaseTypes currentAssembly
            | Some baseTypeInfo ->
                handleBaseTypeInfo
                    state
                    baseTypeInfo
                    currentAssembly
                    findCoreLibraryAssemblyFromGeneric
                    findCoreLibraryAssemblyFromResolved

        let state, baseClassTypes =
            let mainMethodTypeHandle =
                mainMethodFromMetadata.RequiredDeclaringType.Definition.Get

            // The walk to System.Object ends only if the chain does.
            let assemblies, failure =
                BaseChainLoading.tryEnsureTypeDefinitionBaseAssembliesLoaded
                    (IlMachineState.loader loggerFactory state)
                    state.TypeSystem._LoadedAssemblies
                    dumped
                    mainMethodTypeHandle

            match failure with
            | Some failure ->
                failwith
                    $"the class declaring the entry point of %s{dumped.DefinitionFullName} cannot be loaded: %O{failure}"
            | None ->

            let state = state.WithTypeSystem (state.TypeSystem.WithLoadedAssemblies assemblies)
            findCoreLibraryAssemblyFromGeneric state dumped.TypeDefs.[mainMethodTypeHandle] dumped

        // Concretize the main method for use in the rest of the function
        let state, concretizedMainMethodResult =
            let rawMainMethod =
                mainMethodFromMetadata
                |> MethodInfo.mapTypeGenerics (fun (i, _) -> TypeDefn.GenericTypeParameter i.SequenceNumber)

            ExecutionConcretization.concretizeMethodWithTypeGenerics
                loggerFactory
                baseClassTypes
                ImmutableArray.Empty // No type generics for main method's declaring type
                rawMainMethod
                None
                dumped.DefinitionFullName
                ImmutableArray.Empty
                state

        let concretizedMainMethod, mainTypeHandle =
            BindingStop.bound concretizedMainMethodResult

        let state =
            { state with
                TypeSystem =
                    { state.TypeSystem with
                        ConcreteTypes =
                            Corelib.concretizeAll
                                state.TypeSystem._LoadedAssemblies
                                baseClassTypes
                                state.TypeSystem.ConcreteTypes
                    }
            }

        // Seed AppContext before anything else runs. On CoreCLR this happens in
        // `CorHost2::CreateAppDomainWithManager`, before any managed code at all; the deadline
        // that actually bites is that BCL feature switches latch on first read into a
        // `static readonly` (`EventSource.IsSupported` is the motivating one), so seeding has
        // to precede every initialiser a guest's code can trigger, the entry type's included.
        //
        // The host's properties sit on top of PawPrint's own runtime baseline, which is how
        // "this runtime does not support dynamic code" reaches every guest without each host
        // having to remember to say so. Applied here rather than in `HostConfig.Default` so
        // that a host which builds its `HostConfig` some other way — the App, which replaces
        // `AppContext` wholesale with the guest's `runtimeconfig.json` — cannot drop it.
        let propertiesToSeed =
            AppContextProperties.overlay launch.AppContext hostPopulated
            |> AppContextProperties.withRuntimeBaseline

        /// Build the call that installs the guest's command line, the way
        /// `CorHost2::ExecuteAssembly` does immediately before it runs `Main`.
        let prepareCommandLineInit (state : IlMachineState) : IlMachineState * MethodState =
            logger.LogInformation "Installing the guest's command line"
            CommandLineArgsInit.prepareCall loggerFactory baseClassTypes exePath argv state

        // The first call of startup, which the entry thread is created with. Building it runs no
        // guest code, so it needs no thread; `None` in `seeding` means there was nothing to seed,
        // and the first call is the one that installs the command line.
        let state, firstFrame, seeding =
            match AppContextSeed.prepareCall loggerFactory baseClassTypes propertiesToSeed state with
            | Some (state, setupFrame, readBack) ->
                logger.LogInformation "Seeding AppContext from the host's configuration properties"
                state, setupFrame, Some readBack
            | None ->
                let state, initFrame = prepareCommandLineInit state
                state, initFrame, None

        let state, mainThread = IlMachineState.addThread firstFrame state

        // The VM gives a thread its managed thread id when the thread starts, before it runs
        // managed code.
        let state =
            IlMachineState.seedManagedThreadId loggerFactory baseClassTypes mainThread state

        /// Put the call of `Main`, whose locals are `localTypes`, on the entry thread, to give it
        /// `mainArgs`, and say how it calls `Main`.
        let installMain
            (localTypes : ImmutableArray<ConcreteTypeHandle>)
            (mainArgs : ImmutableArray<CliType>)
            (state : IlMachineState)
            : IlMachineState * MainCall
            =
            logger.LogInformation "Installing the call of Main"

            // The bottom frame, the call it makes, and the type whose initialisation its prologue
            // runs: the bottom frame is entered without a call, so arming it is left to us, and
            // any call it makes arms its callee as every call does. On .NET 10 the bottom frame
            // is `Main`, so `Main`'s prologue runs the entry type's initialiser, as CoreCLR's
            // does: a synchronized `Main` takes its monitor first, and the initialiser sees `Main`
            // on the stack.
            let state, bottomFrame, call, bottomFrameType =
                match MainCaller.ofRuntime (EmulatedRuntime.ofCoreLib baseClassTypes.Corelib) with
                | MainCaller.Vm ->
                    let methodState =
                        match
                            MethodState.Empty
                                state.TypeSystem.ConcreteTypes
                                baseClassTypes
                                state.TypeSystem._LoadedAssemblies
                                dumped
                                concretizedMainMethod
                                ImmutableArray.Empty
                                localTypes
                                mainArgs
                                None
                        with
                        | Ok s -> s
                        | Error _ -> failwith "TODO: I'd be surprised if this could ever happen in a valid program"

                    state, methodState, MainCall.Direct entry.Returns, mainTypeHandle
                | MainCaller.CallEntryPoint ->
                    let state, frame, environmentType, call =
                        EntryPointCall.buildFrame
                            loggerFactory
                            baseClassTypes
                            concretizedMainMethod
                            mainArgs
                            entry.Returns
                            state

                    // `CallEntryPoint`'s `calli` arms the entry type.
                    state, frame, call, environmentType

            // The entry thread's last startup call returned past its bottom frame; we're
            // resurrecting the thread to call Main, so restore Status to Runnable before the
            // scheduler is asked to pick again.
            let threadState =
                state.ThreadState.[mainThread]
                |> ThreadState.replaceFrames (bottomFrame |> MethodState.withPendingTypeInit bottomFrameType)
                |> fun threadState ->
                    { threadState with
                        Status = ThreadStatus.Runnable
                    }

            let state =
                { state with
                    ThreadState = state.ThreadState |> Map.add mainThread threadState
                }

            state, call

        /// Put the call of `Main` on the entry thread, to give it `mainArgs`.
        let enterMain
            (mainArgs : ImmutableArray<CliType>)
            (state : IlMachineState)
            : IlMachineState * AfterStartupCall
            =
            // CoreCLR compiles Main, loading what its locals name, before Main's prologue runs the
            // entry type's `.cctor`, so the `.cctor` already sees those assemblies.
            let state, localTypes =
                ExecutionConcretization.concretizeLocals loggerFactory baseClassTypes concretizedMainMethod state

            let state, call = installMain localTypes mainArgs state
            state, AfterStartupCall.Main call

        let atPhase (state : IlMachineState) (phase : StartupPhase) : RunningProgram =
            {
                State = state
                BaseClassTypes = baseClassTypes
                EntryThread = mainThread
                EntryFrame = EntryFrameKind.StartupCall phase
                LastRan = mainThread
            }

        /// Run `methodState` on the entry thread in place of whatever frame it currently holds.
        /// Every phase after the first installs its call this way; the first phase's call is the
        /// frame the entry thread is created with.
        let installCall (methodState : MethodState) (state : IlMachineState) : IlMachineState =
            let threadState =
                state.ThreadState.[mainThread]
                |> ThreadState.replaceFrames methodState
                |> fun threadState ->
                    { threadState with
                        Status = ThreadStatus.Runnable
                    }

            { state with
                ThreadState = state.ThreadState |> Map.add mainThread threadState
            }

        /// The phase that runs the call `prepareCommandLineInit` builds. The array CoreLib returns
        /// is the one `Main` receives, so there is no second construction of it to disagree.
        let initialisingCommandLine : StartupPhase =
            let onInitialised (state : IlMachineState) : IlMachineState * AfterStartupCall =
                // `InitializeCommandLineArgs` returns the arguments `Main` is to be given,
                // having just built `s_commandLineArgs` from the same input in the same
                // pass. The entry thread has terminated, so its eval stack holds the return
                // value the way it holds `Main`'s.
                let returned =
                    match state.ThreadState.[mainThread].MethodState.EvaluationStack.Values with
                    | EvalStackValue.ObjectRef addr :: _ -> addr
                    | [] ->
                        failwith
                            "System.Environment::InitializeCommandLineArgs returned without leaving its string[] on the eval stack."
                    | other :: _ ->
                        failwith
                            $"System.Environment::InitializeCommandLineArgs left %O{other} on the eval stack; expected the string[] of Main's arguments."

                let mainArgs =
                    if mainTakesStringArrayArg then
                        ImmutableArray.Create (CliType.ofManagedObject returned)
                    else
                        // The call is made regardless — `ExecuteAssembly` makes it before
                        // it knows the entry point's signature, and `GetCommandLineArgs`
                        // must work for a `Main` that takes nothing — so the array is
                        // simply not passed on.
                        ImmutableArray.Empty

                enterMain mainArgs state

            StartupPhase.InitialisingCommandLine onInitialised

        match seeding with
        | None -> atPhase state initialisingCommandLine
        | Some readBack ->
            let onSeeded (state : IlMachineState) : IlMachineState * AfterStartupCall =
                // An exception `Setup` stored rather than let escape is one the VM rethrows, which
                // fails the launch; it gets the same loud failure as one that escaped.
                match AppContextSeed.caught readBack state with
                | Some exn ->
                    failwith
                        $"Seeding AppContext threw an exception, which Setup caught and stored for the host to rethrow:\n%s{UnhandledExceptionReport.describeStored state exn}"
                | None ->
                    let state, initFrame = prepareCommandLineInit state
                    installCall initFrame state, AfterStartupCall.Phase initialisingCommandLine

            atPhase state (StartupPhase.SeedingAppContext onSeeded)
