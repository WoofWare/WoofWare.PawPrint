namespace WoofWare.PawPrint

type ThreadId =
    | ThreadId of int

    override this.ToString () =
        match this with
        | ThreadId.ThreadId i -> $"%i{i}"



/// Currently this is just an opaque handle; it can't be treated as a pointer.
type ManagedHeapAddress =
    | ManagedHeapAddress of int

    override this.ToString () : string =
        match this with
        | ManagedHeapAddress.ManagedHeapAddress i -> $"<object #%i{i}>"

/// Opaque address for PawPrint's emulated GC handle table.
type GcHandleAddress =
    | GcHandleAddress of int

    override this.ToString () : string =
        match this with
        | GcHandleAddress.GcHandleAddress i -> $"<GC handle #%i{i}>"

type FrameId =
    | FrameId of int

    override this.ToString () =
        match this with
        | FrameId.FrameId i -> $"<frame #%i{i}>"

/// Opaque handle for a localloc block owned by a single method frame.
type StackMemoryBlockId =
    | StackMemoryBlockId of int

    override this.ToString () =
        match this with
        | StackMemoryBlockId.StackMemoryBlockId i -> $"<stack memory block #%i{i}>"

/// Opaque handle for a native-heap block allocated by `Marshal.AllocHGlobal` /
/// `NativeMemory.Alloc` and freed by `Marshal.FreeHGlobal` / `NativeMemory.Free`.
/// Globally scoped within the IlMachineState (not frame-local). Freeing deletes
/// the block from the pool so subsequent reads or writes through any retained
/// byref fail loudly — the deterministic simulator catches use-after-free at the
/// site that exercises the dangling pointer.
type NativeMemoryBlockId =
    | NativeMemoryBlockId of int

    override this.ToString () =
        match this with
        | NativeMemoryBlockId.NativeMemoryBlockId i -> $"<native memory block #%i{i}>"

/// Opaque handle for a `System.Threading.LowLevelMonitor` allocated by the
/// `SystemNative_LowLevelMonitor_Create` QCall. Round-trips through guest code
/// as an `IntPtr` (see `NativeIntSource.LowLevelMonitorPtr`). Globally scoped
/// within the `IlMachineState`; never reused after Destroy so that
/// use-after-free is caught at the use site.
type LowLevelMonitorId =
    | LowLevelMonitorId of int

    override this.ToString () =
        match this with
        | LowLevelMonitorId.LowLevelMonitorId i -> $"<low-level monitor #%i{i}>"

/// Opaque handle for a Win32-shaped wait handle (semaphore today; event/mutex
/// in future PRs) minted by the `CreateSemaphoreExW` / `CreateEventExW` /
/// `CreateMutexExW` QCalls. Round-trips through guest code as an `IntPtr` (see
/// `NativeIntSource.WaitHandlePtr`), wrapped by the BCL in a `SafeWaitHandle`.
/// Globally scoped within the `IlMachineState`; never reused after `CloseHandle`
/// so that use-after-free is caught at the use site.
type WaitHandleId =
    | WaitHandleId of int

    override this.ToString () =
        match this with
        | WaitHandleId.WaitHandleId i -> $"<wait handle #%i{i}>"

/// An algorithm of the emulated OpenSSL shim's whose digests are all of one length.
[<RequireQualifiedAccess>]
type EvpDigestAlgorithm =
    | Md5
    | Sha1
    | Sha256
    | Sha384
    | Sha512
    | Sha3_256
    | Sha3_384
    | Sha3_512

    override this.ToString () =
        match this with
        | EvpDigestAlgorithm.Md5 -> "MD5"
        | EvpDigestAlgorithm.Sha1 -> "SHA-1"
        | EvpDigestAlgorithm.Sha256 -> "SHA-256"
        | EvpDigestAlgorithm.Sha384 -> "SHA-384"
        | EvpDigestAlgorithm.Sha512 -> "SHA-512"
        | EvpDigestAlgorithm.Sha3_256 -> "SHA3-256"
        | EvpDigestAlgorithm.Sha3_384 -> "SHA3-384"
        | EvpDigestAlgorithm.Sha3_512 -> "SHA3-512"

/// An algorithm of the emulated OpenSSL shim's whose output is as long as its caller asks for: an
/// extendable-output function.
[<RequireQualifiedAccess>]
type EvpXofAlgorithm =
    | Shake128
    | Shake256

    override this.ToString () =
        match this with
        | EvpXofAlgorithm.Shake128 -> "SHAKE128"
        | EvpXofAlgorithm.Shake256 -> "SHAKE256"

/// What a `const EVP_MD*` names. Round-trips through guest code as an `IntPtr` (see
/// `OpenSslPointer.EvpMd`), which `Interop.Crypto` caches in a static and hands back to every other EVP
/// entry point.
[<RequireQualifiedAccess>]
type EvpMdAlgorithm =
    | Digest of EvpDigestAlgorithm
    | Xof of EvpXofAlgorithm

    override this.ToString () =
        match this with
        | EvpMdAlgorithm.Digest algorithm -> $"%O{algorithm}"
        | EvpMdAlgorithm.Xof algorithm -> $"%O{algorithm}"

/// A value of the Objective-C runtime that `libobjc`'s entry points hand to the guest, which
/// holds it as an `IntPtr` (see `NativeIntSource.ObjcPtr`) and hands it back to `objc_msgSend`.
/// Only the values macOS CoreLib's `Interop.libobjc.GetOperatingSystemVersion` asks for exist.
[<RequireQualifiedAccess>]
type ObjcHandle =
    /// The `Class` `objc_getClass("NSProcessInfo")` returns: Foundation's `NSProcessInfo`.
    | NSProcessInfoClass
    /// The `SEL` `sel_getUid` returns for this name. The runtime registers a selector for any
    /// name and returns one value per name, so a selector is its name.
    | Selector of name : string
    /// The object `+[NSProcessInfo processInfo]` returns: the process's one `NSProcessInfo`.
    | ProcessInfo

    override this.ToString () =
        match this with
        | ObjcHandle.NSProcessInfoClass -> "<Class NSProcessInfo>"
        | ObjcHandle.Selector name -> $"<SEL %s{name}>"
        | ObjcHandle.ProcessInfo -> "<NSProcessInfo processInfo>"

/// Opaque handle for one `EVP_MD_CTX` minted by `CryptoNative_EvpMdCtxCreate` or
/// `CryptoNative_EvpMdCtxCopyEx`. Round-trips through guest code as an `IntPtr` (see
/// `OpenSslPointer.EvpMdCtx`), wrapped by the BCL in a `SafeEvpMdCtxHandle`. Globally
/// scoped within the `IlMachineState`; never reused after `CryptoNative_EvpMdCtxDestroy` so
/// that use-after-free is caught at the use site.
type EvpMdCtxHandle =
    | EvpMdCtxHandle of int64

    override this.ToString () =
        match this with
        | EvpMdCtxHandle.EvpMdCtxHandle i -> $"<EVP_MD_CTX #%i{i}>"

/// Opaque handle for one HMAC context minted by `CryptoNative_HmacCreate` or `CryptoNative_HmacCopy`.
/// Round-trips through guest code as an `IntPtr` (see `OpenSslPointer.HmacCtx`), wrapped by the BCL
/// in a `SafeHmacCtxHandle`. Globally scoped within the `IlMachineState`; never reused after
/// `CryptoNative_HmacDestroy`, so that use-after-free is caught at the use site.
type HmacCtxHandle =
    | HmacCtxHandle of int64

    override this.ToString () =
        match this with
        | HmacCtxHandle.HmacCtxHandle i -> $"<HMAC_CTX #%i{i}>"

/// How long an AES key is, which is the only parameter of the block cipher.
[<RequireQualifiedAccess>]
type AesKeySize =
    | Aes128
    | Aes192
    | Aes256

    override this.ToString () =
        match this with
        | AesKeySize.Aes128 -> "AES-128"
        | AesKeySize.Aes192 -> "AES-192"
        | AesKeySize.Aes256 -> "AES-256"

/// A block cipher, with the length of its key.
[<RequireQualifiedAccess>]
type BlockCipher =
    | Aes of AesKeySize
    /// Triple DES (FIPS 46-3) under three DES keys.
    | TripleDes

    override this.ToString () =
        match this with
        | BlockCipher.Aes size -> string<AesKeySize> size
        | BlockCipher.TripleDes -> "3DES"

/// The modes of operation that make a cipher out of a block cipher without authenticating anything
/// (NIST SP 800-38A).
[<RequireQualifiedAccess>]
type BlockCipherMode =
    | Ecb
    | Cbc
    /// Cipher feedback, a byte at a time.
    | Cfb8
    /// Cipher feedback, a whole block at a time: AES's CFB128, and triple DES's CFB64.
    | CfbBlock

    override this.ToString () =
        match this with
        | BlockCipherMode.Ecb -> "ECB"
        | BlockCipherMode.Cbc -> "CBC"
        | BlockCipherMode.Cfb8 -> "CFB8"
        | BlockCipherMode.CfbBlock -> "CFB"

/// A cipher that authenticates as well as encrypts, and that can authenticate associated data beside its
/// text (RFC 5116).
[<RequireQualifiedAccess>]
type AeadCipher =
    /// AES in Galois/Counter Mode (NIST SP 800-38D).
    | AesGcm of AesKeySize
    /// RFC 8439.
    | ChaCha20Poly1305

    override this.ToString () =
        match this with
        | AeadCipher.AesGcm size -> $"%O{size}-GCM"
        | AeadCipher.ChaCha20Poly1305 -> "ChaCha20-Poly1305"

/// A cipher the emulated OpenSSL shim can run: what a `const EVP_CIPHER*` names.
[<RequireQualifiedAccess>]
type EvpCipherAlgorithm =
    | Block of BlockCipher * BlockCipherMode
    | Aead of AeadCipher

    override this.ToString () =
        match this with
        | EvpCipherAlgorithm.Block (cipher, mode) -> $"%O{cipher}-%O{mode}"
        | EvpCipherAlgorithm.Aead cipher -> string<AeadCipher> cipher

/// Opaque handle for one `EVP_CIPHER_CTX` minted by `CryptoNative_EvpCipherCreate2` or
/// `CryptoNative_EvpCipherCreatePartial`. Round-trips through guest code as an `IntPtr` (see
/// `OpenSslPointer.EvpCipherCtx`), wrapped by the BCL in a `SafeEvpCipherCtxHandle`. Globally scoped
/// within the `IlMachineState`; never reused after `CryptoNative_EvpCipherDestroy`, so that
/// use-after-free is caught at the use site.
type EvpCipherCtxHandle =
    | EvpCipherCtxHandle of int64

    override this.ToString () =
        match this with
        | EvpCipherCtxHandle.EvpCipherCtxHandle i -> $"<EVP_CIPHER_CTX #%i{i}>"

/// Opaque handle for one `EVP_PKEY` that the OpenSSL shim has made. Round-trips through guest code as an
/// `IntPtr` (see `OpenSslPointer.EvpPkey`), wrapped by the BCL in a `SafeEvpPKeyHandle`. Globally scoped
/// within the `IlMachineState`; never reused once the object is freed, so that use-after-free is caught
/// at the use site.
type EvpPkeyHandle =
    | EvpPkeyHandle of int64

    override this.ToString () =
        match this with
        | EvpPkeyHandle.EvpPkeyHandle i -> $"<EVP_PKEY #%i{i}>"

/// Opaque handle for one `EC_KEY` that the OpenSSL shim has made. Round-trips through guest code as an `IntPtr`
/// (see `OpenSslPointer.EcKey`), wrapped by the BCL in a `SafeEcKeyHandle`. Globally scoped within the
/// `IlMachineState`; never reused once the object is freed, so that use-after-free is caught at the use site.
type EcKeyHandle =
    | EcKeyHandle of int64

    override this.ToString () =
        match this with
        | EcKeyHandle.EcKeyHandle i -> $"<EC_KEY #%i{i}>"

/// Opaque handle for one `BIGNUM` that the OpenSSL shim has made for the guest, which frees it. Round-trips
/// through guest code as an `IntPtr` (see `OpenSslPointer.BigNum`), wrapped by the BCL in a
/// `SafeBignumHandle`. Never reused once the object is freed, as `EcKeyHandle` is not.
type BigNumHandle =
    | BigNumHandle of int64

    override this.ToString () =
        match this with
        | BigNumHandle.BigNumHandle i -> $"<BIGNUM #%i{i}>"

/// A key derivation function that `EVP_KDF_fetch` finds by name: what an `EVP_KDF*` names.
[<RequireQualifiedAccess>]
type EvpKdfAlgorithm =
    | Hkdf
    | Kbkdf

    override this.ToString () =
        match this with
        | EvpKdfAlgorithm.Hkdf -> "HKDF"
        | EvpKdfAlgorithm.Kbkdf -> "KBKDF"

/// A pointer the emulated OpenSSL shim handed out, by the C type it points to and the object it
/// names. libcrypto's allocations have no numeric address here.
[<RequireQualifiedAccess>]
type OpenSslPointer =
    /// `const EVP_MD*`: what `CryptoNative_EvpSha256` and its siblings return.
    | EvpMd of EvpMdAlgorithm
    /// `EVP_MD_CTX*`: what `CryptoNative_EvpMdCtxCreate` and `CryptoNative_EvpMdCtxCopyEx` return.
    | EvpMdCtx of EvpMdCtxHandle
    /// What `CryptoNative_HmacCreate` and `CryptoNative_HmacCopy` return: an `HMAC_CTX*` on .NET 10,
    /// and on .NET 11 a `DN_MAC_CTX*`, the shim's own wrapper around one or an `EVP_MAC_CTX*`.
    | HmacCtx of HmacCtxHandle
    /// `const EVP_CIPHER*`: what `CryptoNative_EvpAes128Cbc` and its siblings return.
    | EvpCipher of EvpCipherAlgorithm
    /// `EVP_CIPHER_CTX*`: what `CryptoNative_EvpCipherCreate2` and `CryptoNative_EvpCipherCreatePartial`
    /// return.
    | EvpCipherCtx of EvpCipherCtxHandle
    /// `EVP_KDF*`: what `CryptoNative_EvpKdfFetch` returns.
    | EvpKdf of EvpKdfAlgorithm
    /// `EVP_PKEY*`: what `CryptoNative_DecodePkcs8PrivateKey` and its siblings return.
    | EvpPkey of EvpPkeyHandle
    /// `EC_KEY*`: what `CryptoNative_EcKeyCreateByOid` and its siblings return.
    | EcKey of EcKeyHandle
    /// `BIGNUM*`: what `CryptoNative_GetECKeyParameters` gives for the public point.
    | BigNum of BigNumHandle
    /// `const BIGNUM*`: what `CryptoNative_GetECKeyParameters` gives for the private number. It is the
    /// `EC_KEY`'s own, so it is gone when that is, and the guest does not free it.
    | EcKeyPrivateNumber of EcKeyHandle
    /// `const ASN1_OBJECT*`: what `CryptoNative_ObjNid2Obj` returns for a curve. It is never freed.
    | Asn1ObjectOfCurve of EcCurve

    override this.ToString () =
        match this with
        | OpenSslPointer.EvpMd algorithm -> $"<EVP_MD for %O{algorithm}>"
        | OpenSslPointer.EvpMdCtx handle -> $"%O{handle}"
        | OpenSslPointer.HmacCtx handle -> $"%O{handle}"
        | OpenSslPointer.EvpCipher algorithm -> $"<EVP_CIPHER for %O{algorithm}>"
        | OpenSslPointer.EvpCipherCtx handle -> $"%O{handle}"
        | OpenSslPointer.EvpKdf algorithm -> $"<EVP_KDF for %O{algorithm}>"
        | OpenSslPointer.EvpPkey handle -> $"%O{handle}"
        | OpenSslPointer.EcKey handle -> $"%O{handle}"
        | OpenSslPointer.BigNum handle -> $"%O{handle}"
        | OpenSslPointer.EcKeyPrivateNumber handle -> $"<the private BIGNUM of %O{handle}>"
        | OpenSslPointer.Asn1ObjectOfCurve curve -> $"<ASN1_OBJECT for %O{curve}>"

/// An assembly binder: the native half of an `AssemblyLoadContext`, which decides what an assembly
/// reference binds to. `AssemblyNative_InitializeAssemblyLoadContext` returns one, and it round-trips
/// through guest code as an `IntPtr` (see `NativeIntSource.AssemblyBinderPtr`) in the context's
/// `_nativeAssemblyLoadContext` field, which is how later QCalls find the binder a context stands for.
///
/// One case, because PawPrint binds every assembly reference in one context. Adding a second is what
/// makes each consumer's match non-exhaustive, so the compiler lists the sites that assume one.
[<RequireQualifiedAccess>]
type AssemblyBinder =
    /// CoreCLR's `DefaultAssemblyBinder` (binder/inc/defaultassemblybinder.h): the binder for the
    /// trusted platform assemblies, which `AssemblyLoadContext.Default` wraps.
    | Default

    override this.ToString () =
        match this with
        | AssemblyBinder.Default -> "<default assembly binder>"
