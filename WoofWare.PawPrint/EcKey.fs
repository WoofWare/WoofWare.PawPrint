namespace WoofWare.PawPrint

open System.Collections.Immutable
open System.Numerics

/// What can be wrong with the numbers of a key.
[<RequireQualifiedAccess>]
type EcKeyFault =
    /// Not even with its coordinates reduced modulo the curve's prime.
    | PointNotOnCurve
    /// The point would be on the curve if its coordinates were reduced modulo the curve's prime.
    | CoordinatesNotReduced
    /// The private number is negative, or is not below the curve's order.
    | PrivateNumberOutOfRange
    /// The private number is not the public point's.
    | PrivateNumberNotOfPoint
    /// The private number makes no public point.
    | PointAtInfinity

/// A public key, which is a point on a curve other than the one at infinity.
type EcPublicKey =
    private
        {
            Curve : EcCurve
            X : BigInteger
            Y : BigInteger
        }

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module EcPublicKey =
    let private modulo (n : BigInteger) (i : BigInteger) : BigInteger =
        let remainder = i % n
        if remainder.Sign < 0 then remainder + n else remainder

    /// The key with the point `(x, y)`, which can be any numbers.
    let ofPoint (curve : EcCurve) (x : BigInteger) (y : BigInteger) : Result<EcPublicKey, EcKeyFault> =
        let prime = EcCurve.prime curve
        let reducedX, reducedY = modulo prime x, modulo prime y

        if not (EcCurve.contains curve (EcPoint.Affine (reducedX, reducedY))) then
            Error EcKeyFault.PointNotOnCurve
        elif x <> reducedX || y <> reducedY then
            Error EcKeyFault.CoordinatesNotReduced
        else
            Ok
                {
                    Curve = curve
                    X = x
                    Y = y
                }

    let curve (key : EcPublicKey) : EcCurve = key.Curve

    /// The point's coordinates, each from 0 up to the curve's prime.
    let point (key : EcPublicKey) : BigInteger * BigInteger = key.X, key.Y

/// A private key: a number from 1 up to a curve's order, with the public key it makes.
type EcPrivateKey =
    private
        {
            Public : EcPublicKey
            Number : BigInteger
        }

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module EcPrivateKey =
    /// The key with the private number `d`, which can be any number.
    let ofNumber (curve : EcCurve) (d : BigInteger) : Result<EcPrivateKey, EcKeyFault> =
        let order = EcCurve.order curve

        if (d % order).IsZero then
            Error EcKeyFault.PointAtInfinity
        elif d.Sign < 0 || d >= order then
            Error EcKeyFault.PrivateNumberOutOfRange
        else

        match EcCurve.multiply curve d (EcCurve.generator curve) with
        | EcPoint.Affine (x, y) ->
            Ok
                {
                    Public =
                        {
                            Curve = curve
                            X = x
                            Y = y
                        }
                    Number = d
                }
        | EcPoint.Infinity ->
            failwith "logic error: the generator's order is the curve's, which is above d, and d is above 0"

    /// The key with the private number `d`, which can be any number, if its public key is `publicKey`.
    let ofPair (publicKey : EcPublicKey) (d : BigInteger) : Result<EcPrivateKey, EcKeyFault> =
        if d.Sign < 0 || d >= EcCurve.order publicKey.Curve then
            Error EcKeyFault.PrivateNumberOutOfRange
        else

        match ofNumber publicKey.Curve d with
        | Ok key when key.Public = publicKey -> Ok key
        | Ok _
        | Error _ -> Error EcKeyFault.PrivateNumberNotOfPoint

    /// A new key, which is as likely to be any on the curve.
    let generate (curve : EcCurve) (source : RandomSource<'state>) (state : 'state) : EcPrivateKey * 'state =
        // The order has as many bits as a coordinate.
        let bits = EcCurve.bits curve
        let mask = (BigInteger.One <<< bits) - BigInteger.One

        state
        |> RandomSource.untilSome (fun state ->
            let bytes, state = RandomSource.draw source ((bits + 7) / 8) state

            match ofNumber curve (RsaOctets.toInteger (Seq.toArray bytes) &&& mask) with
            | Ok key -> Some key, state
            // It was 0, or not below the order.
            | Error _ -> None, state
        )

    let publicKey (key : EcPrivateKey) : EcPublicKey = key.Public

    let curve (key : EcPrivateKey) : EcCurve = key.Public.Curve

    /// The private number.
    let number (key : EcPrivateKey) : BigInteger = key.Number

    /// The secret that the owners of `key` and of `peer` have in common (ECDH), which is the X of their product, as
    /// long as a coordinate. `None` if they are on different curves.
    let agree (key : EcPrivateKey) (peer : EcPublicKey) : ImmutableArray<byte> option =
        if peer.Curve <> key.Public.Curve then
            None
        else

        match EcCurve.multiply peer.Curve key.Number (EcPoint.Affine (peer.X, peer.Y)) with
        | EcPoint.Affine (x, _) ->
            RsaOctets.ofInteger ((EcCurve.bits peer.Curve + 7) / 8) x
            |> ImmutableArray.CreateRange
            |> Some
        | EcPoint.Infinity ->
            failwith "logic error: the order of a point on this curve is the curve's, which is above the private number"
