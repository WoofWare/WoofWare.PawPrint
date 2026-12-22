namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `StackSlotAddress` makes up the low 32 bits of a stack slot's address. They have to be bits that
/// some real stack could have, so that nothing a guest works out from them is false on real .NET.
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
