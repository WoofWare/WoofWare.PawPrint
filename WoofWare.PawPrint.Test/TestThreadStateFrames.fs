namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PawPrint.Domain
open WoofWare.PosixKernel

/// Unit tests for `ThreadState`'s focused-frame (`LiveFrames`) primitives:
/// active/inactive lookup and update, call/return transitions, active-frame
/// eval-stack/PC helpers, snapshot immutability, frameless invariants, and
/// ordered `liveFrames` enumeration.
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

        let ops : (IlOp * int) list =
            [
                IlOp.Nullary NullaryIlOp.Nop, 0
                IlOp.Nullary NullaryIlOp.Nop, 1
                IlOp.Nullary NullaryIlOp.Ret, 2
            ]

        let instructions : MethodInstructions =
            { MethodInstructions.onlyRet () with
                Instructions = ops
                Locations = ops |> List.map (fun (op, offset) -> offset, op) |> Map.ofList
            }

        let method =
            objectToString
            |> MethodInfo.mapTypeGenerics (fun _ -> failwith "System.Object::ToString is not type-generic")
            |> MethodInfo.mapMethodGenerics (fun _ _ -> failwith "System.Object::ToString is not method-generic")
            |> MethodInfo.setMethodVars (MethodBody.Il instructions) signature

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
        | Ok frame ->
            { frame with
                LocalVariables = ImmutableArray.Create (CliType.Numeric (CliNumericType.Int32 (tag * 10)))
            }
        | Error missing -> failwith $"Unexpected missing assembly references creating frame: %O{missing}"

    let private frameTag (frame : MethodState) : int =
        match frame.Arguments.[0] with
        | CliType.Numeric (CliNumericType.Int32 tag) -> tag
        | other -> failwith $"Expected Int32 tag in arg 0, got %O{other}"

    let private localTag (frame : MethodState) : int =
        match frame.LocalVariables.[0] with
        | CliType.Numeric (CliNumericType.Int32 tag) -> tag
        | other -> failwith $"Expected Int32 tag in local 0, got %O{other}"

    [<Test>]
    let ``frameless thread has no active frame, rejects active statuses, and fails loudly on frame operations``
        ()
        : unit
        =
        let ts = ThreadState.frameless ThreadStatus.Parked
        let unstarted = ThreadState.frameless (ThreadStatus.NotStarted (CpuId 0))
        unstarted.LiveFrameCount |> shouldEqual 0

        Assert.Throws<Exception> (fun () -> ThreadState.frameless ThreadStatus.Runnable |> ignore)
        |> ignore

        ts.TryActiveMethodState |> shouldEqual None
        ts.LiveFrameCount |> shouldEqual 0
        (ThreadState.liveFrames ts).Length |> shouldEqual 0
        (ThreadState.tryGetFrame (FrameId.FrameId 0) ts).IsNone |> shouldEqual true
        ThreadState.hasFrame (FrameId.FrameId 0) ts |> shouldEqual false
        ThreadState.hasFrame (FrameId.FrameId -1) ts |> shouldEqual false

        Assert.Throws<Exception> (fun () -> ts.ActiveMethodState |> ignore) |> ignore
        Assert.Throws<Exception> (fun () -> ts.MethodState |> ignore) |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.getFrame (FrameId.FrameId 0) ts |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.setFrame (FrameId.FrameId 0) (makeFrame 1) ts |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.mapFrame (FrameId.FrameId 0) id ts |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.setActiveFrameValue (makeFrame 1) ts |> ignore)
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

        Assert.Throws<Exception> (fun () ->
            ThreadState.setLocalVariable (FrameId.FrameId 0) 0us (CliType.Numeric (CliNumericType.Int32 1)) ts
            |> ignore
        )
        |> ignore

        Assert.Throws<Exception> (fun () ->
            ThreadState.setArgument (FrameId.FrameId 0) 0us (CliType.Numeric (CliNumericType.Int32 1)) ts
            |> ignore
        )
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.popFromEvalStack ts |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () ->
            ThreadState.pushToActiveEvalStack (CliType.Numeric (CliNumericType.Int32 1)) ts
            |> ignore
        )
        |> ignore

        Assert.Throws<Exception> (fun () ->
            ThreadState.pushToActiveEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 1)) ts
            |> ignore
        )
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.advanceProgramCounter ts |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.jumpProgramCounter 1 ts |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.loadArgument 0 ts |> ignore)
        |> ignore

    [<Test>]
    let ``active and inactive frame lookups and updates preserve earlier snapshots and isolate frames`` () : unit =
        let f0 = makeFrame 10
        let f1 = makeFrame 20
        let ts0 = ThreadState.New f0
        let id0 = ts0.ActiveMethodState
        let id1, ts1 = ThreadState.pushActiveFrame f1 ts0
        let missing = FrameId.FrameId 99

        id0 |> shouldEqual (FrameId.FrameId 0)
        id1 |> shouldEqual (FrameId.FrameId 1)
        ts1.ActiveMethodState |> shouldEqual id1
        ts1.TryActiveMethodState |> shouldEqual (Some id1)
        ts1.LiveFrameCount |> shouldEqual 2

        // Positive and negative lookups across active and inactive frames.
        ThreadState.hasFrame id0 ts1 |> shouldEqual true
        ThreadState.hasFrame id1 ts1 |> shouldEqual true
        ThreadState.hasFrame missing ts1 |> shouldEqual false

        (ThreadState.tryGetFrame id0 ts1 |> Option.map frameTag)
        |> shouldEqual (Some 10)

        (ThreadState.tryGetFrame id1 ts1 |> Option.map frameTag)
        |> shouldEqual (Some 20)

        (ThreadState.tryGetFrame missing ts1).IsNone |> shouldEqual true

        // Mutate args and locals on both active (id1) and inactive (id0) frames.
        let ts2 =
            ts1
            |> ThreadState.setArgument id1 0us (CliType.Numeric (CliNumericType.Int32 200))
            |> ThreadState.setArgument id0 0us (CliType.Numeric (CliNumericType.Int32 100))
            |> ThreadState.setLocalVariable id1 0us (CliType.Numeric (CliNumericType.Int32 2000))
            |> ThreadState.setLocalVariable id0 0us (CliType.Numeric (CliNumericType.Int32 1000))

        // Earlier snapshots remain completely unchanged.
        frameTag ts0.MethodState |> shouldEqual 10
        localTag ts0.MethodState |> shouldEqual 100
        ts0.LiveFrameCount |> shouldEqual 1
        frameTag (ThreadState.getFrame id0 ts1) |> shouldEqual 10
        localTag (ThreadState.getFrame id0 ts1) |> shouldEqual 100
        frameTag ts1.MethodState |> shouldEqual 20
        localTag ts1.MethodState |> shouldEqual 200

        // Updated snapshot reflects both active and inactive writes.
        frameTag (ThreadState.getFrame id0 ts2) |> shouldEqual 100
        localTag (ThreadState.getFrame id0 ts2) |> shouldEqual 1000
        frameTag ts2.MethodState |> shouldEqual 200
        localTag ts2.MethodState |> shouldEqual 2000
        frameTag (ThreadState.getFrame id1 ts2) |> shouldEqual 200

        // setFrame, mapFrame, and setActiveFrameValue across active and inactive frames.
        let ts3 =
            ts2
            |> ThreadState.setFrame id0 (makeFrame 30)
            |> ThreadState.setFrame id1 (makeFrame 40)

        frameTag (ThreadState.getFrame id0 ts3) |> shouldEqual 30
        frameTag ts3.MethodState |> shouldEqual 40

        let ts4 =
            ts3
            |> ThreadState.mapFrame
                id0
                (fun f ->
                    { f with
                        LocalVariables = f.LocalVariables.SetItem (0, CliType.Numeric (CliNumericType.Int32 301))
                    }
                )
            |> ThreadState.mapFrame
                id1
                (fun f ->
                    { f with
                        LocalVariables = f.LocalVariables.SetItem (0, CliType.Numeric (CliNumericType.Int32 401))
                    }
                )

        localTag (ThreadState.getFrame id0 ts4) |> shouldEqual 301
        localTag ts4.MethodState |> shouldEqual 401

        let ts5 = ThreadState.setActiveFrameValue (makeFrame 50) ts4
        ts5.ActiveMethodState |> shouldEqual id1
        frameTag ts5.MethodState |> shouldEqual 50
        localTag (ThreadState.getFrame id0 ts5) |> shouldEqual 301

        // Missing-frame operations fail loudly on an active thread.
        Assert.Throws<Exception> (fun () -> ThreadState.getFrame missing ts1 |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.setFrame missing (makeFrame 1) ts1 |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.mapFrame missing id ts1 |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () ->
            ThreadState.setLocalVariable missing 0us (CliType.Numeric (CliNumericType.Int32 1)) ts1
            |> ignore
        )
        |> ignore

        Assert.Throws<Exception> (fun () ->
            ThreadState.setArgument missing 0us (CliType.Numeric (CliNumericType.Int32 1)) ts1
            |> ignore
        )
        |> ignore

    [<Test>]
    let ``appendFrame, pushActiveFrameWithCaller, popActiveFrameTo, and setActiveFrame manage focus`` () : unit =
        let f0 = makeFrame 1
        let f0Updated = makeFrame 11
        let f1 = makeFrame 2
        let f2 = makeFrame 3
        let ts0 = ThreadState.New f0
        let id0 = ts0.ActiveMethodState

        // appendFrame installs an inactive frame without changing active focus.
        let idAppended, tsAppended = ThreadState.appendFrame f2 ts0
        idAppended |> shouldEqual (FrameId.FrameId 1)
        tsAppended.ActiveMethodState |> shouldEqual id0
        tsAppended.LiveFrameCount |> shouldEqual 2
        frameTag tsAppended.MethodState |> shouldEqual 1
        frameTag (ThreadState.getFrame idAppended tsAppended) |> shouldEqual 3

        // setActiveFrame to the already-active frame is a no-op; missing id fails loudly.
        let tsSame = ThreadState.setActiveFrame id0 tsAppended
        tsSame.ActiveMethodState |> shouldEqual id0
        tsSame.LiveFrameCount |> shouldEqual 2

        Assert.Throws<Exception> (fun () -> ThreadState.setActiveFrame (FrameId.FrameId 99) tsAppended |> ignore)
        |> ignore

        Assert.Throws<Exception> (fun () -> ThreadState.removeFrame (FrameId.FrameId 99) tsAppended |> ignore)
        |> ignore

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
    let ``active-frame eval stack and PC helpers update only the active frame`` () : unit =
        let f0 = makeFrame 10
        let f1 = makeFrame 20
        let ts0 = ThreadState.New f0
        let id0 = ts0.ActiveMethodState
        let _, ts1 = ThreadState.pushActiveFrame f1 ts0

        let ts2 =
            ts1
            |> ThreadState.pushToActiveEvalStack (CliType.Numeric (CliNumericType.Int32 42))
            |> ThreadState.pushToActiveEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 99))
            |> ThreadState.loadArgument 0
            |> ThreadState.advanceProgramCounter
            |> ThreadState.jumpProgramCounter 1

        ts2.MethodState.IlOpIndex |> shouldEqual 2
        (ThreadState.getFrame id0 ts2).IlOpIndex |> shouldEqual 0
        (ThreadState.getFrame id0 ts2).EvaluationStack.Values |> shouldEqual []

        ThreadState.peekEvalStack ts2
        |> shouldEqual (Some (EvalStackValue.Int32 (Int32Source.Verbatim 20)))

        let top, ts3 = ThreadState.popFromEvalStack ts2
        top |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 20))
        let second, ts4 = ThreadState.popFromEvalStack ts3
        second |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 99))
        let third, ts5 = ThreadState.popFromEvalStack ts4
        third |> shouldEqual (EvalStackValue.Int32 (Int32Source.Verbatim 42))
        ThreadState.peekEvalStack ts5 |> shouldEqual None

        // Earlier snapshot is untouched.
        ts1.MethodState.IlOpIndex |> shouldEqual 0
        ThreadState.peekEvalStack ts1 |> shouldEqual None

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
        let f1 = makeFrame 8
        let f2 = makeFrame 9
        let ts0 = ThreadState.frameless ThreadStatus.Parked
        let ts1 = ThreadState.replaceFrames f0 ts0

        ts1.ActiveMethodState |> shouldEqual (FrameId.FrameId 0)
        ts1.TryActiveMethodState |> shouldEqual (Some (FrameId.FrameId 0))
        ts1.LiveFrameCount |> shouldEqual 1
        ts1.NextFrameId |> shouldEqual 1
        frameTag ts1.MethodState |> shouldEqual 7

        // Replacing a multi-frame active thread discards all prior frames and advances NextFrameId.
        let _, tsWithTwo = ThreadState.pushActiveFrame f1 ts1
        let tsReplaced = ThreadState.replaceFrames f2 tsWithTwo

        tsReplaced.ActiveMethodState |> shouldEqual (FrameId.FrameId 2)
        tsReplaced.LiveFrameCount |> shouldEqual 1
        tsReplaced.NextFrameId |> shouldEqual 3
        frameTag tsReplaced.MethodState |> shouldEqual 9
        ThreadState.hasFrame (FrameId.FrameId 0) tsReplaced |> shouldEqual false
        ThreadState.hasFrame (FrameId.FrameId 1) tsReplaced |> shouldEqual false

        let ts2 = ThreadState.clearFrames tsReplaced

        ts2.TryActiveMethodState |> shouldEqual None
        Assert.Throws<Exception> (fun () -> ts2.ActiveMethodState |> ignore) |> ignore
        ts2.LiveFrameCount |> shouldEqual 0
        ts2.NextFrameId |> shouldEqual 0
        (ThreadState.liveFrames ts2).Length |> shouldEqual 0

    // ---- model-based property (reviewer's probe) ----

    type private Target =
        | Live of int
        | Raw of int

    type private Op =
        | PushActive of int
        | PushWithCaller of int * int
        | Append of int
        | PopTo of Target
        | SetActive of Target
        | Remove of Target
        | SetFrame of Target * int
        | MapFrame of Target * int
        | SetLocal of Target * int
        | SetArg of Target * int
        | SetActiveValue of int
        | Replace of int
        | Clear
        | PushEval of int
        | PopEval
        | AdvancePc

    type private Model =
        {
            Frames : Map<int, MethodState>
            Next : int
            Active : int option
        }

    let private baseFrame : Lazy<MethodState> = lazy (makeFrame 0)

    let private frame (tag : int) : MethodState =
        { baseFrame.Force () with
            Arguments = ImmutableArray.Create (CliType.Numeric (CliNumericType.Int32 tag))
        }

    let private int32 (v : int) : CliType = CliType.Numeric (CliNumericType.Int32 v)

    let private withLocal (v : int) (f : MethodState) : MethodState =
        { f with
            LocalVariables = f.LocalVariables.SetItem (0, int32 v)
        }

    let private withArg (v : int) (f : MethodState) : MethodState =
        { f with
            Arguments = f.Arguments.SetItem (0, int32 v)
        }

    let private resolve (m : Model) (t : Target) : int =
        match t with
        | Raw r -> r
        | Live k ->
            let ids = m.Frames |> Map.toArray |> Array.map fst
            if ids.Length = 0 then k else ids.[k % ids.Length]

    /// The specification: one FrameId-keyed map and an optional active id.
    let private stepModel (op : Op) (m : Model) : Model option =
        let requireLive (r : int) : MethodState option = Map.tryFind r m.Frames

        let update (r : int) (f : MethodState -> MethodState) : Model option =
            requireLive r
            |> Option.map (fun existing ->
                { m with
                    Frames = Map.add r (f existing) m.Frames
                }
            )

        let push (fr : MethodState) (m : Model) : Model =
            {
                Frames = Map.add m.Next fr m.Frames
                Next = m.Next + 1
                Active = Some m.Next
            }

        match op with
        | PushActive t -> m.Active |> Option.map (fun _ -> push (frame t) m)
        | PushWithCaller (c, t) ->
            m.Active
            |> Option.map (fun a ->
                push
                    (frame t)
                    { m with
                        Frames = Map.add a (frame c) m.Frames
                    }
            )
        | Append t ->
            m.Active
            |> Option.map (fun _ ->
                { m with
                    Frames = Map.add m.Next (frame t) m.Frames
                    Next = m.Next + 1
                }
            )
        | PopTo t ->
            let r = resolve m t

            match m.Active with
            | None -> None
            | Some a when a = r -> None
            | Some a ->
                requireLive r
                |> Option.map (fun _ ->
                    { m with
                        Frames = Map.remove a m.Frames
                        Active = Some r
                    }
                )
        | SetActive t ->
            let r = resolve m t

            requireLive r
            |> Option.map (fun _ ->
                { m with
                    Active = Some r
                }
            )
        | Remove t ->
            let r = resolve m t

            if m.Active = Some r then
                None
            else
                requireLive r
                |> Option.map (fun _ ->
                    { m with
                        Frames = Map.remove r m.Frames
                    }
                )
        | SetFrame (t, tag) -> update (resolve m t) (fun _ -> frame tag)
        | MapFrame (t, v) -> update (resolve m t) (withLocal v)
        | SetLocal (t, v) -> update (resolve m t) (withLocal v)
        | SetArg (t, v) -> update (resolve m t) (withArg v)
        | SetActiveValue tag -> m.Active |> Option.bind (fun a -> update a (fun _ -> frame tag))
        | Replace tag ->
            Some
                {
                    Frames = Map.empty |> Map.add m.Next (frame tag)
                    Next = m.Next + 1
                    Active = Some m.Next
                }
        | Clear ->
            Some
                {
                    Frames = Map.empty
                    Next = 0
                    Active = None
                }
        | PushEval v ->
            m.Active
            |> Option.bind (fun a -> update a (MethodState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim v))))
        | PopEval ->
            m.Active
            |> Option.bind (fun a ->
                let f = m.Frames.[a]

                match f.EvaluationStack.Values with
                | [] -> None
                | _ -> update a (fun f -> MethodState.popFromStack f |> snd)
            )
        | AdvancePc ->
            m.Active
            |> Option.bind (fun a ->
                try
                    update a MethodState.advanceProgramCounter
                with _ ->
                    None
            )

    let private stepReal (m : Model) (op : Op) (ts : ThreadState) : ThreadState option =
        let fid (t : Target) : FrameId = FrameId.FrameId (resolve m t)

        try
            match op with
            | PushActive t ->
                let id, ts = ThreadState.pushActiveFrame (frame t) ts
                id |> shouldEqual (FrameId.FrameId m.Next)
                ts
            | PushWithCaller (c, t) ->
                let id, ts = ThreadState.pushActiveFrameWithCaller (frame c) (frame t) ts
                id |> shouldEqual (FrameId.FrameId m.Next)
                ts
            | Append t ->
                let id, ts = ThreadState.appendFrame (frame t) ts
                id |> shouldEqual (FrameId.FrameId m.Next)
                ts
            | PopTo t -> ThreadState.popActiveFrameTo (fid t) ts
            | SetActive t -> ThreadState.setActiveFrame (fid t) ts
            | Remove t -> ThreadState.removeFrame (fid t) ts
            | SetFrame (t, tag) -> ThreadState.setFrame (fid t) (frame tag) ts
            | MapFrame (t, v) -> ThreadState.mapFrame (fid t) (withLocal v) ts
            | SetLocal (t, v) -> ThreadState.setLocalVariable (fid t) 0us (int32 v) ts
            | SetArg (t, v) -> ThreadState.setArgument (fid t) 0us (int32 v) ts
            | SetActiveValue tag -> ThreadState.setActiveFrameValue (frame tag) ts
            | Replace tag -> ThreadState.replaceFrames (frame tag) ts
            | Clear -> ThreadState.clearFrames ts
            | PushEval v -> ThreadState.pushToActiveEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim v)) ts
            | PopEval -> ThreadState.popFromEvalStack ts |> snd
            | AdvancePc -> ThreadState.advanceProgramCounter ts
            |> Some
        with
        | :? AssertionException -> reraise ()
        | _ -> None

    let private observe (f : MethodState) : int * int * int * EvalStackValue list =
        frameTag f, localTag f, f.IlOpIndex, f.EvaluationStack.Values

    let private agree (m : Model) (ts : ThreadState) : unit =
        ThreadState.liveFrames ts
        |> Array.map (fun (FrameId.FrameId raw, f) -> raw, observe f)
        |> shouldEqual (m.Frames |> Map.toArray |> Array.map (fun (raw, f) -> raw, observe f))

        ts.TryActiveMethodState |> shouldEqual (m.Active |> Option.map FrameId.FrameId)
        ts.LiveFrameCount |> shouldEqual m.Frames.Count
        ts.NextFrameId |> shouldEqual m.Next

        for raw in -1 .. m.Next + 1 do
            let id = FrameId.FrameId raw
            ThreadState.hasFrame id ts |> shouldEqual (Map.containsKey raw m.Frames)

            ThreadState.tryGetFrame id ts
            |> Option.map observe
            |> shouldEqual (Map.tryFind raw m.Frames |> Option.map observe)

        match m.Active with
        | Some a -> observe ts.MethodState |> shouldEqual (observe m.Frames.[a])
        | None -> ()

    let private genOp : Gen<Op> =
        let target : Gen<Target> =
            Gen.frequency [ 8, Gen.choose (0, 20) |> Gen.map Live ; 1, Gen.choose (-2, 30) |> Gen.map Raw ]

        let tag : Gen<int> = Gen.choose (1, 1000)

        Gen.frequency
            [
                6, tag |> Gen.map PushActive
                4, Gen.zip tag tag |> Gen.map PushWithCaller
                2, tag |> Gen.map Append
                6, target |> Gen.map PopTo
                4, target |> Gen.map SetActive
                2, target |> Gen.map Remove
                2, Gen.zip target tag |> Gen.map SetFrame
                2, Gen.zip target tag |> Gen.map MapFrame
                2, Gen.zip target tag |> Gen.map SetLocal
                2, Gen.zip target tag |> Gen.map SetArg
                2, tag |> Gen.map SetActiveValue
                1, tag |> Gen.map Replace
                1, Gen.constant Clear
                4, tag |> Gen.map PushEval
                3, Gen.constant PopEval
                2, Gen.constant AdvancePc
            ]

    [<Test>]
    let ``LiveFrames agrees with a single-map model on every operation sequence`` () : unit =
        let mutable accepted = 0
        let mutable rejected = 0
        let mutable maxDepth = 0
        let mutable activeNotNewest = 0

        let property (startFrameless : bool, ops : Op list) : unit =
            let mutable model, real =
                if startFrameless then
                    {
                        Frames = Map.empty
                        Next = 0
                        Active = None
                    },
                    ThreadState.frameless ThreadStatus.Parked
                else
                    {
                        Frames = Map.empty |> Map.add 0 (frame 0)
                        Next = 1
                        Active = Some 0
                    },
                    ThreadState.New (frame 0)

            agree model real

            for op in ops do
                match stepModel op model, stepReal model op real with
                | Some m, Some r ->
                    accepted <- accepted + 1
                    model <- m
                    real <- r
                | None, None -> rejected <- rejected + 1
                | Some _, None -> failwith $"model accepts %A{op} but ThreadState refuses it"
                | None, Some _ -> failwith $"model refuses %A{op} but ThreadState accepts it"

                maxDepth <- max maxDepth model.Frames.Count

                match model.Active with
                | Some a when a <> (model.Frames |> Map.toSeq |> Seq.map fst |> Seq.max) ->
                    activeNotNewest <- activeNotNewest + 1
                | _ -> ()

                agree model real

        let gen = Gen.zip (Gen.elements [ true ; false ]) (Gen.listOfLength 60 genOp)
        Check.One (Config.QuickThrowOnFailure.WithMaxTest 3000, Prop.forAll (Arb.fromGen gen) property)

        printfn
            $"accepted=%d{accepted} rejected=%d{rejected} maxDepth=%d{maxDepth} activeNotNewest=%d{activeNotNewest}"

        accepted |> shouldBeGreaterThan 10000
        rejected |> shouldBeGreaterThan 1000
