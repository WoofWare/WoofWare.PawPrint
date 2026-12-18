namespace WoofWare.PawPrint

/// The live method frames of one thread, each under the `FrameId` it was given when it was
/// created, with one of them the *active* frame: the one the thread is executing.
///
/// Either there are no frames, or exactly one live frame is active. Ids are given out in
/// increasing order, so no two frames of one `LiveFrames` ever share one, even when the earlier
/// frame is no longer live; `empty` is the only way to start the sequence again.
///
/// Reading or replacing the active frame costs the same whatever the number of live frames.
[<Struct ; NoEquality ; NoComparison>]
type LiveFrames = struct end

[<RequireQualifiedAccess>]
module LiveFrames =
    /// No frames. The first frame added to it is given `FrameId 0`.
    val empty : LiveFrames

    /// Whether there are no frames, and so no active frame.
    val isEmpty : frames : LiveFrames -> bool

    /// The number of live frames, the active one included.
    val count : frames : LiveFrames -> int

    /// The active frame's id. Fails if there are no frames.
    val activeId : frames : LiveFrames -> FrameId

    /// The active frame. Fails if there are no frames.
    val activeFrame : frames : LiveFrames -> MethodState

    /// The frame with this id, if it is live.
    val tryFind : frameId : FrameId -> frames : LiveFrames -> MethodState option

    /// Every live frame, the active one included, in increasing order of id.
    val toArray : frames : LiveFrames -> (FrameId * MethodState) array

    /// Replace the active frame, leaving it active under the same id. Fails if there are no
    /// frames.
    val withActiveFrame : frame : MethodState -> frames : LiveFrames -> LiveFrames

    /// Replace the frame with this id by `f` of it. Fails if it is not live.
    val update : frameId : FrameId -> f : (MethodState -> MethodState) -> frames : LiveFrames -> LiveFrames

    /// Add `frame` under the next id, which is returned, and make it the active frame; the frame
    /// that was active stays live. Fails if there are no frames: `replaceAll` adds the first.
    val push : frame : MethodState -> frames : LiveFrames -> struct (FrameId * LiveFrames)

    /// Discard every live frame and make `frame`, under the next id, the only one.
    val replaceAll : frame : MethodState -> frames : LiveFrames -> LiveFrames

    /// Make the frame with this id the active one; the frame that was active stays live. Fails
    /// if it is not live.
    val activate : frameId : FrameId -> frames : LiveFrames -> LiveFrames

    /// Discard the frame with this id. Fails if it is the active frame, or is not live.
    val remove : frameId : FrameId -> frames : LiveFrames -> LiveFrames

    /// Discard the active frame and make the frame with this id the active one: `activate`, then
    /// `remove` of the frame that was active. Fails if it is the active frame, or is not live.
    val popTo : frameId : FrameId -> frames : LiveFrames -> LiveFrames
