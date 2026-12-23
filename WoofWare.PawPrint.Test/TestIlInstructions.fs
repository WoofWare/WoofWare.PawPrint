namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `IlInstructions` answers as a list of instructions with their offsets does, and as a map from
/// offset to instruction made from that list.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestIlInstructions =

    /// How an offset stands to the instructions laid out around it.
    [<RequireQualifiedAccess>]
    type private OffsetKind =
        | Starts of size : int
        | Within of size : int
        | BeforeTheFirst
        | PastTheLast

    /// The size of every kind of instruction but `switch`, whose size depends on its operand.
    let private fixedSizes : int list = [ 1 ; 2 ; 3 ; 4 ; 5 ; 6 ; 9 ]

    /// A new object each time, so that finding the wrong one of two instructions that are alike shows.
    let private genOp : Gen<IlOp> =
        let fresh (make : unit -> IlOp) : Gen<IlOp> = Gen.constant () |> Gen.map make

        let token = MetadataOperand.FromDynamicScope 1

        Gen.oneof
            [
                fresh (fun () -> IlOp.Nullary NullaryIlOp.Nop)
                fresh (fun () -> IlOp.Nullary NullaryIlOp.Ceq)
                fresh (fun () -> IlOp.UnaryConst (UnaryConstIlOp.Ldloc_s 4uy))
                fresh (fun () -> IlOp.UnaryConst (UnaryConstIlOp.Unaligned 1uy))
                fresh (fun () -> IlOp.UnaryConst (UnaryConstIlOp.Ldloc 300us))
                fresh (fun () -> IlOp.UnaryMetadataToken (UnaryMetadataTokenIlOp.Call, token))
                fresh (fun () -> IlOp.UnaryMetadataToken (UnaryMetadataTokenIlOp.Ldftn, token))
                fresh (fun () -> IlOp.UnaryStringToken (UnaryStringTokenIlOp.Ldstr, StringOperand.FromDynamicScope 1))
                fresh (fun () -> IlOp.UnaryConst (UnaryConstIlOp.Ldc_I8 0L))
                Gen.choose (0, 4)
                |> Gen.map (fun targets -> IlOp.Switch (ImmutableArray.CreateRange (Seq.replicate targets 0)))
            ]

    let private shouldBeTheObject (expected : IlOp) (actual : IlOp) : unit =
        if not (Object.ReferenceEquals (expected, actual)) then
            failwith $"expected the instruction %O{expected} itself, got %O{actual}"

    [<Test>]
    let ``instructions are found and enumerated where their sizes put them`` () : unit =
        let property (cover : OffsetKind -> unit) (ops : IlOp list) : unit =
            let located, size =
                (0, ops)
                ||> List.mapFold (fun offset op -> (op, offset), offset + IlOp.NumberOfBytes op)

            let byOffset = located |> List.map (fun (op, offset) -> offset, op) |> Map.ofList

            let instructions = IlInstructions.ofOps ops

            // Twice, since each enumeration starts again from the first.
            for _ in 1..2 do
                let enumerated = [ for struct (op, offset) in instructions -> op, offset ]
                List.map snd enumerated |> shouldEqual (List.map snd located)
                List.iter2 shouldBeTheObject ops (List.map fst enumerated)

            match List.tryLast located with
            | Some (_, last) -> instructions.LastOffset |> shouldEqual last
            | None -> ()

            for offset in -2 .. size + 2 do
                match Map.tryFind offset byOffset with
                | Some expected ->
                    cover (OffsetKind.Starts (IlOp.NumberOfBytes expected))

                    match instructions.TryAtOffset offset with
                    | ValueSome actual -> shouldBeTheObject expected actual
                    | ValueNone -> failwith $"found nothing at offset %d{offset}, where %O{expected} starts"

                    instructions.HasOffset offset |> shouldEqual true
                    instructions.AtOffset offset |> shouldBeTheObject expected
                | None ->
                    if offset < 0 then
                        cover OffsetKind.BeforeTheFirst
                    elif offset >= size then
                        cover OffsetKind.PastTheLast
                    else
                        let around, _ = located |> List.findBack (fun (_, start) -> start < offset)
                        cover (OffsetKind.Within (IlOp.NumberOfBytes around))

                    match instructions.TryAtOffset offset with
                    | ValueSome actual -> failwith $"found %O{actual} at offset %d{offset}, where nothing starts"
                    | ValueNone -> ()

                    instructions.HasOffset offset |> shouldEqual false

                    let refusal =
                        Assert.Throws<Exception> (fun () -> instructions.AtOffset offset |> ignore<IlOp>)

                    refusal.Message |> shouldContainText $"offset %d{offset}"

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 300) (Arb.fromGen (Gen.listOf genOp)) property

        // Counted over a fixed sample: a run cannot fall short by chance.
        coverage.Count OffsetKind.BeforeTheFirst |> shouldBeGreaterThan 100
        coverage.Count OffsetKind.PastTheLast |> shouldBeGreaterThan 100

        for size in fixedSizes do
            coverage.Count (OffsetKind.Starts size) |> shouldBeGreaterThan 100

            if size > 1 then
                coverage.Count (OffsetKind.Within size) |> shouldBeGreaterThan 100

    [<Test>]
    let ``a body of no instructions has none to find`` () : unit =
        let instructions = IlInstructions.ofOps []
        Seq.isEmpty instructions |> shouldEqual true
        instructions.HasOffset 0 |> shouldEqual false

        let refusal =
            Assert.Throws<Exception> (fun () -> instructions.LastOffset |> ignore<int>)

        refusal.Message |> shouldContainText "no instructions"

    /// An offset is an `int32`. One `switch` many times over stands in for a body of over 2 GiB.
    [<Test>]
    let ``a body too long for its offsets is refused`` () : unit =
        let megabyte =
            IlOp.Switch (ImmutableArray.CreateRange (Array.zeroCreate<int32> (1 <<< 18)))

        let refusal =
            Assert.Throws<Exception> (fun () ->
                IlInstructions.ofOps (Seq.replicate 2048 megabyte) |> ignore<IlInstructions>
            )

        refusal.Message |> shouldContainText "past the largest offset"

        Seq.length (IlInstructions.ofOps (Seq.replicate 2047 megabyte))
        |> shouldEqual 2047
