namespace WoofWare.PawPrint

open System.Globalization
open System.Numerics

/// A NIST curve over a prime field (FIPS 186-4), `y^2 = x^3 - 3x + b` modulo `p`.
[<RequireQualifiedAccess>]
type EcCurve =
    | P256
    | P384
    | P521

/// A point of an `EcCurve`.
[<RequireQualifiedAccess>]
type internal EcPoint =
    /// The point at infinity, which is the group's zero.
    | Infinity
    /// Both coordinates are from 0 up to the curve's prime.
    | Affine of x : BigInteger * y : BigInteger

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module EcCurve =
    type private Constants =
        {
            Prime : BigInteger
            B : BigInteger
            Order : BigInteger
            Generator : EcPoint
        }

    let private constants (prime : string) (b : string) (order : string) (x : string) (y : string) : Constants =
        let parse (hex : string) : BigInteger =
            // The leading zero is what makes it positive.
            BigInteger.Parse ("0" + hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture)

        {
            Prime = parse prime
            B = parse b
            Order = parse order
            Generator = EcPoint.Affine (parse x, parse y)
        }

    let private p256 : Constants =
        constants
            ("FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF")
            ("5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B")
            ("FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551")
            ("6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296")
            ("4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5")

    let private p384 : Constants =
        constants
            ("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFE"
             + "FFFFFFFF0000000000000000FFFFFFFF")
            ("B3312FA7E23EE7E4988E056BE3F82D19181D9C6EFE8141120314088F5013875A"
             + "C656398D8A2ED19D2A85C8EDD3EC2AEF")
            ("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFC7634D81F4372DDF"
             + "581A0DB248B0A77AECEC196ACCC52973")
            ("AA87CA22BE8B05378EB1C71EF320AD746E1D3B628BA79B9859F741E082542A38"
             + "5502F25DBF55296C3A545E3872760AB7")
            ("3617DE4A96262C6F5D9E98BF9292DC29F8F41DBD289A147CE9DA3113B5F0B8C0"
             + "0A60B1CE1D7E819D7A431D7C90EA0E5F")

    let private p521 : Constants =
        constants
            ("1FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF"
             + "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF"
             + "FFF")
            ("51953EB9618E1C9A1F929A21A0B68540EEA2DA725B99B315F3B8B489918EF109"
             + "E156193951EC7E937B1652C0BD3BB1BF073573DF883D2C34F1EF451FD46B503F"
             + "00")
            ("1FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF"
             + "FFA51868783BF2F966B7FCC0148F709A5D03BB5C9B8899C47AEBB6FB71E91386"
             + "409")
            ("C6858E06B70404E9CD9E3ECB662395B4429C648139053FB521F828AF606B4D3D"
             + "BAA14B5E77EFE75928FE1DC127A2FFA8DE3348B3C1856A429BF97E7E31C2E5BD"
             + "66")
            ("11839296A789A3BC0045C8A5FB42C7D1BD998F54449579B446817AFBD17273E6"
             + "62C97EE72995EF42640C550B9013FAD0761353C7086A272C24088BE94769FD16"
             + "650")

    let private constantsOf (curve : EcCurve) : Constants =
        match curve with
        | EcCurve.P256 -> p256
        | EcCurve.P384 -> p384
        | EcCurve.P521 -> p521

    /// The number of elements in the field the coordinates are from.
    let prime (curve : EcCurve) : BigInteger = (constantsOf curve).Prime

    /// The number of points, which is prime.
    let order (curve : EcCurve) : BigInteger = (constantsOf curve).Order

    let internal generator (curve : EcCurve) : EcPoint = (constantsOf curve).Generator

    /// How many bits a coordinate has.
    let bits (curve : EcCurve) : int =
        match curve with
        | EcCurve.P256 -> 256
        | EcCurve.P384 -> 384
        | EcCurve.P521 -> 521

    let private reduce (p : BigInteger) (x : BigInteger) : BigInteger =
        let x = BigInteger.Remainder (x, p)
        if x.Sign < 0 then x + p else x

    /// Whether `point` satisfies the curve's equation, or is the point at infinity. Its coordinates can be any
    /// numbers.
    let internal contains (curve : EcCurve) (point : EcPoint) : bool =
        match point with
        | EcPoint.Infinity -> true
        | EcPoint.Affine (x, y) ->

        let constants = constantsOf curve
        let isElement (c : BigInteger) : bool = c.Sign >= 0 && c < constants.Prime

        isElement x
        && isElement y
        && (reduce constants.Prime (y * y - x * (x * x - BigInteger 3) - constants.B)).IsZero

    /// The point `(X / Z^2, Y / Z^3)`, or the point at infinity if `Z` is 0. Adding these takes no division.
    [<Struct>]
    type private Jacobian =
        {
            X : BigInteger
            Y : BigInteger
            Z : BigInteger
        }

    let private infinity : Jacobian =
        {
            X = BigInteger.One
            Y = BigInteger.One
            Z = BigInteger.Zero
        }

    let private ofPoint (point : EcPoint) : Jacobian =
        match point with
        | EcPoint.Infinity -> infinity
        | EcPoint.Affine (x, y) ->
            {
                X = x
                Y = y
                Z = BigInteger.One
            }

    let private toPoint (p : BigInteger) (point : Jacobian) : EcPoint =
        if point.Z.IsZero then
            EcPoint.Infinity
        else

        // By Fermat's little theorem.
        let inverse = BigInteger.ModPow (point.Z, p - BigInteger 2, p)
        let square = reduce p (inverse * inverse)
        EcPoint.Affine (reduce p (point.X * square), reduce p (point.Y * reduce p (square * inverse)))

    let private double (p : BigInteger) (point : Jacobian) : Jacobian =
        // This is right for infinity too. No point has order 2, which would need Y to be 0.
        let delta = reduce p (point.Z * point.Z)
        let gamma = reduce p (point.Y * point.Y)
        let beta = reduce p (point.X * gamma)
        // This is where it matters that the equation has -3.
        let alpha = reduce p (BigInteger 3 * (point.X - delta) * (point.X + delta))
        let x = reduce p (alpha * alpha - BigInteger 8 * beta)

        {
            X = x
            Y = reduce p (alpha * (BigInteger 4 * beta - x) - BigInteger 8 * gamma * gamma)
            Z = reduce p (BigInteger 2 * point.Y * point.Z)
        }

    let private addJacobian (p : BigInteger) (a : Jacobian) (b : Jacobian) : Jacobian =
        if a.Z.IsZero then
            b
        elif b.Z.IsZero then
            a
        else

        let aSquare = reduce p (a.Z * a.Z)
        let bSquare = reduce p (b.Z * b.Z)
        let aX = reduce p (a.X * bSquare)
        let bX = reduce p (b.X * aSquare)
        let aY = reduce p (a.Y * reduce p (bSquare * b.Z))
        let bY = reduce p (b.Y * reduce p (aSquare * a.Z))

        if aX = bX then
            if aY = bY then double p a else infinity
        else

        let h = reduce p (bX - aX)
        let r = reduce p (bY - aY)
        let hSquare = reduce p (h * h)
        let hCube = reduce p (hSquare * h)
        let v = reduce p (aX * hSquare)
        let x = reduce p (r * r - hCube - BigInteger 2 * v)

        {
            X = x
            Y = reduce p (r * (v - x) - aY * hCube)
            Z = reduce p (reduce p (a.Z * b.Z) * h)
        }

    /// The sum of two points of `curve`.
    let internal add (curve : EcCurve) (a : EcPoint) (b : EcPoint) : EcPoint =
        let p = prime curve
        addJacobian p (ofPoint a) (ofPoint b) |> toPoint p

    /// `point`, which must be of `curve`, added to itself `scalar` times. `scalar` must not be negative.
    let internal multiply (curve : EcCurve) (scalar : BigInteger) (point : EcPoint) : EcPoint =
        if scalar.Sign < 0 then
            failwith $"EcCurve.multiply: the scalar %O{scalar} is negative."

        let p = prime curve
        let point = ofPoint point

        let rec go (bit : int) (sum : Jacobian) : Jacobian =
            if bit < 0 then
                sum
            else

            let sum = double p sum

            if (scalar >>> bit).IsEven then
                sum
            else
                addJacobian p sum point
            |> go (bit - 1)

        go (int<int64> (scalar.GetBitLength ()) - 1) infinity |> toPoint p
