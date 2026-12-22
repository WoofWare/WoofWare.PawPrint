namespace WoofWare.PawPrint

/// The low 32 bits PawPrint makes up for the address of a stack slot, so that a guest can hash them.
/// `docs/developer/pointers-and-byte-representations.md` ("Narrowing A Byref") says why nothing else
/// is answered from them.
[<RequireQualifiedAccess>]
module internal StackSlotAddress =

    /// The bytes a slot takes up on the stack, which leave the next one aligned to 8.
    let private stackBytes (slot : CliType) : uint32 =
        (uint32<int> (CliType.sizeOf slot) + 7u) &&& ~~~7u

    /// The low 32 bits of the address `ptr` holds, if it is that of a whole local variable or argument
    /// of a live frame; otherwise `ValueNone`.
    ///
    /// They are the bits of one possible stack, holding the arguments and local variables of the
    /// thread's live frames and nothing else. So a slot's bits do not change while its frame is live,
    /// they are a multiple of 8, and the slots of a thread do not overlap. Slots of different threads
    /// may have the same bits, as they may on a real machine, whose addresses are wider.
    ///
    /// Only for an address already truncated to 32 bits, which can never be made a pointer again.
    let tryLow32 (threads : Map<ThreadId, ThreadState>) (ptr : ManagedPointerSource) : int32 voption =
        /// `position` counts through the frame's arguments and then its local variables.
        let address (thread : ThreadId) (frame : FrameId) (position : MethodState -> int) : int32 voption =
            match
                Map.tryFind thread threads
                |> Option.bind (fun threadState ->
                    ThreadState.tryGetFrame frame threadState
                    |> Option.map (fun target -> threadState, target)
                )
            with
            | None -> ValueNone
            | Some (threadState, target) ->

            let slots (live : MethodState) : CliType seq =
                Seq.append live.Arguments live.LocalVariables

            // The stack grows down from its top, outermost frame first, so a slot starts as far below
            // the top as the slots up to and including it take up.
            let belowTop =
                Seq.append
                    (ThreadState.liveFrames threadState
                     |> Seq.takeWhile (fun (id, _) -> id <> frame)
                     |> Seq.collect (snd >> slots))
                    (slots target |> Seq.take (position target + 1))
                |> Seq.sumBy stackBytes

            // Scattered by the thread's number, so that threads in the same method at the same depth
            // get different bits.
            let top =
                let (ThreadId.ThreadId thread) = thread
                let scattered, _ = NonCryptoRandom.step (uint64<int> thread)
                uint32<uint64> scattered &&& ~~~15u

            ValueSome (int32<uint32> (top - belowTop))

        match ptr with
        | ManagedPointerSource.Null
        | ManagedPointerSource.NativeIntPlaceholder _ -> ValueNone
        | ManagedPointerSource.Byref ptr when not ptr.Projections.IsEmpty -> ValueNone
        | ManagedPointerSource.Byref ptr ->
            match ptr.Root with
            | ByrefRoot.Argument (thread, frame, index) -> address thread frame (fun _ -> int<uint16> index)
            | ByrefRoot.LocalVariable (thread, frame, index) ->
                address thread frame (fun target -> target.Arguments.Length + int<uint16> index)
            | ByrefRoot.StackMemoryByte _
            | ByrefRoot.NativeMemoryByte _
            | ByrefRoot.HeapValue _
            | ByrefRoot.HeapObjectField _
            | ByrefRoot.ArrayElement _
            | ByrefRoot.PeByteRange _
            | ByrefRoot.StaticField _
            | ByrefRoot.StringCharAt _
            | ByrefRoot.ExposedClassObject _ -> ValueNone
