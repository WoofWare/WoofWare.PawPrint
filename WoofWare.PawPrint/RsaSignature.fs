namespace WoofWare.PawPrint

open System
open System.Collections.Immutable

/// The two signature schemes of PKCS#1 (RFC 8017).
[<RequireQualifiedAccess>]
type RsaSignatureScheme =
    /// RSASSA-PKCS1-v1_5.
    | Pkcs1
    /// RSASSA-PSS with MGF1, one digest throughout, and a salt as long as the digest.
    | Pss

/// Why there is no signature.
[<RequireQualifiedAccess>]
type RsaSigningFailure =
    /// The hash is not as long as the digest it is said to be of.
    | WrongHashLength
    /// There is no room in the modulus for the encoded hash.
    | KeyTooSmall
    /// The primes of the key are not two odd primes.
    | PrimesNotOddPrimes

[<RequireQualifiedAccess>]
module RsaSignature =
    /// The `DigestInfo` of `hash` in DER.
    let private digestInfo (algorithm : DigestAlgorithm) (hash : byte[]) : byte[] =
        let identifier =
            match algorithm with
            | DigestAlgorithm.Md5 -> "06082A864886F70D0205"
            | DigestAlgorithm.Sha1 -> "06052B0E03021A"
            | DigestAlgorithm.Sha256 -> "0609608648016503040201"
            | DigestAlgorithm.Sha384 -> "0609608648016503040202"
            | DigestAlgorithm.Sha512 -> "0609608648016503040203"
            | DigestAlgorithm.Sha3_256 -> "0609608648016503040208"
            | DigestAlgorithm.Sha3_384 -> "0609608648016503040209"
            | DigestAlgorithm.Sha3_512 -> "060960864801650304020A"
            |> Convert.FromHexString
            |> ImmutableArray.CreateRange

        let parameters = Der.value Der.NullTag ImmutableArray<byte>.Empty

        Der.sequence
            [
                Der.sequence [ identifier ; parameters ]
                Der.value Der.OctetStringTag (ImmutableArray.CreateRange hash)
            ]
        |> Seq.toArray

    /// How many bytes PSS encodes into, which is one fewer than the modulus has if that has one bit more than
    /// a whole number of bytes.
    let private pssLength (key : RsaPublicKey) : int = (RsaPublicKey.bits key - 1 + 7) / 8

    /// Whether the modulus of `key` has room for the encoding of a hash by `algorithm`.
    let hasRoom (algorithm : DigestAlgorithm) (scheme : RsaSignatureScheme) (key : RsaPublicKey) : bool =
        let digestSize = DigestAlgorithm.digestSize algorithm

        match scheme with
        | RsaSignatureScheme.Pkcs1 ->
            // At least eight bytes of padding, and three that are fixed.
            RsaPublicKey.size key
            >= (digestInfo algorithm (Array.zeroCreate digestSize)).Length + 11
        | RsaSignatureScheme.Pss -> pssLength key >= 2 * digestSize + 2

    /// EMSA-PKCS1-v1_5, as long as the modulus.
    let private encodePkcs1 (algorithm : DigestAlgorithm) (hash : byte[]) (key : RsaPublicKey) : byte[] =
        let info = digestInfo algorithm hash

        Array.concat
            [
                [| 0uy ; 1uy |]
                Array.create (RsaPublicKey.size key - info.Length - 3) 0xFFuy
                [| 0uy |]
                info
            ]

    let private pssDigest (algorithm : DigestAlgorithm) (hash : byte[]) (salt : byte[]) : byte[] =
        RsaOctets.digest algorithm [ Array.zeroCreate 8 ; hash ; salt ]

    /// The bits of the first byte of a PSS encoding that the modulus has room for.
    let private pssFirstByte (key : RsaPublicKey) : byte =
        0xFFuy >>> (8 * pssLength key - (RsaPublicKey.bits key - 1))

    /// EMSA-PSS, `pssLength` bytes long.
    let private encodePss
        (algorithm : DigestAlgorithm)
        (hash : byte[])
        (salt : ImmutableArray<byte>)
        (key : RsaPublicKey)
        : byte[]
        =
        let salt = Seq.toArray salt
        let inner = pssDigest algorithm hash salt

        let masked =
            Array.concat
                [
                    Array.zeroCreate (pssLength key - salt.Length - inner.Length - 2)
                    [| 1uy |]
                    salt
                ]
            |> RsaOctets.mask algorithm inner

        masked.[0] <- masked.[0] &&& pssFirstByte key
        Array.concat [ masked ; inner ; [| 0xBCuy |] ]

    /// `encode` is given the hash.
    let private sign
        (algorithm : DigestAlgorithm)
        (scheme : RsaSignatureScheme)
        (encode : byte[] -> byte[])
        (hash : ImmutableArray<byte>)
        (key : RsaPrivateKey)
        : Result<ImmutableArray<byte>, RsaSigningFailure>
        =
        if hash.Length <> DigestAlgorithm.digestSize algorithm then
            Error RsaSigningFailure.WrongHashLength
        elif not (hasRoom algorithm scheme key.Public) then
            Error RsaSigningFailure.KeyTooSmall
        else

        match RsaPrivateKey.operation key (RsaOctets.toInteger (encode (Seq.toArray hash))) with
        | None -> Error RsaSigningFailure.PrimesNotOddPrimes
        | Some signature ->
            RsaOctets.ofInteger (RsaPublicKey.size key.Public) signature
            |> ImmutableArray.CreateRange
            |> Ok

    /// The PKCS#1 signature of `hash`, which is as long as the modulus. The key must pass `RsaPrivateKey.check`.
    let signPkcs1
        (algorithm : DigestAlgorithm)
        (hash : ImmutableArray<byte>)
        (key : RsaPrivateKey)
        : Result<ImmutableArray<byte>, RsaSigningFailure>
        =
        sign algorithm RsaSignatureScheme.Pkcs1 (fun hash -> encodePkcs1 algorithm hash key.Public) hash key

    /// The PSS signature of `hash` with `salt`, which must be random, and as long as the digest. It is as long as the
    /// modulus. The key must pass `RsaPrivateKey.check`.
    let signPss
        (algorithm : DigestAlgorithm)
        (hash : ImmutableArray<byte>)
        (salt : ImmutableArray<byte>)
        (key : RsaPrivateKey)
        : Result<ImmutableArray<byte>, RsaSigningFailure>
        =
        let digestSize = DigestAlgorithm.digestSize algorithm

        if salt.Length <> digestSize then
            invalidArg (nameof salt) $"the salt for %O{algorithm} is %d{digestSize} bytes, not %d{salt.Length}"

        sign algorithm RsaSignatureScheme.Pss (fun hash -> encodePss algorithm hash salt key.Public) hash key

    let private isPssOf (algorithm : DigestAlgorithm) (hash : byte[]) (key : RsaPublicKey) (encoded : byte[]) : bool =
        let digestSize = DigestAlgorithm.digestSize algorithm
        let masked = Array.truncate (encoded.Length - digestSize - 1) encoded
        let inner = Array.sub encoded masked.Length digestSize

        if Array.last encoded <> 0xBCuy || masked.[0] &&& ~~~(pssFirstByte key) <> 0uy then
            false
        else

        let block = RsaOctets.mask algorithm inner masked
        block.[0] <- block.[0] &&& pssFirstByte key
        let padding, salt = Array.splitAt (block.Length - digestSize) block

        Array.last padding = 1uy
        && Array.forall (fun b -> b = 0uy) (Array.truncate (padding.Length - 1) padding)
        && pssDigest algorithm hash salt = inner

    /// Whether `signature` is one of `hash` by the private key of `key`, which must pass `RsaPublicKey.check`.
    let verify
        (algorithm : DigestAlgorithm)
        (scheme : RsaSignatureScheme)
        (hash : ImmutableArray<byte>)
        (signature : ImmutableArray<byte>)
        (key : RsaPublicKey)
        : bool
        =
        let length = RsaPublicKey.size key

        if
            signature.Length <> length
            || hash.Length <> DigestAlgorithm.digestSize algorithm
            || not (hasRoom algorithm scheme key)
        then
            false
        else

        match RsaPublicKey.operation key (RsaOctets.toInteger (Seq.toArray signature)) with
        | None -> false
        | Some encoded ->

        let hash = Seq.toArray hash
        let encoded = RsaOctets.ofInteger length encoded

        match scheme with
        | RsaSignatureScheme.Pkcs1 -> encoded = encodePkcs1 algorithm hash key
        | RsaSignatureScheme.Pss ->
            let spare = length - pssLength key

            Array.forall (fun b -> b = 0uy) (Array.truncate spare encoded)
            && isPssOf algorithm hash key (Array.skip spare encoded)
