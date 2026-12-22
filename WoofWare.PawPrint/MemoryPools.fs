namespace WoofWare.PawPrint

open System.Collections.Generic
open System.Collections.Immutable

/// What a byte of a new memory block reads as until something writes it.
[<RequireQualifiedAccess>]
type MemoryBlockInitialization =
    /// Reads as zero, as a `localloc` in a `localsinit` method or a `calloc` does.
    | ZeroInitialized
    /// Reads as `0xCD`. On CoreCLR such memory holds whatever was there before, and a guest may
    /// legally read it, so PawPrint picks one fixed value rather than refuse the read. It is not
    /// zero, so a guest that relies on luckily zeroed memory is not rescued; it has the high bit
    /// set, so a multi-byte integer read from it is negative; and it is recognisable in a trace.
    | Uninitialized

[<RequireQualifiedAccess>]
module MemoryBlockInitialization =
    /// What a never-written byte of a block so initialised reads as.
    let unwrittenByte (initialization : MemoryBlockInitialization) : byte =
        match initialization with
        | MemoryBlockInitialization.ZeroInitialized -> 0uy
        | MemoryBlockInitialization.Uninitialized -> 0xCDuy

/// The typed cells of a memory block, each with the offset it starts at, in ascending order of
/// offset. Two of these are equal when they hold equal cells at the same offsets.
[<CustomEquality ; NoComparison>]
type MemoryCells =
    | MemoryCells of ImmutableList<struct (int * CliType)>

    override this.Equals (other : obj) : bool =
        // `ImmutableList` itself compares by reference.
        match other with
        | :? MemoryCells as other ->
            let (MemoryCells this) = this
            let (MemoryCells other) = other

            // No shortcut for one list compared with itself: a cell holding a NaN does not equal
            // itself.
            this.Count = other.Count && Seq.forall2 (=) this other
        | _ -> false

    override this.GetHashCode () : int =
        let (MemoryCells this) = this
        (0, this) ||> Seq.fold (fun acc cell -> 31 * acc + hash cell)

[<RequireQualifiedAccess>]
module MemoryCells =
    let empty : MemoryCells = MemoryCells ImmutableList.Empty

    let private byOffset : IComparer<struct (int * CliType)> =
        Comparer.Create (fun (struct (a : int, _)) (struct (b : int, _)) -> a.CompareTo b)

    /// The position of the first cell starting after `offset`, which is the number of cells if
    /// there is none.
    let indexOfFirstAfter (offset : int) (MemoryCells cells) : int =
        // `byOffset` ignores the cell. A miss answers the complement of the position of the next
        // larger element.
        let found =
            cells.BinarySearch (struct (offset, Unchecked.defaultof<CliType>), byOffset)

        if found >= 0 then found + 1 else ~~~found

    /// The cell at position `index`, with the offset it starts at.
    let item (index : int) (MemoryCells cells) : struct (int * CliType) = cells.[index]

    /// The last cell starting at or before `offset`, with the offset it starts at.
    let tryLastAtOrBefore (offset : int) (cells : MemoryCells) : struct (int * CliType) voption =
        match indexOfFirstAfter offset cells with
        | 0 -> ValueNone
        | next -> ValueSome (item (next - 1) cells)

    /// Remove `count` cells from position `index` on.
    let removeRange (index : int) (count : int) (MemoryCells cells) : MemoryCells =
        MemoryCells (cells.RemoveRange (index, count))

    /// Put `cell` at `offset`, replacing the cell which starts there if there is one.
    let set (offset : int) (cell : CliType) (cells : MemoryCells) : MemoryCells =
        let next = indexOfFirstAfter offset cells
        let (MemoryCells items) = cells

        match tryLastAtOrBefore offset cells with
        | ValueSome (struct (existing, _)) when existing = offset ->
            MemoryCells (items.SetItem (next - 1, struct (offset, cell)))
        | _ -> MemoryCells (items.Insert (next, struct (offset, cell)))

/// Frame-owned typed-cell storage for `localloc`. A block stores typed CliType
/// "cells" at known offsets together with a sparse byte overlay for raw byte
/// writes that don't correspond to a typed cell. Bytes that are not covered by
/// either representation read as `ZeroedPrefix` says.
///
/// Cells preserve provenance — for example, `NativeIntSource.FieldHandlePtr`
/// stays a tagged pointer rather than collapsing to its bit pattern. A byte
/// view of a non-byte-addressable cell intentionally fails through the
/// `CliType` byte helpers; that fail-fast is what catches accidental
/// provenance loss.
///
/// Pointers into a block are valid only while the owning method frame is live;
/// if one escapes, later deref fails visibly because the frame-local pool is
/// gone.
type MemoryBlock =
    {
        Size : int
        /// How many of the block's leading bytes were zeroed when they were allocated. A byte never
        /// written reads as `MemoryBlockInitialization.ZeroInitialized` has it if it is one of
        /// these, and as `MemoryBlockInitialization.Uninitialized` does if not. At most `Size`.
        ///
        /// All of a fresh block or none of it; a `calloc`ed block which `realloc` has grown is
        /// zeroed only in part.
        ZeroedPrefix : int
        /// Every cell has at least one byte. Cells must not overlap each other; cell ranges are
        /// also disjoint from `Bytes` keys.
        Cells : MemoryCells
        /// Offset -> raw byte. Keys must not lie inside any cell range.
        Bytes : Map<int, byte>
    }

type StackMemoryPool =
    {
        NextBlockId : int
        Blocks : Map<StackMemoryBlockId, MemoryBlock>
    }

/// Native-heap-backed analogue of `StackMemoryPool`: an explicit free list of
/// `MemoryBlock`s scoped to the whole machine state rather than a method frame.
/// Allocations come from `Marshal.AllocHGlobal` / `NativeMemory.Alloc`; the
/// caller is responsible for freeing them via `Marshal.FreeHGlobal` /
/// `NativeMemory.Free`. Freeing deletes the block; subsequent dereferences of
/// any retained byref fail loudly, matching the deterministic-simulator
/// principle of catching use-after-free at the offending access.
type NativeMemoryPool =
    {
        NextBlockId : int
        Blocks : Map<NativeMemoryBlockId, MemoryBlock>
        Addresses : NativeAddressSpace
    }

/// A primitive byte read from a memory block, classified by where the byte
/// came from. Callers walking byte ranges use the `Cell` arm to amortise per-
/// cell processing; the byte arms describe a single byte each.
[<RequireQualifiedAccess>]
type MemoryByteSource =
    /// Byte lies inside a typed cell. The cell starts at `cellOffset` and
    /// reading byte `n` of it requires the existing byte helpers
    /// (`CliType.BytesAt`); callers must respect the cell's byte
    /// addressability.
    | Cell of cellOffset : int * cell : CliType
    /// Byte was written through the raw byte overlay.
    | Overlay of byte
    /// Byte was never written, so it reads as the `MemoryBlockInitialization.unwrittenByte` of
    /// `MemoryBlock.initializationAt`.
    | Unwritten

/// Block-level primitives shared by `StackMemoryPool` and `NativeMemoryPool`.
/// Both pools wrap an identical `MemoryBlock` shape; the only difference is
/// where the map lives and how blocks are added/removed. Keeping the cell-and-
/// byte logic here means the two pools never drift.
[<RequireQualifiedAccess>]
module MemoryBlock =
    let empty (initialization : MemoryBlockInitialization) (byteCount : int) : MemoryBlock =
        {
            Size = byteCount
            ZeroedPrefix =
                match initialization with
                | MemoryBlockInitialization.ZeroInitialized -> byteCount
                | MemoryBlockInitialization.Uninitialized -> 0
            Cells = MemoryCells.empty
            Bytes = Map.empty
        }

    let internal checkRange
        (operation : string)
        (containerDesc : string)
        (blockLength : int)
        (byteOffset : int)
        (byteCount : int)
        : unit
        =
        if byteOffset < 0 then
            failwith $"%s{operation}: negative byte offset %d{byteOffset} in %s{containerDesc}"

        if byteCount < 0 then
            failwith $"%s{operation}: negative byte count %d{byteCount} in %s{containerDesc}"

        let rangeEnd = int64 byteOffset + int64 byteCount

        if rangeEnd > int64 blockLength then
            failwith
                $"%s{operation}: byte range [%d{byteOffset}, %d{rangeEnd}) is outside %s{containerDesc} of length %d{blockLength}"

    /// Find the unique cell whose covered range contains `offset`, if any.
    let private tryFindCellCoveringRaw (offset : int) (block : MemoryBlock) : (int * CliType) option =
        // Cells have bytes and do not overlap, so no earlier cell reaches past the start of this one.
        match MemoryCells.tryLastAtOrBefore offset block.Cells with
        | ValueSome (struct (cellOffset, cell)) when offset < cellOffset + CliType.sizeOf cell ->
            Some (cellOffset, cell)
        | _ -> None

    /// Find the unique cell whose covered range contains `offset`, if any.
    /// Returns `None` for an in-range offset that no cell covers, and also for
    /// an out-of-range `offset` (consistent with the `try` prefix).
    let tryFindCellCovering (offset : int) (block : MemoryBlock) : (int * CliType) option =
        if offset < 0 || offset >= block.Size then
            None
        else
            tryFindCellCoveringRaw offset block

    /// Return the cell that begins at exactly `offset`, if any.
    let tryReadCell (offset : int) (block : MemoryBlock) : CliType option =
        match MemoryCells.tryLastAtOrBefore offset block.Cells with
        | ValueSome (struct (cellOffset, cell)) when cellOffset = offset -> Some cell
        | _ -> None

    /// Fail unless `block` satisfies the invariants stated on its fields: every cell and
    /// overlay byte lies within the block, every cell has a byte, cells are pairwise disjoint, and
    /// no overlay byte lies inside a cell.
    let checkInvariants (containerDesc : string) (block : MemoryBlock) : unit =
        checkRange "MemoryBlock.checkInvariants (zeroed prefix)" containerDesc block.Size 0 block.ZeroedPrefix

        let (MemoryCells cells) = block.Cells

        let cells =
            cells
            |> Seq.map (fun (struct (offset, cell)) -> offset, CliType.sizeOf cell)
            |> List.ofSeq

        for offset, size in cells do
            checkRange "MemoryBlock.checkInvariants (cell)" containerDesc block.Size offset size

            if size <= 0 then
                failwith $"MemoryBlock.checkInvariants: the cell at %d{offset} in %s{containerDesc} has no bytes"

        // Each cell ending no later than its successor starts says both that they are in order and
        // that no two overlap.
        for (offset, size), (nextOffset, _) in List.pairwise cells do
            if offset + size > nextOffset then
                failwith
                    $"MemoryBlock.checkInvariants: cells at %d{offset} (size %d{size}) and %d{nextOffset} overlap or are out of order in %s{containerDesc}"

        for KeyValue (byteOffset, _) in block.Bytes do
            checkRange "MemoryBlock.checkInvariants (overlay byte)" containerDesc block.Size byteOffset 1

            match tryFindCellCoveringRaw byteOffset block with
            | Some (cellOffset, cell) ->
                failwith
                    $"MemoryBlock.checkInvariants: overlay byte at %d{byteOffset} lies inside the cell at %d{cellOffset} (size %d{CliType.sizeOf cell}) in %s{containerDesc}"
            | None -> ()

    /// How the byte at `offset` was initialised, which is what it reads as until it is written.
    let private initializationAt (offset : int) (block : MemoryBlock) : MemoryBlockInitialization =
        if offset < block.ZeroedPrefix then
            MemoryBlockInitialization.ZeroInitialized
        else
            MemoryBlockInitialization.Uninitialized

    /// Classify a single byte position. Callers walking byte ranges use the
    /// `Cell` arm to dispatch through the existing typed-cell byte helpers.
    let private readByteSource (containerDesc : string) (offset : int) (block : MemoryBlock) : MemoryByteSource =
        checkRange "MemoryBlock.readByteSource" containerDesc block.Size offset 1

        match tryFindCellCoveringRaw offset block with
        | Some (cellOffset, cell) -> MemoryByteSource.Cell (cellOffset, cell)
        | None ->
            match Map.tryFind offset block.Bytes with
            | Some b -> MemoryByteSource.Overlay b
            | None -> MemoryByteSource.Unwritten

    /// Remove the keys in `[rangeStart, rangeEnd)`.
    let private removeBytes (rangeStart : int) (rangeEnd : int) (bytes : Map<int, byte>) : Map<int, byte> =
        let rangeLength = rangeEnd - rangeStart

        // Filtering visits every key once, and removing one key visits the path to it, so filter
        // unless there are many keys for each offset of the range. Counting the keys costs more than
        // it can save when the range is short, as that of most stores is; and `Map.count` would
        // visit every key.
        let fewKeys = min (16L * int64 rangeLength) (int64 System.Int32.MaxValue) |> int

        if rangeLength >= 64 && Seq.length (Seq.truncate fewKeys bytes) < fewKeys then
            let inRange (i : int) : bool = i >= rangeStart && i < rangeEnd

            // `Map.filter` builds a new map even when it drops nothing, and a caller holding many
            // states of the pool wants those with the same overlay to share it.
            if bytes |> Map.exists (fun i _ -> inRange i) then
                bytes |> Map.filter (fun i _ -> not (inRange i))
            else
                bytes
        else
            (bytes, seq { rangeStart .. rangeEnd - 1 })
            ||> Seq.fold (fun bytes i -> if bytes.ContainsKey i then Map.remove i bytes else bytes)

    /// Remove the cells and overlay bytes intersecting `[offset, offset + count)`.
    ///
    /// A cell only partly inside the range keeps the bytes of it that lie outside: they move
    /// to the byte overlay, so a later read of them sees the cell's old bytes rather than the
    /// block's default. That needs each kept byte to have a value, so a partly-intersected
    /// cell is refused when the part of it outside the range has none (a tagged pointer, or a
    /// live reference, say); the alternative is to discard those bytes silently. Only the
    /// kept bytes are asked, so a cell may be partly evicted whenever the part left behind has
    /// bytes, whatever the rest of it holds. A cell wholly inside the range is removed
    /// whatever it holds, since nothing of it survives.
    let private evictRange (containerDesc : string) (offset : int) (count : int) (block : MemoryBlock) : MemoryBlock =
        if count <= 0 then
            block
        else
            let rangeEnd = offset + count

            // The cells intersecting the range are consecutive: from the one covering `offset`, or
            // else the first starting after it, to the last starting before `rangeEnd`.
            let firstEvicted =
                let next = MemoryCells.indexOfFirstAfter offset block.Cells

                match tryFindCellCoveringRaw offset block with
                | Some _ -> next - 1
                | None -> next

            let afterEvicted = MemoryCells.indexOfFirstAfter (rangeEnd - 1) block.Cells
            let mutable bytes = removeBytes offset rangeEnd block.Bytes

            // The kept bytes of a partly-intersected cell. They lie outside the range and
            // inside the cell being removed, so they land on no surviving cell and on no
            // surviving overlay byte: the overlay never held a key inside a cell.
            for index in firstEvicted .. afterEvicted - 1 do
                let struct (cellOffset, cell) = MemoryCells.item index block.Cells
                let cellSize = CliType.sizeOf cell
                let cellEnd = cellOffset + cellSize
                let headCount = max 0 (offset - cellOffset)
                let tailCount = max 0 (cellEnd - rangeEnd)

                // Keep the `keptCount` bytes of the cell starting at block offset `keptStart`.
                let keep (keptStart : int) (keptCount : int) : unit =
                    match CliType.TryBytesAt (keptStart - cellOffset) keptCount cell with
                    | Ok kept ->
                        for i in 0 .. keptCount - 1 do
                            bytes <- Map.add (keptStart + i) kept.[i] bytes
                    | Error rejection ->
                        failwith
                            $"MemoryBlock.evictRange: byte range [%d{offset}, %d{rangeEnd}) covers only part of the cell at %d{cellOffset} (size %d{cellSize}) in %s{containerDesc}, and the bytes [%d{keptStart}, %d{keptStart + keptCount}) of that cell have no byte image to keep: %s{rejection.Description}"

                if headCount > 0 then
                    keep cellOffset headCount

                if tailCount > 0 then
                    keep rangeEnd tailCount

            { block with
                Cells = MemoryCells.removeRange firstEvicted (afterEvicted - firstEvicted) block.Cells
                Bytes = bytes
            }

    /// The block with the contents of `block`'s first `min newSize block.Size` bytes, and any bytes
    /// past those uninitialised.
    ///
    /// Fails if `newSize` cuts through a cell whose bytes before the cut have no value (those of a
    /// pointer, or of a live reference).
    let resize (containerDesc : string) (newSize : int) (block : MemoryBlock) : MemoryBlock =
        if newSize < 0 then
            failwith $"MemoryBlock.resize: negative byte count %d{newSize} for %s{containerDesc}"

        let kept =
            if newSize < block.Size then
                evictRange containerDesc newSize (block.Size - newSize) block
            else
                block

        { kept with
            Size = newSize
            ZeroedPrefix = min block.ZeroedPrefix newSize
        }

    /// Insert a typed cell at `offset`, evicting whatever the new cell's byte range
    /// intersects: every overlay byte within it, and every intersecting cell. A cell the new
    /// one only partly covers keeps its uncovered bytes in the overlay, which is only possible
    /// when those bytes have values; leaving uncovered a byte with none (of a tagged pointer,
    /// or of a live reference) fails. The caller is responsible for ensuring the value is the
    /// intended typed view; provenance carried by the value (such as
    /// `NativeIntSource.FieldHandlePtr`) is preserved.
    let writeCell (containerDesc : string) (offset : int) (value : CliType) (block : MemoryBlock) : MemoryBlock =
        let size = CliType.sizeOf value
        checkRange "MemoryBlock.writeCell" containerDesc block.Size offset size

        // Such a cell would come between an offset and the cell covering it. No value of a type which
        // has values in memory is empty: only the contents of a class can be.
        if size <= 0 then
            failwith
                $"MemoryBlock.writeCell: refusing to store %O{value}, which occupies no bytes, at offset %d{offset} in %s{containerDesc}"

        let evicted = evictRange containerDesc offset size block

        { evicted with
            Cells = MemoryCells.set offset value evicted.Cells
        }

    /// Replace an existing cell at `cellOffset` whose new size matches the
    /// existing cell. Used by the byte-write path to install an updated cell
    /// produced by `CliType.WithBytesAtIfChanged`. Throws if no cell exists at
    /// `cellOffset` or the new value's size differs from the existing cell.
    let private replaceCell
        (containerDesc : string)
        (cellOffset : int)
        (updated : CliType)
        (block : MemoryBlock)
        : MemoryBlock
        =
        match tryReadCell cellOffset block with
        | None ->
            failwith
                $"MemoryBlock.replaceCell: no cell at offset %d{cellOffset} in %s{containerDesc} (this is an interpreter bug)"
        | Some existing ->
            let existingSize = CliType.sizeOf existing
            let updatedSize = CliType.sizeOf updated

            if existingSize <> updatedSize then
                failwith
                    $"MemoryBlock.replaceCell: refusing to change cell size at offset %d{cellOffset} in %s{containerDesc} (was %d{existingSize}, would be %d{updatedSize})"

            { block with
                Cells = MemoryCells.set cellOffset updated block.Cells
            }

    /// Write a single byte through the byte overlay. Caller must ensure
    /// `offset` does not lie inside any cell — typically by walking the cell
    /// covering check first and routing cell-resident writes through
    /// `replaceCell` instead.
    let private writeOverlayByte
        (containerDesc : string)
        (offset : int)
        (value : byte)
        (block : MemoryBlock)
        : MemoryBlock
        =
        checkRange "MemoryBlock.writeOverlayByte" containerDesc block.Size offset 1

        match tryFindCellCoveringRaw offset block with
        | Some (cellOffset, _) ->
            failwith
                $"MemoryBlock.writeOverlayByte: byte offset %d{offset} lies inside cell at %d{cellOffset} in %s{containerDesc} (this is an interpreter bug)"
        | None ->
            { block with
                Bytes = block.Bytes |> Map.add offset value
            }

    /// Read `count` bytes starting at `offset`, returning `ValueNone` when the
    /// range is out of bounds or any byte in it lies inside a cell whose typed
    /// view is not byte-addressable as a whole. Used by writers that want to
    /// short-circuit a write when the bytes already match.
    ///
    /// Stricter than `readBytes`, which answers for a cell holding a pointer or a reference
    /// wherever the range misses it: a store beside a pointer is refused whatever it would write,
    /// so it must not learn here that it would change nothing.
    let tryReadBytes (containerDesc : string) (offset : int) (count : int) (block : MemoryBlock) : byte[] voption =
        let rangeEnd = int64 offset + int64 count

        if offset < 0 || count < 0 || rangeEnd > int64 block.Size then
            ValueNone
        else
            let result = Array.zeroCreate<byte> count
            let mutable readable = true
            let mutable i = 0

            while readable && i < count do
                match readByteSource containerDesc (offset + i) block with
                | MemoryByteSource.Cell (cellOffset, cell) ->
                    match CliType.ByteAddressability cell with
                    | CliByteAddressability.ByteAddressable ->
                        let inCellOffset = offset + i - cellOffset
                        let cellSize = CliType.sizeOf cell
                        let take = min (cellSize - inCellOffset) (count - i)
                        let bytes = CliType.BytesAt inCellOffset take cell
                        Array.blit bytes 0 result i take
                        i <- i + take
                    | CliByteAddressability.SymbolicallyAddressable _
                    | CliByteAddressability.Rejected _ -> readable <- false
                | MemoryByteSource.Overlay b ->
                    result.[i] <- b
                    i <- i + 1
                | MemoryByteSource.Unwritten ->
                    result.[i] <- initializationAt (offset + i) block |> MemoryBlockInitialization.unwrittenByte

                    i <- i + 1

            if readable then ValueSome result else ValueNone

    /// The bytes of `[offset, offset + count)`, where a byte of a native int PawPrint models as an
    /// identity rather than as an address is named rather than materialised. See
    /// <see cref="UInt8Source" />.
    ///
    /// Throws if the range is out of bounds, or reaches a byte with neither a value nor a name: one
    /// of a pointer or of a non-null reference, say. A cell holding such a value is read wherever
    /// the range misses those bytes.
    let readNamedBytes (containerDesc : string) (offset : int) (count : int) (block : MemoryBlock) : UInt8Source[] =
        checkRange "MemoryBlock.readBytes" containerDesc block.Size offset count

        let result = Array.create<UInt8Source> count (UInt8Source.Verbatim 0uy)

        // One value for each initialisation, shared by the unwritten bytes that have it, rather than
        // one per byte.
        let unwrittenZeroed =
            UInt8Source.Verbatim (MemoryBlockInitialization.unwrittenByte MemoryBlockInitialization.ZeroInitialized)

        let unwrittenUninitialized =
            UInt8Source.Verbatim (MemoryBlockInitialization.unwrittenByte MemoryBlockInitialization.Uninitialized)

        let mutable i = 0

        while i < count do
            let pos = offset + i

            match readByteSource containerDesc pos block with
            | MemoryByteSource.Cell (cellOffset, cell) ->
                let inCellOffset = pos - cellOffset
                let cellSize = CliType.sizeOf cell
                let take = min (cellSize - inCellOffset) (count - i)

                match CliType.TryNamedBytesAt inCellOffset take cell with
                | Ok bytes ->
                    Array.blit bytes 0 result i take
                    i <- i + take
                | Error obstruction ->
                    failwith
                        $"MemoryBlock.readBytes: refusing byte view over %s{CliType.DescribeWithoutByteImage obstruction cell} at offset %d{cellOffset} in %s{containerDesc}: bytes [%d{inCellOffset}, %d{inCellOffset + take}) of it have no byte image (%s{obstruction.Description})"
            | MemoryByteSource.Overlay b ->
                result.[i] <- UInt8Source.Verbatim b
                i <- i + 1
            | MemoryByteSource.Unwritten ->
                result.[i] <-
                    match initializationAt pos block with
                    | MemoryBlockInitialization.ZeroInitialized -> unwrittenZeroed
                    | MemoryBlockInitialization.Uninitialized -> unwrittenUninitialized

                i <- i + 1

        result

    /// <see cref="readNamedBytes" />, for callers whose currency is a `byte[]`: a byte that names a
    /// native int rather than holding a number is refused by name. Defined in terms of it so the
    /// two cannot disagree about which bytes a range contains.
    let readBytes (containerDesc : string) (offset : int) (count : int) (block : MemoryBlock) : byte[] =
        readNamedBytes containerDesc offset count block
        |> Array.map (UInt8Source.value $"MemoryBlock.readBytes in %s{containerDesc}")

    /// Scatter `bytes` into the block starting at `offset`. Bytes that fall
    /// inside an existing cell are merged through `CliType.WithBytesAtIfChanged`
    /// (preserving the cell's typed shape) and replace the cell in place via
    /// `replaceCell`. Bytes outside any cell are written through the byte
    /// overlay via `writeOverlayByte`. Throws if the range is out of bounds or
    /// crosses a non-byte-addressable cell.
    let writeBytes (containerDesc : string) (offset : int) (bytes : byte[]) (block : MemoryBlock) : MemoryBlock =
        checkRange "MemoryBlock.writeBytes" containerDesc block.Size offset bytes.Length

        let mutable block = block
        let mutable filled = 0

        while filled < bytes.Length do
            let pos = offset + filled

            match tryFindCellCovering pos block with
            | Some (cellOffset, cell) ->
                match CliType.ByteAddressability cell with
                | CliByteAddressability.ByteAddressable ->
                    let inCellOffset = pos - cellOffset
                    let cellSize = CliType.sizeOf cell
                    let canTake = cellSize - inCellOffset
                    let take = min canTake (bytes.Length - filled)
                    let cellBytes = bytes.[filled .. filled + take - 1]

                    match CliType.WithBytesAtIfChanged inCellOffset cellBytes cell with
                    | None -> ()
                    | Some updatedCell -> block <- replaceCell containerDesc cellOffset updatedCell block

                    filled <- filled + take
                | CliByteAddressability.SymbolicallyAddressable rejection
                | CliByteAddressability.Rejected rejection ->
                    failwith
                        $"MemoryBlock.writeBytes: refusing byte view over %s{rejection.Description} at offset %d{cellOffset} in %s{containerDesc}"
            | None ->
                block <- writeOverlayByte containerDesc pos bytes.[filled] block
                filled <- filled + 1

        block

    /// Set the `count` bytes at `offset` to `value`, whatever they held: evict whatever the range
    /// intersects, as `writeCell` does, and store each byte through the overlay. A cell wholly
    /// inside the range goes whatever it holds, which is why this, unlike `writeBytes`, can store
    /// over a cell that is not byte-addressable.
    let fill (containerDesc : string) (offset : int) (count : int) (value : byte) (block : MemoryBlock) : MemoryBlock =
        checkRange "MemoryBlock.fill" containerDesc block.Size offset count

        let evicted = evictRange containerDesc offset count block
        let mutable bytes = evicted.Bytes

        for i in offset .. offset + count - 1 do
            bytes <- Map.add i value bytes

        { evicted with
            Bytes = bytes
        }

[<RequireQualifiedAccess>]
module StackMemoryPool =
    let empty : StackMemoryPool =
        {
            NextBlockId = 0
            Blocks = Map.empty
        }

    let allocate
        (initialization : MemoryBlockInitialization)
        (byteCount : int)
        (pool : StackMemoryPool)
        : StackMemoryBlockId * StackMemoryPool
        =
        if byteCount < 0 then
            failwith $"StackMemoryPool.allocate: negative byte count %d{byteCount}"

        let blockId = StackMemoryBlockId pool.NextBlockId

        blockId,
        { pool with
            NextBlockId = pool.NextBlockId + 1
            Blocks = pool.Blocks |> Map.add blockId (MemoryBlock.empty initialization byteCount)
        }

    let private getBlock (blockId : StackMemoryBlockId) (pool : StackMemoryPool) : MemoryBlock =
        match pool.Blocks |> Map.tryFind blockId with
        | Some block -> block
        | None -> failwith $"Local memory block %O{blockId} is not live in this method frame"

    /// The byte length of `blockId`, fixed when it was allocated.
    ///
    /// A property of the allocation rather than of anything stored in it, which is why it is
    /// answerable without handing the caller the block: callers want it to bounds-check a
    /// byte-view access before performing one.
    let blockSize (blockId : StackMemoryBlockId) (pool : StackMemoryPool) : int = (getBlock blockId pool).Size

    let private setBlock
        (blockId : StackMemoryBlockId)
        (block : MemoryBlock)
        (pool : StackMemoryPool)
        : StackMemoryPool
        =
        { pool with
            Blocks = pool.Blocks |> Map.add blockId block
        }

    let tryFindCellCovering
        (blockId : StackMemoryBlockId)
        (offset : int)
        (pool : StackMemoryPool)
        : (int * CliType) option
        =
        MemoryBlock.tryFindCellCovering offset (getBlock blockId pool)

    let tryReadCell (blockId : StackMemoryBlockId) (offset : int) (pool : StackMemoryPool) : CliType option =
        MemoryBlock.tryReadCell offset (getBlock blockId pool)

    let internal checkInvariants (blockId : StackMemoryBlockId) (pool : StackMemoryPool) : unit =
        MemoryBlock.checkInvariants (string blockId) (getBlock blockId pool)

    let writeCell
        (blockId : StackMemoryBlockId)
        (offset : int)
        (value : CliType)
        (pool : StackMemoryPool)
        : StackMemoryPool
        =
        let block = getBlock blockId pool
        let updated = MemoryBlock.writeCell (string blockId) offset value block
        setBlock blockId updated pool

    let tryReadBytes
        (blockId : StackMemoryBlockId)
        (offset : int)
        (count : int)
        (pool : StackMemoryPool)
        : byte[] voption
        =
        MemoryBlock.tryReadBytes (string blockId) offset count (getBlock blockId pool)

    let readBytes (blockId : StackMemoryBlockId) (offset : int) (count : int) (pool : StackMemoryPool) : byte[] =
        MemoryBlock.readBytes (string blockId) offset count (getBlock blockId pool)

    /// <see cref="MemoryBlock.readNamedBytes" />.
    let readNamedBytes
        (blockId : StackMemoryBlockId)
        (offset : int)
        (count : int)
        (pool : StackMemoryPool)
        : UInt8Source[]
        =
        MemoryBlock.readNamedBytes (string blockId) offset count (getBlock blockId pool)

    let writeBytes
        (blockId : StackMemoryBlockId)
        (offset : int)
        (bytes : byte[])
        (pool : StackMemoryPool)
        : StackMemoryPool
        =
        let block = getBlock blockId pool
        let updated = MemoryBlock.writeBytes (string blockId) offset bytes block
        setBlock blockId updated pool

    let fill
        (blockId : StackMemoryBlockId)
        (offset : int)
        (count : int)
        (value : byte)
        (pool : StackMemoryPool)
        : StackMemoryPool
        =
        let block = getBlock blockId pool
        let updated = MemoryBlock.fill (string blockId) offset count value block
        setBlock blockId updated pool

[<RequireQualifiedAccess>]
module NativeMemoryPool =
    let empty : NativeMemoryPool =
        {
            NextBlockId = 0
            Blocks = Map.empty
            Addresses = NativeAddressSpace.empty
        }

    let allocate
        (initialization : MemoryBlockInitialization)
        (alignment : NativeBlockAlignment)
        (byteCount : int)
        (pool : NativeMemoryPool)
        : NativeMemoryBlockId * NativeMemoryPool
        =
        if byteCount < 0 then
            failwith $"NativeMemoryPool.allocate: negative byte count %d{byteCount}"

        let blockId = NativeMemoryBlockId pool.NextBlockId

        let _, addresses =
            NativeAddressSpace.place blockId byteCount alignment pool.Addresses

        blockId,
        { pool with
            NextBlockId = pool.NextBlockId + 1
            Blocks = pool.Blocks |> Map.add blockId (MemoryBlock.empty initialization byteCount)
            Addresses = addresses
        }

    /// Release a native-heap block. Subsequent reads or writes through any
    /// retained byref will fail at `getBlock` with a use-after-free message.
    /// Throws when `blockId` does not name a live block — that is either a
    /// double-free or a free of an address PawPrint never allocated.
    let free (blockId : NativeMemoryBlockId) (pool : NativeMemoryPool) : NativeMemoryPool =
        if not (Map.containsKey blockId pool.Blocks) then
            failwith
                $"NativeMemoryPool.free: %O{blockId} is not a live native-heap block (double free, or free of an address PawPrint never allocated)"

        { pool with
            Blocks = pool.Blocks |> Map.remove blockId
            Addresses = NativeAddressSpace.release blockId pool.Addresses
        }

    let isLive (blockId : NativeMemoryBlockId) (pool : NativeMemoryPool) : bool = Map.containsKey blockId pool.Blocks

    let liveBlockCount (pool : NativeMemoryPool) : int = Map.count pool.Blocks

    let private getBlock (blockId : NativeMemoryBlockId) (pool : NativeMemoryPool) : MemoryBlock =
        match pool.Blocks |> Map.tryFind blockId with
        | Some block -> block
        | None ->
            failwith
                $"Use-after-free: native-heap block %O{blockId} was accessed after `NativeMemory.Free` / `Marshal.FreeHGlobal`"

    /// The byte length of `blockId`, fixed when it was allocated. As for the stack pool, a
    /// property of the allocation rather than of its contents. Reports the same
    /// use-after-free failure as any other access to a freed block.
    let blockSize (blockId : NativeMemoryBlockId) (pool : NativeMemoryPool) : int = (getBlock blockId pool).Size

    let tryAddressOf (blockId : NativeMemoryBlockId) (offset : int64) (pool : NativeMemoryPool) : uint64 option =
        match Map.tryFind blockId pool.Blocks, NativeAddressSpace.tryBase blockId pool.Addresses with
        | Some block, Some blockBase when 0L <= offset && offset <= int64 block.Size -> Some (blockBase + uint64 offset)
        | Some _, Some _ -> None
        | None, None -> None
        | Some _, None
        | None, Some _ ->
            failwith
                $"NativeMemoryPool.tryAddressOf: %O{blockId} is live in only one of the pool's blocks and its address space (this is an interpreter bug)"

    let internal checkAddressInvariants (pool : NativeMemoryPool) : unit =
        NativeAddressSpace.checkInvariants pool.Addresses

    let private setBlock
        (blockId : NativeMemoryBlockId)
        (block : MemoryBlock)
        (pool : NativeMemoryPool)
        : NativeMemoryPool
        =
        if not (Map.containsKey blockId pool.Blocks) then
            failwith
                $"NativeMemoryPool.setBlock: %O{blockId} is not a live native-heap block (this is an interpreter bug; the caller should have called `getBlock` first)"

        { pool with
            Blocks = pool.Blocks |> Map.add blockId block
        }

    /// Move `blockId`'s contents to a new block of `byteCount` bytes, as `MemoryBlock.resize` has
    /// them, and free `blockId`. The new block is at a different address whatever its size, so a
    /// pointer into the old one is dangling even where a C library would have left the block where
    /// it was.
    let reallocate
        (blockId : NativeMemoryBlockId)
        (alignment : NativeBlockAlignment)
        (byteCount : int)
        (pool : NativeMemoryPool)
        : NativeMemoryBlockId * NativeMemoryPool
        =
        let contents =
            getBlock blockId pool |> MemoryBlock.resize (string blockId) byteCount

        // Allocated before the old block is freed, so that it cannot be given the old address.
        let newId, pool =
            allocate MemoryBlockInitialization.Uninitialized alignment byteCount pool

        newId, pool |> setBlock newId contents |> free blockId

    let tryFindCellCovering
        (blockId : NativeMemoryBlockId)
        (offset : int)
        (pool : NativeMemoryPool)
        : (int * CliType) option
        =
        MemoryBlock.tryFindCellCovering offset (getBlock blockId pool)

    let tryReadCell (blockId : NativeMemoryBlockId) (offset : int) (pool : NativeMemoryPool) : CliType option =
        MemoryBlock.tryReadCell offset (getBlock blockId pool)

    let internal checkInvariants (blockId : NativeMemoryBlockId) (pool : NativeMemoryPool) : unit =
        MemoryBlock.checkInvariants (string blockId) (getBlock blockId pool)

    let writeCell
        (blockId : NativeMemoryBlockId)
        (offset : int)
        (value : CliType)
        (pool : NativeMemoryPool)
        : NativeMemoryPool
        =
        let block = getBlock blockId pool
        let updated = MemoryBlock.writeCell (string blockId) offset value block
        setBlock blockId updated pool

    let tryReadBytes
        (blockId : NativeMemoryBlockId)
        (offset : int)
        (count : int)
        (pool : NativeMemoryPool)
        : byte[] voption
        =
        MemoryBlock.tryReadBytes (string blockId) offset count (getBlock blockId pool)

    let readBytes (blockId : NativeMemoryBlockId) (offset : int) (count : int) (pool : NativeMemoryPool) : byte[] =
        MemoryBlock.readBytes (string blockId) offset count (getBlock blockId pool)

    /// <see cref="MemoryBlock.readNamedBytes" />.
    let readNamedBytes
        (blockId : NativeMemoryBlockId)
        (offset : int)
        (count : int)
        (pool : NativeMemoryPool)
        : UInt8Source[]
        =
        MemoryBlock.readNamedBytes (string blockId) offset count (getBlock blockId pool)

    let writeBytes
        (blockId : NativeMemoryBlockId)
        (offset : int)
        (bytes : byte[])
        (pool : NativeMemoryPool)
        : NativeMemoryPool
        =
        let block = getBlock blockId pool
        let updated = MemoryBlock.writeBytes (string blockId) offset bytes block
        setBlock blockId updated pool

    let fill
        (blockId : NativeMemoryBlockId)
        (offset : int)
        (count : int)
        (value : byte)
        (pool : NativeMemoryPool)
        : NativeMemoryPool
        =
        let block = getBlock blockId pool
        let updated = MemoryBlock.fill (string blockId) offset count value block
        setBlock blockId updated pool
