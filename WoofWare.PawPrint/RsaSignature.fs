namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable
open System.Numerics

/// The two signature schemes of PKCS#1 (RFC 8017).
[<RequireQualifiedAccess>]
type RsaSignatureScheme =
    /// RSASSA-PKCS1-v1_5.
    | Pkcs1
    /// RSASSA-PSS with MGF1, one digest throughout, and a salt as long as the digest.
    | Pss

/// Why a hash cannot be signed.
[<RequireQualifiedAccess>]
type RsaSigningFailure =
    | NoPrivateKey
    /// The hash is not as long as the digest it is said to be of.
    | WrongHashLength
    /// There is no room in the modulus for the encoded hash.
    | KeyTooSmall of RsaSignatureScheme

[<RequireQualifiedAccess>]
module RsaSignature =
    /// How many bytes a signature by `key` has.
    let length (key : RsaKey) : int = (RsaKey.bits key + 7) / 8

    /// The `DigestInfo` of `hash` in DER.
    let private digestInfo (algorithm : EvpDigestAlgorithm) (hash : byte[]) : byte[] =
        let identifier =
            match algorithm with
            | EvpDigestAlgorithm.Md5 -> "06082A864886F70D0205"
            | EvpDigestAlgorithm.Sha1 -> "06052B0E03021A"
            | EvpDigestAlgorithm.Sha256 -> "0609608648016503040201"
            | EvpDigestAlgorithm.Sha384 -> "0609608648016503040202"
            | EvpDigestAlgorithm.Sha512 -> "0609608648016503040203"
            | EvpDigestAlgorithm.Sha3_256 -> "0609608648016503040208"
            | EvpDigestAlgorithm.Sha3_384 -> "0609608648016503040209"
            | EvpDigestAlgorithm.Sha3_512 -> "060960864801650304020A"
            |> Convert.FromHexString

        let parameters = Der.value Der.NullTag [||]
        Der.sequence [ Der.sequence [ identifier ; parameters ] ; Der.value Der.OctetStringTag hash ]

    /// How many bytes PSS encodes into, which is one fewer than the modulus has if that has one bit more than
    /// a whole number of bytes.
    let private pssLength (key : RsaKey) : int = (RsaKey.bits key - 1 + 7) / 8

    /// Whether the modulus of `key` has room for a hash by `algorithm`.
    let private hasRoom (algorithm : EvpDigestAlgorithm) (scheme : RsaSignatureScheme) (key : RsaKey) : bool =
        let digestSize = EvpDigestAlgorithm.digestSize algorithm

        match scheme with
        | RsaSignatureScheme.Pkcs1 ->
            // At least eight bytes of padding, and three that are fixed.
            length key >= (digestInfo algorithm (Array.zeroCreate digestSize)).Length + 11
        | RsaSignatureScheme.Pss -> pssLength key >= 2 * digestSize + 2

    /// Everything that stops `key` from signing a hash by `algorithm` of `hashLength` bytes.
    let failures
        (algorithm : EvpDigestAlgorithm)
        (scheme : RsaSignatureScheme)
        (hashLength : int)
        (key : RsaKey)
        : RsaSigningFailure Set
        =
        [
            if key.Private.IsNone then
                RsaSigningFailure.NoPrivateKey
            if hashLength <> EvpDigestAlgorithm.digestSize algorithm then
                RsaSigningFailure.WrongHashLength
            if not (hasRoom algorithm scheme key) then
                RsaSigningFailure.KeyTooSmall scheme
        ]
        |> Set.ofList

    let private digest (algorithm : EvpDigestAlgorithm) (parts : byte[] list) : byte[] =
        (EvpDigestState.fresh algorithm, parts)
        ||> List.fold (fun state part -> EvpDigestState.update (ImmutableArray.CreateRange part) state)
        |> EvpDigestState.digest
        |> Seq.toArray

    /// `bytes` exclusive-or'd with the output of MGF1 on `seed`.
    let private mask (algorithm : EvpDigestAlgorithm) (seed : byte[]) (bytes : byte[]) : byte[] =
        let digestSize = EvpDigestAlgorithm.digestSize algorithm

        let stream =
            Array.init
                ((bytes.Length + digestSize - 1) / digestSize)
                (fun i ->
                    // The block's number, in four bytes with the greatest first.
                    let counter = Array.zeroCreate 4
                    BinaryPrimitives.WriteInt32BigEndian (Span<byte> counter, i)
                    digest algorithm [ seed ; counter ]
                )
            |> Array.concat

        Array.map2 (^^^) bytes (Array.truncate bytes.Length stream)

    /// EMSA-PKCS1-v1_5, as long as the modulus.
    let private encodePkcs1 (algorithm : EvpDigestAlgorithm) (hash : byte[]) (key : RsaKey) : byte[] =
        let info = digestInfo algorithm hash

        Array.concat
            [
                [| 0uy ; 1uy |]
                Array.create (length key - info.Length - 3) 0xFFuy
                [| 0uy |]
                info
            ]

    let private pssDigest (algorithm : EvpDigestAlgorithm) (hash : byte[]) (salt : byte[]) : byte[] =
        digest algorithm [ Array.zeroCreate 8 ; hash ; salt ]

    /// The bits of the first byte of a PSS encoding that the modulus has room for.
    let private pssFirstByte (key : RsaKey) : byte =
        0xFFuy >>> (8 * pssLength key - (RsaKey.bits key - 1))

    /// EMSA-PSS, `pssLength` bytes long.
    let private encodePss
        (algorithm : EvpDigestAlgorithm)
        (hash : byte[])
        (salt : ImmutableArray<byte>)
        (key : RsaKey)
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
            |> mask algorithm inner

        masked.[0] <- masked.[0] &&& pssFirstByte key
        Array.concat [ masked ; inner ; [| 0xBCuy |] ]

    let private toInteger (bytes : byte[]) : BigInteger =
        BigInteger (ReadOnlySpan<byte> bytes, isUnsigned = true, isBigEndian = true)

    /// `i` in `length` bytes, which it must fit in.
    let private ofInteger (length : int) (i : BigInteger) : byte[] =
        let bytes = i.ToByteArray (isUnsigned = true, isBigEndian = true)
        Array.append (Array.zeroCreate (length - bytes.Length)) bytes

    let private signEncoded (key : RsaKey) (encoded : byte[]) : ImmutableArray<byte> option =
        toInteger encoded
        |> RsaKey.privateOperation key
        |> Option.map (ofInteger (length key) >> ImmutableArray.CreateRange)

    /// The PKCS#1 signature of `hash`. There must be no `failures`. `None` if `RsaKey.privateOperation` has no
    /// answer for `key`.
    let signPkcs1
        (algorithm : EvpDigestAlgorithm)
        (hash : ImmutableArray<byte>)
        (key : RsaKey)
        : ImmutableArray<byte> option
        =
        encodePkcs1 algorithm (Seq.toArray hash) key |> signEncoded key

    /// The PSS signature of `hash` with `salt`, which must be as long as the digest. There must be no
    /// `failures`. `None` if `RsaKey.privateOperation` has no answer for `key`.
    let signPss
        (algorithm : EvpDigestAlgorithm)
        (hash : ImmutableArray<byte>)
        (salt : ImmutableArray<byte>)
        (key : RsaKey)
        : ImmutableArray<byte> option
        =
        encodePss algorithm (Seq.toArray hash) salt key |> signEncoded key

    let private isPssOf (algorithm : EvpDigestAlgorithm) (hash : byte[]) (key : RsaKey) (encoded : byte[]) : bool =
        let digestSize = EvpDigestAlgorithm.digestSize algorithm
        let masked = Array.truncate (encoded.Length - digestSize - 1) encoded
        let inner = Array.sub encoded masked.Length digestSize

        if Array.last encoded <> 0xBCuy || masked.[0] &&& ~~~(pssFirstByte key) <> 0uy then
            false
        else

        let block = mask algorithm inner masked
        block.[0] <- block.[0] &&& pssFirstByte key
        let padding, salt = Array.splitAt (block.Length - digestSize) block

        Array.last padding = 1uy
        && Array.forall (fun b -> b = 0uy) (Array.truncate (padding.Length - 1) padding)
        && pssDigest algorithm hash salt = inner

    /// Whether a signature by `key` can have `signatureLength` bytes. OpenSSL takes a PSS signature with fewer
    /// bytes than the modulus as the number they make, so that zeros at its start can be left out.
    let canHaveLength (scheme : RsaSignatureScheme) (signatureLength : int) (key : RsaKey) : bool =
        match scheme with
        | RsaSignatureScheme.Pkcs1 -> signatureLength = length key
        | RsaSignatureScheme.Pss -> signatureLength > 0 && signatureLength <= length key

    /// Whether `signature` is one of `hash` by `key`, as OpenSSL answers.
    let verify
        (algorithm : EvpDigestAlgorithm)
        (scheme : RsaSignatureScheme)
        (hash : ImmutableArray<byte>)
        (signature : ImmutableArray<byte>)
        (key : RsaKey)
        : bool
        =
        let length = length key

        if
            not (canHaveLength scheme signature.Length key)
            || hash.Length <> EvpDigestAlgorithm.digestSize algorithm
            || not (hasRoom algorithm scheme key)
        then
            false
        else

        match RsaKey.publicOperation key (toInteger (Seq.toArray signature)) with
        | None -> false
        | Some encoded ->

        let hash = Seq.toArray hash
        let encoded = ofInteger length encoded

        match scheme with
        | RsaSignatureScheme.Pkcs1 -> encoded = encodePkcs1 algorithm hash key
        | RsaSignatureScheme.Pss ->
            let spare = length - pssLength key

            Array.forall (fun b -> b = 0uy) (Array.truncate spare encoded)
            && isPssOf algorithm hash key (Array.skip spare encoded)
