namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `StackSlotAddress` makes up the low 32 bits of a stack slot's address, and how far apart two slots
/// are. They have to be what some real stack could have, so that nothing a guest works out from them is
/// false on real .NET.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestStackSlotAddress =

    let private baseClassTypes : BaseClassTypes<DumpedAssembly> =
        BaseClassTypes.ofCorelib ThreadFixtures.corelib

    let private concreteTypes : AllConcreteTypes =
        let loaded =
            LoadedAssemblies.ofAssemblies
                (NativeRuntimeMachine.ofCoreLib ThreadFixtures.corelib)
                [ ThreadFixtures.corelib ]

        Corelib.concretizeAll loaded baseClassTypes AllConcreteTypes.Empty

    let private int32Handle : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle concreteTypes baseClassTypes.Int32

    /// What a slot holds. Some of these are not a multiple of 8 bytes long.
    [<RequireQualifiedAccess>]
    type private Slot =
        | Bool
        | Char
        | Int32
        | Int64
        | Object
        /// A struct of this many `int` fields.
        | Ints of count : int

    /// A struct of `count` `int` fields.
    let private structOfInts (layout : Layout) (count : int) : CliType =
        List.init
            count
            (fun i ->
                {
                    Id = FieldId.named $"F%d{i}"
                    Name = $"F%d{i}"
                    Contents = CliType.Numeric (CliNumericType.Int32 0)
                    Offset = None
                    Type = int32Handle
                    MarshallingDescriptor = None
                }
            )
        |> SynthesisedLayoutKind.ofFields
            baseClassTypes
            concreteTypes
            int32Handle
            layout
            System.Runtime.InteropServices.CharSet.Ansi
        |> CliType.ValueType

    let private valueOf (slot : Slot) : CliType =
        match slot with
        | Slot.Bool -> CliType.Bool 0uy
        | Slot.Char -> CliType.Char (0uy, 0uy)
        | Slot.Int32 -> CliType.Numeric (CliNumericType.Int32 0)
        | Slot.Int64 -> CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim 0L))
        | Slot.Object -> CliType.ObjectRef None
        | Slot.Ints count -> structOfInts Layout.Default count

    /// How many bytes a slot holds.
    let private bytesOf (slot : Slot) : int64 =
        match slot with
        | Slot.Bool -> 1L
        | Slot.Char -> 2L
        | Slot.Int32 -> 4L
        | Slot.Int64
        | Slot.Object -> 8L
        | Slot.Ints count -> 4L * int64<int> count

    type private Frame =
        {
            Arguments : Slot list
            Locals : Slot list
        }

    let private aFrame : MethodState =
        ThreadFixtures.bare () |> ThreadFixtures.aFrame |> snd

    let private methodState (frame : Frame) : MethodState =
        { aFrame with
            Arguments = frame.Arguments |> List.map valueOf |> ImmutableArray.CreateRange
            LocalVariables = frame.Locals |> List.map valueOf |> ImmutableArray.CreateRange
        }

    let private call (thread : ThreadState) (frame : Frame) : ThreadState =
        ThreadState.pushActiveFrame (methodState frame) thread |> snd

    /// A thread whose first method has the frame `entry`, and which has called into `calls` in turn.
    let private threadIn (entry : Frame) (calls : Frame list) : ThreadState =
        List.fold call (ThreadState.New (methodState entry)) calls

    let private low32 (thread : ThreadId) (state : ThreadState) (slot : ByrefRoot) : uint32 =
        let ptr =
            ManagedPointerSource.Byref
                {
                    Root = slot
                    Projections = []
                }

        match StackSlotAddress.tryLow32 (Map.ofList [ thread, state ]) ptr with
        | ValueSome bits -> uint32<int32> bits
        | ValueNone -> failwith $"%O{slot} has no address"

    /// The slots of one live frame, each with its address and its size.
    let private slotsOf (thread : ThreadId) (state : ThreadState) (frame : FrameId) : (uint32 * uint32) list =
        let live = ThreadState.getFrame frame state

        let addressed (root : uint16 -> ByrefRoot) (values : CliType ImmutableArray) : (uint32 * uint32) list =
            values
            |> Seq.mapi (fun i value -> low32 thread state (root (uint16 i)), uint32 (CliType.sizeOf value))
            |> List.ofSeq

        addressed (fun i -> ByrefRoot.Argument (thread, frame, i)) live.Arguments
        @ addressed (fun i -> ByrefRoot.LocalVariable (thread, frame, i)) live.LocalVariables

    let private allSlots (thread : ThreadId) (state : ThreadState) : (uint32 * uint32) list =
        ThreadState.liveFrames state
        |> List.ofArray
        |> List.collect (fun (frame, _) -> slotsOf thread state frame)

    let private genFrame : Gen<Frame> =
        let genSlot : Gen<Slot> =
            Gen.oneof
                [
                    Gen.elements [ Slot.Bool ; Slot.Char ; Slot.Int32 ; Slot.Int64 ; Slot.Object ]
                    Gen.choose (1, 12) |> Gen.map Slot.Ints
                ]

        let genSlots (fewest : int) : Gen<Slot list> =
            Gen.choose (fewest, 4) |> Gen.bind (fun count -> Gen.listOfLength count genSlot)

        Gen.map2
            (fun arguments locals ->
                {
                    Arguments = arguments
                    Locals = locals
                }
            )
            (genSlots 1)
            (genSlots 0)

    let private genCalls : Gen<Frame list> =
        Gen.choose (0, 5) |> Gen.bind (fun count -> Gen.listOfLength count genFrame)

    let private genThread : Gen<ThreadId> =
        Gen.choose (0, 1000) |> Gen.map ThreadId.ThreadId

    [<Test>]
    let ``the slots of a thread are aligned and do not overlap`` () : unit =
        let property (thread : ThreadId, entry : Frame, calls : Frame list) : unit =
            let slots = allSlots thread (threadIn entry calls) |> List.indexed

            for i, (address, size) in slots do
                address % 8u |> shouldEqual 0u

                for j, (other, _) in slots do
                    // How far above this slot the other one starts, in addresses that wrap at 2^32.
                    if i <> j && other - address < size then
                        failwith
                            $"slot %d{i} is at 0x%08x{address} and has %d{size} bytes, so it overlaps slot %d{j}, at 0x%08x{other}"

        Gen.zip3 genThread genFrame genCalls
        |> Arb.fromGen
        |> fun arb -> Prop.forAll arb property
        |> Check.QuickThrowOnFailure

    [<Test>]
    let ``a slot keeps its address through calls and returns, and a repeated call gets the same addresses`` () : unit =
        let property (thread : ThreadId, (entry : Frame, calls : Frame list), callee : Frame) : unit =
            let before = threadIn entry calls
            let caller = before.ActiveMethodState
            let expected = allSlots thread before

            let callersSlots (state : ThreadState) : (uint32 * uint32) list =
                ThreadState.liveFrames state
                |> List.ofArray
                |> List.filter (fun (frame, _) -> frame <= caller)
                |> List.collect (fun (frame, _) -> slotsOf thread state frame)

            let called = call before callee
            callersSlots called |> shouldEqual expected

            let returned = ThreadState.popActiveFrameTo caller called
            allSlots thread returned |> shouldEqual expected

            let calledAgain = call returned callee
            calledAgain.ActiveMethodState |> shouldNotEqual called.ActiveMethodState

            slotsOf thread calledAgain calledAgain.ActiveMethodState
            |> shouldEqual (slotsOf thread called called.ActiveMethodState)

        Gen.zip3 genThread (Gen.zip genFrame genCalls) genFrame
        |> Arb.fromGen
        |> fun arb -> Prop.forAll arb property
        |> Check.QuickThrowOnFailure

    /// Every slot of `thread`'s frames, outermost frame first and arguments before local variables, with
    /// how many bytes it holds. The frames are the only ones the thread has had.
    let private slotsInOrder (thread : ThreadId) (frames : Frame list) : (ByteStorageIdentity * int64) list =
        frames
        |> List.indexed
        |> List.collect (fun (id, frame) ->
            let frameId = FrameId.FrameId id

            (frame.Arguments
             |> List.mapi (fun i slot -> ByteStorageIdentity.StackArgument (thread, frameId, uint16 i), bytesOf slot))
            @ (frame.Locals
               |> List.mapi (fun i slot -> ByteStorageIdentity.StackLocal (thread, frameId, uint16 i), bytesOf slot))
        )

    [<Test>]
    let ``two slots of a thread are as far apart as a stack holding nothing else puts them`` () : unit =
        let property (thread : ThreadId, entry : Frame, calls : Frame list) : unit =
            let state = threadIn entry calls
            let threads = Map.ofList [ thread, state ]

            // Each slot starts at a multiple of 8 below the one before it, with room for what it holds.
            let placed, _ =
                (0L, slotsInOrder thread (entry :: calls))
                ||> List.mapFold (fun above (slot, bytes) ->
                    let start = above - (bytes + 7L) / 8L * 8L
                    (slot, start, bytes), start
                )

            let slots = List.zip placed (allSlots thread state |> List.map fst)

            for (source, sourceStart, sourceBytes), sourceAddress in slots do
                for (target, targetStart, targetBytes), targetAddress in slots do
                    let distance =
                        match StackSlotAddress.tryDistance threads source target with
                        | ValueSome distance -> distance
                        | ValueNone -> failwith $"no distance from %O{source} to %O{target}"

                    distance |> shouldEqual (targetStart - sourceStart)

                    // A guest can also work out how far apart they are from their addresses.
                    uint32<int64> distance |> shouldEqual (targetAddress - sourceAddress)

                    // Neither slot reaches into the other.
                    if source <> target && distance < sourceBytes && -distance < targetBytes then
                        failwith $"%O{source} and %O{target} overlap: the second is %d{distance} bytes above the first"

        Check.One (
            // Each case checks every pair of a thread's slots.
            Config.QuickThrowOnFailure.WithMaxTest 30,
            Prop.forAll (Gen.zip3 genThread genFrame genCalls |> Arb.fromGen) property
        )

    [<Test>]
    let ``slots have addresses on a stack of more than 4 GiB`` () : unit =
        let thread = ThreadId.ThreadId 0

        // Every frame shares one value, which takes as much of the host's memory as its size.
        let frame =
            { aFrame with
                Arguments =
                    structOfInts (Layout.Custom (size = (1 <<< 24), packingSize = 0)) 1
                    |> ImmutableArray.Create
                LocalVariables = ImmutableArray.Empty
            }

        let state =
            Seq.replicate 300 frame
            |> Seq.fold (fun state frame -> ThreadState.pushActiveFrame frame state |> snd) (ThreadState.New frame)

        let slots = allSlots thread state

        slots
        |> List.sumBy (fun (_, size) -> uint64<uint32> size)
        |> shouldBeGreaterThan (1UL <<< 32)

        // Each slot starts its own size below the one before, in addresses that wrap at 2^32.
        for (outer, _), (inner, size) in List.pairwise slots do
            outer - inner |> shouldEqual size

        // The distance does not wrap.
        let argumentOf (frame : FrameId) : ByteStorageIdentity =
            ByteStorageIdentity.StackArgument (thread, frame, 0us)

        let outermost, _ = ThreadState.liveFrames state |> Array.head

        StackSlotAddress.tryDistance
            (Map.ofList [ thread, state ])
            (argumentOf outermost)
            (argumentOf state.ActiveMethodState)
        |> shouldEqual (ValueSome (-300L * int64<int> (1 <<< 24)))

    /// A thread in one method, which has an argument and a local variable.
    let private simpleThread : ThreadState =
        threadIn
            {
                Arguments = [ Slot.Int32 ]
                Locals = [ Slot.Int32 ]
            }
            []

    [<Test>]
    let ``threads in the same method at the same depth have different addresses`` () : unit =
        // Threads that wait on one another hash these so as not to retry in step.
        [ 0..63 ]
        |> List.map (fun thread ->
            let thread = ThreadId.ThreadId thread
            low32 thread simpleThread (ByrefRoot.Argument (thread, FrameId.FrameId 0, 0us))
        )
        |> List.distinct
        |> List.length
        |> shouldEqual 64

    [<Test>]
    let ``a thread that finishes keeps the addresses of its first frame`` () : unit =
        // Another thread may still hold one as a number, which a method's return does not change.
        let thread = ThreadId.ThreadId 0

        for finished in [ ThreadStatus.Terminated ; ThreadStatus.WaitingForForegroundThreads ] do
            let state =
                { simpleThread with
                    Status = finished
                }

            allSlots thread state |> shouldEqual (allSlots thread simpleThread)

    [<Test>]
    let ``only a whole slot of a frame that the thread has is given an address`` () : unit =
        let thread = ThreadId.ThreadId 0
        let frame = FrameId.FrameId 0
        let object = ManagedHeapAddress.ManagedHeapAddress 1

        let hasAddress (ptr : ManagedPointerSource) : bool =
            (StackSlotAddress.tryLow32 (Map.ofList [ thread, simpleThread ]) ptr).IsSome

        let whole (root : ByrefRoot) : ManagedPointerSource =
            ManagedPointerSource.Byref
                {
                    Root = root
                    Projections = []
                }

        for slot in
            [
                ByrefRoot.Argument (thread, frame, 0us)
                ByrefRoot.LocalVariable (thread, frame, 0us)
            ] do
            hasAddress (whole slot) |> shouldEqual true

        for other in
            [
                ManagedPointerSource.Null
                ManagedPointerSource.NativeIntPlaceholder 8L
                // The frame has one of each.
                whole (ByrefRoot.Argument (thread, frame, 1us))
                whole (ByrefRoot.LocalVariable (thread, frame, 1us))
                whole (ByrefRoot.Argument (thread, FrameId.FrameId 1, 0us))
                whole (ByrefRoot.Argument (ThreadId.ThreadId 1, frame, 0us))
                whole (ByrefRoot.StackMemoryByte (thread, frame, StackMemoryBlockId.StackMemoryBlockId 0, 0))
                whole (ByrefRoot.NativeMemoryByte (NativeMemoryBlockId.NativeMemoryBlockId 0, 0))
                whole (ByrefRoot.HeapValue object)
                whole (ByrefRoot.ArrayElement (object, 0))
                whole (ByrefRoot.StringCharAt (object, 0))
                ManagedPointerSource.Byref
                    {
                        Root = ByrefRoot.LocalVariable (thread, frame, 0us)
                        Projections = [ ByrefProjection.ReinterpretAs int32Handle ]
                    }
            ] do
            hasAddress other |> shouldEqual false

    [<Test>]
    let ``only two slots of frames that one thread has are given a distance`` () : unit =
        let thread = ThreadId.ThreadId 0
        let other = ThreadId.ThreadId 1
        let frame = FrameId.FrameId 0
        let object = ManagedHeapAddress.ManagedHeapAddress 1

        // The two threads are in the same method.
        let threads = Map.ofList [ thread, simpleThread ; other, simpleThread ]

        let hasDistance (left : ByteStorageIdentity) (right : ByteStorageIdentity) : bool =
            let forwards = StackSlotAddress.tryDistance threads left right
            let backwards = StackSlotAddress.tryDistance threads right left
            forwards.IsSome |> shouldEqual backwards.IsSome
            forwards.IsSome

        let argument = ByteStorageIdentity.StackArgument (thread, frame, 0us)
        let local = ByteStorageIdentity.StackLocal (thread, frame, 0us)

        hasDistance argument local |> shouldEqual true

        for elsewhere in
            [
                ByteStorageIdentity.StackArgument (other, frame, 0us)
                ByteStorageIdentity.StackLocal (other, frame, 0us)
                // The frame has one of each.
                ByteStorageIdentity.StackArgument (thread, frame, 1us)
                ByteStorageIdentity.StackLocal (thread, frame, 1us)
                ByteStorageIdentity.StackArgument (thread, FrameId.FrameId 1, 0us)
                ByteStorageIdentity.StackMemory (thread, frame, StackMemoryBlockId.StackMemoryBlockId 0)
                ByteStorageIdentity.NativeMemory (NativeMemoryBlockId.NativeMemoryBlockId 0)
                ByteStorageIdentity.HeapObject object
                ByteStorageIdentity.Array object
                ByteStorageIdentity.String object
            ] do
            hasDistance argument elsewhere |> shouldEqual false
            hasDistance local elsewhere |> shouldEqual false
