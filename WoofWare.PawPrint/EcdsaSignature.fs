namespace WoofWare.PawPrint

open System
open System.Collections.Immutable
open System.Numerics

/// The two numbers of an ECDSA signature.
type EcdsaSignature =
    {
        R : BigInteger
        S : BigInteger
    }

/// Why a hash cannot be signed.
[<RequireQualifiedAccess>]
type EcdsaSigningFailure =
    /// There is less room for the signature than the longest needs, whatever this one would.
    | BufferTooSmall
    | NoPrivateKey

/// ECDSA (FIPS 186-5), with signatures as OpenSSL has them: a DER SEQUENCE of two INTEGERs.
[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module EcdsaSignature =
    let toDer (signature : EcdsaSignature) : byte[] =
        Der.sequence [ Der.integer signature.R ; Der.integer signature.S ]

    /// The signature that `bytes` encodes, whose numbers need not be in range. `None` for anything but DER.
    let ofDer (bytes : byte[]) : EcdsaSignature option =
        match Der.tryRead Der.SequenceTag (ReadOnlyMemory<byte> bytes) with
        | None -> None
        | Some (contents, _) ->

        match Der.tryReadInteger contents with
        | None -> None
        | Some (r, rest) ->

        match Der.tryReadInteger rest with
        | None -> None
        | Some (s, _) ->

        let signature =
            {
                R = r
                S = s
            }

        // This finds whatever `Der` reads and DER does not allow, and anything left over.
        if toDer signature = bytes then Some signature else None

    /// How many bytes the longest signature by a key on `curve` has.
    let maxLength (curve : EcCurve) : int =
        let largest = EcCurve.order curve - BigInteger.One

        toDer
            {
                R = largest
                S = largest
            }
        |> Array.length

    /// Whether the numbers of `signature` are above 0 and below the curve's order, as those of every good one are.
    let isInRange (curve : EcCurve) (signature : EcdsaSignature) : bool =
        let isInRange (i : BigInteger) : bool = i.Sign > 0 && i < EcCurve.order curve
        isInRange signature.R && isInRange signature.S

    /// How many bytes at the start of a hash count towards a signature. The rest of a longer one make no difference.
    let hashLength (curve : EcCurve) : int =
        // The order has as many bits as a coordinate.
        (EcCurve.bits curve + 7) / 8

    /// The leftmost bits of `hash`, as many as the order of `curve` has.
    let private hashNumber (curve : EcCurve) (hash : ImmutableArray<byte>) : BigInteger =
        let length = min hash.Length (hashLength curve)

        RsaOctets.toInteger (hash.AsSpan(0, length).ToArray ())
        >>> max 0 (8 * length - EcCurve.bits curve)

    let private inverse (curve : EcCurve) (i : BigInteger) : BigInteger =
        // The order is prime.
        let order = EcCurve.order curve
        BigInteger.ModPow (i, order - BigInteger 2, order)

    /// How many random bytes `tryNonce` wants.
    let nonceRandomLength : int = 64

    /// A nonce for signing `hash` with the private number `d`. As long as `random` is random it is as likely to be any
    /// number from 1 up to the curve's order. If `random` has been used before, it is still a different one for a
    /// different `d`, or for a `hash` that has a different signature, and says nothing of `d`. `None` if other random bytes must be tried.
    let tryNonce
        (curve : EcCurve)
        (d : BigInteger)
        (hash : ImmutableArray<byte>)
        (random : ImmutableArray<byte>)
        : BigInteger option
        =
        if random.Length <> nonceRandomLength then
            failwith $"Asked for a nonce from %d{random.Length} random bytes rather than %d{nonceRandomLength}."

        // OpenSSL also makes it from the SHA-512 of these three, though not of just these bytes.
        let bits = EcCurve.bits curve
        let length = (bits + 7) / 8

        let block (index : int) : byte[] =
            RsaOctets.digest
                EvpDigestAlgorithm.Sha512
                [
                    [| byte<int> index |]
                    RsaOctets.ofInteger length d
                    RsaOctets.ofInteger length (hashNumber curve hash)
                    Seq.toArray random
                ]

        let bytes = Array.append (block 0) (block 1)

        let nonce =
            RsaOctets.toInteger (Array.truncate length bytes) >>> (8 * length - bits)

        if nonce.IsZero || nonce >= EcCurve.order curve then
            None
        else
            Some nonce

    /// The signature of `hash` by the private number `d`. `nonce` is a private number too, which must be random
    /// and used once, and `nonceX` is the X of its public point. `None` if that nonce will not do, as almost none
    /// will not.
    let trySign
        (curve : EcCurve)
        (d : BigInteger)
        (nonce : BigInteger)
        (nonceX : BigInteger)
        (hash : ImmutableArray<byte>)
        : EcdsaSignature option
        =
        let order = EcCurve.order curve
        let r = nonceX % order
        let s = inverse curve nonce * (hashNumber curve hash + r * d) % order

        if r.IsZero || s.IsZero then
            None
        else
            Some
                {
                    R = r
                    S = s
                }

    /// Whether `signature` is one of `hash` by the private number of the public point `(x, y)`, which must be on the
    /// curve.
    let verify
        (curve : EcCurve)
        (x : BigInteger)
        (y : BigInteger)
        (hash : ImmutableArray<byte>)
        (signature : EcdsaSignature)
        : bool
        =
        if not (isInRange curve signature) then
            false
        else

        let order = EcCurve.order curve
        let w = inverse curve signature.S

        let point =
            EcCurve.add
                curve
                (EcCurve.multiply curve (hashNumber curve hash * w % order) (EcCurve.generator curve))
                (EcCurve.multiply curve (signature.R * w % order) (EcPoint.Affine (x, y)))

        match point with
        | EcPoint.Infinity -> false
        | EcPoint.Affine (x, _) -> x % order = signature.R
