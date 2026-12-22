namespace WoofWare.PawPrint.Test

open System
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// A block of a memory pool agrees with a model which looks at every cell on every operation, and
/// the cost of an operation does not grow with the number of cells in the block.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestMemoryPoolModel =

    let private config : Config = Config.QuickThrowOnFailure.WithMaxTest 500

    let private blockLength : int = 32

    /// What a store of a typed cell stores.
    [<RequireQualifiedAccess>]
    type private Value =
        /// An integer as wide as its little-endian image.
        | Bytes of byte[]
        /// A native int which has no byte image.
        | Handle of int

    type private Op =
        | WriteCell of offset : int * Value
        | WriteBytes of offset : int * byte[]
        | Fill of offset : int * count : int * byte

    /// Where the bytes of the model come from. Every offset covered by neither reads as 0xCD.
    type private Model =
        {
            /// Unordered.
            Cells : (int * Value) list
            Bytes : Map<int, byte>
        }

    [<RequireQualifiedAccess>]
    type private Shape =
        | ReplacesOneCellExactly
        | EvictsSeveralCells
        | EvictsNothing
        | CutsHead
        | CutsTail
        | CutsBothEndsOfOneCell
        | EvictsOverlayByte
        | RefusesStoreOverPartOfHandle
        | RefusesBytesIntoHandle
        | EditsCellInPlace
        | EmptyRangeInsideCell

    let private widthOf (value : Value) : int =
        match value with
        | Value.Bytes bytes -> bytes.Length
        | Value.Handle _ -> 8

    let private cellOf (value : Value) : CliType =
        match value with
        | Value.Handle n -> CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.FieldHandlePtr (int64 n)))
        | Value.Bytes bytes ->
            match bytes.Length with
            | 1 -> CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim bytes.[0]))
            | 2 -> CliType.Numeric (CliNumericType.Int16 (GuestBytes.ToInt16 (bytes, 0)))
            | 4 -> CliType.Numeric (CliNumericType.Int32 (GuestBytes.ToInt32 (bytes, 0)))
            | 8 -> CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim (GuestBytes.ToInt64 (bytes, 0))))
            | other -> failwith $"no primitive cell is %d{other} bytes wide"

    let private intersects (offset : int) (count : int) (cellOffset : int, value : Value) : bool =
        count > 0 && cellOffset < offset + count && offset < cellOffset + widthOf value

    /// `Error` holds the offset of the cell on whose account the operation is refused.
    let private evict (offset : int) (count : int) (model : Model) : Result<Model, int> =
        let inRange (i : int) : bool = i >= offset && i < offset + count
        let hit, kept = model.Cells |> List.partition (intersects offset count)

        // The bytes a cell leaves behind, or `None` for a handle not wholly replaced.
        let remains (cellOffset : int, value : Value) : (int * byte) list option =
            let outside =
                [ cellOffset .. cellOffset + widthOf value - 1 ] |> List.filter (inRange >> not)

            match value with
            | Value.Bytes bytes -> outside |> List.map (fun i -> i, bytes.[i - cellOffset]) |> Some
            | Value.Handle _ -> if outside.IsEmpty then Some [] else None

        match hit |> List.filter (remains >> Option.isNone) with
        | [] ->
            let bytes = model.Bytes |> Map.filter (fun i _ -> not (inRange i))

            let bytes =
                (bytes, hit |> List.choose remains |> List.concat)
                ||> List.fold (fun bytes (i, b) -> Map.add i b bytes)

            Ok
                {
                    Cells = kept
                    Bytes = bytes
                }
        | refused -> refused |> List.map fst |> List.min |> Error

    let private stepModel (op : Op) (model : Model) : Result<Model, int> =
        match op with
        | Op.WriteCell (offset, value) ->
            evict offset (widthOf value) model
            |> Result.map (fun model ->
                { model with
                    Cells = (offset, value) :: model.Cells
                }
            )
        | Op.Fill (offset, count, value) ->
            evict offset count model
            |> Result.map (fun model ->
                { model with
                    Bytes =
                        (model.Bytes, [ offset .. offset + count - 1 ])
                        ||> List.fold (fun bytes i -> Map.add i value bytes)
                }
            )
        | Op.WriteBytes (offset, written) ->
            let handles =
                model.Cells
                |> List.filter (fun (cellOffset, value) ->
                    match value with
                    | Value.Handle _ -> intersects offset written.Length (cellOffset, value)
                    | Value.Bytes _ -> false
                )

            if not handles.IsEmpty then
                handles |> List.map fst |> List.min |> Error
            else

            ((model, List.indexed (List.ofArray written))
             ||> List.fold (fun model (i, b) ->
                 let at = offset + i

                 match model.Cells |> List.tryFind (intersects at 1) with
                 | None ->
                     { model with
                         Bytes = Map.add at b model.Bytes
                     }
                 | Some (cellOffset, _) ->
                     { model with
                         Cells =
                             model.Cells
                             |> List.map (fun (o, value) ->
                                 match value with
                                 | Value.Bytes bytes when o = cellOffset ->
                                     o, Value.Bytes (Array.updateAt (at - o) b bytes)
                                 | _ -> o, value
                             )
                     }
             ))
            |> Ok

    let private genBytes (count : int) : Gen<byte[]> =
        Gen.arrayOfLength count (Gen.choose (0, 255) |> Gen.map byte)

    let private genOp : Gen<Op> =
        let genCell =
            gen {
                let! value =
                    Gen.frequency
                        [
                            4, Gen.elements [ 1 ; 2 ; 4 ; 8 ] |> Gen.bind genBytes |> Gen.map Value.Bytes
                            1, Gen.choose (1, 1000) |> Gen.map Value.Handle
                        ]

                let! offset = Gen.choose (0, blockLength - widthOf value)
                return Op.WriteCell (offset, value)
            }

        let genRange =
            gen {
                let! offset = Gen.choose (0, blockLength)
                let! count = Gen.choose (0, min 12 (blockLength - offset))
                return offset, count
            }

        let genWriteBytes =
            gen {
                let! offset, count = genRange
                let! bytes = genBytes count
                return Op.WriteBytes (offset, bytes)
            }

        let genFill =
            gen {
                let! offset, count = genRange
                let! value = Gen.choose (0, 255)
                return Op.Fill (offset, count, byte value)
            }

        Gen.frequency [ 5, genCell ; 1, genWriteBytes ; 1, genFill ]

    let private step (block : StackMemoryBlockId) (op : Op) (pool : StackMemoryPool) : StackMemoryPool =
        match op with
        | Op.WriteCell (offset, value) -> StackMemoryPool.writeCell block offset (cellOf value) pool
        | Op.WriteBytes (offset, bytes) -> StackMemoryPool.writeBytes block offset bytes pool
        | Op.Fill (offset, count, value) -> StackMemoryPool.fill block offset count value pool

    let private shouldAgree (block : StackMemoryBlockId) (model : Model) (pool : StackMemoryPool) : unit =
        StackMemoryPool.checkInvariants block pool

        for at in -1 .. blockLength do
            let covering = model.Cells |> List.filter (intersects at 1) |> List.tryExactlyOne

            StackMemoryPool.tryFindCellCovering block at pool
            |> shouldEqual (covering |> Option.map (fun (o, value) -> o, cellOf value))

            StackMemoryPool.tryReadCell block at pool
            |> shouldEqual (
                match covering with
                | Some (o, value) when o = at -> Some (cellOf value)
                | _ -> None
            )

            let expected =
                if at < 0 || at >= blockLength then
                    ValueNone
                else
                    match covering with
                    | Some (_, Value.Handle _) -> ValueNone
                    | Some (o, Value.Bytes bytes) -> ValueSome [| bytes.[at - o] |]
                    | None -> ValueSome [| model.Bytes |> Map.tryFind at |> Option.defaultValue 0xCDuy |]

            StackMemoryPool.tryReadBytes block at 1 pool |> shouldEqual expected

    let private coverShapes (cover : Shape -> unit) (op : Op) (model : Model) (refused : bool) : unit =
        let evicting (offset : int) (count : int) : unit =
            let hit = model.Cells |> List.filter (intersects offset count)

            let cutsHead (o : int, _ : Value) = o < offset
            let cutsTail (o : int, value : Value) = o + widthOf value > offset + count

            if refused then
                cover Shape.RefusesStoreOverPartOfHandle
            elif count = 0 then
                if model.Cells |> List.exists (fun (o, v) -> o < offset && offset < o + widthOf v) then
                    cover Shape.EmptyRangeInsideCell
            else
                match hit with
                | [] -> cover Shape.EvictsNothing
                | [ o, v ] when o = offset && widthOf v = count -> cover Shape.ReplacesOneCellExactly
                | [ _ ] -> ()
                | _ -> cover Shape.EvictsSeveralCells

                if hit |> List.exists (fun c -> cutsHead c && cutsTail c) then
                    cover Shape.CutsBothEndsOfOneCell

                if hit |> List.exists cutsHead then
                    cover Shape.CutsHead

                if hit |> List.exists cutsTail then
                    cover Shape.CutsTail

                if model.Bytes |> Map.exists (fun i _ -> i >= offset && i < offset + count) then
                    cover Shape.EvictsOverlayByte

        match op with
        | Op.WriteCell (offset, value) -> evicting offset (widthOf value)
        | Op.Fill (offset, count, _) -> evicting offset count
        | Op.WriteBytes (offset, bytes) ->
            if refused then
                cover Shape.RefusesBytesIntoHandle
            elif model.Cells |> List.exists (intersects offset bytes.Length) then
                cover Shape.EditsCellInPlace

    [<Test>]
    let ``A block agrees with a model that looks at every cell`` () : unit =
        let property (cover : Shape -> unit) (ops : Op list) : unit =
            let block, pool =
                StackMemoryPool.allocate MemoryBlockInitialization.Uninitialized blockLength StackMemoryPool.empty

            let start =
                {
                    Cells = []
                    Bytes = Map.empty
                }

            let history =
                ((start, pool), ops)
                ||> List.scan (fun (model, pool) op ->
                    let next = stepModel op model
                    coverShapes cover op model (Result.isError next)

                    match next with
                    | Ok next -> next, step block op pool
                    | Error refusedAt ->
                        let ex = Assert.Throws<Exception> (fun () -> step block op pool |> ignore)
                        // The offset ends the word: "at offset 1 " is not a prefix of "at offset 12 ".
                        let named =
                            match op with
                            | Op.WriteBytes _ -> $"at offset %d{refusedAt} in"
                            | Op.WriteCell _
                            | Op.Fill _ -> $"only part of the cell at %d{refusedAt} (size"

                        ex.Message |> shouldContainText named
                        model, pool
                )

            // Compared once every operation has run, so that this also says no operation changed
            // the pool it was given.
            for model, pool in history do
                shouldAgree block model pool

            // Pools are equal exactly when they hold the same things, however they came to.
            let contents (model : Model) = Set.ofList model.Cells, model.Bytes

            for (model, pool), (nextModel, nextPool) in List.pairwise history do
                (pool = nextPool) |> shouldEqual (contents model = contents nextModel)

            let model, pool = List.last history

            let rebuilt =
                let _, fresh =
                    StackMemoryPool.allocate MemoryBlockInitialization.Uninitialized blockLength StackMemoryPool.empty

                let withCells =
                    (fresh, Set.ofList model.Cells)
                    ||> Set.fold (fun pool (offset, value) ->
                        StackMemoryPool.writeCell block offset (cellOf value) pool
                    )

                (withCells, model.Bytes)
                ||> Map.fold (fun pool offset b -> StackMemoryPool.writeBytes block offset [| b |] pool)

            rebuilt |> shouldEqual pool
            hash rebuilt |> shouldEqual (hash pool)

        let coverage = CoverageSample.check config (Arb.fromGen (Gen.listOf genOp)) property

        let shapes =
            [
                Shape.ReplacesOneCellExactly
                Shape.EvictsSeveralCells
                Shape.EvictsNothing
                Shape.CutsHead
                Shape.CutsTail
                Shape.CutsBothEndsOfOneCell
                Shape.EvictsOverlayByte
                Shape.RefusesStoreOverPartOfHandle
                Shape.RefusesBytesIntoHandle
                Shape.EditsCellInPlace
                Shape.EmptyRangeInsideCell
            ]
            |> List.map (fun shape -> shape, coverage.Count shape)

        for shape, count in shapes do
            if count < 50 then
                failwith $"The generator reached %A{shape} only %d{count} times: %A{shapes}"

    let private wideBlockCells : int = 2000

    /// A block of `wideBlockCells` two-byte cells, with no gap.
    let private wideBlock : Lazy<StackMemoryBlockId * StackMemoryPool> =
        lazy
            let block, pool =
                StackMemoryPool.allocate
                    MemoryBlockInitialization.ZeroInitialized
                    (2 * wideBlockCells)
                    StackMemoryPool.empty

            let pool =
                (pool, [ 0 .. wideBlockCells - 1 ])
                ||> List.fold (fun pool i ->
                    StackMemoryPool.writeCell block (2 * i) (CliType.Numeric (CliNumericType.Int16 (int16 i))) pool
                )

            block, pool

    let private allocatedBy (f : unit -> unit) : int64 =
        // Once first, so that what is allocated on a first call only is not counted.
        f ()
        let before = GC.GetAllocatedBytesForCurrentThread ()
        f ()
        GC.GetAllocatedBytesForCurrentThread () - before

    [<TestCase "writeCell">]
    [<TestCase "writeBytes">]
    [<TestCase "fill">]
    [<TestCase "tryFindCellCovering">]
    [<TestCase "tryReadCell">]
    [<TestCase "readBytes">]
    [<TestCase "tryReadBytes">]
    let ``An operation on a few bytes does not visit every cell of the block`` (operation : string) : unit =
        let block, pool = wideBlock.Force ()

        let run (offset : int) : unit =
            match operation with
            | "writeCell" ->
                StackMemoryPool.writeCell block offset (CliType.Numeric (CliNumericType.Int16 -1s)) pool
                |> ignore
            | "writeBytes" -> StackMemoryPool.writeBytes block offset [| 0xFFuy ; 0xFFuy |] pool |> ignore
            | "fill" -> StackMemoryPool.fill block offset 2 0xFFuy pool |> ignore
            | "tryFindCellCovering" -> StackMemoryPool.tryFindCellCovering block offset pool |> ignore
            | "tryReadCell" -> StackMemoryPool.tryReadCell block offset pool |> ignore
            | "readBytes" -> StackMemoryPool.readBytes block offset 2 pool |> ignore
            | "tryReadBytes" -> StackMemoryPool.tryReadBytes block offset 2 pool |> ignore
            | other -> failwith $"no operation is called %s{other}"

        // Allocation rather than time, so that the answer does not depend on how busy the machine
        // is. Visiting a cell allocates at least the enumerator's or the filter's node for it.
        for cell in [ 0 ; wideBlockCells / 2 ; wideBlockCells - 1 ] do
            let allocated = allocatedBy (fun () -> run (2 * cell))

            if allocated > 8L * int64 wideBlockCells then
                failwith $"%s{operation} at cell %d{cell} of %d{wideBlockCells} allocated %d{allocated} bytes"
