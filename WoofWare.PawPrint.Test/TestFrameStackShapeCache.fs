namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open Microsoft.Extensions.Logging
open NUnit.Framework
open WoofWare.PawPrint

/// A frame caches its body's stack shape (`MethodState.StackShape`), so that the per-instruction
/// stack-shape step reads it instead of looking it up in `RuntimeGlobals.StackShapes`. The cache
/// claims that a resolved frame holds the very shape `RuntimeGlobals.StackShapes` holds for its
/// body, and `RuntimeSetup.CheckFrameStackShapes` checks the claim at every instruction. These tests
/// check when a frame resolves its shape, that the check holds over a guest reaching every kind of
/// key, and that the check would catch a frame caching the wrong shape.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFrameStackShapeCache =

    /// Each of `Add` (behind a `.cctor`), `PlainAdd`, the recursive `Fact`, both instantiations of
    /// `Id` and the dynamic method `Three` is called on each of the loop's two passes, so each has a
    /// frame made before its body's shape is analysed and a frame made after.
    let private source =
        """
using System;
using System.Reflection.Emit;

static class WithCctor
{
    static int s = 10;
    public static int Add(int x) => x + s;
}

static class Program
{
    static int PlainAdd(int x) => x + 1;
    static int Fact(int n) => n <= 1 ? 1 : n * Fact(n - 1);
    static T Id<T>(T x) => x;

    static int Main()
    {
        DynamicMethod three = new DynamicMethod("Three", typeof(int), Type.EmptyTypes, typeof(Program).Module);
        ILGenerator il = three.GetILGenerator();
        il.Emit(OpCodes.Ldc_I4_3);
        il.Emit(OpCodes.Ret);
        Func<int> callThree = (Func<int>)three.CreateDelegate(typeof(Func<int>));

        int total = 0;
        for (int i = 0; i < 2; i++)
        {
            total += WithCctor.Add(i);
            total += PlainAdd(i);
            total += Fact(4);
            total += Id(1) + Id("ab").Length;
            total += callThree();
        }
        return total;
    }
}
"""

    /// What `Main` returns: (10 + 11) + (1 + 2) + 2 * 24 + 2 * 3 + 2 * 3.
    let private expectedTotal = 84

    let private image = lazy (Roslyn.compile [ source ])

    /// The guest, started up and about to run, with `CheckFrameStackShapes` set as given.
    let private prepare (check : bool) : Program.PreparedProgram * (unit -> LogLine list) * ILoggerFactory =
        let messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", "FrameStackShapeCache.cs" ]

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                GuestApplication.InMemory

        let hostConfig = HostConfig.Default dotnetRuntimes

        let hostConfig =
            { hostConfig with
                Guest =
                    { hostConfig.Guest with
                        AppContext =
                            AppContextProperties.ofMap (
                                Map.ofList
                                    [
                                        "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                                    ]
                            )
                    }
            }

        use peImage = new MemoryStream (image.Force ())

        let (Program.ProgramStartResult.Ready prepared) =
            Program.prepare loggerFactory (Some "FrameStackShapeCache.cs") peImage hostConfig

        let state = prepared.State

        let prepared =
            prepared.WithState
                { state with
                    Setup =
                        { state.Setup with
                            CheckFrameStackShapes = check
                        }
                }

        prepared, messages, loggerFactory

    let private withMessagesOnFailure (messages : unit -> LogLine list) (f : unit -> 'a) : 'a =
        try
            f ()
        with _ ->
            LoggerFactory.writeToTestOutput messages

            reraise ()

    /// The guest's name for the method `frame` runs, or `None` for a method that is not the guest's.
    let private guestMethodOf (frame : MethodState) : string option =
        match StackShapeKey.ofMethod frame.ExecutingMethod with
        | Some (StackShapeKey.Dynamic _) -> Some frame.ExecutingMethod.Name
        | Some (StackShapeKey.Metadata _) ->
            match frame.ExecutingMethod.TryDeclaringType with
            | Some ty when ty.Name = "WithCctor" || ty.Name = "Program" ->
                Some $"%s{ty.Name}.%s{frame.ExecutingMethod.Name}"
            | _ -> None
        | None -> None

    let private describe (shape : FrameStackShape) : string =
        match shape with
        | FrameStackShape.Unresolved -> "Unresolved"
        | FrameStackShape.Resolved _ -> "Resolved"

    /// A guest method, as its name and its method generics: an instantiation of its own, told
    /// apart without consulting the stack-shape key under test.
    type private Instantiation = string * ConcreteTypeHandle list

    /// Step `prepared` to its end, collecting, for each guest frame, its method's instantiation and
    /// what its cached stack shape was when it first became the entry thread's active frame.
    let private runCollectingEntries
        (loggerFactory : ILoggerFactory)
        (prepared : Program.PreparedProgram)
        : int * Set<Instantiation * string>
        =
        let logger = loggerFactory.CreateLogger "TestFrameStackShapeCache"

        let rec go
            (seen : Set<FrameId>)
            (entries : Set<Instantiation * string>)
            (prepared : Program.PreparedProgram)
            : int * Set<Instantiation * string>
            =
            let threadState = prepared.State.ThreadState.[prepared.EntryThread]

            let seen, entries =
                if ThreadStatus.hasNoActiveFrame threadState.Status then
                    seen, entries
                else
                    let frameId = threadState.ActiveMethodState
                    let frame = threadState.MethodState

                    match guestMethodOf frame with
                    | Some name when not (seen.Contains frameId) ->
                        let instantiation = name, List.ofSeq frame.ExecutingMethod.Generics
                        seen.Add frameId, entries.Add (instantiation, describe frame.StackShape)
                    | _ -> seen, entries

            match Program.stepPrepared loggerFactory logger prepared with
            | Program.ProgramStepOutcome.InstructionStepped (prepared, _, _, _)
            | Program.ProgramStepOutcome.WorkerTerminated (prepared, _) -> go seen entries prepared
            | Program.ProgramStepOutcome.Completed outcome ->
                match outcome with
                | RunOutcome.NormalExit (state, _, _)
                | RunOutcome.ProcessExit (state, _, _) -> state.LatchedExitCode, entries
                | other -> failwith $"guest did not exit normally: %O{other}"
            | Program.ProgramStepOutcome.Deadlocked (_, stuck) ->
                failwith $"guest deadlocked: %s{GuestLocation.renderThreads stuck}"

        go Set.empty Set.empty prepared

    [<Test>]
    let ``Every frame's cached stack shape is the one RuntimeGlobals.StackShapes holds`` () =
        let prepared, messages, loggerFactory = prepare true
        use _loggerFactoryResource = loggerFactory

        withMessagesOnFailure
            messages
            (fun () ->
                let exitCode, entries = runCollectingEntries loggerFactory prepared
                exitCode |> shouldEqual expectedTotal

                // The methods the loop calls, and how many instantiations of each: `Id` has two.
                let called =
                    Map.ofList
                        [
                            "WithCctor.Add", 1
                            "Program.PlainAdd", 1
                            "Program.Fact", 1
                            "Program.Id", 2
                            "Three", 1
                        ]

                let kindsByInstantiation =
                    entries
                    |> Seq.filter (fun ((name, _), _) -> called.ContainsKey name)
                    |> Seq.groupBy fst
                    |> Seq.map (fun (instantiation, entries) -> instantiation, entries |> Seq.map snd |> Set.ofSeq)
                    |> List.ofSeq

                kindsByInstantiation
                |> List.countBy (fun ((name, _), _) -> name)
                |> Map.ofList
                |> shouldEqual called

                // Every instantiation has a frame that resolved its shape itself and a frame made
                // already resolved, so the check above saw both kinds of frame for each kind of key.
                for (name, generics), kinds in kindsByInstantiation do
                    (name, generics.Length, kinds)
                    |> shouldEqual (name, generics.Length, Set.ofList [ "Resolved" ; "Unresolved" ])
            )

    /// Step `prepared` until the entry thread is about to run the first instruction of a frame of
    /// `PlainAdd` made already resolved, cache `corrupt` of its shape and the state on that frame
    /// instead, and run to the end.
    let private runWithPlainAddCorrupted
        (loggerFactory : ILoggerFactory)
        (corrupt : StackShape -> IlMachineState -> StackShape)
        (prepared : Program.PreparedProgram)
        : unit
        =
        let logger = loggerFactory.CreateLogger "TestFrameStackShapeCache"

        let rec untilResolvedPlainAdd (prepared : Program.PreparedProgram) : Program.PreparedProgram =
            let threadState = prepared.State.ThreadState.[prepared.EntryThread]

            let corrupted =
                if ThreadStatus.hasNoActiveFrame threadState.Status then
                    None
                else
                    let frame = threadState.MethodState

                    match guestMethodOf frame, frame.StackShape with
                    | Some "Program.PlainAdd", FrameStackShape.Resolved shape when frame.IlOpIndex = 0 ->
                        let wrong = corrupt shape prepared.State

                        IlMachineState.mapFrame
                            prepared.EntryThread
                            threadState.ActiveMethodState
                            (MethodState.withStackShape (FrameStackShape.Resolved wrong))
                            prepared.State
                        |> Some
                    | _ -> None

            match corrupted with
            | Some state -> prepared.WithState state
            | None ->

            match Program.stepPrepared loggerFactory logger prepared with
            | Program.ProgramStepOutcome.InstructionStepped (prepared, _, _, _)
            | Program.ProgramStepOutcome.WorkerTerminated (prepared, _) -> untilResolvedPlainAdd prepared
            | Program.ProgramStepOutcome.Completed outcome ->
                failwith $"the guest ended (%O{outcome}) before PlainAdd had a frame made already resolved"
            | Program.ProgramStepOutcome.Deadlocked (_, stuck) ->
                failwith $"the guest deadlocked: %s{GuestLocation.renderThreads stuck}"

        Program.pumpPrepared loggerFactory logger (untilResolvedPlainAdd prepared)
        |> ignore

    /// Another body's shape.
    let private anotherBodysShape (own : StackShape) (state : IlMachineState) : StackShape =
        state.StackShapes
        |> Map.toSeq
        |> Seq.map snd
        |> Seq.find (fun shape -> not (obj.ReferenceEquals (shape, own)))

    /// A copy of the body's own shape, equal to it but not it.
    let private copyOfOwnShape (own : StackShape) (_ : IlMachineState) : StackShape =
        { own with
            Entry = own.Entry
        }

    [<TestCase true>]
    [<TestCase false>]
    let ``Checking frame shapes catches a frame caching a shape other than its body's`` (anotherBody : bool) =
        let prepared, messages, loggerFactory = prepare true
        use _loggerFactoryResource = loggerFactory

        let corrupt = if anotherBody then anotherBodysShape else copyOfOwnShape

        let error =
            try
                runWithPlainAddCorrupted loggerFactory corrupt prepared
                None
            with e ->
                Some (e.ToString ())

        match error with
        | None ->
            LoggerFactory.writeToTestOutput messages

            failwith "the run ended normally, though a frame of PlainAdd cached a shape other than its body's"
        | Some error -> error |> shouldContainText "RuntimeGlobals.StackShapes"

    [<Test>]
    let ``A frame resolves its stack shape at its first instruction and is made resolved once the shape exists``
        ()
        : unit
        =
        let prepared, messages, loggerFactory = prepare true
        use _loggerFactoryResource = loggerFactory
        let logger = loggerFactory.CreateLogger "TestFrameStackShapeCache"

        let baseClassTypes =
            prepared.State.TypeSystem._LoadedAssemblies.DefinitionNames
            |> Seq.find (fun name -> name.StartsWith ("System.Private.CoreLib,", System.StringComparison.Ordinal))
            |> prepared.State.TypeSystem._LoadedAssemblies.ByDefinitionName
            |> BaseClassTypes.ofCorelib

        let mutable sawPrologueUnresolved = false
        let mutable sawPlainFirstCallEntryUnresolved = false
        let mutable sawFirstCallLaterResolved = false
        let mutable sawSecondCallEntryResolved = false
        let mutable sawResolvedStepLeavesStateAlone = false
        let mutable firstAddFrameId : FrameId option = None
        let mutable firstPlainFrameId : FrameId option = None

        let rec loop (prepared : Program.PreparedProgram) : int =
            let stateBefore = prepared.State
            let thread = prepared.EntryThread
            let threadState = stateBefore.ThreadState.[thread]

            if not (ThreadStatus.hasNoActiveFrame threadState.Status) then
                let frameId = threadState.ActiveMethodState
                let frame = threadState.MethodState

                match guestMethodOf frame with
                | Some "WithCctor.Add" ->
                    let key = StackShapeKey.ofMethod frame.ExecutingMethod |> Option.get

                    if firstAddFrameId.IsNone then
                        firstAddFrameId <- Some frameId

                    if Some frameId = firstAddFrameId then
                        if frame.PendingTypeInit.IsSome then
                            // The `.cctor` prologue has not run, so neither has the body: its shape
                            // must not have been analysed yet.
                            frame.StackShape |> describe |> shouldEqual "Unresolved"
                            Map.containsKey key stateBefore.StackShapes |> shouldEqual false
                            sawPrologueUnresolved <- true
                        elif frame.IlOpIndex > 0 then
                            match frame.StackShape with
                            | FrameStackShape.Resolved shape ->
                                obj.ReferenceEquals (shape, Map.find key stateBefore.StackShapes)
                                |> shouldEqual true

                                sawFirstCallLaterResolved <- true

                                if not (Map.containsKey frame.IlOpIndex shape.Promotions) then
                                    // An instruction with nothing to widen leaves the state alone.
                                    let after = StackShapeOfMethod.beforeInstruction baseClassTypes thread stateBefore
                                    obj.ReferenceEquals (after, stateBefore) |> shouldEqual true
                                    sawResolvedStepLeavesStateAlone <- true
                            | FrameStackShape.Unresolved ->
                                failwith "a frame of Add was still Unresolved after its first instruction"
                    elif frame.IlOpIndex = 0 then
                        match frame.StackShape with
                        | FrameStackShape.Resolved shape ->
                            obj.ReferenceEquals (shape, Map.find key stateBefore.StackShapes)
                            |> shouldEqual true

                            sawSecondCallEntryResolved <- true
                        | FrameStackShape.Unresolved ->
                            failwith "the second call of Add made its frame Unresolved, though its body was analysed"
                | Some "Program.PlainAdd" ->
                    let key = StackShapeKey.ofMethod frame.ExecutingMethod |> Option.get

                    if firstPlainFrameId.IsNone then
                        firstPlainFrameId <- Some frameId

                    if Some frameId = firstPlainFrameId && frame.IlOpIndex = 0 then
                        frame.StackShape |> describe |> shouldEqual "Unresolved"
                        Map.containsKey key stateBefore.StackShapes |> shouldEqual false
                        sawPlainFirstCallEntryUnresolved <- true
                | _ -> ()

            match Program.stepPrepared loggerFactory logger prepared with
            | Program.ProgramStepOutcome.Completed outcome ->
                match outcome with
                | RunOutcome.NormalExit (terminalState, _, _)
                | RunOutcome.ProcessExit (terminalState, _, _) -> terminalState.LatchedExitCode
                | other -> failwith $"guest did not exit normally: %O{other}"
            | Program.ProgramStepOutcome.Deadlocked (_, stuck) ->
                failwith $"guest deadlocked: %s{GuestLocation.renderThreads stuck}"
            | Program.ProgramStepOutcome.WorkerTerminated (p, _) -> loop p
            | Program.ProgramStepOutcome.InstructionStepped (p, _, _, _) -> loop p

        withMessagesOnFailure
            messages
            (fun () ->
                loop prepared |> shouldEqual expectedTotal
                sawPrologueUnresolved |> shouldEqual true
                sawPlainFirstCallEntryUnresolved |> shouldEqual true
                sawFirstCallLaterResolved |> shouldEqual true
                sawSecondCallEntryResolved |> shouldEqual true
                sawResolvedStepLeavesStateAlone |> shouldEqual true
            )
