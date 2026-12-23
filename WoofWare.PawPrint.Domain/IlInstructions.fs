namespace WoofWare.PawPrint

open System
open System.Collections
open System.Collections.Generic
open System.Collections.Immutable

/// Goes through `ops` in order, giving each with its offset, which `offsets` holds at the same index.
[<Sealed>]
type private IlInstructionsEnumerator (ops : ImmutableArray<IlOp>, offsets : ImmutableArray<int>) =
    // The interpreter scans a body at every call of an `[Intrinsic]` method, so this is all that
    // enumerating one allocates.
    let mutable index = -1

    member private _.Here : struct (IlOp * int) = struct (ops.[index], offsets.[index])

    interface IEnumerator<struct (IlOp * int)> with
        member this.Current : struct (IlOp * int) = this.Here

    interface IEnumerator with
        member this.Current : obj = box this.Here

        member _.MoveNext () : bool =
            if index < ops.Length then
                index <- index + 1

            index < ops.Length

        member _.Reset () : unit = index <- -1

    interface IDisposable with
        member _.Dispose () : unit = ()

/// <summary>
/// The instructions of a method body, laid out one after another from offset 0: each starts where the
/// bytes of the one before it end (<c>IlOp.NumberOfBytes</c>).
/// </summary>
/// <remarks>
/// Branch targets, exception regions and program counters all name an instruction by its offset, and
/// so do the lookups here. To enumerate this is to read the body from the start: it gives each
/// instruction with its offset.
/// </remarks>
[<Sealed ; NoEquality ; NoComparison>]
type IlInstructions private (ops : ImmutableArray<IlOp>, offsets : ImmutableArray<int>) =
    // `offsets.[i]` is where `ops.[i]` starts. No instruction is empty, so the offsets ascend, and
    // can be searched.

    /// `ops`, in order from offset 0. Fails if they take more bytes than the largest offset.
    static member ofOps (ops : IlOp seq) : IlInstructions =
        let ops = ImmutableArray.CreateRange ops
        let offsets = ImmutableArray.CreateBuilder<int> ops.Length
        let mutable offset = 0

        for op in ops do
            offsets.Add offset
            let next = int64 offset + int64 (IlOp.NumberOfBytes op)

            if next > int64 Int32.MaxValue then
                failwith
                    $"The instructions of a method body run past the largest offset, %d{Int32.MaxValue}: %O{op}, at offset %d{offset}, ends at %d{next}"

            offset <- int next

        IlInstructions (ops, offsets.MoveToImmutable ())

    /// The instruction that starts at `offset`, if one does.
    member _.TryAtOffset (offset : int) : IlOp voption =
        let index = offsets.BinarySearch offset
        if index >= 0 then ValueSome ops.[index] else ValueNone

    /// Whether an instruction starts at `offset`.
    member this.HasOffset (offset : int) : bool = (this.TryAtOffset offset).IsSome

    /// The instruction that starts at `offset`. Fails if none does.
    member this.AtOffset (offset : int) : IlOp =
        match this.TryAtOffset offset with
        | ValueSome op -> op
        | ValueNone -> failwith $"No instruction of this method body starts at offset %d{offset}"

    /// The offset of the last instruction. Fails if there are no instructions.
    member _.LastOffset : int =
        if offsets.IsEmpty then
            failwith "This method body has no instructions, so none is the last"

        offsets.[offsets.Length - 1]

    interface IEnumerable<struct (IlOp * int)> with
        member _.GetEnumerator () : IEnumerator<struct (IlOp * int)> =
            new IlInstructionsEnumerator (ops, offsets) :> IEnumerator<struct (IlOp * int)>

    interface IEnumerable with
        member this.GetEnumerator () : IEnumerator =
            (this :> IEnumerable<struct (IlOp * int)>).GetEnumerator () :> IEnumerator
