namespace WoofWare.PawPrint

open System
open System.Collections.Immutable

/// A Huffman code to write with. Symbol `i` is written as the low `Lengths.[i]` bits of `Bits.[i]`, lowest first, and has
/// no code if that is 0.
type internal DeflateCodeBook =
    {
        Lengths : ImmutableArray<int>
        Bits : ImmutableArray<int>
    }

/// One symbol of a dynamic block's description of its codes, and the extra bits that follow it.
[<Struct>]
type internal CodeLengthSymbol =
    {
        Symbol : int
        Extra : int
        ExtraBits : int
    }

/// The codes made for one block, and all that its header says of them.
type internal DynamicCodes =
    {
        Literals : DeflateCodeBook
        /// How many literal and length symbols the header describes.
        LiteralCount : int
        Distances : DeflateCodeBook
        /// How many distance symbols the header describes.
        DistanceCount : int
        CodeLengths : DeflateCodeBook
        /// How many lengths of `CodeLengths` the header gives, in `DeflateFormat.codeLengthOrder`.
        CodeLengthCount : int
        /// The lengths of `Literals` and then those of `Distances`.
        Description : ImmutableArray<CodeLengthSymbol>
        /// The length of the header after its first three bits, and of the block's symbols with their extra bits.
        BitCount : int64
    }

/// The Huffman codes that zlib-ng 2.2.5 gives a block (`trees.c`).
[<RequireQualifiedAccess>]
module internal DeflateHuffman =
    /// How many literal and length symbols a block may use.
    [<Literal>]
    let LiteralSymbols = 286

    /// How many distance symbols a block may use.
    [<Literal>]
    let DistanceSymbols = 30

    [<Literal>]
    let private MaxCodeLength = 15

    [<Literal>]
    let private MaxCodeLengthCodeLength = 7

    /// The lengths of an optimal code for symbols that occur `frequencies` times, none longer than `maxLength`, and the
    /// last symbol that has one. At least two symbols are given a code, whether or not they occur.
    ///
    /// There are many optimal codes. This is the one that zlib-ng finds.
    let codeLengths (maxLength : int) (frequencies : ImmutableArray<int>) : ImmutableArray<int> * int =
        let symbols = frequencies.Length
        // The tree's nodes: the symbols, and then each node that joins two others.
        let frequency = Array.zeroCreate<int> (2 * symbols)
        frequencies.CopyTo frequency
        let depth = Array.zeroCreate<int> (2 * symbols)
        let parent = Array.zeroCreate<int> (2 * symbols)

        // From 1 to `heapLength`, a heap of the nodes not yet joined, least frequent first. From `sortedFrom` on, those that
        // have been, most frequent first.
        let heap = Array.zeroCreate<int> (2 * symbols + 1)
        let mutable heapLength = 0
        let mutable sortedFrom = heap.Length
        let mutable lastSymbol = -1

        for symbol = 0 to symbols - 1 do
            if frequency.[symbol] <> 0 then
                heapLength <- heapLength + 1
                heap.[heapLength] <- symbol
                lastSymbol <- symbol

        while heapLength < 2 do
            let symbol =
                if lastSymbol < 2 then
                    lastSymbol <- lastSymbol + 1
                    lastSymbol
                else
                    0

            frequency.[symbol] <- 1
            heapLength <- heapLength + 1
            heap.[heapLength] <- symbol

        let precedes (left : int) (right : int) : bool =
            frequency.[left] < frequency.[right]
            || (frequency.[left] = frequency.[right] && depth.[left] <= depth.[right])

        let siftDown (from : int) : unit =
            let node = heap.[from]
            let mutable hole = from
            let mutable child = 2 * from
            let mutable settled = false

            while not settled && child <= heapLength do
                if child < heapLength && precedes heap.[child + 1] heap.[child] then
                    child <- child + 1

                if precedes node heap.[child] then
                    settled <- true
                else
                    heap.[hole] <- heap.[child]
                    hole <- child
                    child <- 2 * child

            heap.[hole] <- node

        for i = heapLength / 2 downto 1 do
            siftDown i

        let mutable joined = symbols

        while heapLength >= 2 do
            let least = heap.[1]
            heap.[1] <- heap.[heapLength]
            heapLength <- heapLength - 1
            siftDown 1
            let next = heap.[1]

            sortedFrom <- sortedFrom - 2
            heap.[sortedFrom + 1] <- least
            heap.[sortedFrom] <- next

            frequency.[joined] <- frequency.[least] + frequency.[next]
            depth.[joined] <- max depth.[least] depth.[next] + 1
            parent.[least] <- joined
            parent.[next] <- joined
            heap.[1] <- joined
            joined <- joined + 1
            siftDown 1

        // The root is the last node made, and has length 0. Every other node comes after its parent.
        let lengths = Array.zeroCreate<int> (2 * symbols)
        let ofLength = Array.zeroCreate<int> (maxLength + 1)
        let mutable tooLong = 0

        for i = sortedFrom to heap.Length - 1 do
            let node = heap.[i]
            let length = lengths.[parent.[node]] + 1

            if length > maxLength then
                tooLong <- tooLong + 1

            let length = min length maxLength
            lengths.[node] <- length

            if node < symbols then
                ofLength.[length] <- ofLength.[length] + 1

        if tooLong > 0 then
            // Each step moves one symbol of the longest length that can grow down by one, to make room beside it for one that
            // was too long.
            while tooLong > 0 do
                let mutable length = maxLength - 1

                while ofLength.[length] = 0 do
                    length <- length - 1

                ofLength.[length] <- ofLength.[length] - 1
                ofLength.[length + 1] <- ofLength.[length + 1] + 2
                ofLength.[maxLength] <- ofLength.[maxLength] - 1
                tooLong <- tooLong - 2

            // The lengths are given out again, the longest to the least frequent.
            let mutable i = heap.Length

            for length = maxLength downto 1 do
                let mutable left = ofLength.[length]

                while left > 0 do
                    i <- i - 1

                    if heap.[i] < symbols then
                        lengths.[heap.[i]] <- length
                        left <- left - 1

        ImmutableArray.Create<int> (lengths, 0, symbols), lastSymbol

    /// The canonical code (RFC 1951 section 3.2.2) with `lengths`.
    let codeBook (lengths : ImmutableArray<int>) : DeflateCodeBook =
        let ofLength = Array.zeroCreate<int> (MaxCodeLength + 1)

        for length in lengths do
            if length > 0 then
                ofLength.[length] <- ofLength.[length] + 1

        let next = Array.zeroCreate<int> (MaxCodeLength + 1)

        for length = 2 to MaxCodeLength do
            next.[length] <- (next.[length - 1] + ofLength.[length - 1]) <<< 1

        let bits = ImmutableArray.CreateBuilder<int> lengths.Length

        for length in lengths do
            let mutable reversed = 0

            if length > 0 then
                let code = next.[length]
                next.[length] <- code + 1

                for i = 0 to length - 1 do
                    reversed <- reversed ||| (((code >>> i) &&& 1) <<< (length - 1 - i))

            bits.Add reversed

        {
            Lengths = lengths
            Bits = bits.MoveToImmutable ()
        }

    /// The code of RFC 1951 section 3.2.6 for literals and lengths.
    let fixedLiterals : DeflateCodeBook = codeBook DeflateFormat.fixedLiteralLengths

    /// The code of RFC 1951 section 3.2.6 for distances.
    let fixedDistances : DeflateCodeBook =
        Seq.replicate DeflateFormat.distanceCodes.Length 5
        |> ImmutableArray.CreateRange
        |> codeBook

    /// The length of a block's symbols, with their extra bits.
    let symbolBits
        (literalFrequencies : ImmutableArray<int>)
        (literals : DeflateCodeBook)
        (distanceFrequencies : ImmutableArray<int>)
        (distances : DeflateCodeBook)
        : int64
        =
        let mutable total = 0L

        for symbol = 0 to literalFrequencies.Length - 1 do
            let extra =
                if symbol <= DeflateFormat.EndOfBlock then
                    0
                else
                    let struct (_, extra) =
                        DeflateFormat.lengthCodes.[symbol - DeflateFormat.EndOfBlock - 1]

                    extra

            total <-
                total
                + int64<int> literalFrequencies.[symbol]
                  * int64<int> (literals.Lengths.[symbol] + extra)

        for symbol = 0 to distanceFrequencies.Length - 1 do
            let struct (_, extra) = DeflateFormat.distanceCodes.[symbol]

            total <-
                total
                + int64<int> distanceFrequencies.[symbol]
                  * int64<int> (distances.Lengths.[symbol] + extra)

        total

    /// The symbols that say what the first `count` of `lengths` are.
    let private describe (lengths : ImmutableArray<int>) (count : int) (into : ResizeArray<CodeLengthSymbol>) : unit =
        let add (symbol : int) (extra : int) (extraBits : int) : unit =
            into.Add
                {
                    Symbol = symbol
                    Extra = extra
                    ExtraBits = extraBits
                }

        /// The longest and shortest repeat to look for, once a length equal to `previous` or not is followed by `next`.
        let limits (previous : int) (next : int) : struct (int * int) =
            if next = 0 then struct (138, 3)
            elif next = previous then struct (6, 3)
            else struct (7, 4)

        let mutable previous = -1
        let mutable repeats = 0
        let struct (longest, shortest) = limits -1 lengths.[0]
        let mutable longest = longest
        let mutable shortest = shortest

        for i = 0 to count - 1 do
            let current = lengths.[i]
            let next = if i + 1 < count then lengths.[i + 1] else -1
            repeats <- repeats + 1

            if repeats >= longest || current <> next then
                if repeats < shortest then
                    for _ = 1 to repeats do
                        add current 0 0
                elif current <> 0 then
                    if current <> previous then
                        add current 0 0
                        repeats <- repeats - 1

                    add 16 (repeats - 3) 2
                elif repeats <= 10 then
                    add 17 (repeats - 3) 3
                else
                    add 18 (repeats - 11) 7

                repeats <- 0
                previous <- current
                let struct (nextLongest, nextShortest) = limits current next
                longest <- nextLongest
                shortest <- nextShortest

    /// The codes for a block whose symbols occur so often.
    let dynamicCodes
        (literalFrequencies : ImmutableArray<int>)
        (distanceFrequencies : ImmutableArray<int>)
        : DynamicCodes
        =
        let literalLengths, lastLiteral = codeLengths MaxCodeLength literalFrequencies
        let distanceLengths, lastDistance = codeLengths MaxCodeLength distanceFrequencies
        let description = ResizeArray<CodeLengthSymbol> ()
        describe literalLengths (lastLiteral + 1) description
        describe distanceLengths (lastDistance + 1) description

        let codeLengthFrequencies =
            Array.zeroCreate<int> DeflateFormat.codeLengthOrder.Length

        for symbol in description do
            codeLengthFrequencies.[symbol.Symbol] <- codeLengthFrequencies.[symbol.Symbol] + 1

        let codeLengthLengths, _ =
            codeLengths MaxCodeLengthCodeLength (ImmutableArray.CreateRange codeLengthFrequencies)

        // The format cannot give fewer than four.
        let mutable codeLengthCount = DeflateFormat.codeLengthOrder.Length

        while codeLengthCount > 4
              && codeLengthLengths.[DeflateFormat.codeLengthOrder.[codeLengthCount - 1]] = 0 do
            codeLengthCount <- codeLengthCount - 1

        let literals = codeBook literalLengths
        let distances = codeBook distanceLengths

        let descriptionBits =
            description
            |> Seq.sumBy (fun symbol -> int64<int> (codeLengthLengths.[symbol.Symbol] + symbol.ExtraBits))

        {
            Literals = literals
            LiteralCount = lastLiteral + 1
            Distances = distances
            DistanceCount = lastDistance + 1
            CodeLengths = codeBook codeLengthLengths
            CodeLengthCount = codeLengthCount
            Description = description.ToImmutableArray ()
            BitCount =
                symbolBits literalFrequencies literals distanceFrequencies distances
                + descriptionBits
                + 3L * int64<int> codeLengthCount
                + 14L
        }
