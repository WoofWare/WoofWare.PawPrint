namespace WoofWare.PawPrint

open System.Buffers.Binary
open System.Collections.Immutable

/// State carried when an object's monitor is `Held` by some thread.
type LockedSyncBlock =
    {
        LockingThread : ThreadId
        /// How many `Monitor.Enter`s of `LockingThread` are still to be left: at least 1, and the
        /// monitor is released when the last of them is.
        ReentrancyCount : int
    }

/// Who holds an object's monitor.
type SyncBlockLock =
    /// Nobody holds the monitor. Whichever thread asks for it first gets it, whether or not others are
    /// queued for it, unless it is reserved for those that are (`QueueStarvation.MonitorReserved`).
    | Free
    | Held of LockedSyncBlock

/// How long the threads queued for a monitor have gone without it.
type QueueStarvation =
    {
        /// Since when none of them has got it, by the virtual clock in milliseconds as CoreCLR records
        /// it: in 32 bits, and as `UInt32.MaxValue` when those read 0.
        SinceMs : uint32
        /// Whether they have been found to have gone too long, so that only a queued thread may take
        /// the monitor next: `AwareLock`'s `ShouldNotPreemptWaiters`.
        MonitorReserved : bool
    }

/// What woke a thread that was asleep on an object's monitor.
[<RequireQualifiedAccess>]
type MonitorWake =
    /// A release of the monitor, for which the thread was queued. The thread does not hold it, and
    /// may find when it runs that another has taken it.
    | Released
    /// `Monitor.Pulse` or `PulseAll`, or a spurious wake-up, for a thread in `Monitor.Wait`. The
    /// thread has yet to get the monitor back.
    | Pulsed
    /// The thread's own deadline, in the queue for the monitor or in `Monitor.Wait`.
    | TimedOut

/// The monitor of one object, as .NET 10's runtime keeps it: CoreCLR's `AwareLock` and the queue
/// of waiting threads in `SyncBlock`. `SyncBlockMonitor` is what changes it.
///
/// A thread asleep here is inside a native call, which it carries on with once woken and run
/// (`MonitorSleep`).
type SyncBlock =
    {
        Lock : SyncBlockLock
        /// The threads asleep until the monitor is released (`BlockedOnSyncBlockAcquire`), in the
        /// order in which releases wake them.
        AcquireQueue : ThreadId list
        /// The threads in `Monitor.Wait` that no pulse has reached, in the order in which pulses
        /// reach them.
        WaitQueue : ThreadId list
        /// The threads which have been woken and have yet to run since, with what woke each. At most
        /// one was `Released`: until it has run, a release wakes nobody else.
        Woken : Map<ThreadId, MonitorWake>
        /// `None` when nobody is queued for the monitor, which a `Released` thread still is.
        Starvation : QueueStarvation option
    }

[<RequireQualifiedAccess>]
module SyncBlock =
    /// The monitor of a newly allocated object: free, and nobody waiting.
    let empty : SyncBlock =
        {
            Lock = SyncBlockLock.Free
            AcquireQueue = []
            WaitQueue = []
            Woken = Map.empty
            Starvation = None
        }

/// What is left of a `Monitor.TryEnter`'s timeout as its thread goes to sleep.
type MonitorTimeout =
    {
        /// How long the thread may sleep, in milliseconds.
        RemainingMs : int
        /// When it went to sleep, by the virtual clock in milliseconds.
        AsleepSinceMs : int64
    }

/// What a blocking call on an object's monitor keeps while its thread sleeps, and carries on from
/// when the thread next runs: the C++ locals of CoreCLR's `AwareLock::EnterEpilogHelper` and
/// `SyncBlock::Wait`.
[<RequireQualifiedAccess>]
type MonitorSleep =
    /// `Monitor.Enter`, or `Monitor.TryEnter` with a timeout, is queued for the monitor.
    | Entering of timeout : MonitorTimeout option
    /// `Monitor.Wait` is waiting for a pulse, having released a monitor held `depth` deep.
    | Waiting of depth : int
    /// `Monitor.Wait` has had its pulse, or its timeout, and is queued to get the monitor back
    /// `depth` deep. The call then returns `signalled`.
    | Returning of depth : int * signalled : bool

/// .NET 11's sync block for one object, as far as its monitor goes: the handle CoreCLR's
/// `SyncBlock::m_Lock` keeps to the `Lock` that the object's thin lock inflated to.
[<RequireQualifiedAccess>]
type MonitorLock =
    /// `ObjectHeader_GetOrCreateLockObject` on `inflater` is running CoreLib's
    /// `Lock.InitializeForMonitor` on the `Lock` that `handle` holds, to hand it the thin lock's
    /// owner. CoreCLR holds the sync block's spin lock until that returns, so another thread
    /// inflating the same object waits for it.
    | Inflating of inflater : ThreadId * handle : GcHandleAddress
    /// The handle to the object's `Lock`, which `ObjectHeader.GetLockHandleIfExists` returns.
    | Inflated of handle : GcHandleAddress

type AllocatedNonArrayObject =
    {
        // TODO: this is a slightly odd domain; the same type for value types as class types!
        Contents : CliValueType
        ConcreteType : ConcreteTypeHandle
    }

    static member DereferenceField (name : string) (f : AllocatedNonArrayObject) : CliType =
        CliValueType.DereferenceField name f.Contents

    static member DereferenceFieldById (field : FieldId) (f : AllocatedNonArrayObject) : CliType =
        CliValueType.DereferenceFieldById field f.Contents

    static member SetField (name : string) (v : CliType) (f : AllocatedNonArrayObject) : AllocatedNonArrayObject =
        { f with
            Contents = CliValueType.WithFieldSet name v f.Contents
        }

    static member SetFieldById (field : FieldId) (v : CliType) (f : AllocatedNonArrayObject) : AllocatedNonArrayObject =
        { f with
            Contents = CliValueType.WithFieldSetById field v f.Contents
        }

/// Everything about an array except its contents: the element type, the total element
/// count, the per-dimension lengths, and the two element-type facts the access paths need —
/// the byte stride between cells and the element's zero value. All of them are fixed when
/// the array is allocated and never change afterwards, so reading them is not a
/// guest-visible memory access — unlike reading a cell, which is.
///
/// The absence of an `Elements` field is the point. A caller that needs only the rank or
/// the length holds a value from which no cell can be reached, so a shape query cannot
/// silently become a data read as the code around it changes. Cell reads go through
/// `ManagedHeap.getArrayValue`.
type ArrayShape =
    {
        ConcreteType : ConcreteTypeHandle
        /// Total element count, equal to the product of `Lengths`.
        Length : int
        /// Per-dimension lengths in row-major order; length 1 for szarrays, else the rank.
        Lengths : ImmutableArray<int>
        /// The byte distance between consecutive cells.
        ///
        /// A property of the *element type*, not of any stored value: CoreCLR fixes it when
        /// the array type is laid out, and no store into a cell can change it. It is recorded
        /// here at allocation, from the element zero the allocator was handed, rather than
        /// recovered later by measuring a cell — measuring a cell would be a read of guest
        /// memory to answer a question about a type, showing up as an access with no
        /// counterpart in the program under test, and it has no answer at all for an empty
        /// array.
        ///
        /// Always strictly positive: every CLI type occupies at least one byte, a fieldless
        /// struct included (CoreCLR pads it to 1, and `CliValueType.SizeOfFieldStorage`
        /// follows). Consumers divide by it — see `floorDivRem` — so a zero here would be a
        /// silent wrong answer rather than a loud one.
        ///
        /// `ManagedHeap.allocateArray` checks positivity, checks the value against
        /// `ElementZero`, and checks it against cell 0 of every non-empty allocation, so it
        /// can never drift from either.
        ElementStride : int
        /// The zero value of the element type: what every cell held immediately after
        /// allocation, and the canonical witness for "what shape is a cell of this array".
        ///
        /// Like `ElementStride`, a property of the element type rather than of any stored
        /// value, recorded from the zero factory the allocator was handed. Callers asking a
        /// *type* question — is this store whole-cell-shaped, what template should this
        /// decoded value take — read this instead of sampling cell 0. Sampling cell 0 is
        /// wrong in three separate ways: it is a guest-visible read performed to answer a
        /// question about a type, it has no answer for an empty array, and cell 0 is only a
        /// sample, so a store to cell 5 ends up validated against whatever provenance cell 0
        /// happens to be carrying.
        ///
        /// Not a substitute for reading a cell. A cell legitimately drifts from this shape —
        /// an `IntPtr[]` slot holding a `TypeHandlePtr` after a typed store through a fixed
        /// pointer — so anything that cares what is *actually stored* must still go through
        /// `getArrayValue`.
        ///
        /// `ElementStride` is exactly `CliType.sizeOf ElementZero`, checked at
        /// `allocateArray`. It is stored rather than recomputed because `CliType.sizeOf`
        /// walks a value type's whole field tree, and the stride is read on every byte-view
        /// array access.
        ElementZero : CliType
    }

/// The `2 * rank` int32 block that CoreCLR lays out between a multi-dimensional array's
/// length header and its element 0: the length of each dimension, then the lower bound of
/// each. CoreLib reads it by pointer arithmetic from `Unsafe.As<RawArrayData>(array).Data`
/// (`Array.Clear(Array, int, int)`, `Array.GetFlattenedIndex`), so a byte-view read that
/// lands before element 0 of such an array is a read of this block.
[<RequireQualifiedAccess>]
module MultiDimArrayBounds =
    /// The block's size in bytes on an array of the given rank.
    let sizeInBytes (rank : int) : int = 2 * rank * sizeof<int32>

    /// The block's bytes, little-endian, for a multi-dimensional array; `None` for a szarray,
    /// which has no block. Every lower bound is zero: `Array.InternalCreate` refuses a non-zero
    /// lower bound, and no other allocation path takes one (`Array.GetLowerBound` answers 0 for
    /// the same reason).
    let tryBytes (shape : ArrayShape) : byte[] option =
        match shape.ConcreteType with
        | ConcreteTypeHandle.Array (_, rank) ->
            if shape.Lengths.Length <> rank then
                failwith $"multi-dimensional array of rank %d{rank} records %d{shape.Lengths.Length} dimension lengths"

            let block = Array.zeroCreate<byte> (sizeInBytes rank)

            for i in 0 .. rank - 1 do
                BinaryPrimitives.WriteInt32LittleEndian (
                    System.Span<byte> (block, i * sizeof<int32>, sizeof<int32>),
                    shape.Lengths.[i]
                )

            Some block
        | _ -> None

type AllocatedArray =
    {
        /// Identity and dimensions, fixed at allocation. Held as a nested record rather
        /// than inlined so that a caller wanting only the shape can be handed a value
        /// from which no cell is reachable; see `ArrayShape`.
        Shape : ArrayShape
        /// Backing store in row-major order. For multi-dim arrays the element at
        /// `(i_0, ..., i_{n-1})` lives at flat offset
        /// `((((i_0)*d_1)+i_1)*d_2 + i_2)*...*d_{n-1} + i_{n-1}`, where `d_k = Lengths.[k]`.
        Elements : PersistentVector<CliType>
    }
