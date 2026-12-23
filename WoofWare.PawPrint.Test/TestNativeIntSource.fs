namespace WoofWare.PawPrint.Test

open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestNativeIntSource =

    let private storageIdentities : ByteStorageIdentity array =
        [|
            ByteStorageIdentity.Array (ManagedHeapAddress 301)
            ByteStorageIdentity.String (ManagedHeapAddress 302)
            ByteStorageIdentity.StackMemory (ThreadId 0, FrameId 30, StackMemoryBlockId 0)
            ByteStorageIdentity.StackLocal (ThreadId 0, FrameId 31, 1us)
            ByteStorageIdentity.StackArgument (ThreadId 0, FrameId 32, 2us)
        |]

    /// Build a SyntheticCrossArrayOffset whose source and target identities are guaranteed distinct,
    /// drawn uniformly from `storageIdentities`.
    let private genSyntheticCrossArrayOffset : Gen<SyntheticCrossArrayOffset> =
        gen {
            let! sourceIndex = Gen.choose (0, storageIdentities.Length - 1)
            let! distance = Gen.choose (1, storageIdentities.Length - 1)
            let targetIndex = (sourceIndex + distance) % storageIdentities.Length
            let! sourceOffset = ArbMap.defaults |> ArbMap.generate<int64>
            let! targetOffset = ArbMap.defaults |> ArbMap.generate<int64>

            return
                SyntheticCrossArrayOffset.make
                    storageIdentities.[targetIndex]
                    targetOffset
                    storageIdentities.[sourceIndex]
                    sourceOffset
        }

    let private propertyConfig : Config = Config.QuickThrowOnFailure.WithMaxTest 500

    [<Test>]
    let ``negate is involutive on SyntheticCrossArrayOffset`` () : unit =
        let property (s : SyntheticCrossArrayOffset) : unit =
            SyntheticCrossArrayOffset.negate (SyntheticCrossArrayOffset.negate s)
            |> shouldEqual s

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSyntheticCrossArrayOffset) property)

    [<Test>]
    let ``negate swaps target and source roots`` () : unit =
        let property (s : SyntheticCrossArrayOffset) : unit =
            let negated = SyntheticCrossArrayOffset.negate s

            SyntheticCrossArrayOffset.targetRoot negated
            |> shouldEqual (SyntheticCrossArrayOffset.sourceRoot s)

            SyntheticCrossArrayOffset.sourceRoot negated
            |> shouldEqual (SyntheticCrossArrayOffset.targetRoot s)

            SyntheticCrossArrayOffset.targetOffset negated
            |> shouldEqual (SyntheticCrossArrayOffset.sourceOffset s)

            SyntheticCrossArrayOffset.sourceOffset negated
            |> shouldEqual (SyntheticCrossArrayOffset.targetOffset s)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSyntheticCrossArrayOffset) property)

    [<Test>]
    let ``make rejects identical source and target storage`` () : unit =
        let property (storage : int) (sourceOffset : int64) (targetOffset : int64) : unit =
            let identity = storageIdentities.[abs storage % storageIdentities.Length]

            let ex =
                Assert.Throws<System.Exception> (fun () ->
                    SyntheticCrossArrayOffset.make identity targetOffset identity sourceOffset
                    |> ignore
                )

            ex.Message |> shouldContainText "not a cross-array offset"

        Check.One (
            propertyConfig,
            Prop.forAll
                (ArbMap.defaults |> ArbMap.generate<int * int64 * int64> |> Arb.fromGen)
                (fun (storage, src, tgt) -> property storage src tgt)
        )

    /// Comparands drawn from the allowed magnitude band (-2^40, 2^40), in both signs, mixing
    /// small magnitudes (< 1024) with ones spread across the whole band: a uniform draw over
    /// the band almost never lands near zero, so we explicitly weight the buckets.
    let private allowedComparandGen : Gen<int64> =
        Gen.frequency
            [
                1, Gen.choose64 (-1023L, 1023L)
                1, Gen.choose64 (0L, (1L <<< 40) - 1L)
                1, Gen.choose64 (-((1L <<< 40) - 1L), 0L)
            ]

    [<RequireQualifiedAccess>]
    type private ComparandSign =
        | Nonnegative
        | Negative

    [<Test>]
    let ``cltUnVerbatim places the delta by the comparand's sign`` () : unit =
        // Track buckets to confirm both signs actually arrive.
        let property (cover : ComparandSign -> unit) (s : SyntheticCrossArrayOffset) (comparand : int64) : unit =
            if comparand >= 0L then
                cover ComparandSign.Nonnegative
            else
                cover ComparandSign.Negative

            // A nonnegative comparand's unsigned image is below the delta's band, so the delta
            // is not unsigned-less than it; a negative comparand's is above the band.
            SyntheticCrossArrayOffset.cltUnVerbatim s comparand
            |> shouldEqual (comparand < 0L)

        let coverage =
            CoverageSample.check
                propertyConfig
                (Gen.zip genSyntheticCrossArrayOffset allowedComparandGen |> Arb.fromGen)
                (fun cover (s, c) -> property cover s c)

        let nonnegativeComparands = coverage.Count ComparandSign.Nonnegative
        let negativeComparands = coverage.Count ComparandSign.Negative

        // Counted over a fixed sample, so a run cannot miss a sign by chance; each sign carries at
        // least a third of the generator's weight, so the sample reaches both many times. Asserting
        // both buckets fire guards against a future generator change silently dropping a sign.
        if nonnegativeComparands = 0 || negativeComparands = 0 then
            failwith $"generator missed a sign: nonnegative=%d{nonnegativeComparands}, negative=%d{negativeComparands}"

    [<Test>]
    let ``cgtUnVerbatim places the delta by the comparand's sign`` () : unit =
        let property (s : SyntheticCrossArrayOffset) (comparand : int64) : unit =
            SyntheticCrossArrayOffset.cgtUnVerbatim s comparand
            |> shouldEqual (comparand >= 0L)

        Check.One (
            propertyConfig,
            Prop.forAll
                (Gen.zip genSyntheticCrossArrayOffset allowedComparandGen |> Arb.fromGen)
                (fun (s, c) -> property s c)
        )

    [<Test>]
    let ``unsigned comparisons at the comparand band edges`` () : unit =
        let s =
            SyntheticCrossArrayOffset.make storageIdentities.[0] 4L storageIdentities.[1] 8L

        // Zero sits below the delta's band, minus one above it (its unsigned image is
        // 2^64 - 1); the extreme allowed magnitudes stay answerable on both sides.
        SyntheticCrossArrayOffset.cgtUnVerbatim s 0L |> shouldEqual true
        SyntheticCrossArrayOffset.cltUnVerbatim s 0L |> shouldEqual false
        SyntheticCrossArrayOffset.cgtUnVerbatim s (-1L) |> shouldEqual false
        SyntheticCrossArrayOffset.cltUnVerbatim s (-1L) |> shouldEqual true

        SyntheticCrossArrayOffset.cgtUnVerbatim s ((1L <<< 40) - 1L) |> shouldEqual true

        SyntheticCrossArrayOffset.cltUnVerbatim s ((1L <<< 40) - 1L)
        |> shouldEqual false

        SyntheticCrossArrayOffset.cgtUnVerbatim s (-((1L <<< 40) - 1L))
        |> shouldEqual false

        SyntheticCrossArrayOffset.cltUnVerbatim s (-((1L <<< 40) - 1L))
        |> shouldEqual true

    [<Test>]
    let ``cltUnVerbatim refuses comparands at or beyond the synthetic separation`` () : unit =
        let property (s : SyntheticCrossArrayOffset) (comparand : int64) : unit =
            let largeMagnitude = (1L <<< 40) + (comparand &&& 0x3F_FFFF_FFFFL)

            for outOfBand in [ largeMagnitude ; -largeMagnitude ] do
                let ex =
                    Assert.Throws<System.Exception> (fun () ->
                        SyntheticCrossArrayOffset.cltUnVerbatim s outOfBand |> ignore
                    )

                ex.Message |> shouldContainText "magnitude below 2^40"

        Check.One (
            propertyConfig,
            Prop.forAll
                (Gen.zip genSyntheticCrossArrayOffset (ArbMap.defaults |> ArbMap.generate<int64>)
                 |> Arb.fromGen)
                (fun (s, c) -> property s c)
        )

    [<Test>]
    let ``cgtUnVerbatim refuses comparands at or beyond the synthetic separation`` () : unit =
        let property (s : SyntheticCrossArrayOffset) (comparand : int64) : unit =
            let largeMagnitude = (1L <<< 40) + (comparand &&& 0x3F_FFFF_FFFFL)

            for outOfBand in [ largeMagnitude ; -largeMagnitude ] do
                let ex =
                    Assert.Throws<System.Exception> (fun () ->
                        SyntheticCrossArrayOffset.cgtUnVerbatim s outOfBand |> ignore
                    )

                ex.Message |> shouldContainText "magnitude below 2^40"

        Check.One (
            propertyConfig,
            Prop.forAll
                (Gen.zip genSyntheticCrossArrayOffset (ArbMap.defaults |> ArbMap.generate<int64>)
                 |> Arb.fromGen)
                (fun (s, c) -> property s c)
        )

    [<Test>]
    let ``unsigned native-int comparison places a cross-storage offset by the comparand's sign`` () : unit =
        let property (s : SyntheticCrossArrayOffset) (comparand : int64) : unit =
            let synthetic =
                EvalStackValue.NativeInt (NativeIntSource.SyntheticCrossArrayOffset s)

            let verbatim = EvalStackValue.NativeInt (NativeIntSource.Verbatim comparand)

            // The delta's unsigned image lies inside the band (2^40, 2^64 - 2^40); a small
            // nonnegative comparand sits below it, a small-magnitude negative one above it.
            // Equality between the two is impossible, so cgt.un and clt.un with the operands
            // swapped must agree, and with the operands fixed must be complementary.
            EvalStackValueComparisons.cgtUn synthetic verbatim
            |> shouldEqual (comparand >= 0L)

            EvalStackValueComparisons.cltUn synthetic verbatim
            |> shouldEqual (comparand < 0L)

            EvalStackValueComparisons.cgtUn verbatim synthetic
            |> shouldEqual (comparand < 0L)

            EvalStackValueComparisons.cltUn verbatim synthetic
            |> shouldEqual (comparand >= 0L)

        Check.One (
            propertyConfig,
            Prop.forAll
                (Gen.zip genSyntheticCrossArrayOffset allowedComparandGen |> Arb.fromGen)
                (fun (s, c) -> property s c)
        )

    [<Test>]
    let ``NativeIntSource.isZero is false for any cross-storage offset`` () : unit =
        let property (s : SyntheticCrossArrayOffset) : unit =
            NativeIntSource.SyntheticCrossArrayOffset s
            |> NativeIntSource.isZero
            |> shouldEqual false

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSyntheticCrossArrayOffset) property)

    [<Test>]
    let ``Int64Source.negate on a cross-storage offset returns the negated synthetic`` () : unit =
        let property (s : SyntheticCrossArrayOffset) : unit =
            match Int64Source.negate "test" (Int64Source.SyntheticCrossArrayOffset s) PointerHashState.empty with
            | Some (Int64Source.SyntheticCrossArrayOffset negated, _) ->
                negated |> shouldEqual (SyntheticCrossArrayOffset.negate s)
            | other -> failwith $"expected negate to return Some (synthetic), got %O{other}"

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSyntheticCrossArrayOffset) property)

    [<Test>]
    let ``Int64Source.negate on a cross-storage offset is involutive`` () : unit =
        let property (s : SyntheticCrossArrayOffset) : unit =
            let original = Int64Source.SyntheticCrossArrayOffset s

            match Int64Source.negate "test" original PointerHashState.empty with
            | None -> failwith "negate of synthetic returned None"
            | Some (onceNegated, counters) ->
                match Int64Source.negate "test" onceNegated counters with
                | None -> failwith "double-negate of synthetic returned None"
                | Some (twiceNegated, _) -> twiceNegated |> shouldEqual original

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSyntheticCrossArrayOffset) property)

    [<Test>]
    let ``equality on NativeIntSource.SyntheticCrossArrayOffset is structural`` () : unit =
        let property (s : SyntheticCrossArrayOffset) : unit =
            let lifted = NativeIntSource.SyntheticCrossArrayOffset s

            let recreated =
                NativeIntSource.SyntheticCrossArrayOffset (
                    SyntheticCrossArrayOffset.make
                        (SyntheticCrossArrayOffset.targetRoot s)
                        (SyntheticCrossArrayOffset.targetOffset s)
                        (SyntheticCrossArrayOffset.sourceRoot s)
                        (SyntheticCrossArrayOffset.sourceOffset s)
                )

            lifted |> shouldEqual recreated
            lifted.GetHashCode () |> shouldEqual (recreated.GetHashCode ())

            // Negation produces a distinct value (sources/targets swap), and equality must reflect that.
            let negated =
                NativeIntSource.SyntheticCrossArrayOffset (SyntheticCrossArrayOffset.negate s)

            if lifted = negated then
                failwith $"expected synthetic and its negation to compare unequal: %O{s}"

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSyntheticCrossArrayOffset) property)

    /// Distances near zero, where the slots of a stack are from one another, and anywhere else.
    let private genDistance : Gen<int64> =
        Gen.frequency
            [
                3, Gen.choose64 (-64L, 64L)
                2, Gen.choose64 (System.Int64.MinValue, System.Int64.MaxValue)
                1, Gen.elements [ System.Int64.MinValue ; -1L ; 0L ; 1L ; System.Int64.MaxValue ]
            ]

    /// An offset between two slots of one thread's stack, and its distance.
    let private genSlotOffset : Gen<int64 * SyntheticCrossArrayOffset> =
        let slots =
            [|
                ByteStorageIdentity.StackLocal (ThreadId 0, FrameId 31, 1us)
                ByteStorageIdentity.StackLocal (ThreadId 0, FrameId 32, 1us)
                ByteStorageIdentity.StackArgument (ThreadId 0, FrameId 32, 1us)
                ByteStorageIdentity.StackArgument (ThreadId 0, FrameId 32, 2us)
            |]

        gen {
            let! distance = genDistance
            let! source = Gen.choose (0, slots.Length - 1)
            let! past = Gen.choose (1, slots.Length - 1)
            let! sourceOffset = Gen.choose64 (0L, 64L)
            let! targetOffset = Gen.choose64 (0L, 64L)

            return
                distance,
                SyntheticCrossArrayOffset.makeOnStack
                    distance
                    slots.[(source + past) % slots.Length]
                    targetOffset
                    slots.[source]
                    sourceOffset
        }

    [<Test>]
    let ``negating an offset with a distance negates the distance`` () : unit =
        let property (distance : int64, offset : SyntheticCrossArrayOffset) : unit =
            SyntheticCrossArrayOffset.tryDistance offset |> shouldEqual (ValueSome distance)
            let negated = SyntheticCrossArrayOffset.negate offset

            SyntheticCrossArrayOffset.tryDistance negated
            |> shouldEqual (ValueSome (0L - distance))

            SyntheticCrossArrayOffset.negate negated |> shouldEqual offset

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSlotOffset) property)

    [<Test>]
    let ``only an offset between two slots of one thread is given a distance`` () : unit =
        let thread0Slots =
            [
                ByteStorageIdentity.StackLocal (ThreadId 0, FrameId 0, 0us)
                ByteStorageIdentity.StackArgument (ThreadId 0, FrameId 1, 0us)
            ]

        let others =
            [
                ByteStorageIdentity.StackLocal (ThreadId 1, FrameId 0, 0us)
                ByteStorageIdentity.StackArgument (ThreadId 1, FrameId 1, 0us)
                ByteStorageIdentity.StackMemory (ThreadId 0, FrameId 0, StackMemoryBlockId 0)
                ByteStorageIdentity.NativeMemory (NativeMemoryBlockId.NativeMemoryBlockId 0)
                ByteStorageIdentity.Array (ManagedHeapAddress 1)
            ]

        for target in thread0Slots @ others do
            for source in thread0Slots @ others do
                if target <> source then
                    let isAllowed =
                        try
                            SyntheticCrossArrayOffset.makeOnStack 8L target 0L source 0L |> ignore
                            true
                        with _ ->
                            false

                    // The two that `others` has of thread 1 are on one stack too.
                    let onOneStack =
                        (List.contains target thread0Slots && List.contains source thread0Slots)
                        || (List.contains target (List.take 2 others)
                            && List.contains source (List.take 2 others))

                    if isAllowed <> onOneStack then
                        failwith $"a distance between %O{target} and %O{source} was allowed: %b{isAllowed}"

    /// Whether a comparison was answered, and if so how. An exception is PawPrint declining to answer.
    let private tryCompare (compare : unit -> bool) : bool option =
        try
            compare () |> Some
        with _ ->
            None

    /// Every way the interpreter compares two operands: the comparison opcodes and the branches.
    let private comparisons : (string * (EvalStackValue -> EvalStackValue -> bool)) list =
        let equality (outcome : CeqOutcome) : bool =
            match outcome with
            | CeqOutcome.Decided answer -> answer
            | CeqOutcome.NeedsByteLocation _ -> failwith "neither operand is a byref, so no location decides this"

        let order (outcome : UnsignedOrderOutcome) : bool =
            match outcome with
            | UnsignedOrderOutcome.Decided answer -> answer
            | UnsignedOrderOutcome.NeedsByteLocation _ ->
                failwith "neither operand is a byref, so no location decides this"

        [
            "ceq", (fun a b -> EvalStackValueComparisons.ceqDeferred PointerHashState.empty a b |> equality)
            "bne.un", (fun a b -> EvalStackValueComparisons.bneUnDeferred PointerHashState.empty a b |> equality)
            "clt", EvalStackValueComparisons.clt
            "cgt", EvalStackValueComparisons.cgt
            "ble", EvalStackValueComparisons.cle
            "bge", EvalStackValueComparisons.cge
            "clt.un", (fun a b -> EvalStackValueComparisons.cltUnDeferred a b |> order)
            "cgt.un", (fun a b -> EvalStackValueComparisons.cgtUnDeferred a b |> order)
            "blt.un", (fun a b -> EvalStackValueComparisons.bltUnDeferred a b |> order)
            "bgt.un", (fun a b -> EvalStackValueComparisons.bgtUnDeferred a b |> order)
            "ble.un", (fun a b -> EvalStackValueComparisons.bleUnDeferred a b |> order)
            "bge.un", (fun a b -> EvalStackValueComparisons.bgeUnDeferred a b |> order)
        ]

    let private native (source : NativeIntSource) : EvalStackValue = EvalStackValue.NativeInt source

    /// What `conv.i8` makes of the native int.
    let private wide (source : NativeIntSource) : EvalStackValue =
        EvalStackValue.Int64 (Int64Source.widenedNativeInt source true)

    [<Test>]
    let ``every comparison takes an offset with a distance for that number`` () : unit =
        /// The operand to compare a native int with, and the one to compare an int64 with. They differ
        /// where the first is an int32, which IL does not compare with an int64.
        let genOther (distance : int64) : Gen<EvalStackValue * EvalStackValue> =
            let bothWidths (source : NativeIntSource) : EvalStackValue * EvalStackValue = native source, wide source

            Gen.frequency
                [
                    // Near the distance, where the answer changes.
                    4,
                    Gen.choose64 (-2L, 2L)
                    |> Gen.map (fun by -> bothWidths (NativeIntSource.Verbatim (distance + by)))
                    3, genDistance |> Gen.map (NativeIntSource.Verbatim >> bothWidths)
                    2,
                    Gen.choose (-64, 64)
                    |> Gen.map (fun i ->
                        EvalStackValue.Int32 (Int32Source.Verbatim i), wide (NativeIntSource.Verbatim (int64<int> i))
                    )
                    1, genDistance |> Gen.map (NativeIntSource.OpaqueHashBits >> bothWidths)
                ]

        let gen =
            gen {
                let! distance, offset = genSlotOffset
                let! other = genOther distance
                return distance, offset, other
            }

        let property
            (cover : string * bool -> unit)
            (
                distance : int64,
                offset : SyntheticCrossArrayOffset,
                (otherNative : EvalStackValue, otherWide : EvalStackValue)
            )
            : unit
            =
            for name, compare in comparisons do
                for width, other in [ native, otherNative ; wide, otherWide ] do
                    let number = width (NativeIntSource.Verbatim distance)
                    let offset = width (NativeIntSource.SyntheticCrossArrayOffset offset)

                    let forwards = tryCompare (fun () -> compare number other)
                    tryCompare (fun () -> compare offset other) |> shouldEqual forwards

                    let backwards = tryCompare (fun () -> compare other number)
                    tryCompare (fun () -> compare other offset) |> shouldEqual backwards

                    forwards |> Option.iter (fun answer -> cover (name, answer))

        // Each case makes every comparison, at both widths and in both orders.
        let coverage =
            CoverageSample.check (propertyConfig.WithMaxTest 150) (Arb.fromGen gen) property

        // A comparison that always gave one answer, or none, would agree with itself.
        for name, _ in comparisons do
            for answer in [ true ; false ] do
                coverage.Count (name, answer) |> shouldBeGreaterThan 10

    [<Test>]
    let ``two offsets with distances compare as those numbers do`` () : unit =
        let property ((distance1 : int64, offset1 : SyntheticCrossArrayOffset), (distance2, offset2)) : unit =
            for name, compare in comparisons do
                for width in [ native ; wide ] do
                    let expected =
                        tryCompare (fun () ->
                            compare
                                (width (NativeIntSource.Verbatim distance1))
                                (width (NativeIntSource.Verbatim distance2))
                        )

                    let actual =
                        tryCompare (fun () ->
                            compare
                                (width (NativeIntSource.SyntheticCrossArrayOffset offset1))
                                (width (NativeIntSource.SyntheticCrossArrayOffset offset2))
                        )

                    if expected.IsNone then
                        failwith $"%s{name} refused two numbers"

                    actual |> shouldEqual expected

        Check.One (
            propertyConfig.WithMaxTest 200,
            Prop.forAll (Gen.zip genSlotOffset genSlotOffset |> Arb.fromGen) property
        )

    [<Test>]
    let ``an offset is zero, at either width, only if it has a distance of zero`` () : unit =
        let isZero (offset : SyntheticCrossArrayOffset) : bool =
            let native =
                NativeIntSource.isZero (NativeIntSource.SyntheticCrossArrayOffset offset)

            Int64Source.isZero (Int64Source.SyntheticCrossArrayOffset offset)
            |> shouldEqual native

            native

        Check.One (
            propertyConfig,
            Prop.forAll
                (Arb.fromGen genSlotOffset)
                (fun (distance, offset) -> isZero offset |> shouldEqual (distance = 0L))
        )

        Check.One (
            propertyConfig,
            Prop.forAll (Arb.fromGen genSyntheticCrossArrayOffset) (fun offset -> isZero offset |> shouldEqual false)
        )

    /// `ceq`, in each order of its operands and at each width, which must all agree.
    let private ceqEitherWay (left : NativeIntSource) (right : NativeIntSource) : bool option =
        let answers =
            [
                for width in [ native ; wide ] do
                    for a, b in [ left, right ; right, left ] do
                        tryCompare (fun () -> EvalStackValueComparisons.ceq PointerHashState.empty (width a) (width b))
            ]

        match List.distinct answers with
        | [ answer ] -> answer
        | answers -> failwith $"ceq of %O{left} and %O{right} depends on the width or the order: %A{answers}"

    [<Test>]
    let ``whether an offset with no distance is a number is answered only for zero`` () : unit =
        let property (offset : SyntheticCrossArrayOffset) (number : int64) : unit =
            let offset = NativeIntSource.SyntheticCrossArrayOffset offset

            ceqEitherWay offset (NativeIntSource.Verbatim 0L) |> shouldEqual (Some false)

            if number <> 0L then
                ceqEitherWay offset (NativeIntSource.Verbatim number) |> shouldEqual None

        Check.One (
            propertyConfig,
            Prop.forAll
                (Gen.zip genSyntheticCrossArrayOffset genDistance |> Arb.fromGen)
                (fun (offset, number) -> property offset number)
        )

    [<Test>]
    let ``two offsets with no distance are compared only between the same two containers`` () : unit =
        let genPlaces : Gen<int64 * int64> =
            Gen.zip (Gen.choose64 (0L, 16L)) (Gen.choose64 (0L, 16L))

        let property ((target1 : int64, source1 : int64), (target2 : int64, source2 : int64)) : unit =
            let offset (target : ByteStorageIdentity, targetOffset : int64) (source, sourceOffset) : NativeIntSource =
                SyntheticCrossArrayOffset.make target targetOffset source sourceOffset
                |> NativeIntSource.SyntheticCrossArrayOffset

            let first = storageIdentities.[0]
            let second = storageIdentities.[1]
            let third = storageIdentities.[2]

            // Moving both ends by the same amount leaves them as far apart as they were.
            ceqEitherWay (offset (first, target1) (second, source1)) (offset (first, target2) (second, source2))
            |> shouldEqual (Some (target1 - source1 = target2 - source2))

            for other in
                [
                    offset (first, target2) (third, source2)
                    offset (third, target2) (second, source2)
                    offset (second, target2) (first, source2)
                ] do
                ceqEitherWay (offset (first, target1) (second, source1)) other
                |> shouldEqual None

        Check.One (propertyConfig, Prop.forAll (Gen.zip genPlaces genPlaces |> Arb.fromGen) property)

    [<Test>]
    let ``an offset with no distance is compared with one that has a distance only if that is zero`` () : unit =
        let property
            ((distance : int64, offset : SyntheticCrossArrayOffset), unknown : SyntheticCrossArrayOffset)
            : unit
            =
            ceqEitherWay
                (NativeIntSource.SyntheticCrossArrayOffset offset)
                (NativeIntSource.SyntheticCrossArrayOffset unknown)
            |> shouldEqual (if distance = 0L then Some false else None)

        Check.One (
            propertyConfig,
            Prop.forAll (Gen.zip genSlotOffset genSyntheticCrossArrayOffset |> Arb.fromGen) property
        )

    /// Pair of synthetic cross-array offsets that differ in at least one root or offset, so binary
    /// arithmetic operations that demand a specific shape (e.g. negate or equal) reliably hit the
    /// failure branch.
    let private genDistinctOffsetPair : Gen<SyntheticCrossArrayOffset * SyntheticCrossArrayOffset> =
        gen {
            let! a = genSyntheticCrossArrayOffset
            let! b = genSyntheticCrossArrayOffset
            // Reject cases where b coincides with a or with -a; the rejection rate is tiny because
            // each offset carries two independent int64 fields, so the chance of collision per draw
            // is on the order of 2^-64.
            if b = a || b = SyntheticCrossArrayOffset.negate a then
                // XOR with a nonzero constant to guarantee the offset changes without risk of
                // arithmetic overflow wrapping back to the original value.
                let tweakedTargetOffset = SyntheticCrossArrayOffset.targetOffset b ^^^ 1L

                return
                    a,
                    SyntheticCrossArrayOffset.make
                        (SyntheticCrossArrayOffset.targetRoot b)
                        tweakedTargetOffset
                        (SyntheticCrossArrayOffset.sourceRoot b)
                        (SyntheticCrossArrayOffset.sourceOffset b)
            else
                return a, b
        }

    [<Test>]
    let ``ArithmeticOperation.add of opposite cross-array offsets returns int64 zero`` () : unit =
        let property (s : SyntheticCrossArrayOffset) : unit =
            ArithmeticOperation.add.CrossArrayOffsets s (SyntheticCrossArrayOffset.negate s)
            |> shouldEqual 0L

            ArithmeticOperation.add.CrossArrayOffsets (SyntheticCrossArrayOffset.negate s) s
            |> shouldEqual 0L

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSyntheticCrossArrayOffset) property)

    [<Test>]
    let ``ArithmeticOperation.addOvf of opposite cross-array offsets returns int64 zero`` () : unit =
        let property (s : SyntheticCrossArrayOffset) : unit =
            ArithmeticOperation.addOvf.Op.CrossArrayOffsets s (SyntheticCrossArrayOffset.negate s)
            |> shouldEqual 0L

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSyntheticCrossArrayOffset) property)

    [<Test>]
    let ``ArithmeticOperation.add refuses unrelated cross-array offsets`` () : unit =
        let property (a : SyntheticCrossArrayOffset, b : SyntheticCrossArrayOffset) : unit =
            let ex =
                Assert.Throws<System.Exception> (fun () -> ArithmeticOperation.add.CrossArrayOffsets a b |> ignore)

            ex.Message |> shouldContainText "refusing to add SyntheticCrossArrayOffsets"

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genDistinctOffsetPair) property)

    [<Test>]
    let ``ArithmeticOperation.sub of equal cross-array offsets returns int64 zero`` () : unit =
        let property (s : SyntheticCrossArrayOffset) : unit =
            ArithmeticOperation.sub.CrossArrayOffsets s s |> shouldEqual 0L

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genSyntheticCrossArrayOffset) property)

    [<Test>]
    let ``ArithmeticOperation.sub refuses unrelated cross-array offsets`` () : unit =
        let property (a : SyntheticCrossArrayOffset, b : SyntheticCrossArrayOffset) : unit =
            let ex =
                Assert.Throws<System.Exception> (fun () -> ArithmeticOperation.sub.CrossArrayOffsets a b |> ignore)

            ex.Message |> shouldContainText "refusing to sub SyntheticCrossArrayOffsets"

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genDistinctOffsetPair) property)

    [<Test>]
    let ``ArithmeticOperation.mul refuses any cross-array offset pair`` () : unit =
        let property (a : SyntheticCrossArrayOffset) (b : SyntheticCrossArrayOffset) : unit =
            let ex =
                Assert.Throws<System.Exception> (fun () -> ArithmeticOperation.mul.CrossArrayOffsets a b |> ignore)

            ex.Message |> shouldContainText "refusing to mul SyntheticCrossArrayOffsets"

        Check.One (
            propertyConfig,
            Prop.forAll
                (Gen.zip genSyntheticCrossArrayOffset genSyntheticCrossArrayOffset |> Arb.fromGen)
                (fun (a, b) -> property a b)
        )

    [<Test>]
    let ``ArithmeticOperation.div refuses any cross-array offset pair`` () : unit =
        let property (a : SyntheticCrossArrayOffset) (b : SyntheticCrossArrayOffset) : unit =
            let ex =
                Assert.Throws<System.Exception> (fun () -> ArithmeticOperation.div.Op.CrossArrayOffsets a b |> ignore)

            ex.Message |> shouldContainText "refusing to div SyntheticCrossArrayOffsets"

        Check.One (
            propertyConfig,
            Prop.forAll
                (Gen.zip genSyntheticCrossArrayOffset genSyntheticCrossArrayOffset |> Arb.fromGen)
                (fun (a, b) -> property a b)
        )

    [<Test>]
    let ``ArithmeticOperation.rem refuses any cross-array offset pair`` () : unit =
        let property (a : SyntheticCrossArrayOffset) (b : SyntheticCrossArrayOffset) : unit =
            let ex =
                Assert.Throws<System.Exception> (fun () -> ArithmeticOperation.rem.Op.CrossArrayOffsets a b |> ignore)

            ex.Message |> shouldContainText "refusing to rem SyntheticCrossArrayOffsets"

        Check.One (
            propertyConfig,
            Prop.forAll
                (Gen.zip genSyntheticCrossArrayOffset genSyntheticCrossArrayOffset |> Arb.fromGen)
                (fun (a, b) -> property a b)
        )

    [<Test>]
    let ``ArithmeticOperation.remUn refuses any cross-array offset pair`` () : unit =
        let property (a : SyntheticCrossArrayOffset) (b : SyntheticCrossArrayOffset) : unit =
            let ex =
                Assert.Throws<System.Exception> (fun () -> ArithmeticOperation.remUn.Op.CrossArrayOffsets a b |> ignore)

            ex.Message |> shouldContainText "refusing to rem_un SyntheticCrossArrayOffsets"

        Check.One (
            propertyConfig,
            Prop.forAll
                (Gen.zip genSyntheticCrossArrayOffset genSyntheticCrossArrayOffset |> Arb.fromGen)
                (fun (a, b) -> property a b)
        )

    [<Test>]
    let ``ArithmeticOperation.mulOvf refuses any cross-array offset pair`` () : unit =
        let property (a : SyntheticCrossArrayOffset) (b : SyntheticCrossArrayOffset) : unit =
            let ex =
                Assert.Throws<System.Exception> (fun () ->
                    ArithmeticOperation.mulOvf.Op.CrossArrayOffsets a b |> ignore
                )

            ex.Message |> shouldContainText "refusing to mul_ovf SyntheticCrossArrayOffsets"

        Check.One (
            propertyConfig,
            Prop.forAll
                (Gen.zip genSyntheticCrossArrayOffset genSyntheticCrossArrayOffset |> Arb.fromGen)
                (fun (a, b) -> property a b)
        )

    [<Test>]
    let ``ArithmeticOperation.mulOvfUn refuses any cross-array offset pair`` () : unit =
        let property (a : SyntheticCrossArrayOffset) (b : SyntheticCrossArrayOffset) : unit =
            let ex =
                Assert.Throws<System.Exception> (fun () ->
                    ArithmeticOperation.mulOvfUn.Op.CrossArrayOffsets a b |> ignore
                )

            ex.Message
            |> shouldContainText "refusing to mul_ovf_un SyntheticCrossArrayOffsets"

        Check.One (
            propertyConfig,
            Prop.forAll
                (Gen.zip genSyntheticCrossArrayOffset genSyntheticCrossArrayOffset |> Arb.fromGen)
                (fun (a, b) -> property a b)
        )

    /// The whole 64-bit range, which the default generator reaches only sparsely at its extremes.
    let private genBits : Gen<int64> =
        Gen.frequency
            [
                4, ArbMap.defaults |> ArbMap.generate<int64>
                1, Gen.elements [ 0L ; 1L ; -1L ; System.Int64.MinValue ; System.Int64.MaxValue ]
            ]

    [<Test>]
    let ``ofManagedPointer holds a bit-pattern pointer as its bits`` () : unit =
        let property (bits : int64) : unit =
            NativeIntSource.ofManagedPointer (ManagedPointerSource.ofBitPattern bits)
            |> shouldEqual (NativeIntSource.Verbatim bits)

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genBits) property)

    [<Test>]
    let ``ofManagedPointer keeps a pointer into storage`` () : unit =
        let pointer : AddressedByref =
            {
                Root = ByrefRoot.ArrayElement (ManagedHeapAddress 7, 2)
                Projections = []
            }

        NativeIntSource.ofManagedPointer (ManagedPointerSource.Byref pointer)
        |> shouldEqual (NativeIntSource.ManagedPointer pointer)

    let private genPointerIntoStorage : Gen<AddressedByref> =
        gen {
            let! root =
                Gen.oneof
                    [
                        Gen.choose (0, 7)
                        |> Gen.map (fun index -> ByrefRoot.ArrayElement (ManagedHeapAddress 7, index))
                        Gen.choose (0, 15)
                        |> Gen.map (fun offset ->
                            ByrefRoot.StackMemoryByte (ThreadId 0, FrameId 0, StackMemoryBlockId 0, offset)
                        )
                    ]

            let! projections =
                Gen.oneof
                    [
                        Gen.constant []
                        Gen.choose (0, 3)
                        |> Gen.map (fun n -> [ ByrefProjection.ReinterpretAs (ConcreteTypeHandle.Concrete n) ])
                        Gen.zip (Gen.choose (0, 3)) (Gen.choose (1, 7))
                        |> Gen.map (fun (n, offset) ->
                            [
                                ByrefProjection.ReinterpretAs (ConcreteTypeHandle.Concrete n)
                                ByrefProjection.ByteOffset offset
                            ]
                        )
                    ]

            return
                {
                    Root = root
                    Projections = projections
                }
        }

    type private PointerKind =
        | Null
        | BitPattern
        | IntoStorage

    let private genManagedPointer : Gen<ManagedPointerSource> =
        Gen.frequency
            [
                1, Gen.constant ManagedPointerSource.Null
                2, genBits |> Gen.map ManagedPointerSource.ofBitPattern
                2, genPointerIntoStorage |> Gen.map ManagedPointerSource.Byref
            ]

    let private requireEveryPointerKind (coverage : Coverage<PointerKind>) : unit =
        for kind in [ PointerKind.Null ; PointerKind.BitPattern ; PointerKind.IntoStorage ] do
            if coverage.Count kind < 20 then
                failwith $"only %d{coverage.Count kind} cases were %O{kind} pointers; the generator has drifted"

    [<Test>]
    let ``tryAsManagedPointer inverts ofManagedPointer`` () : unit =
        let property (cover : PointerKind -> unit) (ptr : ManagedPointerSource) : unit =
            match ptr with
            | ManagedPointerSource.Null -> cover PointerKind.Null
            | ManagedPointerSource.NativeIntPlaceholder _ -> cover PointerKind.BitPattern
            | ManagedPointerSource.Byref _ -> cover PointerKind.IntoStorage

            NativeIntSource.tryAsManagedPointer (NativeIntSource.ofManagedPointer ptr)
            |> shouldEqual (ValueSome ptr)

        CoverageSample.check propertyConfig (Arb.fromGen genManagedPointer) property
        |> requireEveryPointerKind

    [<Test>]
    let ``ofManagedPointer inverts tryAsManagedPointer wherever it answers`` () : unit =
        let genAddress : Gen<NativeIntSource> =
            Gen.oneof
                [
                    genBits |> Gen.map NativeIntSource.Verbatim
                    genPointerIntoStorage |> Gen.map NativeIntSource.ManagedPointer
                ]

        let property (n : NativeIntSource) : unit =
            match NativeIntSource.tryAsManagedPointer n with
            | ValueSome ptr -> NativeIntSource.ofManagedPointer ptr |> shouldEqual n
            | ValueNone -> failwith $"expected %O{n} to be an address"

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genAddress) property)

    [<Test>]
    let ``tryAsManagedPointer gives no pointer for a native int that is not an address`` () : unit =
        let closed (n : int) : RuntimeTypeHandleTarget =
            RuntimeTypeHandleTarget.Closed (ConcreteTypeHandle.Concrete n)

        let genNotAnAddress : Gen<NativeIntSource> =
            Gen.oneof
                [
                    Gen.elements
                        [
                            NativeIntSource.TypeHandlePtr (closed 1)
                            NativeIntSource.TypeDescPtr (
                                RuntimeTypeHandleTarget.Closed (
                                    ConcreteTypeHandle.Pointer (ConcreteTypeHandle.Concrete 1)
                                )
                            )
                            NativeIntSource.MethodTablePtr (closed 1)
                            NativeIntSource.MethodTableAuxiliaryDataPtr (closed 1)
                            NativeIntSource.PerInstInfoPtr (ConcreteTypeHandle.Concrete 1)
                            NativeIntSource.PerInstDictPtr (ConcreteTypeHandle.Concrete 1)
                            NativeIntSource.MethodHandlePtr 99L
                            NativeIntSource.FieldHandlePtr 1234L
                            NativeIntSource.AssemblyHandle "System.Private.CoreLib"
                            NativeIntSource.ModuleHandle "System.Private.CoreLib"
                            NativeIntSource.MetadataImportHandle "System.Private.CoreLib"
                            NativeIntSource.EventPipeProviderPtr 1L
                            NativeIntSource.EventPipeEventPtr 1L
                        ]
                    // Zero included: hash bits that happen to be zero are still not the null pointer.
                    genBits |> Gen.map NativeIntSource.OpaqueHashBits
                    genSyntheticCrossArrayOffset
                    |> Gen.map NativeIntSource.SyntheticCrossArrayOffset
                ]

        let property (n : NativeIntSource) : unit =
            NativeIntSource.tryAsManagedPointer n |> shouldEqual ValueNone

        Check.One (propertyConfig, Prop.forAll (Arb.fromGen genNotAnAddress) property)
