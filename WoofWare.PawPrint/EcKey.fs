namespace WoofWare.PawPrint

open System.Numerics

/// What an `EcKey` has besides its curve.
[<RequireQualifiedAccess>]
type EcKeyNumbers =
    /// The key has been made and not yet given any.
    | NotSet
    /// The coordinates of the public point, which is on the curve.
    | Public of x : BigInteger * y : BigInteger
    /// The public point's coordinates, and the private number, which is above 0 and below the curve's order,
    /// that the generator is multiplied by to make that point.
    | Private of x : BigInteger * y : BigInteger * d : BigInteger

type EcKey =
    {
        Curve : EcCurve
        Numbers : EcKeyNumbers
    }

/// What OpenSSL can find wrong with the numbers of a key.
[<RequireQualifiedAccess>]
type EcKeyFault =
    /// Not even with its coordinates reduced modulo the curve's prime.
    | PointNotOnCurve
    /// The point would be on the curve if its coordinates were reduced modulo the curve's prime.
    | CoordinatesNotReduced
    /// The private number is not below the curve's order.
    | PrivateNumberTooLarge
    /// The private number is not the public point's.
    | PrivateNumberNotOfPoint
    /// The private number makes no public point.
    | PointAtInfinity

/// Why two keys have no secret in common.
[<RequireQualifiedAccess>]
type EcAgreementFailure =
    | DifferentCurves
    | NoPrivateKey

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module EcKey =
    /// The key with the public point `(x, y)`, neither of which can be negative.
    let ofPublic (curve : EcCurve) (x : BigInteger) (y : BigInteger) : Result<EcKey, EcKeyFault> =
        let prime = EcCurve.prime curve

        if not (EcCurve.contains curve (EcPoint.Affine (x % prime, y % prime))) then
            Error EcKeyFault.PointNotOnCurve
        elif x >= prime || y >= prime then
            Error EcKeyFault.CoordinatesNotReduced
        else
            Ok
                {
                    Curve = curve
                    Numbers = EcKeyNumbers.Public (x, y)
                }

    /// The key with the private number `d`, which cannot be negative.
    let ofPrivate (curve : EcCurve) (d : BigInteger) : Result<EcKey, EcKeyFault> =
        let order = EcCurve.order curve

        match EcCurve.multiply curve (d % order) (EcCurve.generator curve) with
        | EcPoint.Infinity -> Error EcKeyFault.PointAtInfinity
        | EcPoint.Affine (x, y) ->
            if d >= order then
                Error EcKeyFault.PrivateNumberTooLarge
            else
                Ok
                    {
                        Curve = curve
                        Numbers = EcKeyNumbers.Private (x, y, d)
                    }

    /// The key with the public point `(x, y)` and the private number `d`, none of which can be negative.
    let ofPair (curve : EcCurve) (x : BigInteger) (y : BigInteger) (d : BigInteger) : Result<EcKey, EcKeyFault> =
        match ofPublic curve x y with
        | Error fault -> Error fault
        | Ok _ ->

        if d >= EcCurve.order curve then
            Error EcKeyFault.PrivateNumberTooLarge
        else

        match ofPrivate curve d with
        | Ok key when key.Numbers = EcKeyNumbers.Private (x, y, d) -> Ok key
        | Ok _
        | Error _ -> Error EcKeyFault.PrivateNumberNotOfPoint

    /// The secret that the owner of the private number `d` and the owner of the public point `(x, y)` have in common,
    /// which is the X of their product, as long as a coordinate. The point must be on the curve, and `d` above 0 and
    /// below the curve's order.
    let agree (curve : EcCurve) (d : BigInteger) (x : BigInteger) (y : BigInteger) : byte[] =
        match EcCurve.multiply curve d (EcPoint.Affine (x, y)) with
        | EcPoint.Affine (x, _) -> RsaOctets.ofInteger ((EcCurve.bits curve + 7) / 8) x
        | EcPoint.Infinity ->
            failwith "logic error: the order of a point on this curve is the curve's, which is above d"
