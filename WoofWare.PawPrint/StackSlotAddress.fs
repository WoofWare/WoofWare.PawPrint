namespace WoofWare.PawPrint

open System.Collections.Immutable

/// Where PawPrint makes up that a thread's stack slots are, so that a guest can hash the address of one,
/// or compare how far apart two are.
///
/// They are places on one possible stack, holding the arguments and local variables of the thread's
/// frames and nothing else. So a slot does not move while the thread has its frame, and the slots of a
/// thread do not overlap. `docs/developer/pointers-and-byte-representations.md` ("Narrowing A Byref")
/// says why nothing else is answered from them.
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

    /// How many bytes below the top of its thread's stack `slot` starts, if it is a local variable or
    /// argument of a frame which its thread still has; otherwise `ValueNone`.
    let private tryBelowTop (threads : Map<ThreadId, ThreadState>) (slot : ByteStorageIdentity) : uint64 voption =
        /// `upTo` gives the frame's slots, from its first argument up to and including the slot, or
        /// `None` if the frame has no such slot.
        let below (thread : ThreadId) (frame : FrameId) (upTo : MethodState -> CliType seq option) : uint64 voption =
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
                ThreadState.liveFrames threadState
                |> Seq.takeWhile (fun (id, _) -> id <> frame)
                |> Seq.collect (fun (_, outer) -> Seq.append outer.Arguments outer.LocalVariables)
                |> Seq.append slots
                |> Seq.sumBy stackBytes
                |> ValueSome

        match slot with
        | ByteStorageIdentity.StackArgument (thread, frame, index) ->
            below thread frame (fun live -> tryUpTo (int<uint16> index) live.Arguments)
        | ByteStorageIdentity.StackLocal (thread, frame, index) ->
            below
                thread
                frame
                (fun live ->
                    tryUpTo (int<uint16> index) live.LocalVariables
                    |> Option.map (Seq.append live.Arguments)
                )
        | ByteStorageIdentity.Array _
        | ByteStorageIdentity.String _
        | ByteStorageIdentity.PeByteRange _
        | ByteStorageIdentity.StaticField _
        | ByteStorageIdentity.StackMemory _
        | ByteStorageIdentity.NativeMemory _
        | ByteStorageIdentity.HeapObject _ -> ValueNone

    /// The low 32 bits of the address `ptr` holds, if it is that of a whole local variable or argument
    /// of a frame which its thread still has; otherwise `ValueNone`. A thread that finishes keeps its
    /// first frame, so the slots of that frame keep their addresses.
    ///
    /// The bits are a multiple of 8. Slots of different threads may have the same ones, and so may two
    /// slots of one thread that are 4 GiB or more apart, as they may on a real machine, whose addresses
    /// are wider.
    ///
    /// Only for an address already truncated to 32 bits, which can never be made a pointer again.
    let tryLow32 (threads : Map<ThreadId, ThreadState>) (ptr : ManagedPointerSource) : int32 voption =
        let address (thread : ThreadId) (slot : ByteStorageIdentity) : int32 voption =
            // Scattered by the thread's number, so that threads in the same method at the same depth
            // get different bits.
            let top =
                let (ThreadId.ThreadId thread) = thread
                let scattered, _ = NonCryptoRandom.step (uint64<int> thread)
                uint32<uint64> scattered &&& ~~~15u

            tryBelowTop threads slot
            |> ValueOption.map (fun belowTop -> int32<uint32> (top - uint32<uint64> belowTop))

        match ptr with
        | ManagedPointerSource.Null
        | ManagedPointerSource.NativeIntPlaceholder _ -> ValueNone
        | ManagedPointerSource.Byref ptr when not ptr.Projections.IsEmpty -> ValueNone
        | ManagedPointerSource.Byref ptr ->
            match ptr.Root with
            | ByrefRoot.Argument (thread, frame, index) ->
                address thread (ByteStorageIdentity.StackArgument (thread, frame, index))
            | ByrefRoot.LocalVariable (thread, frame, index) ->
                address thread (ByteStorageIdentity.StackLocal (thread, frame, index))
            | ByrefRoot.StackMemoryByte _
            | ByrefRoot.NativeMemoryByte _
            | ByrefRoot.HeapValue _
            | ByrefRoot.HeapObjectField _
            | ByrefRoot.ArrayElement _
            | ByrefRoot.PeByteRange _
            | ByrefRoot.StaticField _
            | ByrefRoot.StringCharAt _
            | ByrefRoot.ExposedClassObject _ -> ValueNone

    /// How many bytes above the start of `source` the start of `target` is (so negative if it is below),
    /// if they are local variables or arguments of frames which one thread still has; otherwise
    /// `ValueNone`. `tryLow32` gives the two addresses that are as far apart as this, modulo 2^32.
    ///
    /// Not to be given to a guest as a plain number, by which it could move a pointer: see
    /// `SyntheticCrossArrayOffset`.
    let tryDistance
        (threads : Map<ThreadId, ThreadState>)
        (source : ByteStorageIdentity)
        (target : ByteStorageIdentity)
        : int64 voption
        =
        if not (ByteStorageIdentity.areSlotsOfOneThread source target) then
            ValueNone
        else

        match tryBelowTop threads source, tryBelowTop threads target with
        | ValueSome sourceBelowTop, ValueSome targetBelowTop ->
            ValueSome (int64<uint64> (sourceBelowTop - targetBelowTop))
        | ValueNone, _
        | _, ValueNone -> ValueNone
