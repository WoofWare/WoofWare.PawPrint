namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Numerics
open System.Security.Cryptography
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Elliptic curve keys. What is wrong with each was measured on real .NET 10 over OpenSSL 1.1.1w, 3.0.2, 3.0.22,
/// 3.5.10 and 3.6.5, which agree, as the curves do; except for the negative numbers, which it cannot be given.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestEcKey =

    let private curves : EcCurve list = [ EcCurve.P256 ; EcCurve.P384 ; EcCurve.P521 ]

    let private pointOf (curve : EcCurve) (d : BigInteger) : BigInteger * BigInteger =
        match EcCurve.multiply curve d (EcCurve.generator curve) with
        | EcPoint.Affine (x, y) -> x, y
        | EcPoint.Infinity -> failwith "Not a private number."

    let private toInteger (bytes : byte[]) : BigInteger =
        BigInteger (ReadOnlySpan<byte> bytes, isUnsigned = true, isBigEndian = true)

    let private get (result : Result<'key, EcKeyFault>) : 'key =
        match result with
        | Ok key -> key
        | Error fault -> failwith $"The key has the fault %O{fault}."

    let private publicKey (curve : EcCurve) (x : BigInteger) (y : BigInteger) : EcPublicKey =
        get (EcPublicKey.ofPoint curve x y)

    let private privateKey (curve : EcCurve) (d : BigInteger) : EcPrivateKey = get (EcPrivateKey.ofNumber curve d)

    [<TestCaseSource(nameof curves)>]
    let ``every point is found to be what OpenSSL says`` (curve : EcCurve) : unit =
        let p = EcCurve.prime curve
        let x, y = pointOf curve (EcCurve.order curve / BigInteger 3)
        let zero = BigInteger.Zero

        for x, y, fault in
            [
                x, (y + BigInteger.One) % p, EcKeyFault.PointNotOnCurve
                x + p, y, EcKeyFault.CoordinatesNotReduced
                x, y + p, EcKeyFault.CoordinatesNotReduced
                x + p, y + p, EcKeyFault.CoordinatesNotReduced
                p, y, EcKeyFault.PointNotOnCurve
                zero, zero, EcKeyFault.PointNotOnCurve
                zero, y, EcKeyFault.PointNotOnCurve
                // `y` and `-y` are both on the curve, and so is `y - p`, which is `y`.
                x, -y, EcKeyFault.CoordinatesNotReduced
                x, y - p, EcKeyFault.CoordinatesNotReduced
                x - p, y, EcKeyFault.CoordinatesNotReduced
                -x, y, EcKeyFault.PointNotOnCurve
            ] do
            EcPublicKey.ofPoint curve x y |> shouldEqual (Error fault)

        for y in [ y ; p - y ] do
            let key = publicKey curve x y
            EcPublicKey.point key |> shouldEqual (x, y)
            EcPublicKey.curve key |> shouldEqual curve

    [<TestCaseSource(nameof curves)>]
    let ``every private number is found to be what OpenSSL says`` (curve : EcCurve) : unit =
        let n = EcCurve.order curve
        let d = n / BigInteger 3
        let x, y = pointOf curve d
        let one = BigInteger.One
        let zero = BigInteger.Zero

        let check (publicKey : EcPublicKey) (d : BigInteger) (key : EcPrivateKey) : unit =
            EcPrivateKey.publicKey key |> shouldEqual publicKey
            EcPrivateKey.number key |> shouldEqual d
            EcPrivateKey.curve key |> shouldEqual curve

        // With its point, and with the point that is that one's negative.
        let point = publicKey curve x y
        let negative = publicKey curve x (EcCurve.prime curve - y)
        EcPrivateKey.ofPair point d |> get |> check point d
        EcPrivateKey.ofPair negative (n - d) |> get |> check negative (n - d)

        EcPrivateKey.ofPair negative d
        |> shouldEqual (Error EcKeyFault.PrivateNumberNotOfPoint)

        for other, fault in
            [
                zero, EcKeyFault.PrivateNumberNotOfPoint
                d + one, EcKeyFault.PrivateNumberNotOfPoint
                n - one, EcKeyFault.PrivateNumberNotOfPoint
                n, EcKeyFault.PrivateNumberOutOfRange
                n + one, EcKeyFault.PrivateNumberOutOfRange
                // These make the same point.
                d + n, EcKeyFault.PrivateNumberOutOfRange
                d - n, EcKeyFault.PrivateNumberOutOfRange
            ] do
            EcPrivateKey.ofPair point other |> shouldEqual (Error fault)

        // Without a point.
        privateKey curve d |> check point d

        for good in [ one ; n - one ] do
            let x, y = pointOf curve good
            privateKey curve good |> check (publicKey curve x y) good

        for other, fault in
            [
                zero, EcKeyFault.PointAtInfinity
                n, EcKeyFault.PointAtInfinity
                -n, EcKeyFault.PointAtInfinity
                n + one, EcKeyFault.PrivateNumberOutOfRange
                d + n, EcKeyFault.PrivateNumberOutOfRange
                d - n, EcKeyFault.PrivateNumberOutOfRange
            ] do
            EcPrivateKey.ofNumber curve other |> shouldEqual (Error fault)

    let private hostCurve (curve : EcCurve) : ECCurve =
        match curve with
        | EcCurve.P256 -> ECCurve.NamedCurves.nistP256
        | EcCurve.P384 -> ECCurve.NamedCurves.nistP384
        | EcCurve.P521 -> ECCurve.NamedCurves.nistP521

    /// The host's key, whose two halves must be a pair.
    let private ofHost (curve : EcCurve) (parameters : ECParameters) : EcPrivateKey =
        let publicKey =
            publicKey curve (toInteger parameters.Q.X) (toInteger parameters.Q.Y)

        get (EcPrivateKey.ofPair publicKey (toInteger parameters.D))

    [<TestCaseSource(nameof curves)>]
    let ``the host's keys are good`` (curve : EcCurve) : unit =
        use ec = ECDsa.Create (hostCurve curve)
        let parameters = ec.ExportParameters true

        privateKey curve (toInteger parameters.D)
        |> shouldEqual (ofHost curve parameters)

    [<TestCaseSource(nameof curves)>]
    let ``two keys agree on the secret that the host's do`` (curve : EcCurve) : unit =
        let agree (ours : EcPrivateKey) (theirs : EcPrivateKey) : byte[] =
            EcPrivateKey.agree ours (EcPrivateKey.publicKey theirs)
            |> Option.get
            |> Seq.toArray

        for _ in 1..20 do
            use ours = ECDiffieHellman.Create (hostCurve curve)
            use theirs = ECDiffieHellman.Create (hostCurve curve)
            let expected = ours.DeriveRawSecretAgreement theirs.PublicKey

            let ours, theirs =
                ofHost curve (ours.ExportParameters true), ofHost curve (theirs.ExportParameters true)

            agree ours theirs |> shouldEqual expected
            agree theirs ours |> shouldEqual expected

    [<Test>]
    let ``keys on different curves have no secret in common`` () : unit =
        for ours in curves do
            for theirs in curves do
                let peer = EcPrivateKey.publicKey (privateKey theirs (BigInteger 3))

                (EcPrivateKey.agree (privateKey ours (BigInteger 2)) peer).IsSome
                |> shouldEqual (ours = theirs)

    [<TestCaseSource(nameof curves)>]
    let ``a secret is as long as a coordinate, however small it is`` (curve : EcCurve) : unit =
        let length = (EcCurve.bits curve + 7) / 8
        let generator = EcPrivateKey.publicKey (privateKey curve BigInteger.One)

        let limit = BigInteger.One <<< (8 * (length - 1))

        // The first private number whose point has an X that is a byte shorter than a coordinate, or more.
        let d, x =
            seq { 1..5000 }
            |> Seq.map (fun d -> BigInteger d, fst (pointOf curve (BigInteger d)))
            |> Seq.find (fun (_, x) -> x < limit)

        let secret : ImmutableArray<byte> =
            Option.get (EcPrivateKey.agree (privateKey curve d) generator)

        secret.Length |> shouldEqual length
        secret.[0] |> shouldEqual 0uy
        toInteger (Seq.toArray secret) |> shouldEqual x
