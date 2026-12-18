namespace WoofWare.PawPrint

// The interpreter reads or replaces the active frame several times per instruction, and looks at
// any other frame far less often, so the active frame is held outside the map of the others.
//
// What every function below maintains:
// * the active frame's id is not a key of `inactive`;
// * `next` is greater than the active frame's id and than every key of `inactive`.
//
// `inactive` is keyed by the integer inside each `FrameId`, which `Map` compares as a primitive;
// it compares a `FrameId` key through F#'s generic structural comparison.
[<Struct ; RequireQualifiedAccess ; NoEquality ; NoComparison>]
type LiveFramesRep =
    | Empty
    | Active of next : int * activeId : FrameId * activeFrame : MethodState * inactive : Map<int, MethodState>

// The signature file gives `LiveFrames` no members and does not mention `LiveFramesRep`, so no
// other file can read a `LiveFrames`'s representation or build one from a representation, and
// only the functions below can break what they maintain. Marking a union's cases `private` does
// not do that: on a type declared in a namespace, it leaves them visible to the whole namespace.
// A struct's default value, which nothing can hide, is `LiveFramesRep.Empty` here: `empty`.
[<Struct ; NoEquality ; NoComparison>]
type LiveFrames (rep : LiveFramesRep) =
    member _.Rep : LiveFramesRep = rep

[<RequireQualifiedAccess>]
module LiveFrames =
    let empty : LiveFrames = LiveFrames LiveFramesRep.Empty

    let isEmpty (frames : LiveFrames) : bool =
        match frames.Rep with
        | LiveFramesRep.Empty -> true
        | LiveFramesRep.Active _ -> false

    let count (frames : LiveFrames) : int =
        match frames.Rep with
        | LiveFramesRep.Empty -> 0
        | LiveFramesRep.Active (_, _, _, inactive) -> 1 + inactive.Count

    let activeId (frames : LiveFrames) : FrameId =
        match frames.Rep with
        | LiveFramesRep.Empty ->
            failwith "LiveFrames.activeId: there is no active frame, because there are no live frames"
        | LiveFramesRep.Active (_, activeId, _, _) -> activeId

    let activeFrame (frames : LiveFrames) : MethodState =
        match frames.Rep with
        | LiveFramesRep.Empty ->
            failwith "LiveFrames.activeFrame: there is no active frame, because there are no live frames"
        | LiveFramesRep.Active (_, _, activeFrame, _) -> activeFrame

    let tryFind (frameId : FrameId) (frames : LiveFrames) : MethodState option =
        match frames.Rep with
        | LiveFramesRep.Empty -> None
        | LiveFramesRep.Active (_, FrameId.FrameId activeRaw, activeFrame, inactive) ->
            let (FrameId.FrameId targetRaw) = frameId

            if targetRaw = activeRaw then
                Some activeFrame
            else
                Map.tryFind targetRaw inactive

    let toArray (frames : LiveFrames) : (FrameId * MethodState) array =
        match frames.Rep with
        | LiveFramesRep.Empty -> Array.empty
        | LiveFramesRep.Active (_, activeId, activeFrame, inactive) ->
            let (FrameId.FrameId activeRaw) = activeId
            let result = Array.zeroCreate (1 + inactive.Count)
            let mutable i = 0
            let mutable activeInserted = false

            // `inactive` enumerates in increasing order of key, so the active frame goes in just
            // before the first key greater than its own.
            for KeyValue (rawId, frame) in inactive do
                if not activeInserted && activeRaw < rawId then
                    result.[i] <- activeId, activeFrame
                    i <- i + 1
                    activeInserted <- true

                result.[i] <- FrameId.FrameId rawId, frame
                i <- i + 1

            if not activeInserted then
                result.[i] <- activeId, activeFrame

            result

    let withActiveFrame (frame : MethodState) (frames : LiveFrames) : LiveFrames =
        match frames.Rep with
        | LiveFramesRep.Empty ->
            failwith "LiveFrames.withActiveFrame: there is no active frame to replace, because there are no live frames"
        | LiveFramesRep.Active (next, activeId, _, inactive) ->
            LiveFrames (LiveFramesRep.Active (next, activeId, frame, inactive))

    let update (frameId : FrameId) (f : MethodState -> MethodState) (frames : LiveFrames) : LiveFrames =
        match frames.Rep with
        | LiveFramesRep.Empty ->
            failwith $"LiveFrames.update: %O{frameId} is not live, because there are no live frames"
        | LiveFramesRep.Active (next, activeId, activeFrame, inactive) ->
            let (FrameId.FrameId activeRaw) = activeId
            let (FrameId.FrameId targetRaw) = frameId

            if targetRaw = activeRaw then
                LiveFrames (LiveFramesRep.Active (next, activeId, f activeFrame, inactive))
            else
                let inactive =
                    inactive
                    |> Map.change
                        targetRaw
                        (fun existing ->
                            match existing with
                            | None -> failwith $"LiveFrames.update: %O{frameId} is not live"
                            | Some frame -> Some (f frame)
                        )

                LiveFrames (LiveFramesRep.Active (next, activeId, activeFrame, inactive))

    let push (frame : MethodState) (frames : LiveFrames) : struct (FrameId * LiveFrames) =
        match frames.Rep with
        | LiveFramesRep.Empty ->
            failwith
                "LiveFrames.push: there is no active frame to push onto, because there are no live frames; replaceAll adds the first frame"
        | LiveFramesRep.Active (next, FrameId.FrameId activeRaw, activeFrame, inactive) ->
            let newId = FrameId.FrameId next

            struct (newId,
                    LiveFrames (
                        LiveFramesRep.Active (next + 1, newId, frame, inactive |> Map.add activeRaw activeFrame)
                    ))

    let replaceAll (frame : MethodState) (frames : LiveFrames) : LiveFrames =
        let next =
            match frames.Rep with
            | LiveFramesRep.Empty -> 0
            | LiveFramesRep.Active (next, _, _, _) -> next

        LiveFrames (LiveFramesRep.Active (next + 1, FrameId.FrameId next, frame, Map.empty))

    let activate (frameId : FrameId) (frames : LiveFrames) : LiveFrames =
        match frames.Rep with
        | LiveFramesRep.Empty ->
            failwith $"LiveFrames.activate: %O{frameId} is not live, because there are no live frames"
        | LiveFramesRep.Active (next, FrameId.FrameId activeRaw, activeFrame, inactive) ->
            let (FrameId.FrameId targetRaw) = frameId

            if targetRaw = activeRaw then
                frames
            else
                match Map.tryFind targetRaw inactive with
                | None -> failwith $"LiveFrames.activate: %O{frameId} is not live"
                | Some targetFrame ->
                    let inactive = inactive |> Map.remove targetRaw |> Map.add activeRaw activeFrame
                    LiveFrames (LiveFramesRep.Active (next, frameId, targetFrame, inactive))

    let remove (frameId : FrameId) (frames : LiveFrames) : LiveFrames =
        match frames.Rep with
        | LiveFramesRep.Empty ->
            failwith $"LiveFrames.remove: %O{frameId} is not live, because there are no live frames"
        | LiveFramesRep.Active (next, activeId, activeFrame, inactive) ->
            let (FrameId.FrameId activeRaw) = activeId
            let (FrameId.FrameId targetRaw) = frameId

            if targetRaw = activeRaw then
                failwith $"LiveFrames.remove: %O{frameId} is the active frame; activate another frame first"

            let inactive =
                inactive
                |> Map.change
                    targetRaw
                    (fun existing ->
                        match existing with
                        | None -> failwith $"LiveFrames.remove: %O{frameId} is not live"
                        | Some _ -> None
                    )

            LiveFrames (LiveFramesRep.Active (next, activeId, activeFrame, inactive))

    let popTo (frameId : FrameId) (frames : LiveFrames) : LiveFrames =
        match frames.Rep with
        | LiveFramesRep.Empty -> failwith $"LiveFrames.popTo: %O{frameId} is not live, because there are no live frames"
        | LiveFramesRep.Active (next, FrameId.FrameId activeRaw, _, inactive) ->
            let (FrameId.FrameId targetRaw) = frameId

            if targetRaw = activeRaw then
                failwith $"LiveFrames.popTo: %O{frameId} is the active frame, which is the one being discarded"

            match Map.tryFind targetRaw inactive with
            | None -> failwith $"LiveFrames.popTo: %O{frameId} is not live"
            | Some targetFrame ->
                LiveFrames (LiveFramesRep.Active (next, frameId, targetFrame, Map.remove targetRaw inactive))
