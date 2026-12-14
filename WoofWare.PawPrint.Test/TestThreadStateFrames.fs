namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PawPrint.Domain

/// Unit tests for `ThreadState`'s focused-frame (`LiveFrames`) primitives:
/// active/inactive lookup and update, call/return transitions, snapshot
/// immutability, frameless sentinels, and ordered `liveFrames` enumeration.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestThreadStateFrames =

    let private corelib : DumpedAssembly =
        let corelibPath = HostImage.coreLibPath
        let _, loggerFactory = LoggerFactory.makeTest ()
        Assembly.readFile loggerFactory corelibPath

    let private baseClassTypes : BaseClassTypes<DumpedAssembly> =
        BaseClassTypes.ofCorelib corelib

    let private makeFrame (tag : int) : MethodState =
        let _, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory

        let state =
            IlMachineState.initial loggerFactory ImmutableArray.Empty HostImage.nativeRuntime corelib

        let objectToString =
            baseClassTypes.Object.Methods
            |> List.find (fun method -> method.Name = "ToString" && MethodInfo.arity method = 0)

        let state, signature =
            IlMachineState.concretizeMethodSignature
                loggerFactory
                baseClassTypes
                state
                corelib.DefinitionFullName
                ImmutableArray.Empty
                ImmutableArray.Empty
                objectToString.Signature

        let method =
            objectToString
            |> MethodInfo.mapTypeGenerics (fun _ -> failwith "System.Object::ToString is not type-generic")
            |> MethodInfo.mapMethodGenerics (fun _ _ -> failwith "System.Object::ToString is not method-generic")
            |> MethodInfo.setMethodVars (MethodBody.Il (MethodInstructions.onlyRet ())) signature

        match
            MethodState.Empty
                state.TypeSystem.ConcreteTypes
                baseClassTypes
                state.TypeSystem._LoadedAssemblies
                corelib
                method
                ImmutableArray.Empty
                ImmutableArray.Empty
                (ImmutableArray.Create (CliType.Numeric (CliNumericType.Int32 tag)))
                None
        with
        | Ok frame -> frame
        | Error missing -> failwith $"Unexpected missing assembly references creating frame: %O{missing}"

    let private frameTag (frame : MethodState) : int =
        match frame.Arguments.[0] with
        | CliType.Numeric (CliNumericType.Int32 tag) -> tag
        | other -> failwith $"Expected Int32 tag in arg 0, got %O{other}"

    [<Test>]
    let ``frameless thread has sentinel id, zero live frames, and fails loudly on frame operations`` () : unit =
        let ts = ThreadState.frameless ThreadStatus.Parked

        ts.ActiveMethodState |> shouldEqual (FrameId.FrameId -1)
        ts.LiveFrameCount |> shouldEqual 0
        (ThreadState.liveFrames ts).Length |> shouldEqual 0
        (ThreadState.tryGetFrame (FrameId.FrameId 0) ts).IsNone |> shouldEqual true
        ThreadState.hasFrame (FrameId.FrameId 0) ts |> shouldEqual false
        ThreadState.hasFrame (FrameId.FrameId -1) ts |> shouldEqual false

        Assert.Throws<Exception> (fun () -> ts.MethodState |> ignore) |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.getFrame (FrameId.FrameId 0) ts |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.setFrame (FrameId.FrameId 0) (makeFrame 1) ts |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.mapFrame (FrameId.FrameId 0) id ts |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.appendFrame (makeFrame 1) ts |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.pushActiveFrame (makeFrame 1) ts |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () ->
            ThreadState.pushActiveFrameWithCaller (makeFrame 1) (makeFrame 2) ts |> ignore
        )
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.popActiveFrameTo (FrameId.FrameId 0) ts |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.setActiveFrame (FrameId.FrameId 0) ts |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.removeFrame (FrameId.FrameId 0) ts |> ignore)
        |> ignore

    [<Test>]
    let ``active and inactive frame updates preserve earlier snapshots and isolate frames`` () : unit =
        let f0 = makeFrame 10
        let f1 = makeFrame 20
        let ts0 = ThreadState.New f0
        let id0 = ts0.ActiveMethodState
        let id1, ts1 = ThreadState.pushActiveFrame f1 ts0

        id0 |> shouldEqual (FrameId.FrameId 0)
        id1 |> shouldEqual (FrameId.FrameId 1)
        ts1.ActiveMethodState |> shouldEqual id1
        ts1.LiveFrameCount |> shouldEqual 2

        // Mutate the active frame (id1) and an inactive frame (id0) independently.
        let ts2 =
            ts1
            |> ThreadState.setArgument id1 0us (CliType.Numeric (CliNumericType.Int32 200))
            |> ThreadState.setArgument id0 0us (CliType.Numeric (CliNumericType.Int32 100))

        // Earlier snapshots remain completely unchanged.
        frameTag ts0.MethodState |> shouldEqual 10
        ts0.LiveFrameCount |> shouldEqual 1
        frameTag (ThreadState.getFrame id0 ts1) |> shouldEqual 10
        frameTag ts1.MethodState |> shouldEqual 20

        // Updated snapshot reflects both active and inactive writes.
        frameTag (ThreadState.getFrame id0 ts2) |> shouldEqual 100
        frameTag ts2.MethodState |> shouldEqual 200
        frameTag (ThreadState.getFrame id1 ts2) |> shouldEqual 200

    [<Test>]
    let ``pushActiveFrameWithCaller updates caller, activates callee, and popActiveFrameTo restores caller`` () : unit =
        let f0 = makeFrame 1
        let f0Updated = makeFrame 11
        let f1 = makeFrame 2
        let ts0 = ThreadState.New f0
        let id0 = ts0.ActiveMethodState

        let id1, ts1 = ThreadState.pushActiveFrameWithCaller f0Updated f1 ts0

        ts1.ActiveMethodState |> shouldEqual id1
        ts1.LiveFrameCount |> shouldEqual 2
        frameTag ts1.MethodState |> shouldEqual 2
        frameTag (ThreadState.getFrame id0 ts1) |> shouldEqual 11

        let ts2 = ThreadState.popActiveFrameTo id0 ts1

        ts2.ActiveMethodState |> shouldEqual id0
        ts2.LiveFrameCount |> shouldEqual 1
        frameTag ts2.MethodState |> shouldEqual 11
        ThreadState.hasFrame id1 ts2 |> shouldEqual false
        (ThreadState.tryGetFrame id1 ts2).IsNone |> shouldEqual true

        // Self-pop and pop to non-live frame both fail loudly.
        Assert.Throws<Exception> (fun () -> ThreadState.popActiveFrameTo id0 ts2 |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.popActiveFrameTo id1 ts2 |> ignore)
        |> ignore

    [<Test>]
    let ``liveFrames stays sorted in ascending FrameId order and preserves reference identity regardless of active position``
        ()
        : unit
        =
        let f0 = makeFrame 0
        let f1 = makeFrame 1
        let f2 = makeFrame 2

        let ts = ThreadState.New f0
        let id0 = ts.ActiveMethodState
        let id1, ts = ThreadState.pushActiveFrame f1 ts
        let id2, ts = ThreadState.pushActiveFrame f2 ts

        let assertOrderedAndIdentical (state : ThreadState) : unit =
            let frames = ThreadState.liveFrames state
            frames |> Array.map fst |> shouldEqual [| id0 ; id1 ; id2 |]
            Object.ReferenceEquals (snd frames.[0], f0) |> shouldEqual true
            Object.ReferenceEquals (snd frames.[1], f1) |> shouldEqual true
            Object.ReferenceEquals (snd frames.[2], f2) |> shouldEqual true

        // Active at highest id (id2).
        assertOrderedAndIdentical ts

        // Active in the middle (id1), as during exception filter search.
        let tsMid = ThreadState.setActiveFrame id1 ts
        tsMid.ActiveMethodState |> shouldEqual id1
        assertOrderedAndIdentical tsMid

        // Active at lowest id (id0).
        let tsLow = ThreadState.setActiveFrame id0 tsMid
        tsLow.ActiveMethodState |> shouldEqual id0
        assertOrderedAndIdentical tsLow

        // Removing an inactive frame while active is lowest leaves remaining frames intact.
        let tsAfterRemove = ThreadState.removeFrame id1 tsLow
        tsAfterRemove.LiveFrameCount |> shouldEqual 2
        ThreadState.hasFrame id1 tsAfterRemove |> shouldEqual false

        ThreadState.liveFrames tsAfterRemove
        |> Array.map fst
        |> shouldEqual [| id0 ; id2 |]

        // Removing the active frame fails loudly.
        Assert.Throws<Exception> (fun () -> ThreadState.removeFrame id0 tsAfterRemove |> ignore)
        |> ignore

    [<Test>]
    let ``replaceFrames and clearFrames transition between frameless and active cleanly`` () : unit =
        let f0 = makeFrame 7
        let ts0 = ThreadState.frameless ThreadStatus.Parked
        let ts1 = ThreadState.replaceFrames f0 ts0

        ts1.ActiveMethodState |> shouldEqual (FrameId.FrameId 0)
        ts1.LiveFrameCount |> shouldEqual 1
        ts1.NextFrameId |> shouldEqual 1
        frameTag ts1.MethodState |> shouldEqual 7

        let ts2 = ThreadState.clearFrames ts1

        ts2.ActiveMethodState |> shouldEqual (FrameId.FrameId -1)
        ts2.LiveFrameCount |> shouldEqual 0
        ts2.NextFrameId |> shouldEqual 0
        (ThreadState.liveFrames ts2).Length |> shouldEqual 0
