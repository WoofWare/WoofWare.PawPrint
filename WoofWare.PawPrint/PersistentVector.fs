namespace WoofWare.PawPrint

open System
open System.Collections
open System.Collections.Generic

/// One level of a `PersistentVector`'s trie. A `Leaf` holds up to 32 elements; a `Branch`
/// holds up to 32 children, and every child of a branch has the same depth, so the leaf
/// holding index `i` is found by consuming five bits of `i` per level from the top.
[<RequireQualifiedAccess>]
type internal PersistentVectorNode<'T> =
    | Leaf of 'T[]
    | Branch of PersistentVectorNode<'T>[]

[<RequireQualifiedAccess>]
module internal PersistentVectorNode =
    /// Bits of the index consumed per level.
    let bits = 5
    /// Fan-out of a node.
    let width = 1 <<< bits
    let mask = width - 1

    /// Builds the trie over `source`. Returns the shift the root is addressed at, which
    /// is `bits` times the number of branch levels: 0 when the root is itself a leaf.
    let ofArray (source : 'T[]) : int * PersistentVectorNode<'T> =
        let n = source.Length

        let leafCount = (n + mask) >>> bits

        let mutable level : PersistentVectorNode<'T>[] =
            Array.init
                leafCount
                (fun leaf ->
                    let start = leaf <<< bits
                    PersistentVectorNode.Leaf (Array.sub source start (min width (n - start)))
                )

        let mutable shift = 0

        while level.Length > 1 do
            let parentCount = (level.Length + mask) >>> bits

            level <-
                Array.init
                    parentCount
                    (fun parent ->
                        let start = parent <<< bits
                        PersistentVectorNode.Branch (Array.sub level start (min width (level.Length - start)))
                    )

            shift <- shift + bits

        if level.Length = 0 then
            0, PersistentVectorNode.Leaf [||]
        else
            shift, level.[0]

    /// `index` must already be known to lie within the vector.
    let rec item (index : int) (shift : int) (node : PersistentVectorNode<'T>) : 'T =
        match node with
        | PersistentVectorNode.Leaf cells -> cells.[index &&& mask]
        | PersistentVectorNode.Branch children -> item index (shift - bits) children.[(index >>> shift) &&& mask]

    /// Copies the path from the root to the leaf holding `index`, sharing every other node
    /// with the input. `index` must already be known to lie within the vector.
    let rec set (index : int) (value : 'T) (shift : int) (node : PersistentVectorNode<'T>) : PersistentVectorNode<'T> =
        match node with
        | PersistentVectorNode.Leaf cells ->
            let cells = Array.copy cells
            cells.[index &&& mask] <- value
            PersistentVectorNode.Leaf cells
        | PersistentVectorNode.Branch children ->
            let child = (index >>> shift) &&& mask
            let children = Array.copy children
            children.[child] <- set index value (shift - bits) children.[child]
            PersistentVectorNode.Branch children

    /// Whether a trie of `length` elements whose root is addressed at `shift` has no room left
    /// under its root.
    let isFull (length : int) (shift : int) : bool =
        // In 64 bits: at the top shift of an `Int32`-length vector the capacity is 2^35, and a
        // 32-bit shift by 35 is a shift by 3.
        int64 length >= (1L <<< (shift + bits))

    /// The leaf whose first element is at `leafStart`, a multiple of `width` known to lie
    /// within the vector.
    let rec leafAt (leafStart : int) (shift : int) (node : PersistentVectorNode<'T>) : 'T[] =
        match node with
        | PersistentVectorNode.Leaf cells -> cells
        | PersistentVectorNode.Branch children ->
            leafAt leafStart (shift - bits) children.[(leafStart >>> shift) &&& mask]

    /// A chain of single-child branches `shift` deep ending in `leaf`.
    let rec pathTo (shift : int) (leaf : PersistentVectorNode<'T>) : PersistentVectorNode<'T> =
        if shift = 0 then
            leaf
        else
            PersistentVectorNode.Branch [| pathTo (shift - bits) leaf |]

    /// `node` with `leaf` as the leaf whose first element is at `leafStart`, a multiple of
    /// `width`: replacing the leaf there, or, where `leafStart` is the first index past every
    /// leaf of `node`, added after them. `leafStart` must lie within what `node` can address at
    /// `shift`. Copies only the path to `leafStart`.
    let rec placeLeaf
        (leafStart : int)
        (leaf : PersistentVectorNode<'T>)
        (shift : int)
        (node : PersistentVectorNode<'T>)
        : PersistentVectorNode<'T>
        =
        match node with
        | PersistentVectorNode.Leaf _ -> leaf
        | PersistentVectorNode.Branch children ->
            let child = (leafStart >>> shift) &&& mask

            if child < children.Length then
                let children = Array.copy children
                children.[child] <- placeLeaf leafStart leaf (shift - bits) children.[child]
                PersistentVectorNode.Branch children
            elif child = children.Length then
                PersistentVectorNode.Branch (Array.append children [| pathTo (shift - bits) leaf |])
            else
                failwith
                    $"PersistentVector: a leaf at %d{leafStart} would leave a gap after the node's %d{children.Length} children (this is a bug in PersistentVector)"

    /// Writes every element, in index order, into `target` starting at `position`; returns
    /// the position after the last element written.
    let rec copyTo (target : 'T[]) (position : int) (node : PersistentVectorNode<'T>) : int =
        match node with
        | PersistentVectorNode.Leaf cells ->
            Array.blit cells 0 target position cells.Length
            position + cells.Length
        | PersistentVectorNode.Branch children -> children |> Array.fold (copyTo target) position

/// An immutable vector with O(log32 n) element read and element replacement, where
/// replacement shares all but the replaced element's root-to-leaf path with the original, and
/// an append that shares all but the rightmost path. That is what a guest array's backing
/// store needs: the heap is a value, so every store into an array produces a new array, and a
/// guest loop that stores into each cell of a 65536-element array must not pay for the whole
/// array on each store. The heap's string storage, which only grows, needs the append too.
///
/// Equality and hashing are structural over the elements, in index order.
[<Sealed>]
type PersistentVector<'T> internal (length : int, shift : int, root : PersistentVectorNode<'T>) =
    member internal _.Shift = shift
    member internal _.Root = root

    member _.Length : int = length
    member _.IsEmpty : bool = length = 0

    member private _.CheckIndex (index : int) : unit =
        if index < 0 || index >= length then
            raise (IndexOutOfRangeException $"index %d{index} is outside the vector's length %d{length}")

    member this.Item
        with get (index : int) : 'T =
            this.CheckIndex index
            PersistentVectorNode.item index shift root

    /// A vector with `value` at `index` and every other element as in this one.
    member this.Set (index : int, value : 'T) : PersistentVector<'T> =
        this.CheckIndex index
        PersistentVector (length, shift, PersistentVectorNode.set index value shift root)

    /// A vector holding this one's elements followed by `values`'s. Copies only the
    /// rightmost path once per leaf it fills or adds, sharing every other node; does not
    /// retain `values`. Raises `ArgumentException` if the result would hold more than
    /// `Array.MaxLength` elements, past which it could not be copied to an array, and so could
    /// not be enumerated.
    member this.Append (values : 'T[]) : PersistentVector<'T> =
        if int64 length + int64 values.Length > int64 Array.MaxLength then
            raise (
                ArgumentException (
                    $"appending %d{values.Length} elements to a vector of %d{length} would exceed Array.MaxLength elements",
                    nameof values
                )
            )

        let width = PersistentVectorNode.width
        let mutable length = length
        let mutable shift = shift
        let mutable root = root
        let mutable taken = 0

        // Fill the last leaf, if it has room, so that every leaf but the last stays full,
        // which is what `item`'s bit arithmetic needs.
        let partial = length &&& PersistentVectorNode.mask

        if partial <> 0 && values.Length > 0 then
            let leafStart = length - partial
            let existing = PersistentVectorNode.leafAt leafStart shift root
            taken <- min (width - partial) values.Length

            let leaf =
                PersistentVectorNode.Leaf (Array.append existing (Array.sub values 0 taken))

            root <- PersistentVectorNode.placeLeaf leafStart leaf shift root
            length <- length + taken

        while taken < values.Length do
            let count = min width (values.Length - taken)
            let leaf = PersistentVectorNode.Leaf (Array.sub values taken count)

            if length = 0 then
                root <- leaf
            elif PersistentVectorNode.isFull length shift then
                // The root is full: it becomes the first child of a root one level higher.
                root <- PersistentVectorNode.Branch [| root ; PersistentVectorNode.pathTo shift leaf |]
                shift <- shift + PersistentVectorNode.bits
            else
                root <- PersistentVectorNode.placeLeaf length leaf shift root

            length <- length + count
            taken <- taken + count

        PersistentVector (length, shift, root)

    member _.ToArray () : 'T[] =
        let target = Array.zeroCreate length
        let written = PersistentVectorNode.copyTo target 0 root

        if written <> length then
            failwith
                $"PersistentVector of length %d{length} holds %d{written} elements (this is a bug in PersistentVector)"

        target

    override this.Equals (other : obj) : bool =
        match other with
        | :? PersistentVector<'T> as other ->
            length = other.Length
            && Seq.forall2 (fun (a : 'T) (b : 'T) -> EqualityComparer<'T>.Default.Equals (a, b)) this other
        | _ -> false

    override this.GetHashCode () : int =
        let mutable hash = HashCode ()
        hash.Add length

        for element in this do
            hash.Add (element, EqualityComparer<'T>.Default)

        hash.ToHashCode ()

    interface IEquatable<PersistentVector<'T>> with
        member this.Equals (other : PersistentVector<'T>) : bool = this.Equals (other :> obj)

    interface IEnumerable<'T> with
        member this.GetEnumerator () : IEnumerator<'T> =
            (this.ToArray () :> IEnumerable<'T>).GetEnumerator ()

    interface IEnumerable with
        member this.GetEnumerator () : IEnumerator =
            (this.ToArray () :> IEnumerable).GetEnumerator ()

[<RequireQualifiedAccess>]
module PersistentVector =
    let empty<'T> : PersistentVector<'T> =
        PersistentVector<'T> (0, 0, PersistentVectorNode.Leaf [||])

    /// The vector holding `source`'s elements. Does not retain `source`.
    let ofArray (source : 'T[]) : PersistentVector<'T> =
        let shift, root = PersistentVectorNode.ofArray source
        PersistentVector (source.Length, shift, root)

    let ofSeq (source : seq<'T>) : PersistentVector<'T> = ofArray (Seq.toArray source)

    /// The vector of length `length` whose element at `i` is `f i`, with `f` called once per
    /// index in increasing order.
    let init (length : int) (f : int -> 'T) : PersistentVector<'T> = ofArray (Array.init length f)

    let length (v : PersistentVector<'T>) : int = v.Length

    let isEmpty (v : PersistentVector<'T>) : bool = v.IsEmpty

    /// Raises `IndexOutOfRangeException` when `index` is not within the vector.
    let item (index : int) (v : PersistentVector<'T>) : 'T = v.[index]

    /// A vector with `value` at `index` and every other element as in `v`. Raises
    /// `IndexOutOfRangeException` when `index` is not within the vector.
    let set (index : int) (value : 'T) (v : PersistentVector<'T>) : PersistentVector<'T> = v.Set (index, value)

    /// The vector holding `v`'s elements followed by `values`'s; see `PersistentVector.Append`.
    let append (values : 'T[]) (v : PersistentVector<'T>) : PersistentVector<'T> = v.Append values

    let toArray (v : PersistentVector<'T>) : 'T[] = v.ToArray ()

    let toSeq (v : PersistentVector<'T>) : seq<'T> = v :> seq<'T>
