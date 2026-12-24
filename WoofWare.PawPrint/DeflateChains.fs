namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable
open System.Runtime.InteropServices

/// Which positions in the window of zlib-ng's compressor have been indexed by the four bytes there. An immutable value.
/// Position 0 also stands for there being none.
type internal DeflateChains =
    private
        {
            /// The latest position indexed under each hash.
            Heads : ImmutableArray<uint16>
            /// What `Heads` had for its hash before each position was indexed. A position's place is itself modulo the
            /// window's size.
            Previous : ImmutableArray<uint16>
        }

    static member Empty (windowSize : int) : DeflateChains =
        let zeros (count : int) : ImmutableArray<uint16> =
            ImmutableCollectionsMarshal.AsImmutableArray (Array.zeroCreate<uint16> count)

        {
            Heads = zeros 65536
            Previous = zeros windowSize
        }

/// A copy of `chains` to be changed, over the positions of `window`, whose bytes it reads as they are at the time of each
/// call. (`insert_string.c`, `slide_hash_c.c`)
[<Sealed>]
type internal DeflateChainsBuilder (chains : DeflateChains, window : byte[]) =
    let heads = chains.Heads.AsSpan().ToArray ()
    let previous = chains.Previous.AsSpan().ToArray ()

    /// Indexes `position` by the four bytes from there. The position that was the latest with their hash.
    member _.Insert (position : int) : int =
        let bytes =
            BinaryPrimitives.ReadUInt32LittleEndian (ReadOnlySpan<byte> (window, position, 4))

        let hash = int<uint32> ((bytes * 2654435761u) >>> 16)
        let head = heads.[hash]

        if int<uint16> head <> position then
            previous.[position &&& (previous.Length - 1)] <- head
            heads.[hash] <- uint16<int> position

        int<uint16> head

    /// The position that was the latest with the same hash when `position` was indexed.
    member _.Before (position : int) : int =
        int<uint16> previous.[position &&& (previous.Length - 1)]

    /// Follows the upper half of the window as it moves down over the lower.
    member _.Slide () : unit =
        let slide (positions : uint16[]) : unit =
            for i = 0 to positions.Length - 1 do
                positions.[i] <- uint16<int> (max 0 (int<uint16> positions.[i] - previous.Length))

        slide heads
        slide previous

    /// Makes every position one that has not been indexed.
    member _.Clear () : unit = Array.Clear heads

    /// The chains as they are now. This must not be used again.
    member _.Build () : DeflateChains =
        {
            Heads = ImmutableCollectionsMarshal.AsImmutableArray heads
            Previous = ImmutableCollectionsMarshal.AsImmutableArray previous
        }
