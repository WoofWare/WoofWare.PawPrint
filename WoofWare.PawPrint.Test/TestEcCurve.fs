namespace WoofWare.PawPrint.Test

open System
open System.Numerics
open System.Security.Cryptography
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestEcCurve =

    let private curves : EcCurve list = [ EcCurve.P256 ; EcCurve.P384 ; EcCurve.P521 ]

    let private hostCurve (curve : EcCurve) : ECCurve =
        match curve with
        | EcCurve.P256 -> ECCurve.NamedCurves.nistP256
        | EcCurve.P384 -> ECCurve.NamedCurves.nistP384
        | EcCurve.P521 -> ECCurve.NamedCurves.nistP521

    let private toInteger (bytes : byte[]) : BigInteger =
        BigInteger (ReadOnlySpan<byte> bytes, isUnsigned = true, isBigEndian = true)

    /// The textbook sum of two points, with a division for each.
    let private slowAdd (curve : EcCurve) (a : EcPoint) (b : EcPoint) : EcPoint =
        let p = EcCurve.prime curve

        let reduce (x : BigInteger) : BigInteger = ((x % p) + p) % p

        let divide (x : BigInteger) (y : BigInteger) : BigInteger =
            reduce (x * BigInteger.ModPow (reduce y, p - BigInteger 2, p))

        let along (slope : BigInteger) (ax : BigInteger, ay : BigInteger) (bx : BigInteger) : EcPoint =
            let x = reduce (slope * slope - ax - bx)
            EcPoint.Affine (x, reduce (slope * (ax - x) - ay))

        match a, b with
        | EcPoint.Infinity, other
        | other, EcPoint.Infinity -> other
        | EcPoint.Affine (ax, ay), EcPoint.Affine (bx, by) ->
            if ax <> bx then
                along (divide (by - ay) (bx - ax)) (ax, ay) bx
            elif ay = by then
                along (divide (BigInteger 3 * ax * ax - BigInteger 3) (BigInteger 2 * ay)) (ax, ay) bx
            else
                EcPoint.Infinity

    let private negate (curve : EcCurve) (point : EcPoint) : EcPoint =
        match point with
        | EcPoint.Infinity -> EcPoint.Infinity
        | EcPoint.Affine (x, y) -> EcPoint.Affine (x, EcCurve.prime curve - y)

    [<TestCaseSource(nameof curves)>]
    let ``the first multiples of the generator are its sums`` (curve : EcCurve) : unit =
        let generator = EcCurve.generator curve

        let mutable sum = EcPoint.Infinity

        for i in 0..40 do
            EcCurve.multiply curve (BigInteger i) generator |> shouldEqual sum
            EcCurve.contains curve sum |> shouldEqual true
            EcCurve.add curve sum generator |> shouldEqual (slowAdd curve sum generator)
            sum <- slowAdd curve sum generator

    [<TestCaseSource(nameof curves)>]
    let ``multiplying round the whole group comes back to zero`` (curve : EcCurve) : unit =
        let generator = EcCurve.generator curve
        let order = EcCurve.order curve
        Primality.isPrime order |> shouldEqual true
        Primality.isPrime (EcCurve.prime curve) |> shouldEqual true

        (EcCurve.prime curve).GetBitLength ()
        |> shouldEqual (int64<int> (EcCurve.bits curve))

        EcCurve.multiply curve order generator |> shouldEqual EcPoint.Infinity

        EcCurve.multiply curve (order - BigInteger.One) generator
        |> shouldEqual (negate curve generator)

        EcCurve.multiply curve (order + BigInteger 2) generator
        |> shouldEqual (slowAdd curve generator generator)

        EcCurve.multiply curve (BigInteger 5) EcPoint.Infinity
        |> shouldEqual EcPoint.Infinity

    let private genBytes : Gen<byte[]> =
        Gen.arrayOfLength 66 (Gen.choose (0, 255) |> Gen.map byte<int>)

    [<TestCaseSource(nameof curves)>]
    let ``multiplication turns sums into sums and products into products`` (curve : EcCurve) : unit =
        let generator = EcCurve.generator curve
        let order = EcCurve.order curve

        let property (a : byte[], b : byte[]) : unit =
            let a = toInteger a % order
            let b = toInteger b % order
            let aPoint = EcCurve.multiply curve a generator
            let bPoint = EcCurve.multiply curve b generator
            let sum = EcCurve.multiply curve ((a + b) % order) generator
            EcCurve.add curve aPoint bPoint |> shouldEqual sum
            slowAdd curve aPoint bPoint |> shouldEqual sum
            EcCurve.add curve aPoint (negate curve aPoint) |> shouldEqual EcPoint.Infinity

            EcCurve.multiply curve b aPoint
            |> shouldEqual (EcCurve.multiply curve (a * b % order) generator)

        Check.One (
            Config.QuickThrowOnFailure.WithMaxTest 25,
            Prop.forAll (Arb.fromGen (Gen.zip genBytes genBytes)) property
        )

    [<TestCaseSource(nameof curves)>]
    let ``public keys are the host's`` (curve : EcCurve) : unit =
        for _ in 1..5 do
            use ec = ECDsa.Create (hostCurve curve)
            let parameters = ec.ExportParameters true

            let expected = EcPoint.Affine (toInteger parameters.Q.X, toInteger parameters.Q.Y)

            EcCurve.multiply curve (toInteger parameters.D) (EcCurve.generator curve)
            |> shouldEqual expected

            EcCurve.contains curve expected |> shouldEqual true

    [<TestCaseSource(nameof curves)>]
    let ``a point is on the curve only with both its coordinates in the field`` (curve : EcCurve) : unit =
        let p = EcCurve.prime curve

        match EcCurve.generator curve with
        | EcPoint.Infinity -> failwith "The generator is not zero."
        | EcPoint.Affine (x, y) ->

        for x, y, expected in
            [
                x, y, true
                x, p - y, true
                x, y + BigInteger.One, false
                x + BigInteger.One, y, false
                y, x, false
                BigInteger.Zero, BigInteger.Zero, false
                // These satisfy the equation, and are not reduced.
                x + p, y, false
                x, y + p, false
                x - p, y, false
                x, -y, false
            ] do
            EcCurve.contains curve (EcPoint.Affine (x, y)) |> shouldEqual expected

        EcCurve.contains curve EcPoint.Infinity |> shouldEqual true

    [<Test>]
    let ``a negative scalar is refused`` () : unit =
        let exn =
            Assert.Catch (fun () ->
                EcCurve.multiply EcCurve.P256 BigInteger.MinusOne (EcCurve.generator EcCurve.P256)
                |> ignore<EcPoint>
            )

        exn.Message |> shouldContainText "negative"
