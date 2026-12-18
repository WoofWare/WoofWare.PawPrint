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

/// `ThreadState`'s frame operations, and through them `LiveFrames`: examples of each, and a
/// property holding every sequence of them to a specification that keeps all the frames in one map.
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

    /// Requires `f` to fail with a `failwith` whose message contains `fragment`, which names the
    /// check that is expected to refuse.
    let private shouldFailWith (fragment : string) (f : unit -> 'a) : unit =
        let ex = Assert.Throws<Exception> (fun () -> f () |> ignore)
        ex.Message |> shouldContainText fragment

    let private int32 (v : int) : CliType =
        CliType.Numeric (CliNumericType.Int32 v)

    let private withNoFrames (ts : ThreadState) : ThreadState =
        { ts with
            _Frames = LiveFrames.empty
        }

    [<Test>]
    let ``a thread with no frames has no active frame and refuses every frame operation`` () : unit =
        let ts = FramelessThread.ofStatus ThreadStatus.Parked
        let frame = makeFrame 1
        let other = makeFrame 2
        let id0 = FrameId.FrameId 0

        ts.TryActiveMethodState |> shouldEqual None
        ts.LiveFrameCount |> shouldEqual 0
        (ThreadState.liveFrames ts).Length |> shouldEqual 0
        (ThreadState.tryGetFrame id0 ts).IsNone |> shouldEqual true
        (ThreadState.tryGetFrame (FrameId.FrameId -1) ts).IsNone |> shouldEqual true

        shouldFailWith "LiveFrames.activeId" (fun () -> ts.ActiveMethodState)
        shouldFailWith "LiveFrames.activeFrame" (fun () -> ts.MethodState)
        shouldFailWith "is not live in this thread" (fun () -> ThreadState.getFrame id0 ts)
        shouldFailWith "LiveFrames.update" (fun () -> ThreadState.setFrame id0 frame ts)
        shouldFailWith "LiveFrames.update" (fun () -> ThreadState.mapFrame id0 id ts)
        shouldFailWith "LiveFrames.withActiveFrame" (fun () -> ThreadState.setActiveFrameValue frame ts)
        shouldFailWith "LiveFrames.push" (fun () -> ThreadState.pushActiveFrame frame ts)
        shouldFailWith "LiveFrames.withActiveFrame" (fun () -> ThreadState.pushActiveFrameWithCaller frame other ts)
        shouldFailWith "LiveFrames.popTo" (fun () -> ThreadState.popActiveFrameTo id0 ts)
        shouldFailWith "LiveFrames.activate" (fun () -> ThreadState.setActiveFrame id0 ts)
        shouldFailWith "LiveFrames.remove" (fun () -> ThreadState.removeFrame id0 ts)
        shouldFailWith "LiveFrames.update" (fun () -> ThreadState.setLocalVariable id0 0us (int32 1) ts)
        shouldFailWith "LiveFrames.update" (fun () -> ThreadState.setArgument id0 0us (int32 1) ts)
        shouldFailWith "LiveFrames.activeFrame" (fun () -> ThreadState.peekEvalStack ts)
        shouldFailWith "LiveFrames.activeFrame" (fun () -> ThreadState.popFromEvalStack ts)
        shouldFailWith "LiveFrames.activeFrame" (fun () -> ThreadState.pushToActiveEvalStack (int32 1) ts)

        shouldFailWith
            "LiveFrames.activeFrame"
            (fun () -> ThreadState.pushToActiveEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim 1)) ts)

        shouldFailWith "LiveFrames.activeFrame" (fun () -> ThreadState.advanceProgramCounter ts)
        shouldFailWith "LiveFrames.activeFrame" (fun () -> ThreadState.jumpProgramCounter 1 ts)
        shouldFailWith "LiveFrames.activeFrame" (fun () -> ThreadState.loadArgument 0 ts)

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
        (ThreadState.tryGetFrame id0 ts1 |> Option.map frameTag)
        |> shouldEqual (Some 10)

        (ThreadState.tryGetFrame id1 ts1 |> Option.map frameTag)
        |> shouldEqual (Some 20)

        (ThreadState.tryGetFrame missing ts1).IsNone |> shouldEqual true

        // Mutate args and locals on both active (id1) and inactive (id0) frames.
        let ts2 =
            ts1
            |> ThreadState.setArgument id1 0us (int32 200)
            |> ThreadState.setArgument id0 0us (int32 100)
            |> ThreadState.setLocalVariable id1 0us (int32 2000)
            |> ThreadState.setLocalVariable id0 0us (int32 1000)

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
                        LocalVariables = f.LocalVariables.SetItem (0, int32 301)
                    }
                )
            |> ThreadState.mapFrame
                id1
                (fun f ->
                    { f with
                        LocalVariables = f.LocalVariables.SetItem (0, int32 401)
                    }
                )

        localTag (ThreadState.getFrame id0 ts4) |> shouldEqual 301
        localTag ts4.MethodState |> shouldEqual 401

        let ts5 = ThreadState.setActiveFrameValue (makeFrame 50) ts4
        ts5.ActiveMethodState |> shouldEqual id1
        frameTag ts5.MethodState |> shouldEqual 50
        localTag (ThreadState.getFrame id0 ts5) |> shouldEqual 301

        // Operations on a frame that is not live fail, naming the frame.
        shouldFailWith "<frame #99> is not live in this thread" (fun () -> ThreadState.getFrame missing ts1)
        shouldFailWith "LiveFrames.update: <frame #99> is not live" (fun () -> ThreadState.setFrame missing f0 ts1)
        shouldFailWith "LiveFrames.update: <frame #99> is not live" (fun () -> ThreadState.mapFrame missing id ts1)

        shouldFailWith
            "LiveFrames.update: <frame #99> is not live"
            (fun () -> ThreadState.setLocalVariable missing 0us (int32 1) ts1)

        shouldFailWith
            "LiveFrames.update: <frame #99> is not live"
            (fun () -> ThreadState.setArgument missing 0us (int32 1) ts1)

    [<Test>]
    let ``pushActiveFrameWithCaller, popActiveFrameTo, setActiveFrame and removeFrame move the active frame``
        ()
        : unit
        =
        let f0 = makeFrame 1
        let f0Updated = makeFrame 11
        let f1 = makeFrame 2
        let ts0 = ThreadState.New f0
        let id0 = ts0.ActiveMethodState
        let missing = FrameId.FrameId 99

        let id1, ts1 = ThreadState.pushActiveFrameWithCaller f0Updated f1 ts0

        id1 |> shouldEqual (FrameId.FrameId 1)
        ts1.ActiveMethodState |> shouldEqual id1
        ts1.LiveFrameCount |> shouldEqual 2
        frameTag ts1.MethodState |> shouldEqual 2
        frameTag (ThreadState.getFrame id0 ts1) |> shouldEqual 11

        // Making the active frame active changes nothing.
        let tsSame = ThreadState.setActiveFrame id1 ts1
        tsSame.ActiveMethodState |> shouldEqual id1
        tsSame.LiveFrameCount |> shouldEqual 2

        shouldFailWith "LiveFrames.activate: <frame #99> is not live" (fun () -> ThreadState.setActiveFrame missing ts1)
        shouldFailWith "LiveFrames.remove: <frame #99> is not live" (fun () -> ThreadState.removeFrame missing ts1)

        shouldFailWith "LiveFrames.remove: <frame #1> is the active frame" (fun () -> ThreadState.removeFrame id1 ts1)

        let ts2 = ThreadState.popActiveFrameTo id0 ts1

        ts2.ActiveMethodState |> shouldEqual id0
        ts2.LiveFrameCount |> shouldEqual 1
        frameTag ts2.MethodState |> shouldEqual 11
        (ThreadState.tryGetFrame id1 ts2).IsNone |> shouldEqual true

        shouldFailWith
            "LiveFrames.popTo: <frame #0> is the active frame"
            (fun () -> ThreadState.popActiveFrameTo id0 ts2)

        shouldFailWith "LiveFrames.popTo: <frame #1> is not live" (fun () -> ThreadState.popActiveFrameTo id1 ts2)

        // The id of a frame that is gone is not given to the next one.
        let id2, _ = ThreadState.pushActiveFrame f1 ts2
        id2 |> shouldEqual (FrameId.FrameId 2)

    [<Test>]
    let ``active-frame eval stack and PC helpers update only the active frame`` () : unit =
        let f0 = makeFrame 10
        let f1 = makeFrame 20
        let ts0 = ThreadState.New f0
        let id0 = ts0.ActiveMethodState
        let _, ts1 = ThreadState.pushActiveFrame f1 ts0

        let ts2 =
            ts1
            |> ThreadState.pushToActiveEvalStack (int32 42)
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
        (ThreadState.tryGetFrame id1 tsAfterRemove).IsNone |> shouldEqual true

        ThreadState.liveFrames tsAfterRemove
        |> Array.map fst
        |> shouldEqual [| id0 ; id2 |]

        shouldFailWith
            "LiveFrames.remove: <frame #0> is the active frame"
            (fun () -> ThreadState.removeFrame id0 tsAfterRemove)

    [<Test>]
    let ``replaceFrames continues the frame ids, and a thread with no frames starts them again`` () : unit =
        let f0 = makeFrame 7
        let f1 = makeFrame 8
        let f2 = makeFrame 9
        let ts0 = FramelessThread.ofStatus ThreadStatus.Parked
        let ts1 = ThreadState.replaceFrames f0 ts0

        ts1.ActiveMethodState |> shouldEqual (FrameId.FrameId 0)
        ts1.TryActiveMethodState |> shouldEqual (Some (FrameId.FrameId 0))
        ts1.LiveFrameCount |> shouldEqual 1
        frameTag ts1.MethodState |> shouldEqual 7

        // Replacing the frames of a thread that has some discards them all, and the new frame
        // takes the next id.
        let _, tsWithTwo = ThreadState.pushActiveFrame f1 ts1
        let tsReplaced = ThreadState.replaceFrames f2 tsWithTwo

        tsReplaced.ActiveMethodState |> shouldEqual (FrameId.FrameId 2)
        tsReplaced.LiveFrameCount |> shouldEqual 1
        frameTag tsReplaced.MethodState |> shouldEqual 9

        (ThreadState.tryGetFrame (FrameId.FrameId 0) tsReplaced).IsNone
        |> shouldEqual true

        (ThreadState.tryGetFrame (FrameId.FrameId 1) tsReplaced).IsNone
        |> shouldEqual true

        let ts2 = withNoFrames tsReplaced

        ts2.TryActiveMethodState |> shouldEqual None
        ts2.LiveFrameCount |> shouldEqual 0
        (ThreadState.liveFrames ts2).Length |> shouldEqual 0

        (ThreadState.replaceFrames f0 ts2).ActiveMethodState
        |> shouldEqual (FrameId.FrameId 0)

    // ---- the specification, and the property holding `ThreadState` to it ----

    /// Which frame an operation names.
    type private Target =
        /// The live frame at this index among the live frames in order of id, wrapping round.
        | Live of int
        /// As `Live`, but among the live frames other than the active one.
        | Inactive of int
        /// The frame with this id, whether or not it is live.
        | Raw of int

    type private Op =
        | PushActive of int
        | PushWithCaller of int * int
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

    let private opName (op : Op) : string =
        match op with
        | PushActive _ -> "PushActive"
        | PushWithCaller _ -> "PushWithCaller"
        | PopTo _ -> "PopTo"
        | SetActive _ -> "SetActive"
        | Remove _ -> "Remove"
        | SetFrame _ -> "SetFrame"
        | MapFrame _ -> "MapFrame"
        | SetLocal _ -> "SetLocal"
        | SetArg _ -> "SetArg"
        | SetActiveValue _ -> "SetActiveValue"
        | Replace _ -> "Replace"
        | Clear -> "Clear"
        | PushEval _ -> "PushEval"
        | PopEval -> "PopEval"
        | AdvancePc -> "AdvancePc"

    /// Every operation but `Replace` and `Clear`, which nothing refuses.
    let private refusableOps : string list =
        [
            "PushActive"
            "PushWithCaller"
            "PopTo"
            "SetActive"
            "Remove"
            "SetFrame"
            "MapFrame"
            "SetLocal"
            "SetArg"
            "SetActiveValue"
            "PushEval"
            "PopEval"
            "AdvancePc"
        ]

    /// The specification: every live frame in one map by id, the id the next frame will take, and
    /// which live frame is active.
    type private Model =
        {
            Frames : Map<int, MethodState>
            Next : int
            Active : int option
        }

    let private baseFrame : Lazy<MethodState> = lazy (makeFrame 0)

    let private frame (tag : int) : MethodState =
        { baseFrame.Force () with
            Arguments = ImmutableArray.Create (int32 tag)
        }

    let private withLocal (v : int) (f : MethodState) : MethodState =
        { f with
            LocalVariables = f.LocalVariables.SetItem (0, int32 v)
        }

    let private withArg (v : int) (f : MethodState) : MethodState =
        { f with
            Arguments = f.Arguments.SetItem (0, int32 v)
        }

    let private resolve (m : Model) (t : Target) : int =
        let pick (ids : int array) (k : int) : int =
            if ids.Length = 0 then k else ids.[k % ids.Length]

        match t with
        | Raw r -> r
        | Live k -> pick (m.Frames |> Map.toArray |> Array.map fst) k
        | Inactive k ->
            pick
                (m.Frames
                 |> Map.toArray
                 |> Array.map fst
                 |> Array.filter (fun id -> Some id <> m.Active))
                k

    /// What the specification makes of `op`, or `None` if it refuses it.
    let private stepModel (op : Op) (m : Model) : Model option =
        let update (r : int) (f : MethodState -> MethodState) : Model option =
            Map.tryFind r m.Frames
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
        | PopTo t ->
            let r = resolve m t

            match m.Active with
            | None -> None
            | Some a when a = r -> None
            | Some a ->
                Map.tryFind r m.Frames
                |> Option.map (fun _ ->
                    { m with
                        Frames = Map.remove a m.Frames
                        Active = Some r
                    }
                )
        | SetActive t ->
            let r = resolve m t

            Map.tryFind r m.Frames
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
                Map.tryFind r m.Frames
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
            |> Option.bind (fun a ->
                update a (MethodState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim v)))
            )
        | PopEval ->
            m.Active
            |> Option.bind (fun a ->
                match m.Frames.[a].EvaluationStack.Values with
                | [] -> None
                | _ -> update a (fun f -> MethodState.popFromStack f |> snd)
            )
        | AdvancePc ->
            m.Active
            |> Option.bind (fun a ->
                // The frames' method is three one-byte instructions, and there is nothing to
                // advance over once the program counter has passed the last.
                if m.Frames.[a].IlOpIndex > 2 then
                    None
                else
                    update a MethodState.advanceProgramCounter
            )

    /// What `ThreadState` makes of `op`, or `None` if it refuses it. `m` is the specification's
    /// state before `op`, which says which frame a `Target` names and which id a new frame is due.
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
            | PopTo t -> ThreadState.popActiveFrameTo (fid t) ts
            | SetActive t -> ThreadState.setActiveFrame (fid t) ts
            | Remove t -> ThreadState.removeFrame (fid t) ts
            | SetFrame (t, tag) -> ThreadState.setFrame (fid t) (frame tag) ts
            | MapFrame (t, v) -> ThreadState.mapFrame (fid t) (withLocal v) ts
            | SetLocal (t, v) -> ThreadState.setLocalVariable (fid t) 0us (int32 v) ts
            | SetArg (t, v) -> ThreadState.setArgument (fid t) 0us (int32 v) ts
            | SetActiveValue tag -> ThreadState.setActiveFrameValue (frame tag) ts
            | Replace tag -> ThreadState.replaceFrames (frame tag) ts
            | Clear -> withNoFrames ts
            | PushEval v -> ThreadState.pushToActiveEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim v)) ts
            | PopEval -> ThreadState.popFromEvalStack ts |> snd
            | AdvancePc -> ThreadState.advanceProgramCounter ts
            |> Some
        with
        | :? AssertionException -> reraise ()
        | _ -> None

    let private observe (f : MethodState) : int * int * int * EvalStackValue list =
        frameTag f, localTag f, f.IlOpIndex, f.EvaluationStack.Values

    /// Fails unless everything `ThreadState` will say about its frames is what the specification
    /// says.
    let private agree (m : Model) (ts : ThreadState) : unit =
        ThreadState.liveFrames ts
        |> Array.map (fun (FrameId.FrameId raw, f) -> raw, observe f)
        |> shouldEqual (m.Frames |> Map.toArray |> Array.map (fun (raw, f) -> raw, observe f))

        ts.TryActiveMethodState |> shouldEqual (m.Active |> Option.map FrameId.FrameId)
        ts.LiveFrameCount |> shouldEqual m.Frames.Count

        for raw in -1 .. m.Next + 1 do
            ThreadState.tryGetFrame (FrameId.FrameId raw) ts
            |> Option.map observe
            |> shouldEqual (Map.tryFind raw m.Frames |> Option.map observe)

        match m.Active with
        | Some a ->
            ts.ActiveMethodState |> shouldEqual (FrameId.FrameId a)
            observe ts.MethodState |> shouldEqual (observe m.Frames.[a])

            observe (ThreadState.getFrame (FrameId.FrameId a) ts)
            |> shouldEqual (observe m.Frames.[a])
        | None -> ()

    /// One step of a sequence: an operation, and perhaps a frame to restart with instead if the
    /// thread has no frames when the step is reached. With no frames nothing but `Replace` is
    /// accepted, so without the restart a sequence would spend the steps after each `Clear` being
    /// refused; with one every time, no operation would be tried on a thread with no frames.
    let private genStep (pushWeight : int) : Gen<Op * int option> =
        let target : Gen<Target> =
            Gen.frequency
                [
                    5, Gen.choose (0, 20) |> Gen.map Inactive
                    3, Gen.choose (0, 20) |> Gen.map Live
                    1, Gen.choose (-2, 30) |> Gen.map Raw
                ]

        let tag : Gen<int> = Gen.choose (1, 1000)

        let op : Gen<Op> =
            Gen.frequency
                [
                    pushWeight, tag |> Gen.map PushActive
                    pushWeight, Gen.zip tag tag |> Gen.map PushWithCaller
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

        let restart : Gen<int option> =
            Gen.frequency [ 1, tag |> Gen.map Some ; 1, Gen.constant None ]

        Gen.zip op restart

    [<Test>]
    let ``ThreadState's frames agree with a one-map specification after every sequence of operations`` () : unit =
        let accepted = System.Collections.Generic.Dictionary<string, int> ()
        let refused = System.Collections.Generic.Dictionary<string, int> ()
        let mutable maxDepth = 0
        let mutable activeNotNewest = 0

        let count (counts : System.Collections.Generic.Dictionary<string, int>) (op : Op) : unit =
            let name = opName op

            counts.[name] <-
                match counts.TryGetValue name with
                | true, n -> n + 1
                | false, _ -> 1

        let property (startWithNoFrames : bool, steps : (Op * int option) list) : unit =
            let mutable model, real =
                if startWithNoFrames then
                    {
                        Frames = Map.empty
                        Next = 0
                        Active = None
                    },
                    FramelessThread.ofStatus ThreadStatus.Parked
                else
                    {
                        Frames = Map.empty |> Map.add 0 (frame 0)
                        Next = 1
                        Active = Some 0
                    },
                    ThreadState.New (frame 0)

            agree model real

            for op, restart in steps do
                let op =
                    match model.Active, restart with
                    | None, Some tag -> Replace tag
                    | _, _ -> op

                match stepModel op model, stepReal model op real with
                | Some m, Some r ->
                    count accepted op
                    model <- m
                    real <- r
                | None, None -> count refused op
                | Some _, None -> failwith $"the specification accepts %A{op} but ThreadState refuses it"
                | None, Some _ -> failwith $"the specification refuses %A{op} but ThreadState accepts it"

                maxDepth <- max maxDepth model.Frames.Count

                match model.Active with
                | Some a when a <> (model.Frames |> Map.toSeq |> Seq.map fst |> Seq.max) ->
                    activeNotNewest <- activeNotNewest + 1
                | _ -> ()

                agree model real

        // Sequences that mostly pop keep the thread near one frame, and sequences that mostly push
        // build deep stacks, so the weight given to pushing is itself drawn per sequence.
        let gen : Gen<bool * (Op * int option) list> =
            Gen.elements [ 2 ; 6 ; 20 ]
            |> Gen.bind (fun pushWeight ->
                Gen.zip (Gen.elements [ true ; false ]) (Gen.listOfLength 60 (genStep pushWeight))
            )

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 1000, Prop.forAll (Arb.fromGen gen) property)

        let total (counts : System.Collections.Generic.Dictionary<string, int>) : int = counts.Values |> Seq.sum

        let report (counts : System.Collections.Generic.Dictionary<string, int>) : string =
            counts
            |> Seq.sortBy (fun kv -> kv.Key)
            |> Seq.map (fun kv -> $"%s{kv.Key}=%d{kv.Value}")
            |> String.concat " "

        printfn $"accepted: %s{report accepted}"
        printfn $"refused: %s{report refused}"
        printfn $"maxDepth=%d{maxDepth} activeNotNewest=%d{activeNotNewest}"

        // The property says nothing unless the sequences reach every operation, both taking
        // effect and being refused, on deep stacks and with an older frame active. Each bound is
        // a small fraction of what a run produces; the least of them, the refusals of an
        // operation that only a thread with no frames refuses, came to about eighty.
        for name in refusableOps @ [ "Replace" ; "Clear" ] do
            match accepted.TryGetValue name with
            | true, n -> n |> shouldBeGreaterThan 100
            | false, _ -> failwith $"no %s{name} was ever accepted"

        for name in refusableOps do
            match refused.TryGetValue name with
            | true, n -> n |> shouldBeGreaterThan 0
            | false, _ -> failwith $"no %s{name} was ever refused"

        total accepted |> shouldBeGreaterThan (2 * total refused)
        maxDepth |> shouldBeGreaterThan 15
        activeNotNewest |> shouldBeGreaterThan 1000
