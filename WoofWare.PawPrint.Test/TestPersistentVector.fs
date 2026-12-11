namespace WoofWare.PawPrint.Test

open System
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestPersistentVector =

    /// The trie's shape changes at each power of 32, so lengths are drawn per regime rather
    /// than uniformly: a uniform draw up to 70000 would almost never produce a leaf-only
    /// vector, and never an empty one.
    [<RequireQualifiedAccess>]
    type private Regime =
        | Empty
        | Leaf
        | OneBranch
        | TwoBranch
        | ThreeBranch

    let private lengthOf (regime : Regime) : Gen<int> =
        match regime with
        | Regime.Empty -> Gen.constant 0
        | Regime.Leaf -> Gen.choose (1, 32)
        | Regime.OneBranch -> Gen.choose (33, 1024)
        | Regime.TwoBranch -> Gen.choose (1025, 32768)
        | Regime.ThreeBranch -> Gen.choose (32769, 70000)

    let private regimes =
        [
            Regime.Empty
            Regime.Leaf
            Regime.OneBranch
            Regime.TwoBranch
            Regime.ThreeBranch
        ]

    let private regimeGen : Gen<Regime> = Gen.elements regimes

    let private assertEveryRegimeSeen (seen : Coverage<Regime>) : unit =
        for regime in regimes do
            let count = seen.Count regime

            if count < 10 then
                failwith $"regime %A{regime} was generated only %d{count} times; the generator is not exploring it"

    /// A vector and the array it was built from, plus a sequence of in-range replacements.
    type private Scenario =
        {
            Regime : Regime
            Source : int[]
            Ops : (int * int) list
        }

    let private scenarioGen : Gen<Scenario> =
        gen {
            let! regime = regimeGen
            let! length = lengthOf regime
            let! source = Gen.arrayOfLength length (Gen.choose (-1000, 1000))

            let! ops =
                if length = 0 then
                    Gen.constant []
                else
                    Gen.listOf (Gen.zip (Gen.choose (0, length - 1)) (Gen.choose (-1000, 1000)))
                    |> Gen.map (List.truncate 20)

            return
                {
                    Regime = regime
                    Source = source
                    Ops = ops
                }
        }

    [<Test>]
    let ``Every version agrees with a mutable array snapshot taken at the same point`` () =
        let property (cover : Regime -> unit) (scenario : Scenario) : unit =
            cover scenario.Regime

            let initial = PersistentVector.ofArray scenario.Source
            let reference = Array.copy scenario.Source

            // Every version is kept so that a later `set` which wrongly mutated a shared
            // node would show up as an earlier version changing.
            let versions =
                (([ initial, Array.copy reference ], reference), scenario.Ops)
                ||> List.fold (fun (acc, reference) (index, value) ->
                    let latest, _ = List.head acc
                    let next = PersistentVector.set index value latest
                    reference.[index] <- value
                    (next, Array.copy reference) :: acc, reference
                )
                |> fst

            // Enumeration is checked on the final version only: it walks the same nodes as
            // `toArray`, and doing it per version doubles a test already dominated by the
            // 70000-element regime.
            let (latest, latestSnapshot) = List.head versions
            Seq.toList latest |> shouldEqual (List.ofArray latestSnapshot)

            for (vector, snapshot) in versions do
                vector.Length |> shouldEqual snapshot.Length
                vector.IsEmpty |> shouldEqual (snapshot.Length = 0)
                PersistentVector.toArray vector |> shouldEqual snapshot

                for (index, _) in scenario.Ops do
                    PersistentVector.item index vector |> shouldEqual snapshot.[index]

                if snapshot.Length > 0 then
                    vector.[0] |> shouldEqual snapshot.[0]
                    vector.[snapshot.Length - 1] |> shouldEqual snapshot.[snapshot.Length - 1]

        let config = Config.QuickThrowOnFailure.WithMaxTest 300

        // Counted over a fixed sample: a run cannot fall short by chance.
        CoverageSample.check config (Arb.fromGen scenarioGen) property
        |> assertEveryRegimeSeen

    [<Test>]
    let ``ofSeq and init agree with ofArray`` () =
        let property (regime : Regime, length : int) : unit =
            let source = Array.init length (fun i -> i * 7 - 3)
            let expected = PersistentVector.ofArray source
            PersistentVector.ofSeq (Seq.ofArray source) |> shouldEqual expected

            let calls = ResizeArray<int> ()

            let built =
                PersistentVector.init
                    length
                    (fun i ->
                        calls.Add i
                        i * 7 - 3
                    )

            built |> shouldEqual expected
            List.ofSeq calls |> shouldEqual [ 0 .. length - 1 ]

        let gen =
            gen {
                let! regime = regimeGen
                let! length = lengthOf regime
                return regime, length
            }

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 100, Prop.forAll (Arb.fromGen gen) property)

    [<Test>]
    let ``Reading or replacing outside the vector raises IndexOutOfRangeException`` () =
        let gen =
            gen {
                let! regime = regimeGen
                let! length = lengthOf regime
                let! distance = Gen.choose (0, 100)
                let! below = Gen.elements [ true ; false ]
                let index = if below then -1 - distance else length + distance
                return length, index
            }

        let property (length : int, index : int) : unit =
            let vector = PersistentVector.init length id

            (fun () -> PersistentVector.item index vector |> ignore<int>)
            |> shouldFail<IndexOutOfRangeException>

            (fun () -> PersistentVector.set index 0 vector |> ignore<PersistentVector<int>>)
            |> shouldFail<IndexOutOfRangeException>

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 200, Prop.forAll (Arb.fromGen gen) property)

    /// Whether the two vectors of a pair have the same contents.
    [<RequireQualifiedAccess>]
    type private Contents =
        | Equal
        | Unequal

    [<Test>]
    let ``Equality and hashing are structural`` () =
        let gen =
            gen {
                let! regime = regimeGen
                let! length = lengthOf regime
                let! source = Gen.arrayOfLength length (Gen.choose (-5, 5))
                let! sameContents = Gen.elements [ true ; false ]

                let! other =
                    if sameContents || length = 0 then
                        Gen.constant (Array.copy source)
                    else
                        gen {
                            let! index = Gen.choose (0, length - 1)
                            let copy = Array.copy source
                            // Guaranteed to differ: the alphabet is -5..5 and this is outside it.
                            copy.[index] <- 100
                            return copy
                        }

                return source, other
            }

        let property (cover : Contents -> unit) (source : int[], other : int[]) : unit =
            let a = PersistentVector.ofArray source
            let b = PersistentVector.ofArray other

            if source = other then
                cover Contents.Equal
                a |> shouldEqual b
                a.GetHashCode () |> shouldEqual (b.GetHashCode ())
            else
                cover Contents.Unequal
                a |> shouldNotEqual b

            // A replacement that is undone gives back an equal vector.
            if source.Length > 0 then
                let index = source.Length / 2

                let roundTrip =
                    a |> PersistentVector.set index 999 |> PersistentVector.set index source.[index]

                roundTrip |> shouldEqual a
                roundTrip.GetHashCode () |> shouldEqual (a.GetHashCode ())

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 300) (Arb.fromGen gen) property

        // Counted over a fixed sample: a run cannot fall short by chance.
        let equalCases = coverage.Count Contents.Equal
        let unequalCases = coverage.Count Contents.Unequal

        if equalCases < 30 || unequalCases < 30 then
            failwith $"saw %d{equalCases} equal and %d{unequalCases} unequal pairs; the generator is not exploring both"

    /// Equal hashes for unequal vectors are legal, so the structural test above cannot tell a
    /// hash that reads the elements from one that reads only the length. This can: two
    /// same-length vectors differing in one element hash apart in all but a negligible
    /// fraction of cases.
    [<Test>]
    let ``Vectors that differ in one element almost always hash differently`` () =
        let mutable pairs = 0
        let mutable collisions = 0

        let gen =
            gen {
                let! regime = Gen.elements [ Regime.Leaf ; Regime.OneBranch ; Regime.TwoBranch ]
                let! length = lengthOf regime
                let! source = Gen.arrayOfLength length (Gen.choose (-5, 5))
                let! index = Gen.choose (0, length - 1)
                let other = Array.copy source
                // Outside the alphabet, so the pair is guaranteed unequal.
                other.[index] <- 100
                return source, other
            }

        let property (source : int[], other : int[]) : unit =
            pairs <- pairs + 1

            if (PersistentVector.ofArray source).GetHashCode () = (PersistentVector.ofArray other).GetHashCode () then
                collisions <- collisions + 1

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 300, Prop.forAll (Arb.fromGen gen) property)

        // `HashCode` mixes every element, so a collision is a 2^-32 event; a hash that ignored
        // the elements would collide on every pair.
        if collisions * 10 > pairs then
            failwith $"%d{collisions} of %d{pairs} one-element-different pairs hashed alike"

    /// The reason the structure exists: a replacement copies one root-to-leaf path and shares
    /// every other node by reference. Observed through the internal node type, since the
    /// public API cannot distinguish sharing from copying.
    [<Test>]
    let ``A replacement shares every node off the replaced element's path`` () =
        let rec sharedAndCopied (before : PersistentVectorNode<int>) (after : PersistentVectorNode<int>) : int * int =
            if obj.ReferenceEquals (before, after) then
                1, 0
            else
                match before, after with
                | PersistentVectorNode.Leaf _, PersistentVectorNode.Leaf _ -> 0, 1
                | PersistentVectorNode.Branch b, PersistentVectorNode.Branch a ->
                    a.Length |> shouldEqual b.Length

                    let shared, copied =
                        Array.fold2
                            (fun (shared, copied) b a ->
                                let s, c = sharedAndCopied b a
                                shared + s, copied + c
                            )
                            (0, 0)
                            b
                            a

                    shared, copied + 1
                | _ -> failwith "a replacement changed the trie's shape"

        let rec depth (node : PersistentVectorNode<int>) : int =
            match node with
            | PersistentVectorNode.Leaf _ -> 1
            | PersistentVectorNode.Branch children -> 1 + depth children.[0]

        let gen =
            gen {
                let! regime = Gen.elements [ Regime.Leaf ; Regime.OneBranch ; Regime.TwoBranch ; Regime.ThreeBranch ]
                let! length = lengthOf regime
                let! index = Gen.choose (0, length - 1)
                return length, index
            }

        let property (length : int, index : int) : unit =
            let before = PersistentVector.init length id
            let after = PersistentVector.set index -1 before
            let _, copied = sharedAndCopied before.Root after.Root
            // Exactly the path: one node per level, no more.
            copied |> shouldEqual (depth before.Root)
            after.Shift |> shouldEqual before.Shift

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 200, Prop.forAll (Arb.fromGen gen) property)

    /// A vector built from `Source` and then extended by each of `Appends` in turn.
    type private AppendScenario =
        {
            Regime : Regime
            Source : int[]
            Appends : int[] list
        }

    let private appendScenarioGen : Gen<AppendScenario> =
        gen {
            let! regime = regimeGen
            let! length = lengthOf regime
            let! source = Gen.arrayOfLength length (Gen.choose (-1000, 1000))

            // Short chunks exercise filling the last leaf; long ones cross several leaves, and
            // the root's growth by a level when a chunk crosses a power of 32.
            let chunk =
                gen {
                    let! size = Gen.frequency [ 3, Gen.choose (0, 40) ; 1, Gen.choose (41, 2000) ]
                    return! Gen.arrayOfLength size (Gen.choose (-1000, 1000))
                }

            let! appends = Gen.listOf chunk |> Gen.map (List.truncate 6)

            return
                {
                    Regime = regime
                    Source = source
                    Appends = appends
                }
        }

    [<Test>]
    let ``Appending agrees with Array.append and leaves every earlier version as it was`` () =
        let property (cover : Regime -> unit) (scenario : AppendScenario) : unit =
            cover scenario.Regime

            let versions =
                (([ PersistentVector.ofArray scenario.Source, scenario.Source ]), scenario.Appends)
                ||> List.fold (fun acc chunk ->
                    let latest, contents = List.head acc
                    (PersistentVector.append chunk latest, Array.append contents chunk) :: acc
                )

            for (vector, contents) in versions do
                vector.Length |> shouldEqual contents.Length
                PersistentVector.toArray vector |> shouldEqual contents
                // The trie an append builds is the one `ofArray` builds for the same contents,
                // so every operation that walks it addresses the same nodes.
                vector.Shift |> shouldEqual (PersistentVector.ofArray contents).Shift

                if contents.Length > 0 then
                    vector.[contents.Length - 1] |> shouldEqual contents.[contents.Length - 1]
                    let middle = contents.Length / 2
                    let replaced = PersistentVector.set middle 7777 vector
                    replaced.[middle] |> shouldEqual 7777
                    PersistentVector.toArray vector |> shouldEqual contents

        let config = Config.QuickThrowOnFailure.WithMaxTest 300

        // Counted over a fixed sample: a run cannot fall short by chance.
        CoverageSample.check config (Arb.fromGen appendScenarioGen) property
        |> assertEveryRegimeSeen

    /// What makes appending cheap: an append copies only the nodes on the vector's rightmost
    /// path, and shares every node to the left of it by reference.
    [<Test>]
    let ``An append shares every node left of the rightmost path`` () =
        let rec copiedNodes (before : PersistentVectorNode<int>) (after : PersistentVectorNode<int>) : int =
            if obj.ReferenceEquals (before, after) then
                0
            else
                match before, after with
                | PersistentVectorNode.Leaf _, PersistentVectorNode.Leaf _ -> 1
                | PersistentVectorNode.Branch b, PersistentVectorNode.Branch a ->
                    // Every child but the last of the old node is shared.
                    for i in 0 .. b.Length - 2 do
                        if not (obj.ReferenceEquals (b.[i], a.[i])) then
                            failwith $"child %d{i} of %d{b.Length} was copied, but only the last child may be"

                    1 + copiedNodes b.[b.Length - 1] a.[b.Length - 1]
                | _ -> failwith "an append changed the kind of a node it kept"

        let gen =
            gen {
                let! regime = Gen.elements [ Regime.Leaf ; Regime.OneBranch ; Regime.TwoBranch ; Regime.ThreeBranch ]
                let! length = lengthOf regime
                let! extra = Gen.choose (1, 31)
                return length, extra
            }

        let property (length : int, extra : int) : unit =
            let before = PersistentVector.init length id
            let after = PersistentVector.append (Array.init extra id) before

            // Where the root grew a level, the new root's first child is the old root, with its
            // last leaf filled if it had room.
            let copied =
                if after.Shift > before.Shift then
                    after.Shift |> shouldEqual (before.Shift + 5)

                    match after.Root with
                    | PersistentVectorNode.Branch children -> copiedNodes before.Root children.[0]
                    | PersistentVectorNode.Leaf _ -> failwith "a grown root is a leaf"
                else
                    copiedNodes before.Root after.Root

            // At most the old rightmost path, one node per level.
            copied |> shouldBeSmallerThan (before.Shift / 5 + 2)

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 200, Prop.forAll (Arb.fromGen gen) property)

    /// Checked against arithmetic that cannot overflow, at every shift a vector of `Int32`
    /// length can have, and at lengths either side of each level's capacity: the capacity at
    /// the top shift is 2^35, past what a 32-bit shift can say.
    [<Test>]
    let ``isFull agrees with exact arithmetic at every shift`` () =
        let gen =
            gen {
                let! level = Gen.choose (0, 6)
                let shift = level * 5
                let capacity = 1I <<< (shift + 5)

                let! length =
                    Gen.oneof
                        [
                            Gen.choose (0, Int32.MaxValue)
                            Gen.choose (-40, 40)
                            |> Gen.map (fun delta -> capacity + bigint delta)
                            |> Gen.map (fun l -> int (min (bigint Int32.MaxValue) (max 0I l)))
                        ]

                return length, shift
            }

        let property (length : int, shift : int) : unit =
            PersistentVectorNode.isFull length shift
            |> shouldEqual (bigint length >= (1I <<< (shift + 5)))

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 1000, Prop.forAll (Arb.fromGen gen) property)

    [<Test>]
    let ``An append longer than Array.MaxLength in total raises ArgumentException`` () =
        let gen =
            gen {
                let! existing = Gen.choose (Array.MaxLength - 64, Int32.MaxValue)
                let! extra = Gen.choose (max 1 (Array.MaxLength - existing + 1), Array.MaxLength - existing + 64)
                return existing, extra
            }

        let property (existing : int, extra : int) : unit =
            // Only the length is read before the check, so a vector claiming `existing` elements
            // stands in for one that holds them.
            let vector = PersistentVector<int> (existing, 30, PersistentVectorNode.Leaf [||])

            (fun () ->
                PersistentVector.append (Array.zeroCreate extra) vector
                |> ignore<PersistentVector<int>>
            )
            |> shouldFail<ArgumentException>

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 20, Prop.forAll (Arb.fromGen gen) property)
