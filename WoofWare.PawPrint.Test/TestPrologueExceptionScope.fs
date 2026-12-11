namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// A frame whose prologue has not finished has not started, so its exception-handling regions are
/// not in scope for the exception the prologue itself raises. Nor are they while the frame is
/// calling a monitor helper for its synchronized method, which CoreCLR's JIT calls outside every
/// clause of the method's own, whatever instruction the frame is at; the tests of that are at the
/// end.
///
/// The CLR emits the type-initialisation check outside the method's EH regions, so a failure goes
/// to the *caller* even when the method's try region starts at the first instruction and catches
/// exactly that type. Measured on .NET 10 with a whole-body `catch (TypeInitializationException)`
/// over a type already marked failed: the caller catches it and the method's own handler never
/// runs.
///
/// PawPrint raises that exception with the callee's frame established — which is what lets the
/// trace name the method — so the frame's clauses are reachable and `PendingTypeInit` must
/// exclude them; without that gate, the frame's own `catch` would be selected.
///
/// Asserted here rather than by a `sourcesPure` guest because the guest cannot reach it: the test
/// harness compiles unoptimized, which puts a `nop` at IL offset 0 *outside* the try, so the
/// region does not cover the offset the prologue raises from. Optimized IL — which is what every
/// BCL assembly PawPrint interprets — starts the try at 0.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestPrologueExceptionScope =

    // The factory is intentionally not disposed: the DumpedAssembly keeps the logger.
    let private corelib : DumpedAssembly =
        let corelibPath = HostImage.coreLibPath
        let _, loggerFactory = LoggerFactory.makeTest ()
        Assembly.readFile loggerFactory corelibPath

    let private bct : BaseClassTypes<DumpedAssembly> = BaseClassTypes.ofCorelib corelib

    let private loaded : LoadedAssemblies =
        LoadedAssemblies.ofAssemblies (NativeRuntimeMachine.ofCoreLib corelib) [ corelib ]

    let private concreteTypes : AllConcreteTypes =
        Corelib.concretizeAll loaded bct AllConcreteTypes.Empty

    /// A `catch (object)` covering IL offsets 0..3, with its handler body at offset 10. Catching
    /// `System.Object` makes the clause match anything, so a search that considers this frame at
    /// all must select it — the test cannot pass by the exception not being assignable.
    let private catchAllOffset : ExceptionOffset =
        {
            TryOffset = 0
            TryLength = 4
            HandlerOffset = 10
            HandlerLength = 1
        }

    let private methodWithRegion
        (loggerFactory : Microsoft.Extensions.Logging.ILoggerFactory)
        (region : ExceptionRegion)
        (state : IlMachineState)
        : IlMachineState * WoofWare.PawPrint.MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>
        =
        let objectConstructor =
            bct.Object.Methods
            |> List.find (fun method -> method.Name = ".ctor" && (MethodInfo.arity method = 0))

        let state, signature =
            IlMachineState.concretizeMethodSignature
                loggerFactory
                bct
                state
                corelib.DefinitionFullName
                ImmutableArray.Empty
                ImmutableArray.Empty
                objectConstructor.Signature

        let ops : (IlOp * int) list =
            [
                IlOp.Nullary NullaryIlOp.Nop, 0
                IlOp.Nullary NullaryIlOp.Nop, 1
                IlOp.Nullary NullaryIlOp.Pop, 10
                IlOp.Nullary NullaryIlOp.Ret, 11
            ]

        let instructions : MethodInstructions =
            {
                Instructions = ops
                Locations = ops |> List.map (fun (op, offset) -> offset, op) |> Map.ofList
                LocalsInit = false
                LocalVars = None
                ExceptionRegions = ImmutableArray.Create region
            }

        let method =
            objectConstructor
            |> MethodInfo.mapTypeGenerics (fun _ -> failwith "System.Object::.ctor is not type-generic")
            |> MethodInfo.mapMethodGenerics (fun _ _ -> failwith "System.Object::.ctor is not method-generic")
            |> MethodInfo.setMethodVars (MethodBody.Il instructions) signature

        state, method

    /// Two frames of the given method, the callee returning into the caller at offset 0 — so the
    /// caller's try covers its call site and its handler is a genuine candidate.
    let private twoFrames
        (loggerFactory : Microsoft.Extensions.Logging.ILoggerFactory)
        (region : ExceptionRegion)
        : IlMachineState * ThreadId * FrameId * FrameId
        =
        let state =
            let initialState =
                IlMachineState.initial loggerFactory ImmutableArray.Empty HostImage.nativeRuntime corelib

            { initialState with
                TypeSystem =
                    { initialState.TypeSystem with
                        ConcreteTypes = concreteTypes
                    }
            }

        let state, method = methodWithRegion loggerFactory region state

        let methodState =
            match
                MethodState.Empty
                    state.TypeSystem.ConcreteTypes
                    bct
                    state.TypeSystem._LoadedAssemblies
                    corelib
                    method
                    ImmutableArray.Empty
                    ImmutableArray.Empty
                    (ImmutableArray.Create (CliType.ObjectRef None))
                    None
            with
            | Ok methodState -> methodState
            | Error missing -> failwith $"Unexpected missing assembly references creating test frame: %O{missing}"

        let thread = ThreadId.ThreadId 0

        let state =
            { state with
                ThreadState = Map.empty |> Map.add thread (ThreadState.New methodState)
            }

        let threadState = state.ThreadState.[thread]
        let callerFrameId = threadState.ActiveMethodState

        let returnState : MethodReturnState =
            {
                JumpTo = callerFrameId
                WasInitialisingType = None
                Constructing = ConstructionState.NotConstructing
                CallSiteIlOpIndex = 0
                ReturnValueDisposition = ReturnValueDisposition.PushToCaller
                ExceptionEscape = ExceptionEscape.Propagate
                OnSuspension = None
            }

        let calleeFrame =
            { threadState.MethodState with
                ReturnState = Some returnState
            }

        let calleeFrameId, threadState = ThreadState.appendFrame calleeFrame threadState
        let threadState = ThreadState.setActiveFrame calleeFrameId threadState

        { state with
            ThreadState = state.ThreadState |> Map.add thread threadState
        },
        thread,
        callerFrameId,
        calleeFrameId

    let private objectHandle () : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle concreteTypes bct.Object

    let private dispatchAtCallee
        (loggerFactory : Microsoft.Extensions.Logging.ILoggerFactory)
        (state : IlMachineState)
        (thread : ThreadId)
        : IlMachineState
        =
        let cliException : CliException<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle> =
            {
                ExceptionObject = ManagedHeapAddress 42
                Trace =
                    {
                        Frames = []
                        HeadOrigin = TraceHeadOrigin.IlThrow
                    }
            }

        match
            ExceptionDispatching.dispatchException
                loggerFactory
                bct
                state
                thread
                cliException
                (objectHandle ())
                ObjectTraceStatus.FramesPending
        with
        | ExceptionDispatchResult.Dispatched state -> state
        | other -> failwith $"Expected the exception to be delivered to a handler, got %O{other}"

    let private catchAll : ExceptionRegion =
        ExceptionRegion.Catch (
            ExceptionCatchType.FromMetadata (MetadataToken.TypeDefinition bct.Object.TypeDefHandle),
            catchAllOffset
        )

    [<Test>]
    let ``a frame awaiting its prologue does not catch`` () : unit =
        let _, loggerFactory = LoggerFactory.makeTest ()
        let state, thread, callerFrameId, calleeFrameId = twoFrames loggerFactory catchAll

        // The callee has not run its type-initialisation check, so it has not started.
        let state =
            state
            |> IlMachineState.mapFrame thread calleeFrameId (MethodState.withPendingTypeInit (objectHandle ()))

        let state = dispatchAtCallee loggerFactory state thread

        // The caller's handler took it, and the callee frame was unwound on the way.
        let threadState = state.ThreadState.[thread]
        threadState.ActiveMethodState |> shouldEqual callerFrameId
        threadState.LiveFrameCount |> shouldEqual 1
        threadState.MethodState.IlOpIndex |> shouldEqual catchAllOffset.HandlerOffset

    [<Test>]
    let ``a frame that has started does catch`` () : unit =
        // The control for the test above: with no pending prologue the callee's own clause is
        // selected, so that test is measuring the gate rather than some unrelated reason the
        // callee could never have caught anything.
        let _, loggerFactory = LoggerFactory.makeTest ()
        let state, thread, _callerFrameId, calleeFrameId = twoFrames loggerFactory catchAll

        let state = dispatchAtCallee loggerFactory state thread

        let threadState = state.ThreadState.[thread]
        threadState.ActiveMethodState |> shouldEqual calleeFrameId
        threadState.LiveFrameCount |> shouldEqual 2
        threadState.MethodState.IlOpIndex |> shouldEqual catchAllOffset.HandlerOffset

    [<Test>]
    let ``a frame awaiting its prologue runs no cleanup`` () : unit =
        // The second pass obeys the same scope rule as the first. A frame that never began has no
        // `finally` to run, so the unwind must pass straight through it — otherwise cleanup for a
        // method whose first instruction never executed would run against uninitialised locals.
        let _, loggerFactory = LoggerFactory.makeTest ()

        let state, thread, callerFrameId, calleeFrameId =
            twoFrames loggerFactory (ExceptionRegion.Finally catchAllOffset)

        let state =
            state
            |> IlMachineState.mapFrame thread calleeFrameId (MethodState.withPendingTypeInit (objectHandle ()))

        let cliException : CliException<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle> =
            {
                ExceptionObject = ManagedHeapAddress 42
                Trace =
                    {
                        Frames = []
                        HeadOrigin = TraceHeadOrigin.IlThrow
                    }
            }

        // Both frames run the same method, so both carry the same `finally`; the *caller's* is
        // legitimate and does run. What distinguishes the two is which frame the machine ends up
        // in — the callee's cleanup would be entered first, with the callee still live.
        let state =
            match
                ExceptionDispatching.dispatchException
                    loggerFactory
                    bct
                    state
                    thread
                    cliException
                    (objectHandle ())
                    ObjectTraceStatus.FramesPending
            with
            | ExceptionDispatchResult.Dispatched state -> state
            | other -> failwith $"Expected the caller's finally to be entered, got %O{other}"

        let threadState = state.ThreadState.[thread]
        threadState.MethodState.IlOpIndex |> shouldEqual catchAllOffset.HandlerOffset
        threadState.ActiveMethodState |> shouldEqual callerFrameId
        threadState.LiveFrameCount |> shouldEqual 1

    [<Test>]
    let ``a frame that has started does run its cleanup`` () : unit =
        // The control for the test above: the same two frames and the same `finally`, differing
        // only in whether the callee's prologue is outstanding. Here the callee's own cleanup is
        // entered, with the callee still live — which is what the assertion above rules out.
        let _, loggerFactory = LoggerFactory.makeTest ()

        let state, thread, _callerFrameId, calleeFrameId =
            twoFrames loggerFactory (ExceptionRegion.Finally catchAllOffset)

        let cliException : CliException<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle> =
            {
                ExceptionObject = ManagedHeapAddress 42
                Trace =
                    {
                        Frames = []
                        HeadOrigin = TraceHeadOrigin.IlThrow
                    }
            }

        let state =
            match
                ExceptionDispatching.dispatchException
                    loggerFactory
                    bct
                    state
                    thread
                    cliException
                    (objectHandle ())
                    ObjectTraceStatus.FramesPending
            with
            | ExceptionDispatchResult.Dispatched state -> state
            | other -> failwith $"Expected the callee's finally to be entered, got %O{other}"

        let threadState = state.ThreadState.[thread]
        threadState.ActiveMethodState |> shouldEqual calleeFrameId
        threadState.LiveFrameCount |> shouldEqual 2
        threadState.MethodState.IlOpIndex |> shouldEqual catchAllOffset.HandlerOffset

    let private anException : CliException<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle> =
        {
            ExceptionObject = ManagedHeapAddress 42
            Trace =
                {
                    Frames = []
                    HeadOrigin = TraceHeadOrigin.IlThrow
                }
        }

    /// How far the callee's synchronized method has got with its monitor, as each test sets it.
    [<RequireQualifiedAccess>]
    type private Progress =
        | Entering
        | Holding
        | ExitingOnReturn
        | ExitingOnUnwind

    /// `twoFrames` over `region`, with the callee made a synchronized method's frame that has got
    /// as far as `progress` with a monitor over a fresh `lockTaken` cell. The callee's program
    /// counter is 0, inside `region`'s `try`.
    let private synchronizedFrames
        (loggerFactory : Microsoft.Extensions.Logging.ILoggerFactory)
        (region : ExceptionRegion)
        (progress : Progress)
        : IlMachineState * ThreadId * FrameId * FrameId
        =
        let state, thread, callerFrameId, calleeFrameId = twoFrames loggerFactory region

        let lockTaken, pool =
            NativeFlagCell.allocate (IlMachineState.getNativeMemoryPool state)

        let monitor : SynchronizedMonitor =
            {
                Lock = ManagedHeapAddress 7
                LockTaken = lockTaken
            }

        let synchronized =
            match progress with
            | Progress.Entering -> SynchronizedFrame.Entering monitor
            | Progress.Holding -> SynchronizedFrame.Holding monitor
            | Progress.ExitingOnReturn -> SynchronizedFrame.ExitingOnReturn monitor
            | Progress.ExitingOnUnwind ->
                // The fault handler is calling the exit helper for an earlier exception, which
                // nothing catches.
                SynchronizedFrame.ExitingOnUnwind (
                    monitor,
                    {
                        Exception = anException
                        ExceptionType = objectHandle ()
                        Frame = calleeFrameId
                        PC = 0
                        Target = ExceptionSearchOutcome.NoHandler
                    }
                )

        let state =
            state
            |> IlMachineState.setNativeMemoryPool pool
            |> IlMachineState.mapFrame
                thread
                calleeFrameId
                (fun frame ->
                    { frame with
                        Synchronized = Some synchronized
                    }
                )

        state, thread, callerFrameId, calleeFrameId

    let private dispatchFromCallee
        (loggerFactory : Microsoft.Extensions.Logging.ILoggerFactory)
        (state : IlMachineState)
        (thread : ThreadId)
        : IlMachineState
        =
        match
            ExceptionDispatching.dispatchException
                loggerFactory
                bct
                state
                thread
                anException
                (objectHandle ())
                ObjectTraceStatus.FramesPending
        with
        | ExceptionDispatchResult.Dispatched state -> state
        | other -> failwith $"Expected the exception to be dispatched, got %O{other}"

    /// The callee is parked, at its program counter of 0, for its fault handler to call the exit
    /// helper on the way to `target`, having entered none of its own clauses.
    let private assertParkedForFaultExit
        (state : IlMachineState)
        (thread : ThreadId)
        (target : ExceptionSearchOutcome)
        (calleeFrameId : FrameId)
        : unit
        =
        let threadState = state.ThreadState.[thread]
        threadState.ActiveMethodState |> shouldEqual calleeFrameId
        threadState.LiveFrameCount |> shouldEqual 2
        threadState.MethodState.IlOpIndex |> shouldEqual 0

        match threadState.MethodState.Synchronized with
        | Some (SynchronizedFrame.ExitingOnUnwind (_, unwind)) -> unwind.Target |> shouldEqual target
        | other -> failwith $"Expected the callee to be calling its fault handler's exit helper, got %A{other}"

    [<TestCase "Entering">]
    [<TestCase "ExitingOnReturn">]
    let ``a frame calling its monitor helper does not catch, and calls the exit helper as the exception leaves``
        (progress : string)
        : unit
        =
        let progress =
            match progress with
            | "Entering" -> Progress.Entering
            | "ExitingOnReturn" -> Progress.ExitingOnReturn
            | other -> failwith $"unknown progress %s{other}"

        let _, loggerFactory = LoggerFactory.makeTest ()

        let state, thread, callerFrameId, calleeFrameId =
            synchronizedFrames loggerFactory catchAll progress

        let state = dispatchFromCallee loggerFactory state thread

        assertParkedForFaultExit state thread (ExceptionSearchOutcome.CaughtAt (callerFrameId, catchAll)) calleeFrameId

    [<TestCase "Entering">]
    [<TestCase "ExitingOnReturn">]
    let ``a frame calling its monitor helper runs none of its cleanup`` (progress : string) : unit =
        let progress =
            match progress with
            | "Entering" -> Progress.Entering
            | "ExitingOnReturn" -> Progress.ExitingOnReturn
            | other -> failwith $"unknown progress %s{other}"

        let _, loggerFactory = LoggerFactory.makeTest ()

        let state, thread, _callerFrameId, calleeFrameId =
            synchronizedFrames loggerFactory (ExceptionRegion.Finally catchAllOffset) progress

        let state = dispatchFromCallee loggerFactory state thread
        // Nothing catches: both frames carry only the `finally`.
        assertParkedForFaultExit state thread ExceptionSearchOutcome.NoHandler calleeFrameId

    [<Test>]
    let ``a frame holding its monitor does catch and does run its cleanup`` () : unit =
        // The control for the tests above and below: the same frames between calls of the monitor
        // helpers offer their own clauses.
        let _, loggerFactory = LoggerFactory.makeTest ()

        for region in [ catchAll ; ExceptionRegion.Finally catchAllOffset ] do
            let state, thread, _callerFrameId, calleeFrameId =
                synchronizedFrames loggerFactory region Progress.Holding

            let state = dispatchFromCallee loggerFactory state thread

            let threadState = state.ThreadState.[thread]
            threadState.ActiveMethodState |> shouldEqual calleeFrameId
            threadState.LiveFrameCount |> shouldEqual 2
            threadState.MethodState.IlOpIndex |> shouldEqual catchAllOffset.HandlerOffset

    [<Test>]
    let ``an exception escaping the fault handler's exit helper leaves the frame with nothing more of it run``
        ()
        : unit
        =
        let _, loggerFactory = LoggerFactory.makeTest ()

        for region in [ catchAll ; ExceptionRegion.Finally catchAllOffset ] do
            let state, thread, callerFrameId, _calleeFrameId =
                synchronizedFrames loggerFactory region Progress.ExitingOnUnwind

            let state = dispatchFromCallee loggerFactory state thread

            // The caller's clause, of the same region, is the one entered, and the callee is gone.
            let threadState = state.ThreadState.[thread]
            threadState.ActiveMethodState |> shouldEqual callerFrameId
            threadState.LiveFrameCount |> shouldEqual 1
            threadState.MethodState.IlOpIndex |> shouldEqual catchAllOffset.HandlerOffset

    [<Test>]
    let ``an unwind the fault handler's exit helper resumes runs none of the frame's cleanup`` () : unit =
        // The enter helper raised at the callee's program counter of 0, inside its `finally`'s
        // `try`. Once the fault handler's exit helper returns, the unwind goes on to the caller's
        // `finally` without entering the callee's.
        let _, loggerFactory = LoggerFactory.makeTest ()

        let state, thread, callerFrameId, calleeFrameId =
            synchronizedFrames loggerFactory (ExceptionRegion.Finally catchAllOffset) Progress.Entering

        let state = dispatchFromCallee loggerFactory state thread
        assertParkedForFaultExit state thread ExceptionSearchOutcome.NoHandler calleeFrameId

        let state =
            match
                SynchronizedMethodMonitor.resume loggerFactory bct SynchronizedMethodStep.AfterExitOnUnwind thread state
            with
            | ExecutionResult.Stepped (state, _, _) -> state
            | other -> failwith $"Expected the unwind to resume, got %O{other}"

        let threadState = state.ThreadState.[thread]
        threadState.ActiveMethodState |> shouldEqual callerFrameId
        threadState.LiveFrameCount |> shouldEqual 1
        threadState.MethodState.IlOpIndex |> shouldEqual catchAllOffset.HandlerOffset
