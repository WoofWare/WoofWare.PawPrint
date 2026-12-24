namespace WoofWare.PawPrint.Test

open System
open System.Numerics
open System.Security.Cryptography
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Elliptic curve keys without a guest. What is wrong with each was measured on real .NET 10 over every OpenSSL
/// that `OpenSslVersion` names, which agree, as the curves do.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestEcKey =

    let private curves : EcCurve list = [ EcCurve.P256 ; EcCurve.P384 ; EcCurve.P521 ]

    let private pointOf (curve : EcCurve) (d : BigInteger) : BigInteger * BigInteger =
        match EcCurve.multiply curve d (EcCurve.generator curve) with
        | EcPoint.Affine (x, y) -> x, y
        | EcPoint.Infinity -> failwith "Not a private number."

    let private isError (fault : EcKeyFault) (result : Result<EcKey, EcKeyFault>) : unit =
        result |> shouldEqual (Error fault)

    [<TestCaseSource(nameof curves)>]
    let ``every point is found to be what OpenSSL says, whatever the private number`` (curve : EcCurve) : unit =
        let p = EcCurve.prime curve
        let n = EcCurve.order curve
        let d = n / BigInteger 3
        let x, y = pointOf curve d
        let zero = BigInteger.Zero

        let numbers =
            [
                d
                zero
                n
                n - BigInteger.One
                n + BigInteger.One
                d + n
                d + BigInteger.One
            ]

        for x, y, fault in
            [
                x, (y + BigInteger.One) % p, EcKeyFault.PointNotOnCurve
                x + p, y, EcKeyFault.CoordinatesNotReduced
                x, y + p, EcKeyFault.CoordinatesNotReduced
                x + p, y + p, EcKeyFault.CoordinatesNotReduced
                p, y, EcKeyFault.PointNotOnCurve
                zero, zero, EcKeyFault.PointNotOnCurve
                zero, y, EcKeyFault.PointNotOnCurve
            ] do
            EcKey.ofPublic curve x y |> isError fault

            for d in numbers do
                EcKey.ofPair curve x y d |> isError fault

    [<TestCaseSource(nameof curves)>]
    let ``every private number is found to be what OpenSSL says`` (curve : EcCurve) : unit =
        let n = EcCurve.order curve
        let d = n / BigInteger 3
        let x, y = pointOf curve d
        let one = BigInteger.One
        let zero = BigInteger.Zero

        let key (numbers : EcKeyNumbers) : Result<EcKey, EcKeyFault> =
            Ok
                {
                    Curve = curve
                    Numbers = numbers
                }

        // With its point, and with the point that is that one's negative.
        EcKey.ofPublic curve x y |> shouldEqual (key (EcKeyNumbers.Public (x, y)))
        EcKey.ofPair curve x y d |> shouldEqual (key (EcKeyNumbers.Private (x, y, d)))
        let negative = EcCurve.prime curve - y

        EcKey.ofPublic curve x negative
        |> shouldEqual (key (EcKeyNumbers.Public (x, negative)))

        EcKey.ofPair curve x negative d |> isError EcKeyFault.PrivateNumberNotOfPoint

        EcKey.ofPair curve x negative (n - d)
        |> shouldEqual (key (EcKeyNumbers.Private (x, negative, n - d)))

        for other, fault in
            [
                zero, EcKeyFault.PrivateNumberNotOfPoint
                d + one, EcKeyFault.PrivateNumberNotOfPoint
                n - one, EcKeyFault.PrivateNumberNotOfPoint
                n, EcKeyFault.PrivateNumberTooLarge
                n + one, EcKeyFault.PrivateNumberTooLarge
                // This makes the same point.
                d + n, EcKeyFault.PrivateNumberTooLarge
            ] do
            EcKey.ofPair curve x y other |> isError fault

        // Without a point.
        EcKey.ofPrivate curve d |> shouldEqual (key (EcKeyNumbers.Private (x, y, d)))

        for good in [ one ; n - one ] do
            let x, y = pointOf curve good

            EcKey.ofPrivate curve good
            |> shouldEqual (key (EcKeyNumbers.Private (x, y, good)))

        for other, fault in
            [
                zero, EcKeyFault.PointAtInfinity
                n, EcKeyFault.PointAtInfinity
                n + one, EcKeyFault.PrivateNumberTooLarge
                d + n, EcKeyFault.PrivateNumberTooLarge
            ] do
            EcKey.ofPrivate curve other |> isError fault

    [<Test>]
    let ``the host's keys are good`` () : unit =
        let toInteger (bytes : byte[]) : BigInteger =
            BigInteger (ReadOnlySpan<byte> bytes, isUnsigned = true, isBigEndian = true)

        for curve, host in
            [
                EcCurve.P256, ECCurve.NamedCurves.nistP256
                EcCurve.P384, ECCurve.NamedCurves.nistP384
                EcCurve.P521, ECCurve.NamedCurves.nistP521
            ] do
            use ec = ECDsa.Create host
            let parameters = ec.ExportParameters true

            let x, y, d =
                toInteger parameters.Q.X, toInteger parameters.Q.Y, toInteger parameters.D

            let expected : Result<EcKey, EcKeyFault> =
                Ok
                    {
                        Curve = curve
                        Numbers = EcKeyNumbers.Private (x, y, d)
                    }

            EcKey.ofPair curve x y d |> shouldEqual expected
            EcKey.ofPrivate curve d |> shouldEqual expected

    [<TestCaseSource(nameof curves)>]
    let ``two keys agree on the secret that the host's do`` (curve : EcCurve) : unit =
        let host =
            match curve with
            | EcCurve.P256 -> ECCurve.NamedCurves.nistP256
            | EcCurve.P384 -> ECCurve.NamedCurves.nistP384
            | EcCurve.P521 -> ECCurve.NamedCurves.nistP521

        let toInteger (bytes : byte[]) : BigInteger =
            BigInteger (ReadOnlySpan<byte> bytes, isUnsigned = true, isBigEndian = true)

        let agree (ours : ECParameters) (theirs : ECParameters) : byte[] =
            EcKey.agree curve (toInteger ours.D) (toInteger theirs.Q.X) (toInteger theirs.Q.Y)

        for _ in 1..20 do
            use ours = ECDiffieHellman.Create host
            use theirs = ECDiffieHellman.Create host
            let expected = ours.DeriveRawSecretAgreement theirs.PublicKey
            let ours, theirs = ours.ExportParameters true, theirs.ExportParameters true
            agree ours theirs |> shouldEqual expected
            agree theirs ours |> shouldEqual expected

    [<TestCaseSource(nameof curves)>]
    let ``a secret is as long as a coordinate, however small it is`` (curve : EcCurve) : unit =
        let length = (EcCurve.bits curve + 7) / 8
        let generatorX, generatorY = pointOf curve BigInteger.One

        let limit = BigInteger.One <<< (8 * (length - 1))

        // The first private number whose point has an X that is a byte shorter than a coordinate, or more.
        let d, x =
            seq { 1..5000 }
            |> Seq.map (fun d -> BigInteger d, fst (pointOf curve (BigInteger d)))
            |> Seq.find (fun (_, x) -> x < limit)

        let secret = EcKey.agree curve d generatorX generatorY
        secret.Length |> shouldEqual length
        secret.[0] |> shouldEqual 0uy

        BigInteger (ReadOnlySpan<byte> secret, isUnsigned = true, isBigEndian = true)
        |> shouldEqual x
