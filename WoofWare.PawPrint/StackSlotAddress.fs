namespace WoofWare.PawPrint

open System.Collections.Immutable

/// The low 32 bits PawPrint makes up for the address of a stack slot, so that a guest can hash them.
/// `docs/developer/pointers-and-byte-representations.md` ("Narrowing A Byref") says why nothing else
/// is answered from them.
[<RequireQualifiedAccess>]
module internal StackSlotAddress =

    /// The bytes a slot takes up on the stack, which leave the next one aligned to 8.
    let private stackBytes (slot : CliType) : uint64 =
        (uint64<int> (CliType.sizeOf slot) + 7UL) &&& ~~~7UL

    /// The slots up to and including `index`, if there is one there.
    let private tryUpTo (index : int) (slots : CliType ImmutableArray) : CliType seq option =
        if index < slots.Length then
            Some (Seq.take (index + 1) slots)
        else
            None

    /// The low 32 bits of the address `ptr` holds, if it is that of a whole local variable or argument
    /// of a frame which its thread still has; otherwise `ValueNone`. A thread that finishes keeps its
    /// first frame, so the slots of that frame keep their addresses.
    ///
    /// They are the bits of one possible stack, holding the arguments and local variables of the
    /// thread's frames and nothing else. So a slot's bits do not change while the thread has its frame,
    /// they are a multiple of 8, and the slots of a thread do not overlap. Slots of different threads
    /// may have the same bits, and so may two slots of one thread that are 4 GiB or more apart, as they
    /// may on a real machine, whose addresses are wider.
    ///
    /// Only for an address already truncated to 32 bits, which can never be made a pointer again.
    let tryLow32 (threads : Map<ThreadId, ThreadState>) (ptr : ManagedPointerSource) : int32 voption =
        /// `upTo` gives the frame's slots, from its first argument up to and including the slot, or
        /// `None` if the frame has no such slot.
        let address (thread : ThreadId) (frame : FrameId) (upTo : MethodState -> CliType seq option) : int32 voption =
            match
                Map.tryFind thread threads
                |> Option.bind (fun threadState ->
                    ThreadState.tryGetFrame frame threadState
                    |> Option.bind upTo
                    |> Option.map (fun slots -> threadState, slots)
                )
            with
            | None -> ValueNone
            | Some (threadState, slots) ->

            // The stack grows down from its top, outermost frame first, so a slot starts as far below
            // the top as the slots up to and including it take up. That can be more than 4 GiB, and
            // `Seq.sumBy` throws if a sum overflows.
            let belowTop : uint64 =
                ThreadState.liveFrames threadState
                |> Seq.takeWhile (fun (id, _) -> id <> frame)
                |> Seq.collect (fun (_, outer) -> Seq.append outer.Arguments outer.LocalVariables)
                |> Seq.append slots
                |> Seq.sumBy stackBytes

            // Scattered by the thread's number, so that threads in the same method at the same depth
            // get different bits.
            let top =
                let (ThreadId.ThreadId thread) = thread
                let scattered, _ = NonCryptoRandom.step (uint64<int> thread)
                uint32<uint64> scattered &&& ~~~15u

            ValueSome (int32<uint32> (top - uint32<uint64> belowTop))

        match ptr with
        | ManagedPointerSource.Null
        | ManagedPointerSource.NativeIntPlaceholder _ -> ValueNone
        | ManagedPointerSource.Byref ptr when not ptr.Projections.IsEmpty -> ValueNone
        | ManagedPointerSource.Byref ptr ->
            match ptr.Root with
            | ByrefRoot.Argument (thread, frame, index) ->
                address thread frame (fun live -> tryUpTo (int<uint16> index) live.Arguments)
            | ByrefRoot.LocalVariable (thread, frame, index) ->
                address
                    thread
                    frame
                    (fun live ->
                        tryUpTo (int<uint16> index) live.LocalVariables
                        |> Option.map (Seq.append live.Arguments)
                    )
            | ByrefRoot.StackMemoryByte _
            | ByrefRoot.NativeMemoryByte _
            | ByrefRoot.HeapValue _
            | ByrefRoot.HeapObjectField _
            | ByrefRoot.ArrayElement _
            | ByrefRoot.PeByteRange _
            | ByrefRoot.StaticField _
            | ByrefRoot.StringCharAt _
            | ByrefRoot.ExposedClassObject _ -> ValueNone
