namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable
open System.Text

/// The `libSystem.Security.Cryptography.Native.OpenSsl` shim: the EVP digest entry points
/// `System.Security.Cryptography` reaches on Linux (`Interop.EVP.cs`,
/// `Interop.EVP.DigestAlgs.cs`), the HMAC ones (`Interop.Hmac.cs`), `CryptoNative_Pbkdf2`, the
/// `EVP_KDF` ones for HKDF and KBKDF (`Interop.EVP.Kdf.cs`), the `EVP_PKEY` ones that read, write and
/// count references to an RSA key (`Interop.EvpPkey.cs`), or make, sign, verify,
/// encrypt or decrypt with one (`Interop.EvpPkey.Rsa.cs`), those for the keys of three elliptic curves
/// (`Interop.EcKey.cs`, `Interop.EcDsa.ImportExport.cs`), and the
/// EVP cipher ones for AES, triple DES and ChaCha20-Poly1305 (`Interop.EVP.Cipher.cs`). Also
/// the `CryptoNative_EnsureOpenSslInitialized` call that `Interop.CryptoInitializer`'s class
/// constructor makes before any of them (every other `Interop.Crypto` member is preceded by that
/// class constructor), `CryptoNative_GetRandomBytes`, behind `RandomNumberGenerator`, and the two that
/// `Interop.Crypto.CreateOpenSslCryptographicException` makes an exception from (`Interop.ERR.cs`).
///
/// The digests modelled are the cases of `EvpMdAlgorithm`. The opaque pointers
/// OpenSSL hands out are `NativeIntSource.OpenSslPtr`s rather than numbers, so a guest cannot
/// invent one: the `const EVP_MD*` is `OpenSslPointer.EvpMd`, naming the algorithm and
/// nothing else; each `EVP_MD_CTX` is an `OpenSslPointer.EvpMdCtx` naming an entry in
/// `IlMachineState.EvpDigests`; and the HMAC and cipher contexts are likewise
/// `OpenSslPointer.HmacCtx` and `OpenSslPointer.EvpCipherCtx`, and the keys `OpenSslPointer.EvpPkey` and
/// `OpenSslPointer.EcKey`, in tables of their own.
///
/// The contracts here are the shim's own C (`pal_evp.c`), whose digest entry points are the same
/// on every runtime PawPrint emulates, and below it OpenSSL's documented `EVP_Digest*` ones (1 on
/// success, 0 on failure; `EVP_DigestFinal_ex` writes the digest and its length; `EVP_MAX_MD_SIZE`
/// is 64). An argument the C screens is answered as the C answers it. One it passes on to OpenSSL
/// outside that documented contract is refused.
///
/// The HMAC entry points' C (`pal_hmac.c`) is not the same on every runtime: .NET 10's calls OpenSSL's
/// `HMAC_*` functions, and .NET 11's its `EVP_MAC_*` ones where the OpenSSL has them. The two answer
/// alike within the documented contract, and a call on which they could differ is refused.
///
/// The cipher entry points' C (`pal_evp_cipher.c`) differs between runtimes only in what concerns AES
/// key wrap, which is not modelled. OpenSSL pads by default, and CoreLib turns that off to pad for
/// itself, so a context still padding when it is used is refused.
/// GCM has no padding. What it is refused is what its standard or OpenSSL does not define, such as a
/// second message under one nonce, and nonces of other than 12 bytes.
///
/// The OpenSSL under the shim is not pinned with the runtime. `opensslshim.c` `dlopen`s
/// whichever `libssl` the machine has: the version `DOTNET_OPENSSL_VERSION_OVERRIDE` names if
/// that loads, else `libssl.so.3`, then `1.1`, then older. Its version is therefore a fact about
/// the machine, as the C library's is, and can change under an unchanged runtime. It is host data
/// here too (`KernelConfig.OpenSslVersion`). An entry point that does not consult it answers only what
/// every OpenSSL the shim loads would answer, and refuses where they differ.
///
/// OpenSSL keeps a queue of errors for each thread, whose last CoreLib makes an exception of when a call
/// fails (`CryptoNative_ErrGetExceptionError`). An entry point says here what it left there only for a
/// failure that has been measured. After any other call the queue is `OpenSslLastError.NotModelled`, and
/// reading it is refused.
[<RequireQualifiedAccess>]
module NativeCryptoNative =
    /// `EVP_MAX_MD_SIZE` from `<openssl/evp.h>`: the largest digest any `EVP_MD` produces,
    /// which `Interop.Crypto.EVP_MAX_MD_SIZE` caches and `LiteHash` sizes its buffers by.
    [<Literal>]
    let private evpMaxMdSize = 64

    let private pushInt32 (value : int) (ctx : NativeCallContext) (state : IlMachineState) : NativeHandlerResult =
        state
        |> IlMachineState.pushToEvalStack' (EvalStackValue.Int32 (Int32Source.Verbatim value)) ctx.Thread
        |> NativeHandlerResult.completed

    let private pushNativeInt
        (source : NativeIntSource)
        (ctx : NativeCallContext)
        (state : IlMachineState)
        : NativeHandlerResult
        =
        state
        |> IlMachineState.pushToEvalStack' (EvalStackValue.NativeInt source) ctx.Thread
        |> NativeHandlerResult.completed

    /// The calling thread's error queue ends with `error`.
    let private failedWith (error : OpenSslError) (ctx : NativeCallContext) (state : IlMachineState) : IlMachineState =
        let report = OpenSslError.report state.Kernel.OpenSslVersion error
        state.MapKernel (EmulatedKernel.withOpenSslLastError ctx.Thread (Some (OpenSslLastError.Error report)))

    /// The calling thread's error queue is empty.
    let private emptiedErrorQueue (ctx : NativeCallContext) (state : IlMachineState) : IlMachineState =
        state.MapKernel (EmulatedKernel.withOpenSslLastError ctx.Thread None)

    /// What this shim will accept where OpenSSL takes an opaque pointer: one it handed out
    /// earlier, or a null.
    ///
    /// A number the guest invented is not one of those, however its bits compare: an `EVP_MD`
    /// and an `EVP_MD_CTX` are addresses of libcrypto's own allocations, and a `(nint)1` is not
    /// the address of anything.
    [<RequireQualifiedAccess>]
    type private OpenSslPointerArgument =
        | Null
        | Pointer of OpenSslPointer

    let private openSslPointerArgument
        (operation : string)
        (argName : string)
        (arg : CliType)
        : OpenSslPointerArgument
        =
        match CliType.unwrapPrimitiveLikeDeep arg with
        | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.OpenSslPtr pointer)) ->
            OpenSslPointerArgument.Pointer pointer
        | CliType.RuntimePointer (CliRuntimePointer.Managed ManagedPointerSource.Null) -> OpenSslPointerArgument.Null
        | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L))
        | CliType.RuntimePointer (CliRuntimePointer.Verbatim 0L) -> OpenSslPointerArgument.Null
        | other ->
            failwith
                $"%s{operation}: %s{argName} is %O{other}, which is not a pointer this shim handed out. Pass the EVP_MD an accessor such as CryptoNative_EvpSha256 returns, or a context from CryptoNative_EvpMdCtxCreate/CopyEx or CryptoNative_HmacCreate/HmacCopy; libcrypto's allocations have no numeric address a guest can compute, so an invented one names nothing on a real run."

    /// The algorithm a `const EVP_MD*` argument names, for an entry point whose C screens a null one,
    /// which is `None`.
    let private screenedEvpMd (operation : string) (argName : string) (arg : CliType) : EvpMdAlgorithm option =
        match openSslPointerArgument operation argName arg with
        | OpenSslPointerArgument.Pointer (OpenSslPointer.EvpMd algorithm) -> Some algorithm
        | OpenSslPointerArgument.Null -> None
        | OpenSslPointerArgument.Pointer other ->
            failwith
                $"%s{operation}: %s{argName} is %O{other} rather than an EVP_MD. Pass the EVP_MD an accessor such as CryptoNative_EvpSha256 returns."

    /// The algorithm a `const EVP_MD*` argument names, for an entry point that hands it to OpenSSL
    /// unscreened.
    let private algorithmOfEvpMd (operation : string) (argName : string) (arg : CliType) : EvpMdAlgorithm =
        match screenedEvpMd operation argName arg with
        | Some algorithm -> algorithm
        | None ->
            failwith
                $"%s{operation}: %s{argName} is a null EVP_MD. CoreLib never passes one, so this is a hand-rolled P/Invoke. The shim's C passes the null on to OpenSSL, whose answer PawPrint does not model. Pass an EVP_MD from one of the CryptoNative_Evp<Algorithm> accessors."

    /// `algorithm`, for an entry point that needs one whose digests are all of one length.
    let private fixedLengthAlgorithm
        (operation : string)
        (argName : string)
        (algorithm : EvpMdAlgorithm)
        : DigestAlgorithm
        =
        match algorithm with
        | EvpMdAlgorithm.Digest algorithm -> algorithm
        | EvpMdAlgorithm.Xof algorithm ->
            failwith
                $"%s{operation}: %s{argName} is the EVP_MD for %O{algorithm}, whose output has no length of its own, and PawPrint does not model what OpenSSL does with it here: EVP_MD_get_size, for one, differs between versions. SHAKE128 and SHAKE256 are available through the CryptoNative_EvpDigest*XOF entry points and CryptoNative_EvpDigestSqueeze, which take a length."

    /// The context an `EVP_MD_CTX*` argument names, for an entry point whose C screens a null one,
    /// which is `None`.
    let private screenedCtxArgument (operation : string) (argName : string) (arg : CliType) : EvpMdCtxHandle option =
        match openSslPointerArgument operation argName arg with
        | OpenSslPointerArgument.Pointer (OpenSslPointer.EvpMdCtx handle) -> Some handle
        | OpenSslPointerArgument.Null -> None
        | OpenSslPointerArgument.Pointer other ->
            failwith
                $"%s{operation}: %s{argName} is %O{other} rather than an EVP_MD_CTX. Pass a context from CryptoNative_EvpMdCtxCreate/CopyEx."

    /// The context an `EVP_MD_CTX*` argument names, for an entry point that hands it to OpenSSL
    /// unscreened.
    let private ctxHandleOfArgument (operation : string) (argName : string) (arg : CliType) : EvpMdCtxHandle =
        match screenedCtxArgument operation argName arg with
        | Some handle -> handle
        | None ->
            failwith
                $"%s{operation}: %s{argName} is a null EVP_MD_CTX. CoreLib never marshals one: CheckValidOpenSslHandle rejects an invalid SafeEvpMdCtxHandle at creation, so this is a hand-rolled P/Invoke. The shim's C passes the null on to OpenSSL, whose answer PawPrint does not model. Pass a context from CryptoNative_EvpMdCtxCreate/CopyEx."

    let private withRegistry (registry : EvpDigestRegistry) (state : IlMachineState) : IlMachineState =
        { state with
            Handles =
                { state.Handles with
                    EvpDigests = registry
                }
        }

    /// `*s = digest.Length`.
    let private writeDigestSize
        (ctx : NativeCallContext)
        (operation : string)
        (s : ManagedPointerSource)
        (digest : ImmutableArray<byte>)
        (state : IlMachineState)
        : IlMachineState
        =
        let size = Array.zeroCreate<byte> 4
        BinaryPrimitives.WriteUInt32LittleEndian (Span<byte> size, uint32 digest.Length)
        NativeSystemNative.writeBytesThrough ctx operation s (ImmutableArray.CreateRange size) state

    /// `*md = digest; *s = digest.Length`, as `EVP_DigestFinal_ex` leaves its two
    /// out-parameters.
    let private writeDigest
        (ctx : NativeCallContext)
        (operation : string)
        (md : ManagedPointerSource)
        (s : ManagedPointerSource)
        (digest : ImmutableArray<byte>)
        (state : IlMachineState)
        : IlMachineState
        =
        state
        |> NativeSystemNative.writeBytesThrough ctx operation md digest
        |> writeDigestSize ctx operation s digest

    let private ensureOpenSslInitialized (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EnsureOpenSslInitialized(void)`: libcrypto's threading and
        // error-string setup, run once by `Interop.CryptoInitializer`'s class constructor, which
        // throws `InvalidOperationException` on anything but 0. There is no libcrypto to set up, so all
        // there is to record is that it has been.
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            { state with
                Kernel =
                    { state.Kernel with
                        OpenSslLoaded = true
                    }
            }
            |> pushInt32 0 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    let private getMaxMdSize (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_GetMaxMdSize(void)`: `EVP_MAX_MD_SIZE`.
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            pushInt32 evpMaxMdSize ctx state
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    /// `const EVP_MD* CryptoNative_Evp<Algorithm>(void)`: the `EVP_MD` for `algorithm`.
    let private evpMd (algorithm : EvpMdAlgorithm) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            pushNativeInt (NativeIntSource.OpenSslPtr (OpenSslPointer.EvpMd algorithm)) ctx state
        | _ -> NativeCall.refuseDeclaration ctx "nint ()"

    let private evpMdSize (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpMdSize(const EVP_MD* md)`: `EVP_MD_get_size`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpMdSize"

            let algorithm =
                algorithmOfEvpMd operation "md" instruction.Arguments.[0]
                |> fixedLengthAlgorithm operation "md"

            pushInt32 (DigestAlgorithm.digestSize algorithm) ctx state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint)"

    let private evpMdCtxCreate (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `EVP_MD_CTX* CryptoNative_EvpMdCtxCreate(const EVP_MD* type)`: `EVP_MD_CTX_new`
        // then `EVP_DigestInit_ex(ctx, type, NULL)`. The managed wrapper wraps the answer in a
        // `SafeEvpMdCtxHandle`, whose `IsInvalid` is a comparison with `IntPtr.Zero`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            let operation = "CryptoNative_EvpMdCtxCreate"
            let algorithm = algorithmOfEvpMd operation "type" instruction.Arguments.[0]

            let handle, registry = EvpDigestRegistry.create algorithm state.EvpDigests

            withRegistry registry state
            |> pushNativeInt (NativeIntSource.OpenSslPtr (OpenSslPointer.EvpMdCtx handle)) ctx
        | _ -> NativeCall.refuseDeclaration ctx "nint (nint)"

    let private evpMdCtxCopyEx (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `EVP_MD_CTX* CryptoNative_EvpMdCtxCopyEx(const EVP_MD_CTX* ctx)`: a fresh context
        // that `EVP_MD_CTX_copy_ex` has made a duplicate of `ctx`, or null for a null `ctx`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            let operation = "CryptoNative_EvpMdCtxCopyEx"

            match screenedCtxArgument operation "ctx" instruction.Arguments.[0] with
            | None -> pushNativeInt (NativeIntSource.Verbatim 0L) ctx state
            | Some source ->
                let handle, registry = EvpDigestRegistry.copy operation source state.EvpDigests

                withRegistry registry state
                |> pushNativeInt (NativeIntSource.OpenSslPtr (OpenSslPointer.EvpMdCtx handle)) ctx
        | _ -> NativeCall.refuseDeclaration ctx "nint (nint)"

    let private evpMdCtxDestroy (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `void CryptoNative_EvpMdCtxDestroy(EVP_MD_CTX* ctx)`: `EVP_MD_CTX_free`, or nothing
        // for a null `ctx`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ], MethodReturnType.Void ->
            let operation = "CryptoNative_EvpMdCtxDestroy"

            match screenedCtxArgument operation "ctx" instruction.Arguments.[0] with
            | None -> NativeHandlerResult.completed state
            | Some handle ->
                let registry = EvpDigestRegistry.destroy operation handle state.EvpDigests

                withRegistry registry state |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (nint)"

    let private evpDigestReset (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpDigestReset(EVP_MD_CTX* ctx, const EVP_MD* type)`:
        // `EVP_DigestInit_ex(ctx, type, NULL)`, which discards whatever the context was doing.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpDigestReset"
            let handle = ctxHandleOfArgument operation "ctx" instruction.Arguments.[0]
            let algorithm = algorithmOfEvpMd operation "type" instruction.Arguments.[1]

            let registry =
                EvpDigestRegistry.set operation handle (EvpDigestContext.reset algorithm) state.EvpDigests

            withRegistry registry state |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, nint)"

    let private evpDigestUpdate (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpDigestUpdate(EVP_MD_CTX* ctx, const void* d, int32_t cnt)`:
        // `EVP_DigestUpdate(ctx, d, (size_t)cnt)`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpDigestUpdate"
            let handle = ctxHandleOfArgument operation "ctx" instruction.Arguments.[0]
            let count = NativeCall.int32Argument operation instruction.Arguments.[2]

            if count < 0 then
                failwith
                    $"%s{operation}: %O{handle} was given cnt %d{count}, which is negative. CoreLib passes a span's length, so this is a hand-rolled P/Invoke. The shim's C widens the count to a size_t, so OpenSSL would read nearly 2^64 bytes from the buffer and fault; PawPrint does not model that fault."

            // Zero bytes read nothing, so the buffer is never resolved: `LiteHash.Append` returns
            // before the call for an empty span, but a hand-rolled P/Invoke may pass `(NULL, 0)`,
            // which OpenSSL accepts.
            let bytes =
                if count = 0 then
                    ImmutableArray<byte>.Empty
                else
                    let buffer =
                        NativeSystemNative.bufferPointerArgument operation "d" instruction.Arguments.[1]

                    let storage = NativeSystemNative.requireUnscreenedStorage operation "d" buffer
                    NativeSystemNative.readBytesThrough ctx operation storage count state

            let context =
                EvpDigestRegistry.get operation handle state.EvpDigests
                |> EvpDigestContext.update operation handle bytes

            let registry = EvpDigestRegistry.set operation handle context state.EvpDigests
            withRegistry registry state |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int)"

    let private evpDigestFinalEx (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpDigestFinalEx(EVP_MD_CTX* ctx, uint8_t* md, uint32_t* s)`:
        // `EVP_DigestFinal_ex`, after which the context accepts only a reset.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpDigestFinalEx"
            let handle = ctxHandleOfArgument operation "ctx" instruction.Arguments.[0]

            let md =
                NativeSystemNative.bufferPointerArgument operation "md" instruction.Arguments.[1]
                |> NativeSystemNative.requireUnscreenedStorage operation "md"

            let s =
                NativeSystemNative.bufferPointerArgument operation "s" instruction.Arguments.[2]
                |> NativeSystemNative.requireUnscreenedStorage operation "s"

            let digest, context =
                EvpDigestRegistry.get operation handle state.EvpDigests
                |> EvpDigestContext.finalise operation handle

            let registry = EvpDigestRegistry.set operation handle context state.EvpDigests

            withRegistry registry state
            |> writeDigest ctx operation md s digest
            |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, uint*)"

    let private evpDigestCurrent (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpDigestCurrent(const EVP_MD_CTX* ctx, uint8_t* md, uint32_t* s)`:
        // `EVP_DigestFinal_ex` on an `EVP_MD_CTX_copy_ex` of the context, so the context itself
        // keeps running. A null `ctx` has no copy, and answers 0.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpDigestCurrent"

            match screenedCtxArgument operation "ctx" instruction.Arguments.[0] with
            | None -> pushInt32 0 ctx state
            | Some handle ->
                let md =
                    NativeSystemNative.bufferPointerArgument operation "md" instruction.Arguments.[1]
                    |> NativeSystemNative.requireUnscreenedStorage operation "md"

                let s =
                    NativeSystemNative.bufferPointerArgument operation "s" instruction.Arguments.[2]
                    |> NativeSystemNative.requireUnscreenedStorage operation "s"

                let digest =
                    EvpDigestRegistry.get operation handle state.EvpDigests
                    |> EvpDigestContext.current operation handle

                state |> writeDigest ctx operation md s digest |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, uint*)"

    let private evpDigestOneShot (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpDigestOneShot(const EVP_MD* type, const void* source,
        // int32_t sourceSize, uint8_t* md, uint32_t* mdSize)`: init, update and final on a
        // context of its own. A null `type`, `md` or `mdSize`, or a negative `sourceSize`, answers 0
        // before any of that.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpDigestOneShot"
            let sourceSize = NativeCall.int32Argument operation instruction.Arguments.[2]

            let md =
                NativeSystemNative.bufferPointerArgument operation "md" instruction.Arguments.[3]

            let mdSize =
                NativeSystemNative.bufferPointerArgument operation "mdSize" instruction.Arguments.[4]

            let screened =
                sourceSize < 0
                || md = BufferPointer.RawAddress 0UL
                || mdSize = BufferPointer.RawAddress 0UL

            if screened then
                pushInt32 0 ctx state
            else

            match screenedEvpMd operation "type" instruction.Arguments.[0] with
            | None -> pushInt32 0 ctx state
            | Some algorithm ->

            let algorithm = fixedLengthAlgorithm operation "type" algorithm

            // An empty `ReadOnlySpan` pins to a null reference, so `source` is null exactly
            // when `sourceSize` is 0 on CoreLib's own path; nothing is read in that case.
            let bytes =
                if sourceSize = 0 then
                    ImmutableArray<byte>.Empty
                else
                    let buffer =
                        NativeSystemNative.bufferPointerArgument operation "source" instruction.Arguments.[1]

                    let storage = NativeSystemNative.requireUnscreenedStorage operation "source" buffer
                    NativeSystemNative.readBytesThrough ctx operation storage sourceSize state

            let md = NativeSystemNative.requireStorage operation "md" md
            let mdSize = NativeSystemNative.requireStorage operation "mdSize" mdSize

            let digest =
                DigestState.fresh algorithm |> DigestState.update bytes |> DigestState.digest

            state |> writeDigest ctx operation md mdSize digest |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int, byte*, uint*)"

    /// `*destination = value`.
    let private writeInt32
        (ctx : NativeCallContext)
        (operation : string)
        (destination : ManagedPointerSource)
        (value : int)
        (state : IlMachineState)
        : IlMachineState
        =
        let bytes = Array.zeroCreate<byte> 4
        BinaryPrimitives.WriteInt32LittleEndian (Span<byte> bytes, value)
        NativeSystemNative.writeBytesThrough ctx operation destination (ImmutableArray.CreateRange bytes) state

    /// The `len` of an extendable-output entry point.
    let private xofLength (operation : string) (arg : CliType) : int =
        let length = NativeCall.uint32Argument operation arg

        if length > uint32 Int32.MaxValue then
            failwith
                $"%s{operation}: len is %d{length}, which is more than a span can hold, so this is a hand-rolled P/Invoke, and PawPrint does not model what OpenSSL does with it."

        int length

    /// The storage for `length` bytes of output, which is not looked at when there are none. Fails if
    /// there is not room, before the output is computed.
    let private xofDestination
        (ctx : NativeCallContext)
        (operation : string)
        (md : BufferPointer)
        (length : int)
        (state : IlMachineState)
        : ManagedPointerSource option
        =
        if length = 0 then
            None
        else
            let md = NativeSystemNative.requireStorage operation "md" md
            NativeSystemNative.requireBufferRoom ctx operation NativeSystemNative.BufferTransfer.Into md length state
            Some md

    let private writeXof
        (ctx : NativeCallContext)
        (operation : string)
        (md : ManagedPointerSource option)
        (output : ImmutableArray<byte>)
        (state : IlMachineState)
        : IlMachineState
        =
        match md with
        | None -> state
        | Some md -> NativeSystemNative.writeBytesThrough ctx operation md output state

    let private evpDigestFinalXof (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpDigestFinalXOF(EVP_MD_CTX* ctx, uint8_t* md, uint32_t len)`:
        // `EVP_DigestFinalXOF`, after which the context accepts only a reset. For a `len` of 0 the C
        // asks for one byte and discards it. A null `md` for any other `len` answers -1, whatever `ctx`
        // is.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpDigestFinalXOF"

            let md =
                NativeSystemNative.bufferPointerArgument operation "md" instruction.Arguments.[1]

            let len = NativeCall.uint32Argument operation instruction.Arguments.[2]

            if len <> 0u && md = BufferPointer.RawAddress 0UL then
                pushInt32 -1 ctx state
            else

            let handle = ctxHandleOfArgument operation "ctx" instruction.Arguments.[0]
            let length = xofLength operation instruction.Arguments.[2]
            let md = xofDestination ctx operation md length state

            let output, context =
                EvpDigestRegistry.get operation handle state.EvpDigests
                |> EvpDigestContext.finaliseXof operation handle length

            withRegistry (EvpDigestRegistry.set operation handle context state.EvpDigests) state
            |> writeXof ctx operation md output
            |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, uint)"

    let private evpDigestCurrentXof (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpDigestCurrentXOF(const EVP_MD_CTX* ctx, uint8_t* md, uint32_t len)`:
        // `CryptoNative_EvpDigestFinalXOF` on a copy of the context. A null `ctx` has no copy, and
        // answers 0.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpDigestCurrentXOF"

            let md =
                NativeSystemNative.bufferPointerArgument operation "md" instruction.Arguments.[1]

            let len = NativeCall.uint32Argument operation instruction.Arguments.[2]

            match screenedCtxArgument operation "ctx" instruction.Arguments.[0] with
            | None -> pushInt32 0 ctx state
            | Some handle ->

            let context = EvpDigestRegistry.get operation handle state.EvpDigests

            if len <> 0u && md = BufferPointer.RawAddress 0UL then
                pushInt32 -1 ctx state
            else

            let length = xofLength operation instruction.Arguments.[2]
            let md = xofDestination ctx operation md length state
            let output, _ = EvpDigestContext.finaliseXof operation handle length context
            state |> writeXof ctx operation md output |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, uint)"

    let private evpDigestXofOneShot (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpDigestXOFOneShot(const EVP_MD* type, const void* source,
        // int32_t sourceSize, uint8_t* md, uint32_t len)`: init, update and `EVP_DigestFinalXOF` on a
        // context of its own. A null `type`, a negative `sourceSize`, or a null `md` for a `len` other
        // than 0, answers 0 before any of that.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpDigestXOFOneShot"
            let sourceSize = NativeCall.int32Argument operation instruction.Arguments.[2]

            let md =
                NativeSystemNative.bufferPointerArgument operation "md" instruction.Arguments.[3]

            let len = NativeCall.uint32Argument operation instruction.Arguments.[4]

            if sourceSize < 0 || (len <> 0u && md = BufferPointer.RawAddress 0UL) then
                pushInt32 0 ctx state
            else

            match screenedEvpMd operation "type" instruction.Arguments.[0] with
            | None -> pushInt32 0 ctx state
            | Some (EvpMdAlgorithm.Digest algorithm) ->
                failwith
                    $"%s{operation}: type is the EVP_MD for %O{algorithm}, whose digest is of one length only. CoreLib asks for a length only of SHAKE128 and SHAKE256, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."
            | Some (EvpMdAlgorithm.Xof algorithm) ->

            let length = xofLength operation instruction.Arguments.[4]
            let md = xofDestination ctx operation md length state

            let source =
                if sourceSize = 0 then
                    ImmutableArray<byte>.Empty
                else
                    let storage =
                        NativeSystemNative.bufferPointerArgument operation "source" instruction.Arguments.[1]
                        |> NativeSystemNative.requireUnscreenedStorage operation "source"

                    NativeSystemNative.readBytesThrough ctx operation storage sourceSize state

            let output, _ =
                EvpXofAlgorithm.strength algorithm
                |> Shake.empty
                |> Shake.update source
                |> Shake.output
                |> Shake.read length

            state |> writeXof ctx operation md output |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int, byte*, uint)"

    let private evpDigestSqueeze (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpDigestSqueeze(EVP_MD_CTX* ctx, uint8_t* md, uint32_t len,
        // int32_t* haveFeature)`: `EVP_DigestSqueeze`, where the OpenSSL has it, which `*haveFeature`
        // says. Where it does not, the context is left as it was and the answer is 0. A null `ctx` or
        // `haveFeature`, or a null `md` for a `len` other than 0, answers 0 and writes nothing.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32
            ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpDigestSqueeze"

            let md =
                NativeSystemNative.bufferPointerArgument operation "md" instruction.Arguments.[1]

            let len = NativeCall.uint32Argument operation instruction.Arguments.[2]

            let haveFeature =
                NativeSystemNative.bufferPointerArgument operation "haveFeature" instruction.Arguments.[3]

            let screened =
                haveFeature = BufferPointer.RawAddress 0UL
                || (len <> 0u && md = BufferPointer.RawAddress 0UL)

            if screened then
                pushInt32 0 ctx state
            else

            match screenedCtxArgument operation "ctx" instruction.Arguments.[0] with
            | None -> pushInt32 0 ctx state
            | Some handle ->

            let haveFeature =
                NativeSystemNative.requireStorage operation "haveFeature" haveFeature

            if OpenSslVersion.hasDigestSqueeze state.Kernel.OpenSslVersion then
                let length = xofLength operation instruction.Arguments.[2]
                let md = xofDestination ctx operation md length state

                let output, context =
                    EvpDigestRegistry.get operation handle state.EvpDigests
                    |> EvpDigestContext.squeeze operation handle length

                withRegistry (EvpDigestRegistry.set operation handle context state.EvpDigests) state
                |> writeInt32 ctx operation haveFeature 1
                |> writeXof ctx operation md output
                |> pushInt32 1 ctx
            else
                state |> writeInt32 ctx operation haveFeature 0 |> pushInt32 0 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, uint, int*)"

    /// The handle an HMAC context argument names, for an entry point whose C screens a null one,
    /// which is `None`.
    let private screenedHmacCtx (operation : string) (argName : string) (arg : CliType) : HmacCtxHandle option =
        match openSslPointerArgument operation argName arg with
        | OpenSslPointerArgument.Pointer (OpenSslPointer.HmacCtx handle) -> Some handle
        | OpenSslPointerArgument.Null -> None
        | OpenSslPointerArgument.Pointer other ->
            failwith
                $"%s{operation}: %s{argName} is %O{other} rather than an HMAC context. Pass a context from CryptoNative_HmacCreate/HmacCopy."

    /// The handle an HMAC context argument names, for an entry point whose C uses it unscreened.
    let private hmacCtx (operation : string) (argName : string) (arg : CliType) : HmacCtxHandle =
        match screenedHmacCtx operation argName arg with
        | Some handle -> handle
        | None ->
            failwith
                $"%s{operation}: %s{argName} is a null HMAC context. CoreLib never marshals one: CheckValidOpenSslHandle rejects an invalid SafeHmacCtxHandle at creation, so this is a hand-rolled P/Invoke. The shim's C uses the null unscreened, and PawPrint does not model what follows. Pass a context from CryptoNative_HmacCreate/HmacCopy."

    let private withHmacs (registry : HmacRegistry) (state : IlMachineState) : IlMachineState =
        { state with
            Handles =
                { state.Handles with
                    Hmacs = registry
                }
        }

    /// The `count` bytes an entry point is told are at the buffer argument `arg`. No bytes are read
    /// for a `count` of 0, so any pointer will do then, including the null an empty span pins to.
    let private bytesArgument
        (ctx : NativeCallContext)
        (operation : string)
        (argName : string)
        (arg : CliType)
        (countName : string)
        (count : int)
        (state : IlMachineState)
        : ImmutableArray<byte>
        =
        if count < 0 then
            failwith
                $"%s{operation}: %s{countName} is %d{count}, which is negative. CoreLib passes a span's length, so this is a hand-rolled P/Invoke. The shim's C does not screen it, and PawPrint does not model what OpenSSL does with it."
        elif count = 0 then
            ImmutableArray<byte>.Empty
        else
            let storage =
                NativeSystemNative.bufferPointerArgument operation argName arg
                |> NativeSystemNative.requireUnscreenedStorage operation argName

            NativeSystemNative.readBytesThrough ctx operation storage count state

    /// The first bytes at the argument `arg`, as many as `most` if `count` is above that. This is for a buffer of
    /// `count` bytes that the C reads only the start of, and it refuses one whose storage ends before `count`.
    let private prefixArgument
        (ctx : NativeCallContext)
        (operation : string)
        (argName : string)
        (arg : CliType)
        (countName : string)
        (count : int)
        (most : int)
        (state : IlMachineState)
        : ImmutableArray<byte>
        =
        if count > most then
            let storage =
                NativeSystemNative.bufferPointerArgument operation argName arg
                |> NativeSystemNative.requireUnscreenedStorage operation argName

            NativeSystemNative.requireBufferRoom
                ctx
                operation
                NativeSystemNative.BufferTransfer.OutOf
                storage
                count
                state

        bytesArgument ctx operation argName arg countName (min count most) state

    /// The C string at the argument `arg`.
    let private stringArgument
        (ctx : NativeCallContext)
        (operation : string)
        (argName : string)
        (arg : CliType)
        (state : IlMachineState)
        : string
        =
        NativeSystemNative.bufferPointerArgument operation argName arg
        |> NativeSystemNative.requireUnscreenedStorage operation argName
        |> NativeCall.readNullTerminatedUtf8 operation ctx.BaseClassTypes state

    let private hmacCreate (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `HMAC_CTX* CryptoNative_HmacCreate(const uint8_t* key, int32_t keyLen, const EVP_MD* md)`,
        // whose answer is a `DN_MAC_CTX*` on .NET 11. A `keyLen` of 0 is an empty key, whatever `key`
        // is.
        | [ ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            let operation = "CryptoNative_HmacCreate"
            let keyLen = NativeCall.int32Argument operation instruction.Arguments.[1]

            let key =
                bytesArgument ctx operation "key" instruction.Arguments.[0] "keyLen" keyLen state

            let algorithm =
                algorithmOfEvpMd operation "md" instruction.Arguments.[2]
                |> fixedLengthAlgorithm operation "md"

            let handle, registry =
                OpenSslObjectTable.add HmacCtxHandle (HmacContext.Running (HmacState.create algorithm key)) state.Hmacs

            withHmacs registry state
            |> pushNativeInt (NativeIntSource.OpenSslPtr (OpenSslPointer.HmacCtx handle)) ctx
        | _ -> NativeCall.refuseDeclaration ctx "nint (byte*, int, nint)"

    let private hmacDestroy (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `void CryptoNative_HmacDestroy(HMAC_CTX* ctx)`: frees `ctx`, or does nothing for a null.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ], MethodReturnType.Void ->
            let operation = "CryptoNative_HmacDestroy"

            match screenedHmacCtx operation "ctx" instruction.Arguments.[0] with
            | None -> NativeHandlerResult.completed state
            | Some handle ->
                withHmacs (OpenSslObjectTable.remove operation handle state.Hmacs) state
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (nint)"

    let private hmacReset (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_HmacReset(HMAC_CTX* ctx)`: `HMAC_Init_ex(ctx, NULL, 0, NULL, NULL)`,
        // or on .NET 11 its `EVP_MAC_init` equivalent, both of which keep the key.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_HmacReset"
            let handle = hmacCtx operation "ctx" instruction.Arguments.[0]

            let context =
                OpenSslObjectTable.get operation handle state.Hmacs |> HmacContext.reset

            withHmacs (OpenSslObjectTable.set operation handle context state.Hmacs) state
            |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint)"

    let private hmacUpdate (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_HmacUpdate(HMAC_CTX* ctx, const uint8_t* data, int32_t len)`. A
        // negative `len` answers 0, whatever `ctx` is.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_HmacUpdate"
            let len = NativeCall.int32Argument operation instruction.Arguments.[2]

            if len < 0 then
                pushInt32 0 ctx state
            else

            let handle = hmacCtx operation "ctx" instruction.Arguments.[0]
            let context = OpenSslObjectTable.get operation handle state.Hmacs

            let data =
                bytesArgument ctx operation "data" instruction.Arguments.[1] "len" len state

            let context = HmacContext.update operation handle data context

            withHmacs (OpenSslObjectTable.set operation handle context state.Hmacs) state
            |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int)"

    /// `CryptoNative_HmacFinal` and `CryptoNative_HmacCurrent`, which differ only in whether the
    /// context is finalised or a copy of it is. A null `len`, or a negative `*len`, answers 0,
    /// whatever the context is.
    let private hmacFinish (operation : string) (finalises : bool) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_HmacFinal(HMAC_CTX* ctx, uint8_t* md, int32_t* len)`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            match NativeSystemNative.bufferPointerArgument operation "len" instruction.Arguments.[2] with
            | BufferPointer.RawAddress 0UL -> pushInt32 0 ctx state
            | len ->

            let len = NativeSystemNative.requireStorage operation "len" len

            let room =
                let bytes = NativeSystemNative.readBytesThrough ctx operation len 4 state
                BinaryPrimitives.ReadInt32LittleEndian (bytes.AsSpan ())

            if room < 0 then
                pushInt32 0 ctx state
            else

            let handle = hmacCtx operation "ctx" instruction.Arguments.[0]
            let context = OpenSslObjectTable.get operation handle state.Hmacs
            let algorithm = HmacContext.algorithm context
            let mac, context = HmacContext.finalise operation handle context

            // `HMAC_Final`, which .NET 10 calls, ignores the room it is told of and writes the whole
            // MAC; `EVP_MAC_final`, which .NET 11 calls on OpenSSL 3 for every digest but MD5, fails.
            if room < mac.Length && algorithm <> DigestAlgorithm.Md5 then
                failwith
                    $"%s{operation}: *len is %d{room}, but %O{handle} produces %d{mac.Length} bytes. CoreLib always passes a buffer that holds the whole MAC, so this is a hand-rolled P/Invoke. What a short buffer does depends on the runtime and the OpenSSL version, and PawPrint does not model it."

            let md =
                NativeSystemNative.bufferPointerArgument operation "md" instruction.Arguments.[1]
                |> NativeSystemNative.requireUnscreenedStorage operation "md"

            let state =
                if finalises then
                    withHmacs (OpenSslObjectTable.set operation handle context state.Hmacs) state
                else
                    state

            state |> writeDigest ctx operation md len mac |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int*)"

    let private hmacCopy (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `HMAC_CTX* CryptoNative_HmacCopy(const HMAC_CTX* ctx)`: a new context, which continues
        // independently of `ctx`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            let operation = "CryptoNative_HmacCopy"
            let source = hmacCtx operation "ctx" instruction.Arguments.[0]

            let handle, registry =
                OpenSslObjectTable.add HmacCtxHandle (OpenSslObjectTable.get operation source state.Hmacs) state.Hmacs

            withHmacs registry state
            |> pushNativeInt (NativeIntSource.OpenSslPtr (OpenSslPointer.HmacCtx handle)) ctx
        | _ -> NativeCall.refuseDeclaration ctx "nint (nint)"

    let private hmacOneShot (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_HmacOneShot(const EVP_MD* type, const uint8_t* key, int32_t keySize,
        // const uint8_t* source, int32_t sourceSize, uint8_t* md, int32_t* mdSize)`: OpenSSL's
        // `HMAC`, which writes the whole MAC whatever room `*mdSize` claims, or only its length when
        // `md` is null. A null `key` answers -1 unless `keySize` is 0.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_HmacOneShot"
            let keySize = NativeCall.int32Argument operation instruction.Arguments.[2]
            let sourceSize = NativeCall.int32Argument operation instruction.Arguments.[4]

            match NativeSystemNative.bufferPointerArgument operation "key" instruction.Arguments.[1] with
            | BufferPointer.RawAddress 0UL when keySize <> 0 -> pushInt32 -1 ctx state
            | _ ->

            let algorithm =
                algorithmOfEvpMd operation "type" instruction.Arguments.[0]
                |> fixedLengthAlgorithm operation "type"

            let key =
                bytesArgument ctx operation "key" instruction.Arguments.[1] "keySize" keySize state

            let source =
                bytesArgument ctx operation "source" instruction.Arguments.[3] "sourceSize" sourceSize state

            let md =
                match NativeSystemNative.bufferPointerArgument operation "md" instruction.Arguments.[5] with
                | BufferPointer.RawAddress 0UL -> None
                | md -> Some (NativeSystemNative.requireStorage operation "md" md)

            let mdSize =
                NativeSystemNative.bufferPointerArgument operation "mdSize" instruction.Arguments.[6]
                |> NativeSystemNative.requireUnscreenedStorage operation "mdSize"

            let mac = HmacState.create algorithm key |> HmacState.update source |> HmacState.mac

            match md with
            | Some md -> writeDigest ctx operation md mdSize mac state
            | None -> writeDigestSize ctx operation mdSize mac state
            |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int, byte*, int, byte*, int*)"

    let private pbkdf2 (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_Pbkdf2(const char* password, int32_t passwordLength,
        // const unsigned char* salt, int32_t saltLength, int32_t iterations, const EVP_MD* digest,
        // unsigned char* destination, int32_t destinationLength)`: `PKCS5_PBKDF2_HMAC`, once the C has
        // answered -1 for a negative length, for `iterations` that is not positive, for a null `digest`
        // or `destination`, and for a null `salt` or `password` whose length is not 0.
        | [ ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_Pbkdf2"
            let passwordLength = NativeCall.int32Argument operation instruction.Arguments.[1]
            let saltLength = NativeCall.int32Argument operation instruction.Arguments.[3]
            let iterations = NativeCall.int32Argument operation instruction.Arguments.[4]
            let destinationLength = NativeCall.int32Argument operation instruction.Arguments.[7]

            let isNull (argName : string) (arg : CliType) : bool =
                NativeSystemNative.bufferPointerArgument operation argName arg = BufferPointer.RawAddress 0UL

            let screened =
                passwordLength < 0
                || saltLength < 0
                || iterations <= 0
                || destinationLength < 0
                || isNull "destination" instruction.Arguments.[6]
                || (saltLength <> 0 && isNull "salt" instruction.Arguments.[2])
                || (passwordLength <> 0 && isNull "password" instruction.Arguments.[0])

            if screened then
                pushInt32 -1 ctx state
            else

            match screenedEvpMd operation "digest" instruction.Arguments.[5] with
            | None -> pushInt32 -1 ctx state
            | Some algorithm ->

            let algorithm = fixedLengthAlgorithm operation "digest" algorithm

            if destinationLength = 0 then
                failwith
                    $"%s{operation}: destinationLength is 0. CoreLib returns before the call for an empty destination, so this is a hand-rolled P/Invoke. The shim's C passes the 0 on to OpenSSL, whose answer PawPrint does not model."

            let password =
                bytesArgument ctx operation "password" instruction.Arguments.[0] "passwordLength" passwordLength state

            let salt =
                bytesArgument ctx operation "salt" instruction.Arguments.[2] "saltLength" saltLength state

            let destination =
                NativeSystemNative.bufferPointerArgument operation "destination" instruction.Arguments.[6]
                |> NativeSystemNative.requireStorage operation "destination"

            // Refused before the derivation rather than after it, which can be long.
            NativeSystemNative.requireBufferRoom
                ctx
                operation
                NativeSystemNative.BufferTransfer.Into
                destination
                destinationLength
                state

            // Every version reads the whole password, and the salt for the first block, before it writes
            // anything. OpenSSL 1.1.1 reads the salt again for each later block, after writing the blocks
            // before it, where OpenSSL 3 reads a copy; so they differ if a block other than the last one
            // overwrites any of the salt.
            let writtenBeforeLastBlock =
                (Pbkdf2.blockCount algorithm destinationLength - 1)
                * DigestAlgorithm.digestSize algorithm

            if saltLength > 0 && writtenBeforeLastBlock > 0 then
                let resolve (pointer : ManagedPointerSource) : StorageLocation.LocationResolution =
                    StorageLocation.resolve ctx.BaseClassTypes state pointer

                let saltSource =
                    NativeSystemNative.bufferPointerArgument operation "salt" instruction.Arguments.[2]
                    |> NativeSystemNative.requireStorage operation "salt"

                match
                    StorageLocation.rangeOverlap
                        (resolve saltSource)
                        saltLength
                        (resolve destination)
                        writtenBeforeLastBlock
                with
                | StorageLocation.RangeOverlap.Disjoint -> ()
                | StorageLocation.RangeOverlap.Overlapping (storage, saltOffset, destinationOffset) ->
                    failwith
                        $"%s{operation}: salt and destination overlap: the salt is the %d{saltLength} bytes at offset %d{saltOffset} of %O{storage}, and the key's blocks before its last one are the %d{writtenBeforeLastBlock} bytes at offset %d{destinationOffset}. OpenSSL 1.1.1 reads the salt again for each block, after writing the ones before it, and OpenSSL 3 copies it first, so the key depends on the version, and PawPrint gives neither answer. Derive the key into a buffer apart from the salt."
                | StorageLocation.RangeOverlap.Undecidable sharedStorage ->
                    failwith
                        $"%s{operation}: PawPrint cannot tell whether salt and destination overlap: both lie in %A{sharedStorage}, but at least one has no flat byte offset to compare. If they do, the key depends on the version of OpenSSL, and PawPrint gives neither answer. Derive the key into a buffer apart from the salt."

            let key = Pbkdf2.derive algorithm password salt iterations destinationLength

            state
            |> NativeSystemNative.writeBytesThrough ctx operation destination key
            |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, int, byte*, int, int, nint, byte*, int)"

    /// How many references the guest holds to the `EVP_KDF` for `algorithm`, which must be some: a real
    /// run might otherwise read freed memory.
    let private requireKdfReferences (operation : string) (algorithm : EvpKdfAlgorithm) (state : IlMachineState) : int =
        match state.EvpKdfReferences |> Map.tryFind algorithm with
        | Some count -> count
        | None ->
            failwith
                $"%s{operation}: the guest holds no reference to the EVP_KDF for %O{algorithm}. It has given up every one that CryptoNative_EvpKdfFetch gave it, and a real run might read freed memory here."

    let private withKdfReferences
        (algorithm : EvpKdfAlgorithm)
        (count : int)
        (state : IlMachineState)
        : IlMachineState
        =
        let references =
            if count = 0 then
                Map.remove algorithm state.EvpKdfReferences
            else
                Map.add algorithm count state.EvpKdfReferences

        { state with
            Handles =
                { state.Handles with
                    EvpKdfReferences = references
                }
        }

    let private evpKdfFetch (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `EVP_KDF* CryptoNative_EvpKdfFetch(const char* algorithm, int32_t* haveFeature)`:
        // `EVP_KDF_fetch`, or a null pointer with `*haveFeature` 0 if the OpenSSL is too old to have it.
        | [ ConcretePointer _ ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            let operation = "CryptoNative_EvpKdfFetch"

            let haveFeature =
                NativeSystemNative.bufferPointerArgument operation "haveFeature" instruction.Arguments.[1]
                |> NativeSystemNative.requireUnscreenedStorage operation "haveFeature"

            if not (OpenSslVersion.hasEvpKdf state.Kernel.OpenSslVersion) then
                state
                |> writeInt32 ctx operation haveFeature 0
                |> pushNativeInt (NativeIntSource.Verbatim 0L) ctx
            else

            let algorithm =
                match stringArgument ctx operation "algorithm" instruction.Arguments.[0] state with
                | "HKDF" -> EvpKdfAlgorithm.Hkdf
                | "KBKDF" -> EvpKdfAlgorithm.Kbkdf
                | other ->
                    failwith
                        $"%s{operation}: algorithm is \"%s{other}\". CoreLib asks only for HKDF and KBKDF, so this is a hand-rolled P/Invoke, and PawPrint does not model what else OpenSSL has."

            let held = state.EvpKdfReferences |> Map.tryFind algorithm |> Option.defaultValue 0

            state
            |> withKdfReferences algorithm (held + 1)
            |> writeInt32 ctx operation haveFeature 1
            |> pushNativeInt (NativeIntSource.OpenSslPtr (OpenSslPointer.EvpKdf algorithm)) ctx
        | _ -> NativeCall.refuseDeclaration ctx "nint (byte*, int*)"

    let private evpKdfFree (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `void CryptoNative_EvpKdfFree(EVP_KDF* kdf)`: `EVP_KDF_free`, which gives up one reference, or
        // does nothing for a null `kdf`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ], MethodReturnType.Void ->
            let operation = "CryptoNative_EvpKdfFree"

            if not (OpenSslVersion.hasEvpKdf state.Kernel.OpenSslVersion) then
                // The C has nothing to call, and does not look at `kdf`.
                NativeHandlerResult.completed state
            else

            match openSslPointerArgument operation "kdf" instruction.Arguments.[0] with
            | OpenSslPointerArgument.Null -> NativeHandlerResult.completed state
            | OpenSslPointerArgument.Pointer (OpenSslPointer.EvpKdf algorithm) ->
                let held = requireKdfReferences operation algorithm state
                withKdfReferences algorithm (held - 1) state |> NativeHandlerResult.completed
            | OpenSslPointerArgument.Pointer other ->
                failwith
                    $"%s{operation}: kdf is %O{other} rather than an EVP_KDF. Pass a pointer from CryptoNative_EvpKdfFetch."
        | _ -> NativeCall.refuseDeclaration ctx "void (nint)"

    /// The digest whose `HashAlgorithmName` is `name`.
    let private digestOfName (operation : string) (name : string) : DigestAlgorithm =
        match name with
        | "MD5" -> DigestAlgorithm.Md5
        | "SHA1" -> DigestAlgorithm.Sha1
        | "SHA256" -> DigestAlgorithm.Sha256
        | "SHA384" -> DigestAlgorithm.Sha384
        | "SHA512" -> DigestAlgorithm.Sha512
        | "SHA3-256" -> DigestAlgorithm.Sha3_256
        | "SHA3-384" -> DigestAlgorithm.Sha3_384
        | "SHA3-512" -> DigestAlgorithm.Sha3_512
        | other ->
            failwith
                $"%s{operation}: algorithm is \"%s{other}\", which is not the name of a digest PawPrint models as HashAlgorithmName spells it. CoreLib passes only those, so this is a hand-rolled P/Invoke. OpenSSL knows more names than that, which PawPrint does not model."

    /// Which half of HKDF an entry point does.
    [<RequireQualifiedAccess>]
    type private HkdfMode =
        | ExtractAndExpand
        | ExpandOnly
        | ExtractOnly

    /// A pointer and the number of bytes at it, as a key derivation entry point is given them.
    type private KdfInput =
        {
            Name : string
            Pointer : CliType
            Length : int
        }

    /// Checks that `kdf` is the `EVP_KDF*` for `algorithm`, and that the guest still holds a reference to it.
    let private requireKdf
        (operation : string)
        (algorithm : EvpKdfAlgorithm)
        (kdf : CliType)
        (state : IlMachineState)
        : unit
        =
        match openSslPointerArgument operation "kdf" kdf with
        | OpenSslPointerArgument.Pointer (OpenSslPointer.EvpKdf actual) when actual = algorithm ->
            requireKdfReferences operation algorithm state |> ignore<int>
        | OpenSslPointerArgument.Null ->
            failwith
                $"%s{operation}: kdf is a null EVP_KDF. CoreLib derives keys for itself when there is no %O{algorithm}, so this is a hand-rolled P/Invoke. The shim's C passes the null on to OpenSSL, whose answer PawPrint does not model."
        | OpenSslPointerArgument.Pointer other ->
            failwith
                $"%s{operation}: kdf is %O{other} rather than the EVP_KDF for %O{algorithm}. Pass the pointer CryptoNative_EvpKdfFetch returns for \"%O{algorithm}\"."

    /// `HkdfCore`, which the three entry points share: `EVP_KDF_derive`. Whatever it cannot do answers 0
    /// and writes nothing, and so does an OpenSSL without it, whatever the arguments are.
    let private hkdfCore
        (ctx : NativeCallContext)
        (operation : string)
        (mode : HkdfMode)
        (kdf : CliType)
        (key : KdfInput)
        (algorithm : CliType)
        (salt : KdfInput option)
        (info : KdfInput option)
        (destination : KdfInput)
        : NativeHandlerResult
        =
        let state = ctx.State

        if not (OpenSslVersion.hasEvpKdf state.Kernel.OpenSslVersion) then
            pushInt32 0 ctx state
        else

        requireKdf operation EvpKdfAlgorithm.Hkdf kdf state

        let algorithm =
            stringArgument ctx operation "algorithm" algorithm state
            |> digestOfName operation

        let isNull (input : KdfInput) : bool =
            NativeSystemNative.bufferPointerArgument operation input.Name input.Pointer = BufferPointer.RawAddress 0UL

        for input in [ key ; destination ] do
            if input.Length < 0 then
                failwith
                    $"%s{operation}: %s{input.Name}Length is %d{input.Length}, which is negative. CoreLib passes a span's length, so this is a hand-rolled P/Invoke. The shim's C does not screen it, and PawPrint does not model what OpenSSL does with it."

        if isNull key && key.Length > 0 then
            failwith
                $"%s{operation}: %s{key.Name} is null, and %s{key.Name}Length is %d{key.Length}. CoreLib passes a span, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

        // The C leaves out a salt or an info that is null or whose length is not positive.
        let optional (input : KdfInput option) : KdfInput option =
            input |> Option.filter (fun input -> input.Length > 0 && not (isNull input))

        let salt = optional salt
        let info = optional info

        let bytesOf (input : KdfInput) : ImmutableArray<byte> =
            bytesArgument ctx operation input.Name input.Pointer $"%s{input.Name}Length" input.Length state

        let bytesOfOptional (input : KdfInput option) : ImmutableArray<byte> =
            input |> Option.map bytesOf |> Option.defaultValue ImmutableArray<byte>.Empty

        // OpenSSL takes the key, the salt and the info in turn, and reads no more after one it cannot use. It
        // looks at the output's length only once it has them all.
        if isNull key then
            // An empty key will do, but not one that is a null pointer.
            let failure =
                if OpenSslVersion.kdfReportsNullParameter state.Kernel.OpenSslVersion then
                    failedWith OpenSslError.PassedNullParameter
                else
                    emptiedErrorQueue

            state |> failure ctx |> pushInt32 0 ctx
        else

        let key = bytesOf key
        let salt = bytesOfOptional salt

        let infoLength =
            match info with
            | None -> 0
            | Some info -> info.Length

        if not (OpenSslVersion.hkdfAcceptsInfo infoLength state.Kernel.OpenSslVersion) then
            state |> emptiedErrorQueue ctx |> pushInt32 0 ctx
        else

        let info = bytesOfOptional info

        let failure =
            if destination.Length = 0 then
                Some (failedWith OpenSslError.HkdfNoOutput)
            else

            match mode with
            | HkdfMode.ExtractOnly ->
                if destination.Length = DigestAlgorithm.digestSize algorithm then
                    None
                else
                    Some (failedWith OpenSslError.HkdfWrongOutputLength)
            | HkdfMode.ExtractAndExpand
            | HkdfMode.ExpandOnly ->
                if destination.Length <= Hkdf.longestOutput algorithm then
                    None
                else
                    Some emptiedErrorQueue

        match failure with
        | Some failure -> state |> failure ctx |> pushInt32 0 ctx
        | None ->

        let output =
            match mode with
            | HkdfMode.ExtractOnly -> Hkdf.extract algorithm salt key
            | HkdfMode.ExpandOnly -> Hkdf.expand algorithm key info destination.Length
            | HkdfMode.ExtractAndExpand ->
                Hkdf.expand algorithm (Hkdf.extract algorithm salt key) info destination.Length

        let storage =
            NativeSystemNative.bufferPointerArgument operation destination.Name destination.Pointer
            |> NativeSystemNative.requireUnscreenedStorage operation destination.Name

        state
        |> NativeSystemNative.writeBytesThrough ctx operation storage output
        |> pushInt32 1 ctx

    let private kdfInput (operation : string) (name : string) (pointer : CliType) (length : CliType) : KdfInput =
        {
            Name = name
            Pointer = pointer
            Length = NativeCall.int32Argument operation length
        }

    let private hkdfDeriveKey (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_HkdfDeriveKey(EVP_KDF* kdf, uint8_t* ikm, int32_t ikmLength, char* algorithm,
        // uint8_t* salt, int32_t saltLength, uint8_t* info, int32_t infoLength, uint8_t* destination,
        // int32_t destinationLength)`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_HkdfDeriveKey"
            let args = instruction.Arguments

            hkdfCore
                ctx
                operation
                HkdfMode.ExtractAndExpand
                args.[0]
                (kdfInput operation "ikm" args.[1] args.[2])
                args.[3]
                (Some (kdfInput operation "salt" args.[4] args.[5]))
                (Some (kdfInput operation "info" args.[6] args.[7]))
                (kdfInput operation "destination" args.[8] args.[9])
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int, byte*, byte*, int, byte*, int, byte*, int)"

    let private hkdfExpand (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_HkdfExpand(EVP_KDF* kdf, uint8_t* prk, int32_t prkLength, char* algorithm,
        // uint8_t* info, int32_t infoLength, uint8_t* destination, int32_t destinationLength)`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_HkdfExpand"
            let args = instruction.Arguments

            hkdfCore
                ctx
                operation
                HkdfMode.ExpandOnly
                args.[0]
                (kdfInput operation "prk" args.[1] args.[2])
                args.[3]
                None
                (Some (kdfInput operation "info" args.[4] args.[5]))
                (kdfInput operation "destination" args.[6] args.[7])
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int, byte*, byte*, int, byte*, int)"

    let private hkdfExtract (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_HkdfExtract(EVP_KDF* kdf, uint8_t* ikm, int32_t ikmLength, char* algorithm,
        // uint8_t* salt, int32_t saltLength, uint8_t* destination, int32_t destinationLength)`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_HkdfExtract"
            let args = instruction.Arguments

            hkdfCore
                ctx
                operation
                HkdfMode.ExtractOnly
                args.[0]
                (kdfInput operation "ikm" args.[1] args.[2])
                args.[3]
                (Some (kdfInput operation "salt" args.[4] args.[5]))
                None
                (kdfInput operation "destination" args.[6] args.[7])
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int, byte*, byte*, int, byte*, int)"

    let private kbkdfHmacOneShot (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_KbkdfHmacOneShot(EVP_KDF* kdf, uint8_t* key, int32_t keyLength, char*
        // algorithm, uint8_t* label, int32_t labelLength, uint8_t* context, int32_t contextLength, uint8_t*
        // destination, int32_t destinationLength)`: `EVP_KDF_derive`. The C screens nothing, but asserts
        // that no length is negative, that none is 0 for the output, and that no pointer is null unless
        // its length is 0. It makes an empty key a zero byte, which is the same key to HMAC.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_KbkdfHmacOneShot"
            let args = instruction.Arguments

            if not (OpenSslVersion.hasEvpKdf state.Kernel.OpenSslVersion) then
                // The C has nothing to call, and does not look at its arguments.
                pushInt32 0 ctx state
            else

            requireKdf operation EvpKdfAlgorithm.Kbkdf args.[0] state
            let destination = kdfInput operation "destination" args.[8] args.[9]

            if destination.Length < 1 || destination.Length > Kbkdf.LongestOutput then
                failwith
                    $"%s{operation}: destinationLength is %d{destination.Length}. CoreLib asks for 1 to %d{Kbkdf.LongestOutput} bytes, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

            let bytesOf (name : string) (pointer : CliType) (length : CliType) : ImmutableArray<byte> =
                let input = kdfInput operation name pointer length

                if input.Length < 0 then
                    failwith
                        $"%s{operation}: %s{name}Length is %d{input.Length}, which is negative. CoreLib passes a span's length, so this is a hand-rolled P/Invoke, and PawPrint does not model what OpenSSL does with it."

                if
                    input.Length > 0
                    && NativeSystemNative.bufferPointerArgument operation name pointer = BufferPointer.RawAddress 0UL
                then
                    failwith
                        $"%s{operation}: %s{name} is null, and %s{name}Length is %d{input.Length}. CoreLib passes a span, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

                bytesArgument ctx operation name pointer $"%s{name}Length" input.Length state

            let key = bytesOf "key" args.[1] args.[2]

            let algorithm =
                stringArgument ctx operation "algorithm" args.[3] state
                |> digestOfName operation

            let label = bytesOf "label" args.[4] args.[5]
            let context = bytesOf "context" args.[6] args.[7]

            let storage =
                NativeSystemNative.bufferPointerArgument operation destination.Name destination.Pointer
                |> NativeSystemNative.requireUnscreenedStorage operation destination.Name

            // Refused before the derivation rather than after it, which can be long.
            NativeSystemNative.requireBufferRoom
                ctx
                operation
                NativeSystemNative.BufferTransfer.Into
                storage
                destination.Length
                state

            state
            |> NativeSystemNative.writeBytesThrough
                ctx
                operation
                storage
                (Kbkdf.derive algorithm key label context destination.Length)
            |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int, byte*, byte*, int, byte*, int, byte*, int)"

    /// The handle an `EVP_CIPHER_CTX*` argument names, for an entry point whose C screens a null one,
    /// which is `None`.
    let private screenedCipherCtx (operation : string) (argName : string) (arg : CliType) : EvpCipherCtxHandle option =
        match openSslPointerArgument operation argName arg with
        | OpenSslPointerArgument.Pointer (OpenSslPointer.EvpCipherCtx handle) -> Some handle
        | OpenSslPointerArgument.Null -> None
        | OpenSslPointerArgument.Pointer other ->
            failwith
                $"%s{operation}: %s{argName} is %O{other} rather than an EVP_CIPHER_CTX. Pass a context from CryptoNative_EvpCipherCreate2 or CryptoNative_EvpCipherCreatePartial."

    /// The handle an `EVP_CIPHER_CTX*` argument names, for an entry point that hands it to OpenSSL
    /// unscreened.
    let private cipherCtx (operation : string) (argName : string) (arg : CliType) : EvpCipherCtxHandle =
        match screenedCipherCtx operation argName arg with
        | Some handle -> handle
        | None ->
            failwith
                $"%s{operation}: %s{argName} is a null EVP_CIPHER_CTX. CoreLib never marshals one: CheckValidOpenSslHandle rejects an invalid SafeEvpCipherCtxHandle at creation, so this is a hand-rolled P/Invoke. The shim's C passes the null on to OpenSSL, whose answer PawPrint does not model. Pass a context from CryptoNative_EvpCipherCreate2 or CryptoNative_EvpCipherCreatePartial."

    let private withCiphers (registry : EvpCipherRegistry) (state : IlMachineState) : IlMachineState =
        { state with
            Handles =
                { state.Handles with
                    EvpCiphers = registry
                }
        }

    /// The cipher an `EVP_CIPHER*` argument names, for an entry point that hands it to OpenSSL
    /// unscreened.
    let private algorithmOfEvpCipher (operation : string) (argName : string) (arg : CliType) : EvpCipherAlgorithm =
        match openSslPointerArgument operation argName arg with
        | OpenSslPointerArgument.Pointer (OpenSslPointer.EvpCipher algorithm) -> algorithm
        | OpenSslPointerArgument.Pointer other ->
            failwith
                $"%s{operation}: %s{argName} is %O{other} rather than an EVP_CIPHER. Pass the EVP_CIPHER an accessor such as CryptoNative_EvpAes128Cbc returns."
        | OpenSslPointerArgument.Null ->
            failwith
                $"%s{operation}: %s{argName} is a null EVP_CIPHER. CoreLib never passes one, so this is a hand-rolled P/Invoke. The shim's C passes the null on to OpenSSL, whose answer PawPrint does not model."

    /// The context, for an operation CoreLib uses only on AES without authentication.
    let private blockCipherContext
        (operation : string)
        (handle : EvpCipherCtxHandle)
        (state : IlMachineState)
        : EvpBlockCipherContext
        =
        match OpenSslObjectTable.get operation handle state.EvpCiphers with
        | EvpCipherContext.Block context -> context
        | EvpCipherContext.Aead (cipher, _) ->
            failwith
                $"%s{operation}: %O{handle} is for %O{cipher}. CoreLib does not use this on one, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

    /// The context, for an operation OpenSSL defines only on one that has not been finalised, and
    /// PawPrint only on one without padding.
    let private runningCipher
        (operation : string)
        (handle : EvpCipherCtxHandle)
        (state : IlMachineState)
        : EvpBlockCipherContext
        =
        let context = blockCipherContext operation handle state

        match context.Progress with
        | EvpCipherProgress.Finalised ->
            failwith
                $"%s{operation}: %O{handle} has already been finalised. OpenSSL permits no further operation on such a context except a re-initialisation; CoreLib always resets before reusing one, so this is a hand-rolled P/Invoke."
        | EvpCipherProgress.Running -> ()

        if context.Padding then
            failwith
                $"%s{operation}: %O{handle} still has OpenSSL's own padding enabled, which PawPrint does not model. CoreLib pads for itself, and turns this off with CryptoNative_EvpCipherCtxSetPadding as soon as it has created a context, so this is a hand-rolled P/Invoke."

        context

    /// `const EVP_CIPHER* CryptoNative_Evp<Cipher>(void)`: the `EVP_CIPHER` for `algorithm`.
    let private evpCipher (algorithm : EvpCipherAlgorithm) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            pushNativeInt (NativeIntSource.OpenSslPtr (OpenSslPointer.EvpCipher algorithm)) ctx state
        | _ -> NativeCall.refuseDeclaration ctx "nint ()"

    let private evpCipherCreate2 (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `EVP_CIPHER_CTX* CryptoNative_EvpCipherCreate2(const EVP_CIPHER* type, uint8_t* key,
        // int32_t keyLength, unsigned char* iv, int32_t enc)`, whose `keyLength` is in bits. OpenSSL
        // reads as much of `iv` as the cipher needs, which for ECB is nothing.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            let operation = "CryptoNative_EvpCipherCreate2"

            let cipher, mode =
                match algorithmOfEvpCipher operation "type" instruction.Arguments.[0] with
                | EvpCipherAlgorithm.Block (cipher, mode) -> cipher, mode
                | EvpCipherAlgorithm.Aead _ as algorithm ->
                    failwith
                        $"%s{operation}: type is %O{algorithm}. CoreLib makes a context for that with CryptoNative_EvpCipherCreatePartial, so this is a hand-rolled P/Invoke, and PawPrint does not model it."

            let keyBytes = BlockCipher.keySize cipher
            let keyLength = NativeCall.int32Argument operation instruction.Arguments.[2]

            if cipher = BlockCipher.TripleDes && keyLength = 128 then
                // OpenSSL refuses the length before it looks at any later argument. CoreLib asks for this in
                // the one-shot methods of a `TripleDES` whose key is 16 bytes.
                state
                |> failedWith OpenSslError.InvalidCipherKeyLength ctx
                |> pushNativeInt (NativeIntSource.Verbatim 0L) ctx
            else

            if keyLength <> 8 * keyBytes then
                failwith
                    $"%s{operation}: keyLength is %d{keyLength}, but %O{EvpCipherAlgorithm.Block (cipher, mode)} takes %d{8 * keyBytes} bits. CoreLib chooses the cipher by the length of the key, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

            let direction =
                match NativeCall.int32Argument operation instruction.Arguments.[4] with
                | 1 -> CipherDirection.Encrypt
                | 0 -> CipherDirection.Decrypt
                | other ->
                    failwith
                        $"%s{operation}: enc is %d{other}. CoreLib passes 1 to encrypt or 0 to decrypt, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

            let key =
                bytesArgument ctx operation "key" instruction.Arguments.[1] "keyLength" keyBytes state

            let iv =
                bytesArgument
                    ctx
                    operation
                    "iv"
                    instruction.Arguments.[3]
                    "the cipher's IV length"
                    (BlockCipher.ivLength mode cipher)
                    state

            let handle, registry =
                OpenSslObjectTable.add
                    EvpCipherCtxHandle
                    (EvpCipherContext.Block
                        {
                            State = BlockCipherState.create cipher mode direction key iv
                            Padding = true
                            Progress = EvpCipherProgress.Running
                        })
                    state.EvpCiphers

            withCiphers registry state
            |> pushNativeInt (NativeIntSource.OpenSslPtr (OpenSslPointer.EvpCipherCtx handle)) ctx
        | _ -> NativeCall.refuseDeclaration ctx "nint (nint, byte*, int, byte*, int)"

    let private evpCipherDestroy (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `void CryptoNative_EvpCipherDestroy(EVP_CIPHER_CTX* ctx)`: `EVP_CIPHER_CTX_free`, or nothing
        // for a null `ctx`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ], MethodReturnType.Void ->
            let operation = "CryptoNative_EvpCipherDestroy"

            match screenedCipherCtx operation "ctx" instruction.Arguments.[0] with
            | None -> NativeHandlerResult.completed state
            | Some handle ->
                withCiphers (OpenSslObjectTable.remove operation handle state.EvpCiphers) state
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (nint)"

    let private evpCipherCtxSetPadding (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpCipherCtxSetPadding(EVP_CIPHER_CTX* x, int32_t padding)`:
        // `EVP_CIPHER_CTX_set_padding`, which always answers 1.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpCipherCtxSetPadding"
            let handle = cipherCtx operation "x" instruction.Arguments.[0]
            let padding = NativeCall.int32Argument operation instruction.Arguments.[1]

            let context =
                { blockCipherContext operation handle state with
                    Padding = padding <> 0
                }

            withCiphers
                (OpenSslObjectTable.set operation handle (EvpCipherContext.Block context) state.EvpCiphers)
                state
            |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, int)"

    let private evpCipherReset (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpCipherReset(EVP_CIPHER_CTX* ctx, uint8_t* pIv, int32_t cIv)`:
        // `EVP_CipherInit_ex(ctx, NULL, NULL, NULL, pIv, -1)`, which keeps the cipher, the key, the
        // direction and the padding. The C ignores `cIv`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpCipherReset"
            let handle = cipherCtx operation "ctx" instruction.Arguments.[0]
            let context = blockCipherContext operation handle state

            // A null `pIv` for a mode that takes one is refused here: OpenSSL then starts again from the
            // first one, but does not document it.
            let iv =
                bytesArgument
                    ctx
                    operation
                    "pIv"
                    instruction.Arguments.[1]
                    "the cipher's IV length"
                    (BlockCipher.ivLength (BlockCipherState.mode context.State) (BlockCipherState.cipher context.State))
                    state

            let context =
                { context with
                    State = BlockCipherState.restart iv context.State
                    Progress = EvpCipherProgress.Running
                }

            withCiphers
                (OpenSslObjectTable.set operation handle (EvpCipherContext.Block context) state.EvpCiphers)
                state
            |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int)"

    /// Refuses an output buffer that overlaps the `inl` bytes of input, which must not be none, other
    /// than by starting where they do with no earlier input held back. `heldBack` is how many bytes are.
    ///
    /// The buffer is taken to be `heldBack + inl` bytes, however many of them this update writes.
    let private requireNoPartialOverlap
        (ctx : NativeCallContext)
        (operation : string)
        (input : ManagedPointerSource)
        (output : ManagedPointerSource)
        (inl : int)
        (heldBack : int)
        (state : IlMachineState)
        : unit
        =
        // OpenSSL 1.1.1 fails if the `inl` bytes at `out + heldBack` overlap the input without being the
        // same ones, even when it would write nothing; OpenSSL 3 does not look. The `heldBack + inl` bytes
        // at `out` cover those and everything that can be written, so where they are apart from the input
        // every version answers alike.
        let resolve (pointer : ManagedPointerSource) : StorageLocation.LocationResolution =
            StorageLocation.resolve ctx.BaseClassTypes state pointer

        match StorageLocation.rangeOverlap (resolve input) inl (resolve output) (heldBack + inl) with
        | StorageLocation.RangeOverlap.Disjoint -> ()
        | StorageLocation.RangeOverlap.Overlapping (_, inputOffset, outputOffset) when
            inputOffset = outputOffset && heldBack = 0
            ->
            ()
        | StorageLocation.RangeOverlap.Overlapping (storage, inputOffset, outputOffset) ->
            failwith
                $"%s{operation}: `in` and `out` overlap: they are the %d{inl} bytes at offset %d{inputOffset} and the %d{heldBack + inl} at offset %d{outputOffset} of %O{storage}, counting the %d{heldBack} held back from earlier input. OpenSSL 1.1 rejects that and OpenSSL 3 does not check for it, and PawPrint gives neither answer. Make the buffers the same one, or separate."
        | StorageLocation.RangeOverlap.Undecidable sharedStorage ->
            failwith
                $"%s{operation}: PawPrint cannot tell whether `in` and `out` overlap: both lie in %A{sharedStorage}, but at least one has no flat byte offset to compare. OpenSSL allows only an output buffer that is the input's own or apart from it."

    /// The phase of an authenticated cipher's context, for an entry point that only those have.
    let private aeadPhase
        (operation : string)
        (handle : EvpCipherCtxHandle)
        (state : IlMachineState)
        : AeadCipher * EvpAeadPhase
        =
        match OpenSslObjectTable.get operation handle state.EvpCiphers with
        | EvpCipherContext.Aead (cipher, phase) -> cipher, phase
        | EvpCipherContext.Block _ ->
            failwith
                $"%s{operation}: %O{handle} is for a cipher that authenticates nothing. CoreLib uses this only on one that does, such as AES-GCM, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

    let private withAeadPhase
        (operation : string)
        (handle : EvpCipherCtxHandle)
        (cipher : AeadCipher)
        (phase : EvpAeadPhase)
        (state : IlMachineState)
        : IlMachineState
        =
        withCiphers
            (OpenSslObjectTable.set operation handle (EvpCipherContext.Aead (cipher, phase)) state.EvpCiphers)
            state

    /// The message an authenticated cipher's context is part of the way through, and the tag it is to be checked
    /// against, if it has been given one.
    let private aeadMessage
        (operation : string)
        (handle : EvpCipherCtxHandle)
        (phase : EvpAeadPhase)
        : AeadMessage * ImmutableArray<byte> option
        =
        match phase with
        | EvpAeadPhase.Running (message, expectedTag) -> message, expectedTag
        | EvpAeadPhase.AwaitingKey
        | EvpAeadPhase.AwaitingNonce _
        | EvpAeadPhase.Finalised _ ->
            failwith
                $"%s{operation}: %O{handle} has been given no nonce since it was created or last finalised. CoreLib sets one for each message with CryptoNative_EvpCipherSetKeyAndIV, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

    /// The length of a tag, which OpenSSL documents as 1 to 16.
    let private tagLengthArgument (operation : string) (arg : CliType) : int =
        let tagLength = NativeCall.int32Argument operation arg

        if tagLength < 1 || tagLength > AeadCipher.TagSize then
            failwith
                $"%s{operation}: tagLength is %d{tagLength}. A tag is 1 to %d{AeadCipher.TagSize} bytes, and CoreLib checks that, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

        tagLength

    let private openSslAvailable (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_OpenSslAvailable(void)`: whether the shim finds a `libssl` to load.
        // The machine PawPrint emulates has one, as `CryptoNative_EnsureOpenSslInitialized` says too.
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            pushInt32 1 ctx state
        | _ -> NativeCall.refuseDeclaration ctx "int ()"

    let private openSslVersionNumber (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int64_t CryptoNative_OpenSslVersionNumber(void)`: `OpenSSL_version_num()`.
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int64) ->
            state
            |> IlMachineState.pushToEvalStack'
                (EvalStackValue.Int64 (Int64Source.Verbatim (OpenSslVersion.number state.Kernel.OpenSslVersion)))
                ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "long ()"

    let private evpCipherCreatePartial (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `EVP_CIPHER_CTX* CryptoNative_EvpCipherCreatePartial(const EVP_CIPHER* type)`: a context with
        // no key.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            let operation = "CryptoNative_EvpCipherCreatePartial"

            match algorithmOfEvpCipher operation "type" instruction.Arguments.[0] with
            | EvpCipherAlgorithm.Block _ as algorithm ->
                failwith
                    $"%s{operation}: type is %O{algorithm}. CoreLib makes a context for that with CryptoNative_EvpCipherCreate2, so this is a hand-rolled P/Invoke, and PawPrint does not model it."
            | EvpCipherAlgorithm.Aead cipher ->
                let handle, registry =
                    OpenSslObjectTable.add
                        EvpCipherCtxHandle
                        (EvpCipherContext.Aead (cipher, EvpAeadPhase.AwaitingKey))
                        state.EvpCiphers

                withCiphers registry state
                |> pushNativeInt (NativeIntSource.OpenSslPtr (OpenSslPointer.EvpCipherCtx handle)) ctx
        | _ -> NativeCall.refuseDeclaration ctx "nint (nint)"

    let private evpCipherSetKeyAndIV (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpCipherSetKeyAndIV(EVP_CIPHER_CTX* ctx, uint8_t* key, unsigned char*
        // iv, int32_t enc)`: `EVP_CipherInit_ex(ctx, NULL, NULL, key, iv, enc)`, which leaves whichever
        // of the key and the IV is null as it was, and for an `enc` of -1 the direction.
        //
        // CoreLib declares `enc` as its enum `Interop.Crypto.EvpCipherDirection`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePointer _
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpCipherSetKeyAndIV"
            let handle = cipherCtx operation "ctx" instruction.Arguments.[0]
            let cipher, phase = aeadPhase operation handle state

            let direction =
                match NativeCall.int32Argument operation instruction.Arguments.[3] with
                | 1 -> Some CipherDirection.Encrypt
                | 0 -> Some CipherDirection.Decrypt
                | -1 -> None
                | other ->
                    failwith
                        $"%s{operation}: enc is %d{other}. CoreLib passes 1 to encrypt, 0 to decrypt or -1 for no change, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

            let isNull (argName : string) (arg : CliType) : bool =
                NativeSystemNative.bufferPointerArgument operation argName arg = BufferPointer.RawAddress 0UL

            let newKey =
                if isNull "key" instruction.Arguments.[1] then
                    None
                else
                    bytesArgument
                        ctx
                        operation
                        "key"
                        instruction.Arguments.[1]
                        "the cipher's key length"
                        (AeadCipher.keySize cipher)
                        state
                    |> AeadKey.expand cipher
                    |> Some

            let nonce =
                if isNull "iv" instruction.Arguments.[2] then
                    None
                else
                    bytesArgument
                        ctx
                        operation
                        "iv"
                        instruction.Arguments.[2]
                        "the nonce length"
                        AeadCipher.NonceSize
                        state
                    |> Some

            let phase =
                match newKey, nonce with
                | None, None ->
                    failwith
                        $"%s{operation}: neither a key nor an iv was given. CoreLib gives such a context one or the other, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."
                | Some key, None -> EvpAeadPhase.AwaitingNonce key
                | newKey, Some nonce ->
                    let key =
                        match newKey |> Option.orElse (EvpAeadPhase.key phase) with
                        | Some key -> key
                        | None ->
                            failwith
                                $"%s{operation}: an iv was given to %O{handle}, which has no key. CoreLib sets the key first, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

                    let direction =
                        match direction with
                        | Some direction -> direction
                        | None ->
                            failwith
                                $"%s{operation}: enc is -1 where an iv is given. CoreLib passes 1 to encrypt or 0 to decrypt, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

                    EvpAeadPhase.Running (AeadMessage.create direction key nonce, None)

            withAeadPhase operation handle cipher phase state |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, byte*, int enc), where enc may be an enum over int"

    let private evpCipherSetGcmNonceLength (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpCipherSetGcmNonceLength(EVP_CIPHER_CTX* ctx, int32_t ivLength)`:
        // `EVP_CTRL_GCM_SET_IVLEN`. 12 is what a GCM context starts with, and all CoreLib passes.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpCipherSetGcmNonceLength"
            let handle = cipherCtx operation "ctx" instruction.Arguments.[0]
            let ivLength = NativeCall.int32Argument operation instruction.Arguments.[1]

            if ivLength <> AeadCipher.NonceSize then
                failwith
                    $"%s{operation}: ivLength is %d{ivLength}. CoreLib uses only %d{AeadCipher.NonceSize}-byte nonces, so this is a hand-rolled P/Invoke, and PawPrint does not model GCM's other nonce lengths."

            match aeadPhase operation handle state |> snd with
            | EvpAeadPhase.AwaitingKey
            | EvpAeadPhase.AwaitingNonce _ -> ()
            | EvpAeadPhase.Running _
            | EvpAeadPhase.Finalised _ ->
                failwith
                    $"%s{operation}: %O{handle} has already been given a nonce, and OpenSSL takes a length only before one. CoreLib sets the length once, before any nonce, so this is a hand-rolled P/Invoke."

            pushInt32 1 ctx state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, int)"

    /// `operation` is one of two entry points, which differ only in which name for one control they give
    /// OpenSSL.
    let private evpCipherGetTag (operation : string) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpCipherGetGcmTag(EVP_CIPHER_CTX* ctx, uint8_t* tag, int32_t
        // tagLength)`: `EVP_CTRL_GCM_GET_TAG`, which OpenSSL documents for an encryption that has been
        // finalised. `CryptoNative_EvpCipherGetAeadTag` is the same but for `EVP_CTRL_AEAD_GET_TAG`,
        // for which the other is OpenSSL's older name.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let handle = cipherCtx operation "ctx" instruction.Arguments.[0]

            let wholeTag =
                match aeadPhase operation handle state |> snd with
                | EvpAeadPhase.Finalised (_, Some tag) -> tag
                | EvpAeadPhase.Finalised (_, None) ->
                    failwith
                        $"%s{operation}: %O{handle} has been decrypting, and OpenSSL gives only the tag of an encryption. This is a hand-rolled P/Invoke."
                | EvpAeadPhase.AwaitingKey
                | EvpAeadPhase.AwaitingNonce _
                | EvpAeadPhase.Running _ ->
                    failwith
                        $"%s{operation}: %O{handle} has not been finalised, and OpenSSL gives the tag only of an encryption that has. This is a hand-rolled P/Invoke."

            let tagLength = tagLengthArgument operation instruction.Arguments.[2]

            let destination =
                NativeSystemNative.bufferPointerArgument operation "tag" instruction.Arguments.[1]
                |> NativeSystemNative.requireUnscreenedStorage operation "tag"

            NativeSystemNative.writeBytesThrough ctx operation destination (wholeTag.Slice (0, tagLength)) state
            |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int)"

    /// `operation` is one of two entry points, as for `evpCipherGetTag`.
    let private evpCipherSetTag (operation : string) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpCipherSetGcmTag(EVP_CIPHER_CTX* ctx, uint8_t* tag, int32_t
        // tagLength)`: `EVP_CTRL_GCM_SET_TAG`, the tag that finalising a decryption is to check.
        // `CryptoNative_EvpCipherSetAeadTag` is the same but for `EVP_CTRL_AEAD_SET_TAG`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let handle = cipherCtx operation "ctx" instruction.Arguments.[0]
            let cipher, phase = aeadPhase operation handle state
            let message, _ = aeadMessage operation handle phase

            match AeadMessage.direction message with
            | CipherDirection.Decrypt -> ()
            | CipherDirection.Encrypt ->
                failwith
                    $"%s{operation}: %O{handle} is encrypting, and OpenSSL takes a tag only for a decryption to check. This is a hand-rolled P/Invoke."

            let tagLength = tagLengthArgument operation instruction.Arguments.[2]

            let tag =
                bytesArgument ctx operation "tag" instruction.Arguments.[1] "tagLength" tagLength state

            withAeadPhase operation handle cipher (EvpAeadPhase.Running (message, Some tag)) state
            |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int)"

    let private evpCipherUpdate (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpCipherUpdate(EVP_CIPHER_CTX* ctx, uint8_t* out, int32_t* outl,
        // unsigned char* in, int32_t inl)`: `EVP_CipherUpdate`. CoreLib calls it with an `inl` of 0 to
        // finish an empty message, when `in` and `out` may both be null, and on GCM with a null `out`
        // to give the associated data.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePointer _
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpCipherUpdate"
            let handle = cipherCtx operation "ctx" instruction.Arguments.[0]
            let inl = NativeCall.int32Argument operation instruction.Arguments.[4]

            let outl =
                NativeSystemNative.bufferPointerArgument operation "outl" instruction.Arguments.[2]
                |> NativeSystemNative.requireUnscreenedStorage operation "outl"

            let input =
                bytesArgument ctx operation "in" instruction.Arguments.[3] "inl" inl state

            let isNull (argName : string) (arg : CliType) : bool =
                NativeSystemNative.bufferPointerArgument operation argName arg = BufferPointer.RawAddress 0UL

            // `written` is what `*outl` is set to; `heldBack` is how many bytes of earlier input the cipher
            // was still holding.
            let context, output, written, heldBack =
                match OpenSslObjectTable.get operation handle state.EvpCiphers with
                | EvpCipherContext.Block _ ->
                    let context = runningCipher operation handle state
                    let output, cipher = BlockCipherState.update input context.State

                    let updated =
                        { context with
                            State = cipher
                        }

                    EvpCipherContext.Block updated, output, output.Length, BlockCipherState.heldBack context.State
                | EvpCipherContext.Aead (cipher, phase) ->
                    let message, expectedTag = aeadMessage operation handle phase

                    let message, output =
                        if input.IsEmpty then
                            message, input
                        elif isNull "out" instruction.Arguments.[1] then
                            // Input without anywhere for output is associated data, and OpenSSL counts
                            // it in `*outl`.
                            if AeadMessage.hasText message then
                                failwith
                                    $"%s{operation}: associated data was given to %O{handle} after its text had begun. CoreLib gives all of it first, so this is a hand-rolled P/Invoke, and the result is not defined."

                            AeadMessage.associate input message, ImmutableArray<byte>.Empty
                        else
                            let output, message = AeadMessage.update input message
                            message, output

                    EvpCipherContext.Aead (cipher, EvpAeadPhase.Running (message, expectedTag)), output, inl, 0

            let state =
                match NativeSystemNative.bufferPointerArgument operation "out" instruction.Arguments.[1] with
                | _ when inl = 0 -> state
                | BufferPointer.RawAddress 0UL when output.IsEmpty -> state
                | out ->
                    let destination = NativeSystemNative.requireUnscreenedStorage operation "out" out

                    let source =
                        NativeSystemNative.bufferPointerArgument operation "in" instruction.Arguments.[3]
                        |> NativeSystemNative.requireUnscreenedStorage operation "in"

                    requireNoPartialOverlap ctx operation source destination inl heldBack state

                    if output.IsEmpty then
                        state
                    else
                        NativeSystemNative.writeBytesThrough ctx operation destination output state

            withCiphers (OpenSslObjectTable.set operation handle context state.EvpCiphers) state
            |> writeInt32 ctx operation outl written
            |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int*, byte*, int)"

    let private evpCipherFinalEx (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpCipherFinalEx(EVP_CIPHER_CTX* ctx, uint8_t* outm, int32_t* outl)`:
        // `EVP_CipherFinal_ex`. Without padding there is never any output left, so `outm` is not
        // written. It answers 0 if the input was not a whole number of blocks, or on GCM if the tag is
        // wrong, and the C then leaves `*outl` alone.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpCipherFinalEx"
            let handle = cipherCtx operation "ctx" instruction.Arguments.[0]

            let succeeded (state : IlMachineState) : NativeHandlerResult =
                let outl =
                    NativeSystemNative.bufferPointerArgument operation "outl" instruction.Arguments.[2]
                    |> NativeSystemNative.requireUnscreenedStorage operation "outl"

                state |> writeInt32 ctx operation outl 0 |> pushInt32 1 ctx

            match OpenSslObjectTable.get operation handle state.EvpCiphers with
            | EvpCipherContext.Block _ ->
                let context = runningCipher operation handle state

                let finalised =
                    { context with
                        Progress = EvpCipherProgress.Finalised
                    }

                let state =
                    withCiphers
                        (OpenSslObjectTable.set operation handle (EvpCipherContext.Block finalised) state.EvpCiphers)
                        state

                if BlockCipherState.isComplete context.State then
                    succeeded state
                else
                    pushInt32 0 ctx state
            | EvpCipherContext.Aead (cipher, phase) ->
                let message, expectedTag = aeadMessage operation handle phase
                let tag = AeadMessage.tag message
                let key = AeadMessage.key message

                match AeadMessage.direction message with
                | CipherDirection.Encrypt ->
                    withAeadPhase operation handle cipher (EvpAeadPhase.Finalised (key, Some tag)) state
                    |> succeeded
                | CipherDirection.Decrypt ->
                    let expectedTag =
                        match expectedTag with
                        | Some expectedTag -> expectedTag
                        | None ->
                            failwith
                                $"%s{operation}: %O{handle} is decrypting and has been given no tag to check. OpenSSL requires one before this, and CoreLib always gives one, so this is a hand-rolled P/Invoke."

                    let state =
                        withAeadPhase operation handle cipher (EvpAeadPhase.Finalised (key, None)) state

                    // A tag shorter than the whole is compared with the start of it.
                    if Seq.forall2 (=) expectedTag (tag.Slice (0, expectedTag.Length)) then
                        succeeded state
                    else
                        pushInt32 0 ctx state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int*)"

    let private getRandomBytes (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_GetRandomBytes(uint8_t* buf, int32_t num)`: `ERR_clear_error();
        // return RAND_bytes(buf, num) == 1;` (`openssl.c`).
        //
        // OpenSSL answers from a DRBG it seeds with `getrandom(buf, len, 0)`, directly or through
        // glibc's `getentropy`, and reads no descriptor per call. Here each call is one such
        // `getrandom` of its own: no descriptor the guest can close or replace, and the pool every
        // other draw on the machine comes from. A guest cannot tell how often the real DRBG
        // reseeds. The call never fails, because `getrandom` into storage PawPrint owns cannot.
        | [ ConcretePointer (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Byte)
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_GetRandomBytes"
            let num = NativeCall.int32Argument operation instruction.Arguments.[1]

            // `RandomNumberGeneratorImplementation.GetBytes` is reached only for a non-empty span,
            // so this is a hand-rolled P/Invoke, and what `RAND_bytes` answers for a count that
            // is not positive is the linked OpenSSL's, which PawPrint does not model.
            if num <= 0 then
                failwith
                    $"%s{operation}: num is %d{num}. CoreLib asks only for a non-empty span's length, so this is a hand-rolled P/Invoke, and what RAND_bytes answers for a count that is not positive depends on the OpenSSL version the shim links, and PawPrint does not model it."

            let buf =
                NativeSystemNative.bufferPointerArgument operation "buf" instruction.Arguments.[0]
                |> NativeSystemNative.requireUnscreenedStorage operation "buf"

            // Every byte asked for is written, so an over-long count is refused before the draw
            // rather than after it, which for a count near `int.MaxValue` the host could not hold.
            NativeSystemNative.requireBufferRoom ctx operation NativeSystemNative.BufferTransfer.Into buf num state

            let bytes, kernel = LinuxGetRandom.fill operation ctx.Thread num 0u state.Kernel

            state.MapKernel (fun _ -> kernel)
            |> NativeSystemNative.writeBytesThrough ctx operation buf bytes
            |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, int)"

    let private withPkeys (registry : EvpPkeyRegistry) (state : IlMachineState) : IlMachineState =
        { state with
            Handles =
                { state.Handles with
                    EvpPkeys = registry
                }
        }

    let private withEcKeys (registry : EcKeyRegistry) (state : IlMachineState) : IlMachineState =
        { state with
            Handles =
                { state.Handles with
                    EcKeys = registry
                }
        }

    /// Gives up one reference to an `EC_KEY`.
    let private releaseEcKey (operation : string) (handle : EcKeyHandle) (state : IlMachineState) : IlMachineState =
        let key = OpenSslObjectTable.get operation handle state.EcKeys

        let registry =
            if key.References = 1 then
                OpenSslObjectTable.remove operation handle state.EcKeys
            else
                OpenSslObjectTable.set
                    operation
                    handle
                    { key with
                        References = key.References - 1
                    }
                    state.EcKeys

        withEcKeys registry state

    /// Takes one more reference to an `EC_KEY`.
    let private referToEcKey (operation : string) (handle : EcKeyHandle) (state : IlMachineState) : IlMachineState =
        let key = OpenSslObjectTable.get operation handle state.EcKeys

        withEcKeys
            (OpenSslObjectTable.set
                operation
                handle
                { key with
                    References = key.References + 1
                }
                state.EcKeys)
            state

    /// The handle an `EVP_PKEY*` argument names, for an entry point whose C screens a null one, which is
    /// `None`.
    let private screenedPkey (operation : string) (argName : string) (arg : CliType) : EvpPkeyHandle option =
        match openSslPointerArgument operation argName arg with
        | OpenSslPointerArgument.Pointer (OpenSslPointer.EvpPkey handle) -> Some handle
        | OpenSslPointerArgument.Null -> None
        | OpenSslPointerArgument.Pointer other ->
            failwith
                $"%s{operation}: %s{argName} is %O{other} rather than an EVP_PKEY. Pass a key from CryptoNative_DecodePkcs8PrivateKey or CryptoNative_DecodeSubjectPublicKeyInfo."

    /// The key an `EVP_PKEY*` argument has, for an entry point whose C uses it unscreened.
    let private pkeyContent
        (operation : string)
        (argName : string)
        (arg : CliType)
        (state : IlMachineState)
        : EvpPkeyContent
        =
        match screenedPkey operation argName arg with
        | Some handle -> (OpenSslObjectTable.get operation handle state.EvpPkeys).Content
        | None ->
            failwith
                $"%s{operation}: %s{argName} is a null EVP_PKEY. CoreLib never passes one, so this is a hand-rolled P/Invoke. The shim's C passes the null on to OpenSSL, whose answer PawPrint does not model."

    let private refuseEmptyPkey (operation : string) (argName : string) : 'a =
        failwith
            $"%s{operation}: %s{argName} is an EVP_PKEY that has not been given a key. CoreLib gives it one as soon as it has made it, so this is a hand-rolled P/Invoke, and what OpenSSL does depends on its version."

    /// The RSA key an `EVP_PKEY*` argument has, for an entry point whose C uses it unscreened.
    let private pkeyArgument
        (operation : string)
        (argName : string)
        (arg : CliType)
        (state : IlMachineState)
        : RsaKeyContent
        =
        match pkeyContent operation argName arg state with
        | EvpPkeyContent.Rsa key -> key
        | EvpPkeyContent.Empty -> refuseEmptyPkey operation argName
        | EvpPkeyContent.Ec _ ->
            failwith
                $"%s{operation}: %s{argName} is an elliptic curve key. CoreLib calls this only for an RSA key, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

    /// Refuses the `extraHandle` that some entry points take beside a key, unless it is null.
    let private requireNoExtraHandle (operation : string) (arg : CliType) : unit =
        match openSslPointerArgument operation "extraHandle" arg with
        | OpenSslPointerArgument.Null -> ()
        | OpenSslPointerArgument.Pointer other ->
            failwith
                $"%s{operation}: extraHandle is %O{other}. Only a key loaded from an OpenSSL provider has one, and PawPrint does not model those."

    /// Whether the call passes what `CryptoNative_EvpPkeyDestroy` and `CryptoNative_UpRefEvpPkey` take: a
    /// key, and on .NET 10 the `extraHandle` that goes with it, which .NET 11's shim no longer has. Refuses an
    /// `extraHandle` that is not null.
    let private takesPkeyReference (operation : string) (ctx : NativeCallContext) : bool =
        let state = ctx.State

        match ctx.Instruction.ExecutingMethod.Signature.ParameterTypes with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcreteIntPtr state.TypeSystem.ConcreteTypes ] ->
            requireNoExtraHandle operation ctx.Instruction.Arguments.[1]
            true
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ] ->
            match EmulatedRuntime.ofCoreLib ctx.BaseClassTypes.Corelib with
            // The C would take whatever was in the register for the second argument.
            | EmulatedRuntime.Net10 -> false
            | EmulatedRuntime.Net11 -> true
        | _ -> false

    /// The shim's `EvpAlgorithmId.RSA`, which is `EVP_PKEY_RSA`.
    [<Literal>]
    let private rsaAlgorithmId = 6

    /// The shim's `EvpAlgorithmId.ECC`, which is `EVP_PKEY_EC`.
    [<Literal>]
    let private ecAlgorithmId = 408

    /// Makes an `EVP_PKEY` with `content`, to which the guest then has the one reference.
    let private makePkey (content : EvpPkeyContent) (state : IlMachineState) : NativeIntSource * IlMachineState =
        let handle, registry =
            OpenSslObjectTable.add
                EvpPkeyHandle
                {
                    Content = content
                    References = 1
                }
                state.EvpPkeys

        NativeIntSource.OpenSslPtr (OpenSslPointer.EvpPkey handle), withPkeys registry state

    /// Answers with the `EVP_PKEY*` that `makePkey` makes.
    let private answerNewPkey
        (content : EvpPkeyContent)
        (ctx : NativeCallContext)
        (state : IlMachineState)
        : NativeHandlerResult
        =
        let pkey, state = makePkey content state
        pushNativeInt pkey ctx state

    /// `EVP_PKEY* CryptoNative_Decode<Format>(const uint8_t* buf, int32_t len, int32_t algId)`: OpenSSL's
    /// reader for that format, and then the shim's own check of the key. `operation` is the entry point,
    /// `format` its format's name, and `tryRead` finds the key in it.
    let private decodePkey
        (operation : string)
        (format : string)
        (tryRead : ImmutableArray<byte> -> RsaKeyContent option)
        (ctx : NativeCallContext)
        : NativeHandlerResult
        =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            let algorithmId = NativeCall.int32Argument operation instruction.Arguments.[2]

            if algorithmId <> rsaAlgorithmId then
                failwith
                    $"%s{operation}: algId is %d{algorithmId}. PawPrint models only %d{rsaAlgorithmId}, which is RSA."

            let len = NativeCall.int32Argument operation instruction.Arguments.[1]

            let bytes =
                bytesArgument ctx operation "buf" instruction.Arguments.[0] "len" len state

            // OpenSSL reads more than this. It drops what it has no use for, such as the attributes of a
            // PKCS#8, and takes an INTEGER of more bytes than it needs.
            let key =
                match tryRead bytes with
                | Some key -> key
                | None ->
                    failwith
                        $"%s{operation}: the %d{len} bytes at buf are not an RSA key with two primes, written as a %s{format} in the DER that .NET and OpenSSL write. PawPrint does not model what OpenSSL makes of anything else: another encoding of a key (one with attributes, say), another algorithm's key, or damaged bytes. Export the key with .NET or `openssl pkey`, and import that."

            match OpenSslRsa.importFault key with
            | Some fault ->
                state
                |> failedWith (OpenSslError.InvalidRsaKey fault) ctx
                |> pushNativeInt (NativeIntSource.Verbatim 0L) ctx
            | None ->

            answerNewPkey (EvpPkeyContent.Rsa key) ctx state
        | _ -> NativeCall.refuseDeclaration ctx "nint (byte*, int, int)"

    let private rsaGenerateKey (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `EVP_PKEY* CryptoNative_RsaGenerateKey(int keySize)`: `EVP_PKEY_keygen`. A key is not the one that
        // OpenSSL would make from the same random bytes, but one that it could make from some.
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            let operation = "CryptoNative_RsaGenerateKey"
            let bits = NativeCall.int32Argument operation instruction.Arguments.[0]

            if bits < 512 || bits > 16384 || bits % 8 <> 0 then
                failwith
                    $"%s{operation}: keySize is %d{bits}. CoreLib asks only for a multiple of 8 from 512 to 16384, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

            let method = OpenSslVersion.rsaKeyGeneration bits state.Kernel.OpenSslVersion

            let rec prime (kernel : EmulatedKernel) : System.Numerics.BigInteger * EmulatedKernel =
                let seed, kernel =
                    LinuxGetRandom.fill operation ctx.Thread (RsaKeyGeneration.seedLength method bits) 0u kernel

                match RsaKeyGeneration.tryPrime method bits seed with
                | Some prime -> prime, kernel
                | None -> prime kernel

            let first, kernel = prime state.Kernel

            let rec key (kernel : EmulatedKernel) : RsaPrivateKey * EmulatedKernel =
                let second, kernel = prime kernel

                match RsaKeyGeneration.tryKey method bits first second with
                | Some key -> key, kernel
                | None -> key kernel

            let key, kernel = key kernel

            state.MapKernel (fun _ -> kernel)
            |> answerNewPkey (EvpPkeyContent.Rsa (RsaKeyContent.Private key)) ctx
        | _ -> NativeCall.refuseDeclaration ctx "nint (int)"

    let private evpPkeyDestroy (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        let operation = "CryptoNative_EvpPkeyDestroy"

        match signature.ReturnType with
        // `void CryptoNative_EvpPkeyDestroy(EVP_PKEY* pkey, void* extraHandle)`: `EVP_PKEY_free`, which gives
        // up one reference, or nothing for a null `pkey`.
        | MethodReturnType.Void when takesPkeyReference operation ctx ->
            match screenedPkey operation "pkey" instruction.Arguments.[0] with
            | None -> NativeHandlerResult.completed state
            | Some handle ->
                let pkey = OpenSslObjectTable.get operation handle state.EvpPkeys

                if pkey.References > 1 then
                    let pkey =
                        { pkey with
                            References = pkey.References - 1
                        }

                    withPkeys (OpenSslObjectTable.set operation handle pkey state.EvpPkeys) state
                    |> NativeHandlerResult.completed
                else

                let state =
                    withPkeys (OpenSslObjectTable.remove operation handle state.EvpPkeys) state

                match pkey.Content with
                | EvpPkeyContent.Ec key -> releaseEcKey operation key state
                | EvpPkeyContent.Empty
                | EvpPkeyContent.Rsa _ -> state
                |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (nint, nint), or on .NET 11 void (nint)"

    let private upRefEvpPkey (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        let operation = "CryptoNative_UpRefEvpPkey"

        match signature.ReturnType with
        // `int32_t CryptoNative_UpRefEvpPkey(EVP_PKEY* pkey, void* extraHandle)`: `EVP_PKEY_up_ref`, or 0 for
        // a null `pkey`.
        | MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) when
            takesPkeyReference operation ctx
            ->
            match screenedPkey operation "pkey" instruction.Arguments.[0] with
            | None -> pushInt32 0 ctx state
            | Some handle ->
                let pkey = OpenSslObjectTable.get operation handle state.EvpPkeys

                withPkeys
                    (OpenSslObjectTable.set
                        operation
                        handle
                        { pkey with
                            References = pkey.References + 1
                        }
                        state.EvpPkeys)
                    state
                |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, nint), or on .NET 11 int (nint)"

    let private evpPkeyBits (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpPKeyBits(EVP_PKEY* pkey)`: `EVP_PKEY_get_bits`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpPKeyBits"

            let bits =
                match pkeyContent operation "pkey" instruction.Arguments.[0] state with
                | EvpPkeyContent.Rsa key -> RsaPublicKey.bits (RsaKeyContent.publicKey key)
                | EvpPkeyContent.Ec key ->
                    EcCurve.bits (EcKeyContent.curve (OpenSslObjectTable.get operation key state.EcKeys).Key)
                | EvpPkeyContent.Empty -> refuseEmptyPkey operation "pkey"

            pushInt32 bits ctx state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint)"

    let private evpPkeyType (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpPKeyType(EVP_PKEY* key)`: `EVP_PKEY_get_base_id`. CoreLib's declaration
        // returns an enum.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpPKeyType"

            let algorithmId =
                match pkeyContent operation "key" instruction.Arguments.[0] state with
                | EvpPkeyContent.Rsa _ -> rsaAlgorithmId
                | EvpPkeyContent.Ec _ -> ecAlgorithmId
                | EvpPkeyContent.Empty -> refuseEmptyPkey operation "key"

            pushInt32 algorithmId ctx state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint)"

    /// The key as PKCS#8, or `None` if `version` writes none because there is no private half.
    let private pkcs8OfRsa (version : OpenSslVersion) (key : RsaKeyContent) : ImmutableArray<byte> option =
        match key with
        | RsaKeyContent.Private key -> Some (RsaPrivateKey.toPkcs8 key)
        | RsaKeyContent.Public key ->
            if OpenSslVersion.writesPkcs8WithoutPrivateKey version then
                Some (OpenSslRsa.publicKeyAsPkcs8 key)
            else
                None

    let private getPkcs8PrivateKeySize (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_GetPkcs8PrivateKeySize(EVP_PKEY* pkey, int32_t* p8size)`: 1, or -2 for a key
        // that OpenSSL cannot write because it has no private half.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_GetPkcs8PrivateKeySize"
            let key = pkeyArgument operation "pkey" instruction.Arguments.[0] state

            let p8size =
                NativeSystemNative.bufferPointerArgument operation "p8size" instruction.Arguments.[1]
                |> NativeSystemNative.requireUnscreenedStorage operation "p8size"

            match pkcs8OfRsa state.Kernel.OpenSslVersion key with
            | None ->
                state
                |> writeInt32 ctx operation p8size 0
                |> emptiedErrorQueue ctx
                |> pushInt32 -2 ctx
            | Some bytes -> state |> writeInt32 ctx operation p8size bytes.Length |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, int*)"

    /// `int32_t CryptoNative_Encode<Format>(EVP_PKEY* pkey, uint8_t* buf)`: writes the key, and answers how
    /// many bytes that was. `operation` is the entry point.
    let private encodePkey
        (operation : string)
        (write : OpenSslVersion -> RsaKeyContent -> ImmutableArray<byte>)
        (ctx : NativeCallContext)
        : NativeHandlerResult
        =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let bytes =
                pkeyArgument operation "pkey" instruction.Arguments.[0] state
                |> write state.Kernel.OpenSslVersion

            let buf =
                NativeSystemNative.bufferPointerArgument operation "buf" instruction.Arguments.[1]
                |> NativeSystemNative.requireUnscreenedStorage operation "buf"

            state
            |> NativeSystemNative.writeBytesThrough ctx operation buf bytes
            |> pushInt32 bytes.Length ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*)"

    let private encodePkcs8PrivateKey : KeyedNativeHandler =
        let operation = "CryptoNative_EncodePkcs8PrivateKey"

        let write (version : OpenSslVersion) (key : RsaKeyContent) : ImmutableArray<byte> =
            match pkcs8OfRsa version key with
            | Some bytes -> bytes
            | None ->
                failwith
                    $"%s{operation}: the key has no private half. CryptoNative_GetPkcs8PrivateKeySize says so, and CoreLib then does not call this, so this is a hand-rolled P/Invoke, and PawPrint does not model the error OpenSSL reports."

        encodePkey operation write

    let private getSubjectPublicKeyInfoSize (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_GetSubjectPublicKeyInfoSize(EVP_PKEY* pkey)`: `i2d_PUBKEY (pkey, NULL)`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let key =
                pkeyArgument "CryptoNative_GetSubjectPublicKeyInfoSize" "pkey" instruction.Arguments.[0] state

            pushInt32 (RsaPublicKey.toSubjectPublicKeyInfo (RsaKeyContent.publicKey key)).Length ctx state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint)"

    /// Refuses a null `destination`, for an entry point that hands it to an OpenSSL function which then only
    /// answers how long its output would be.
    let private requireDestination (operation : string) (arg : CliType) : unit =
        if NativeSystemNative.bufferPointerArgument operation "destination" arg = BufferPointer.RawAddress 0UL then
            failwith
                $"%s{operation}: destination is null. OpenSSL then answers how long its output would be, and does nothing else. CoreLib never asks that, so this is a hand-rolled P/Invoke, and PawPrint does not model it."

    /// The number that `bytes` make, the greatest first.
    let private unsignedBigEndian (bytes : ImmutableArray<byte>) : System.Numerics.BigInteger =
        System.Numerics.BigInteger (bytes.AsSpan (), isUnsigned = true, isBigEndian = true)

    /// What `CryptoNative_RsaSignHash` and `CryptoNative_RsaVerifyHash` are given alike.
    type private RsaSignatureCall =
        {
            Key : RsaKeyContent
            Scheme : RsaSignatureScheme
            Algorithm : DigestAlgorithm
            HashLength : int
            /// Reads the hash.
            Hash : unit -> ImmutableArray<byte>
        }

    /// The arguments of `int32_t operation(EVP_PKEY* pkey, void* extraHandle, RsaPaddingMode padding, const
    /// EVP_MD* digest, const uint8_t* hash, int32_t hashLen, <pointer>, <length>)`, less the last two.
    /// `None` if the call is declared otherwise.
    let private tryRsaSignatureCall (operation : string) (ctx : NativeCallContext) : RsaSignatureCall option =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcreteIntPtr state.TypeSystem.ConcreteTypes
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let args = instruction.Arguments
            requireNoExtraHandle operation args.[1]
            let hashLength = NativeCall.int32Argument operation args.[5]

            if hashLength < 0 then
                failwith
                    $"%s{operation}: hashLen is %d{hashLength}, which is negative. CoreLib passes a span's length, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

            {
                Key = pkeyArgument operation "pkey" args.[0] state
                Scheme =
                    match NativeCall.int32Argument operation args.[2] with
                    | 0 -> RsaSignatureScheme.Pkcs1
                    | 1 -> RsaSignatureScheme.Pss
                    | other ->
                        failwith
                            $"%s{operation}: padding is %d{other}. The shim has 0, for PKCS#1, and 1, for PSS, and CoreLib passes no other, so this is a hand-rolled P/Invoke."
                Algorithm =
                    algorithmOfEvpMd operation "digest" args.[3]
                    |> fixedLengthAlgorithm operation "digest"
                HashLength = hashLength
                Hash = fun () -> bytesArgument ctx operation "hash" args.[4] "hashLen" hashLength state
            }
            |> Some
        | _ -> None

    let private rsaSignHash (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let operation = "CryptoNative_RsaSignHash"

        match tryRsaSignatureCall operation ctx with
        | None -> NativeCall.refuseDeclaration ctx "int (nint, nint, int, nint, byte*, int, byte*, int)"
        | Some call ->

        // The last two are `uint8_t* destination, int32_t destinationLen`. It answers the signature's length, or
        // -1.
        let args = ctx.Instruction.Arguments
        let version = state.Kernel.OpenSslVersion
        let length = RsaPublicKey.size (RsaKeyContent.publicKey call.Key)
        requireDestination operation args.[6]
        let destinationLength = NativeCall.int32Argument operation args.[7]

        if destinationLength < length then
            failwith
                $"%s{operation}: destinationLen is %d{destinationLength}, and a signature by this key has %d{length} bytes. CoreLib checks this for itself, so this is a hand-rolled P/Invoke, and PawPrint does not model the error OpenSSL reports."

        match OpenSslRsa.signingFailure version call.Algorithm call.Scheme call.HashLength call.Key with
        | Some failure -> state |> failedWith (OpenSslError.RsaSigning failure) ctx |> pushInt32 -1 ctx
        | None ->

        match call.Key with
        | RsaKeyContent.Public _ -> failwith $"logic error: %s{operation}: a public key passed for one that can sign"
        | RsaKeyContent.Private key ->

        let hash = call.Hash ()

        let signature, state =
            match call.Scheme with
            | RsaSignatureScheme.Pkcs1 -> RsaSignature.signPkcs1 call.Algorithm hash key, state
            | RsaSignatureScheme.Pss ->
                // OpenSSL draws the salt from the generator that `CryptoNative_GetRandomBytes` uses.
                let salt, kernel =
                    LinuxGetRandom.fill operation ctx.Thread (DigestAlgorithm.digestSize call.Algorithm) 0u state.Kernel

                RsaSignature.signPss call.Algorithm hash salt key, state.MapKernel (fun _ -> kernel)

        match signature with
        | Error RsaSigningFailure.PrimesNotOddPrimes ->
            failwith
                $"%s{operation}: P and Q of this RSA key are not two odd primes. .NET imports such a key without a word, but OpenSSL then fails or signs wrongly, and PawPrint does not model that. Use a key that `openssl pkey -check` finds valid."
        | Error RsaSigningFailure.WrongHashLength
        | Error RsaSigningFailure.KeyTooSmall ->
            failwith $"logic error: %s{operation}: the hash passed for one that this key can sign"
        | Ok signature ->

        let destination =
            NativeSystemNative.bufferPointerArgument operation "destination" args.[6]
            |> NativeSystemNative.requireUnscreenedStorage operation "destination"

        state
        |> NativeSystemNative.writeBytesThrough ctx operation destination signature
        |> pushInt32 signature.Length ctx

    let private rsaVerifyHash (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let operation = "CryptoNative_RsaVerifyHash"

        match tryRsaSignatureCall operation ctx with
        | None -> NativeCall.refuseDeclaration ctx "int (nint, nint, int, nint, byte*, int, byte*, int)"
        | Some call ->

        // The last two are `const uint8_t* signature, int32_t signatureLen`. It answers 1 or 0. That is 0 too
        // for a signature of the wrong length and for a key that OpenSSL cannot use.
        if call.HashLength <> DigestAlgorithm.digestSize call.Algorithm then
            // The shim says so, before anything is read.
            pushInt32 0 ctx state
        else

        let args = ctx.Instruction.Arguments
        let key = RsaKeyContent.publicKey call.Key
        let signatureLength = NativeCall.int32Argument operation args.[7]

        if signatureLength < 0 then
            failwith
                $"%s{operation}: signatureLen is %d{signatureLength}, which is negative. CoreLib passes a span's length, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."
        elif not (OpenSslRsa.canHaveLength call.Scheme signatureLength key) then
            // OpenSSL does not read it either.
            pushInt32 0 ctx state
        else

        let signature =
            bytesArgument ctx operation "signature" args.[6] "signatureLen" signatureLength state

        let isGood =
            OpenSslRsa.verify call.Algorithm call.Scheme (call.Hash ()) signature key

        pushInt32 (if isGood then 1 else 0) ctx state

    /// What `CryptoNative_RsaEncrypt` and `CryptoNative_RsaDecrypt` are given, whose declarations are alike.
    type private RsaEncryptionCall =
        {
            Key : RsaKeyContent
            Scheme : RsaEncryptionScheme
            SourceLength : int
            /// Reads the source.
            Source : unit -> ImmutableArray<byte>
            Destination : CliType
        }

    /// The arguments of `int32_t operation(EVP_PKEY* pkey, void* extraHandle, const uint8_t* source, int32_t
    /// sourceLen, RsaPaddingMode padding, const EVP_MD* digest, uint8_t* destination, int32_t
    /// destinationLen)`, which answers how many bytes it wrote, or -1. `None` if the call is declared
    /// otherwise.
    let private tryRsaEncryptionCall (operation : string) (ctx : NativeCallContext) : RsaEncryptionCall option =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            NativeCall.PrimitiveOrEnumOver ctx PrimitiveType.Int32
            ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let args = instruction.Arguments
            let key = pkeyArgument operation "pkey" args.[0] state
            requireNoExtraHandle operation args.[1]
            let sourceLength = NativeCall.int32Argument operation args.[3]

            if sourceLength < 0 then
                failwith
                    $"%s{operation}: sourceLen is %d{sourceLength}, which is negative. CoreLib passes a span's length, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

            requireDestination operation args.[6]
            let destinationLength = NativeCall.int32Argument operation args.[7]

            let size = RsaPublicKey.size (RsaKeyContent.publicKey key)

            if destinationLength < size then
                failwith
                    $"%s{operation}: destinationLen is %d{destinationLength}, and the key's modulus has %d{size} bytes. CoreLib always gives it that many, so this is a hand-rolled P/Invoke. OpenSSL's versions differ, and one writes past the end, so PawPrint does not model it."

            {
                Key = key
                Scheme =
                    match NativeCall.int32Argument operation args.[4] with
                    // The shim does not look at the digest, which CoreLib leaves null.
                    | 0 -> RsaEncryptionScheme.Pkcs1
                    | 1 ->
                        algorithmOfEvpMd operation "digest" args.[5]
                        |> fixedLengthAlgorithm operation "digest"
                        |> RsaEncryptionScheme.Oaep
                    | other ->
                        failwith
                            $"%s{operation}: padding is %d{other}. The shim has 0, for PKCS#1, and 1, for OAEP, and CoreLib passes no other, so this is a hand-rolled P/Invoke."
                SourceLength = sourceLength
                Source = fun () -> bytesArgument ctx operation "source" args.[2] "sourceLen" sourceLength state
                Destination = args.[6]
            }
            |> Some
        | _ -> None

    let private answerRsaEncryptionCall
        (operation : string)
        (ctx : NativeCallContext)
        (call : RsaEncryptionCall)
        (output : ImmutableArray<byte>)
        (state : IlMachineState)
        : NativeHandlerResult
        =
        let destination =
            NativeSystemNative.bufferPointerArgument operation "destination" call.Destination
            |> NativeSystemNative.requireUnscreenedStorage operation "destination"

        state
        |> NativeSystemNative.writeBytesThrough ctx operation destination output
        |> pushInt32 output.Length ctx

    let private rsaEncrypt (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let operation = "CryptoNative_RsaEncrypt"

        match tryRsaEncryptionCall operation ctx with
        | None -> NativeCall.refuseDeclaration ctx "int (nint, nint, byte*, int, int, nint, byte*, int)"
        | Some call ->

        let key = RsaKeyContent.publicKey call.Key

        match OpenSslRsa.encryptionFailure call.Scheme call.SourceLength key with
        | Some failure -> state |> failedWith (OpenSslError.RsaEncryption failure) ctx |> pushInt32 -1 ctx
        | None ->

        // OpenSSL draws from the generator that `CryptoNative_GetRandomBytes` uses.
        let draw (length : int) (kernel : EmulatedKernel) : ImmutableArray<byte> * EmulatedKernel =
            LinuxGetRandom.fill operation ctx.Thread length 0u kernel

        /// Draws again in place of each byte that is 0.
        let rec drawNonZero (length : int) (kernel : EmulatedKernel) : ImmutableArray<byte> * EmulatedKernel =
            if length = 0 then
                ImmutableArray<byte>.Empty, kernel
            else

            let bytes, kernel = draw length kernel
            let bytes = bytes.RemoveAll (fun b -> b = 0uy)
            let rest, kernel = drawNonZero (length - bytes.Length) kernel
            bytes.AddRange rest, kernel

        let randomLength = RsaEncryption.randomLength call.Scheme call.SourceLength key

        let random, kernel =
            match call.Scheme with
            | RsaEncryptionScheme.Pkcs1 -> drawNonZero randomLength state.Kernel
            | RsaEncryptionScheme.Oaep _ -> draw randomLength state.Kernel

        let encrypted =
            match RsaEncryption.encrypt call.Scheme random (call.Source ()) key with
            | Some encrypted -> encrypted
            | None -> failwith $"logic error: %s{operation}: the message passed for one that this key can encrypt"

        state.MapKernel (fun _ -> kernel)
        |> answerRsaEncryptionCall operation ctx call encrypted

    let private rsaDecrypt (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let operation = "CryptoNative_RsaDecrypt"

        match tryRsaEncryptionCall operation ctx with
        | None -> NativeCall.refuseDeclaration ctx "int (nint, nint, byte*, int, int, nint, byte*, int)"
        | Some call ->

        let size = RsaPublicKey.size (RsaKeyContent.publicKey call.Key)

        if call.SourceLength <> size then
            failwith
                $"%s{operation}: sourceLen is %d{call.SourceLength}, and the key's modulus has %d{size} bytes. CoreLib checks that they are the same, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

        let padding = OpenSslRsa.padding call.Scheme

        let fail (failure : OpenSslRsaDecryptionFailure) : NativeHandlerResult =
            state |> failedWith (OpenSslError.RsaDecryption failure) ctx |> pushInt32 -1 ctx

        match call.Key with
        | RsaKeyContent.Public _ when OpenSslVersion.checksPrivateKeyFirst state.Kernel.OpenSslVersion ->
            // The ciphertext is not read.
            fail (OpenSslRsaDecryptionFailure.NoPrivateKey padding)
        | RsaKeyContent.Public key ->
            if unsignedBigEndian (call.Source ()) >= key.Modulus then
                fail (OpenSslRsaDecryptionFailure.CiphertextTooLarge padding)
            elif key.Modulus.IsEven then
                fail (OpenSslRsaDecryptionFailure.EvenModulus padding)
            else
                fail (OpenSslRsaDecryptionFailure.NoPrivateKey padding)
        | RsaKeyContent.Private key ->

        match RsaEncryption.decrypt call.Scheme (call.Source ()) key with
        | Ok message -> answerRsaEncryptionCall operation ctx call message state
        | Error RsaDecryptionFailure.CiphertextOutOfRange ->
            // Its length has been seen to be right.
            fail (OpenSslRsaDecryptionFailure.CiphertextTooLarge padding)
        | Error RsaDecryptionFailure.BadPadding -> fail (OpenSslRsaDecryptionFailure.BadPadding padding)
        | Error RsaDecryptionFailure.PrimesNotOddPrimes ->
            failwith
                $"%s{operation}: P and Q of this RSA key are not two odd primes. .NET imports such a key without a word, but OpenSSL then fails or decrypts wrongly, and PawPrint does not model that. Use a key that `openssl pkey -check` finds valid."

    /// OpenSSL's names for a curve: its short name, its object identifier, and its `NID_`.
    let private namesOfCurve (curve : EcCurve) : struct (string * string * int) =
        match curve with
        | EcCurve.P256 -> struct ("prime256v1", "1.2.840.10045.3.1.7", 415)
        | EcCurve.P384 -> struct ("secp384r1", "1.3.132.0.34", 715)
        | EcCurve.P521 -> struct ("secp521r1", "1.3.132.0.35", 716)

    let private curves : EcCurve list = [ EcCurve.P256 ; EcCurve.P384 ; EcCurve.P521 ]

    /// The curve that `OBJ_txt2nid` finds for the C string at the argument `oid`.
    let private curveArgument
        (ctx : NativeCallContext)
        (operation : string)
        (arg : CliType)
        (state : IlMachineState)
        : EcCurve
        =
        let name = stringArgument ctx operation "oid" arg state

        curves
        |> List.tryFind (fun curve ->
            let struct (shortName, oid, _) = namesOfCurve curve
            name = shortName || name = oid
        )
        |> Option.defaultWith (fun () ->
            failwith
                $"%s{operation}: oid is \"%s{name}\". PawPrint models only P-256, P-384 and P-521, as 1.2.840.10045.3.1.7, 1.3.132.0.34 and 1.3.132.0.35, or prime256v1, secp384r1 and secp521r1. OpenSSL has other curves, and does not know every name that .NET takes, so PawPrint does not know what it would answer for this one. Use one of ECCurve.NamedCurves.nistP256, nistP384 and nistP521."
        )

    /// The handle an `EC_KEY*` argument names, for an entry point whose C screens a null one, which is `None`.
    let private screenedEcKey (operation : string) (argName : string) (arg : CliType) : EcKeyHandle option =
        match openSslPointerArgument operation argName arg with
        | OpenSslPointerArgument.Pointer (OpenSslPointer.EcKey handle) -> Some handle
        | OpenSslPointerArgument.Null -> None
        | OpenSslPointerArgument.Pointer other ->
            failwith
                $"%s{operation}: %s{argName} is %O{other} rather than an EC_KEY. Pass a key from CryptoNative_EcKeyCreateByOid or CryptoNative_EcKeyCreateByKeyParameters."

    /// The handle an `EC_KEY*` argument names, for an entry point whose C uses it unscreened.
    let private ecKeyArgument (operation : string) (argName : string) (arg : CliType) : EcKeyHandle =
        match screenedEcKey operation argName arg with
        | Some handle -> handle
        | None ->
            failwith
                $"%s{operation}: %s{argName} is a null EC_KEY. CoreLib never passes one, so this is a hand-rolled P/Invoke. The shim's C passes the null on to OpenSSL, whose answer PawPrint does not model."

    /// `*destination = value`, where `destination` points to a pointer.
    let private writePointer
        (ctx : NativeCallContext)
        (destination : ManagedPointerSource)
        (value : NativeIntSource)
        (state : IlMachineState)
        : IlMachineState
        =
        IlMachineState.writeManagedByrefWithBase
            ctx.BaseClassTypes
            state
            (ManagedPointerSource.requireAddressed destination)
            (CliType.Numeric (CliNumericType.NativeInt value))

    let private nullPointer : NativeIntSource = NativeIntSource.Verbatim 0L

    /// Makes an `EC_KEY`, to which its maker then has the one reference.
    let private makeEcKey (key : EcKeyContent) (state : IlMachineState) : EcKeyHandle * IlMachineState =
        let handle, registry =
            OpenSslObjectTable.add
                EcKeyHandle
                {
                    Key = key
                    References = 1
                }
                state.EcKeys

        handle, withEcKeys registry state

    let private ecKeyPointer (handle : EcKeyHandle) : NativeIntSource =
        NativeIntSource.OpenSslPtr (OpenSslPointer.EcKey handle)

    /// The numbers that a guest gives for a key.
    [<RequireQualifiedAccess>]
    type private GivenEcNumbers =
        | Point of
            x : System.Numerics.BigInteger *
            y : System.Numerics.BigInteger *
            readD : (unit -> System.Numerics.BigInteger) option
        | OnlyPrivate of d : System.Numerics.BigInteger
        /// None that the C looks at, though there may be a pointer or a length.
        | Nothing

    let private argumentIsNull
        (operation : string)
        (index : int)
        (name : string)
        (args : ImmutableArray<CliType>)
        : bool
        =
        NativeSystemNative.bufferPointerArgument operation name args.[index] = BufferPointer.RawAddress 0UL

    /// Reads the arguments from the third on, which are `uint8_t* qx, int32_t qxLength, uint8_t* qy, int32_t
    /// qyLength, uint8_t* d, int32_t dLength`. `privateFirst` is whether the C reads `d` whatever there is for the
    /// point. If not, `d` is not read until the result's `readD` is called, and not looked at if there is something
    /// for one coordinate and no point, such as `qx` and not `qy`, or a length for a null pointer.
    let private ecNumbersArguments
        (ctx : NativeCallContext)
        (operation : string)
        (privateFirst : bool)
        (state : IlMachineState)
        : GivenEcNumbers
        =
        let args = ctx.Instruction.Arguments

        /// Whether the pointer at the argument `index` is null, and the length after it.
        let given (index : int) (name : string) : bool * int =
            let length = NativeCall.int32Argument operation args.[index + 1]

            if length < 0 then
                failwith
                    $"%s{operation}: %s{name}Length is %d{length}, which is negative. CoreLib passes an array's length, so this is a hand-rolled P/Invoke, and PawPrint does not model what OpenSSL does with it."

            not (argumentIsNull operation index name args), length

        let number (index : int) (name : string) (length : int) : System.Numerics.BigInteger =
            bytesArgument ctx operation name args.[index] $"%s{name}Length" length state
            |> unsignedBigEndian

        let hasX, xLength = given 2 "qx"
        let hasY, yLength = given 4 "qy"
        let hasD, dLength = given 6 "d"
        // No bytes are 0 for a coordinate, but for the private number they are none.
        let hasD = hasD && dLength > 0

        if hasX && hasY then
            let readD =
                if not hasD then
                    None
                elif privateFirst then
                    let d = number 6 "d" dLength
                    Some (fun () -> d)
                else
                    Some (fun () -> number 6 "d" dLength)

            GivenEcNumbers.Point (number 2 "qx" xLength, number 4 "qy" yLength, readD)
        elif hasD && (privateFirst || (not hasX && not hasY && xLength = 0 && yLength = 0)) then
            GivenEcNumbers.OnlyPrivate (number 6 "d" dLength)
        else
            GivenEcNumbers.Nothing

    /// What `CryptoNative_EcKeyCreateByKeyParameters` makes of its arguments.
    let private checkedEcKey (curve : EcCurve) (given : GivenEcNumbers) : Result<EcKeyContent, EcKeyFault> =
        match given with
        | GivenEcNumbers.Point (x, y, readD) ->
            match EcPublicKey.ofPoint curve x y, readD with
            | Error fault, _ -> Error fault
            | Ok key, None -> Ok (EcKeyContent.Public key)
            // The private number is not read unless the point is good.
            | Ok key, Some readD -> EcPrivateKey.ofPair key (readD ()) |> Result.map EcKeyContent.Private
        | GivenEcNumbers.OnlyPrivate d -> EcPrivateKey.ofNumber curve d |> Result.map EcKeyContent.Private
        | GivenEcNumbers.Nothing -> Ok (EcKeyContent.OnlyCurve curve)

    /// A key whose private number is as likely to be any from 1 up to the curve's order.
    let private generateEcKey
        (operation : string)
        (curve : EcCurve)
        (ctx : NativeCallContext)
        (state : IlMachineState)
        : EcPrivateKey * IlMachineState
        =
        // The order has as many bits as a coordinate.
        let bits = EcCurve.bits curve

        let mask =
            (System.Numerics.BigInteger.One <<< bits) - System.Numerics.BigInteger.One

        let rec generate (kernel : EmulatedKernel) : EcPrivateKey * EmulatedKernel =
            let bytes, kernel =
                LinuxGetRandom.fill operation ctx.Thread ((bits + 7) / 8) 0u kernel

            match EcPrivateKey.ofNumber curve (unsignedBigEndian bytes &&& mask) with
            | Ok key -> key, kernel
            // It was 0, or not below the order.
            | Error _ -> generate kernel

        let key, kernel = generate state.Kernel
        key, state.MapKernel (fun _ -> kernel)

    let private ecKeyCreateByOid (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `EC_KEY* CryptoNative_EcKeyCreateByOid(const char* oid)`: `EC_KEY_new_by_curve_name`.
        | [ ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            let curve =
                curveArgument ctx "CryptoNative_EcKeyCreateByOid" instruction.Arguments.[0] state

            let key, state = makeEcKey (EcKeyContent.OnlyCurve curve) state

            state |> emptiedErrorQueue ctx |> pushNativeInt (ecKeyPointer key) ctx
        | _ -> NativeCall.refuseDeclaration ctx "nint (byte*)"

    let private ecKeyCreateByKeyParameters (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EcKeyCreateByKeyParameters(EC_KEY** key, const char* oid, uint8_t* qx, int32_t
        // qxLength, uint8_t* qy, int32_t qyLength, uint8_t* d, int32_t dLength)`: 1, or 0 with a null `*key`.
        | [ ConcretePointer _
            ConcretePointer _
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EcKeyCreateByKeyParameters"
            let args = instruction.Arguments

            if argumentIsNull operation 0 "key" args || argumentIsNull operation 1 "oid" args then
                // The C asserts that they are not, which a release build does not check, and writes nothing.
                pushInt32 0 ctx state
            else

            let destination =
                NativeSystemNative.bufferPointerArgument operation "key" args.[0]
                |> NativeSystemNative.requireUnscreenedStorage operation "key"

            // The C does this before it reads anything.
            let state = writePointer ctx destination nullPointer state |> emptiedErrorQueue ctx
            let curve = curveArgument ctx operation args.[1] state

            match ecNumbersArguments ctx operation false state |> checkedEcKey curve with
            | Error fault -> state |> failedWith (OpenSslError.InvalidEcKey fault) ctx |> pushInt32 0 ctx
            | Ok key ->
                let key, state = makeEcKey key state
                state |> writePointer ctx destination (ecKeyPointer key) |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint*, byte*, byte*, int, byte*, int, byte*, int)"

    let private ecKeyDestroy (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `void CryptoNative_EcKeyDestroy(EC_KEY* r)`: `EC_KEY_free`, which gives up one reference, or does
        // nothing for a null `r`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ], MethodReturnType.Void ->
            let operation = "CryptoNative_EcKeyDestroy"

            match screenedEcKey operation "r" instruction.Arguments.[0] with
            | None -> state
            | Some handle -> releaseEcKey operation handle state
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (nint)"

    let private ecKeyUpRef (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EcKeyUpRef(EC_KEY* r)`: `EC_KEY_up_ref`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EcKeyUpRef"
            let handle = ecKeyArgument operation "r" instruction.Arguments.[0]
            referToEcKey operation handle state |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint)"

    let private ecKeyGenerateKey (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EcKeyGenerateKey(EC_KEY* eckey)`: `EC_KEY_generate_key`, which gives the key a
        // private number that is as likely to be any from 1 up to the curve's order.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EcKeyGenerateKey"
            let handle = ecKeyArgument operation "eckey" instruction.Arguments.[0]
            let object = OpenSslObjectTable.get operation handle state.EcKeys

            let key, state = generateEcKey operation (EcKeyContent.curve object.Key) ctx state

            withEcKeys
                (OpenSslObjectTable.set
                    operation
                    handle
                    { object with
                        Key = EcKeyContent.Private key
                    }
                    state.EcKeys)
                state
            |> emptiedErrorQueue ctx
            |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint)"

    /// `int32_t operation(const EC_KEY* key, int32_t* argName)`, which writes `read` of the key's curve and
    /// answers 1, or writes 0 and answers 0 for a null `key`.
    let private ecKeyCurveQuery
        (operation : string)
        (argName : string)
        (read : EcCurve -> int)
        (ctx : NativeCallContext)
        : NativeHandlerResult
        =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            match NativeSystemNative.bufferPointerArgument operation argName instruction.Arguments.[1] with
            // The C looks for this first, and answers 0 whatever the key is.
            | BufferPointer.RawAddress 0UL -> pushInt32 0 ctx state
            | destination ->

            let destination =
                NativeSystemNative.requireUnscreenedStorage operation argName destination

            match screenedEcKey operation "key" instruction.Arguments.[0] with
            | None -> state |> writeInt32 ctx operation destination 0 |> pushInt32 0 ctx
            | Some handle ->
                let key = (OpenSslObjectTable.get operation handle state.EcKeys).Key

                state
                |> writeInt32 ctx operation destination (read (EcKeyContent.curve key))
                |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, int*)"

    /// `BN_num_bytes`: how many bytes a number has without zeros before it, which is none for 0.
    let private bigNumBytes (i : System.Numerics.BigInteger) : byte[] =
        if i.IsZero then
            [||]
        else
            i.ToByteArray (isUnsigned = true, isBigEndian = true)

    /// How an entry point gives out a private number.
    [<RequireQualifiedAccess>]
    type private PrivateNumberOutput =
        /// After the public point, as the private number that belongs to this `EC_KEY`. Where there is none to
        /// give, the C screens each destination.
        | OfKey of EcKeyHandle
        /// After the public point, as a copy for the guest to free.
        | CopyAfterPoint
        /// Before the public point, as a copy for the guest to free.
        | CopyBeforePoint

    /// Gives out the numbers of `key`, from arguments whose second and later are `int32_t includePrivate, BIGNUM** qx,
    /// int32_t* cbQx, BIGNUM** qy, int32_t* cbQy, BIGNUM** d, int32_t* cbD`: 1, or -1 if the private number is asked
    /// for and there is none, or 0 if there is no public point either. The guest must free `*qx` and `*qy`.
    let private giveOutEcNumbers
        (ctx : NativeCallContext)
        (operation : string)
        (key : EcKeyContent)
        (privateNumber : PrivateNumberOutput)
        (state : IlMachineState)
        : NativeHandlerResult
        =
        let args = ctx.Instruction.Arguments
        let includePrivate = NativeCall.int32Argument operation args.[1] <> 0

        let write
            (index : int)
            (name : string)
            (number : NativeIntSource)
            (length : int)
            (state : IlMachineState)
            : IlMachineState
            =
            let storage (index : int) (name : string) : ManagedPointerSource =
                NativeSystemNative.bufferPointerArgument operation name args.[index]
                |> NativeSystemNative.requireUnscreenedStorage operation name

            state
            |> writePointer ctx (storage index name) number
            |> writeInt32 ctx operation (storage (index + 1) $"cb%s{name}") length

        /// Makes a `BIGNUM` for the guest to free.
        let writeOwned
            (index : int)
            (name : string)
            (number : System.Numerics.BigInteger)
            (state : IlMachineState)
            : IlMachineState
            =
            let handle, registry = OpenSslObjectTable.add BigNumHandle number state.BigNums

            { state with
                Handles =
                    { state.Handles with
                        BigNums = registry
                    }
            }
            |> write index name (NativeIntSource.OpenSslPtr (OpenSslPointer.BigNum handle)) (bigNumBytes number).Length

        let none (index : int) (name : string) : IlMachineState -> IlMachineState = write index name nullPointer 0

        /// Writes that there is no private number.
        let noPrivateNumber (state : IlMachineState) : IlMachineState =
            match privateNumber with
            | PrivateNumberOutput.CopyAfterPoint
            | PrivateNumberOutput.CopyBeforePoint -> none 6 "D" state
            | PrivateNumberOutput.OfKey _ ->

            let writeUnlessNull
                (index : int)
                (name : string)
                (write : ManagedPointerSource -> IlMachineState -> IlMachineState)
                (state : IlMachineState)
                : IlMachineState
                =
                match NativeSystemNative.bufferPointerArgument operation name args.[index] with
                | BufferPointer.RawAddress 0UL -> state
                | destination -> write (NativeSystemNative.requireUnscreenedStorage operation name destination) state

            state
            |> writeUnlessNull 6 "D" (fun destination -> writePointer ctx destination nullPointer)
            |> writeUnlessNull 7 "cbD" (fun destination -> writeInt32 ctx operation destination 0)

        let writePoint (key : EcPublicKey) (state : IlMachineState) : IlMachineState =
            let x, y = EcPublicKey.point key
            state |> writeOwned 2 "Qx" x |> writeOwned 4 "Qy" y

        // The C empties the error queue first, and reports nothing whatever it answers.
        let state = emptiedErrorQueue ctx state

        // Its order matters if two of the destinations are the same.
        match key with
        | EcKeyContent.Private key when includePrivate ->
            let d = EcPrivateKey.number key
            let publicKey = EcPrivateKey.publicKey key

            match privateNumber with
            | PrivateNumberOutput.OfKey handle ->
                state
                |> writePoint publicKey
                |> write
                    6
                    "D"
                    (NativeIntSource.OpenSslPtr (OpenSslPointer.EcKeyPrivateNumber handle))
                    (bigNumBytes d).Length
            | PrivateNumberOutput.CopyAfterPoint -> state |> writePoint publicKey |> writeOwned 6 "D" d
            | PrivateNumberOutput.CopyBeforePoint -> state |> writeOwned 6 "D" d |> writePoint publicKey
            |> pushInt32 1 ctx
        | EcKeyContent.Private _
        | EcKeyContent.Public _
        | EcKeyContent.OnlyCurve _ ->

        let publicKey =
            match key with
            | EcKeyContent.Private key -> Some (EcPrivateKey.publicKey key)
            | EcKeyContent.Public key -> Some key
            | EcKeyContent.OnlyCurve _ -> None

        match publicKey with
        | Some publicKey when not includePrivate ->
            match privateNumber with
            | PrivateNumberOutput.OfKey _
            | PrivateNumberOutput.CopyAfterPoint -> state |> writePoint publicKey |> noPrivateNumber
            | PrivateNumberOutput.CopyBeforePoint -> state |> noPrivateNumber |> writePoint publicKey
            |> pushInt32 1 ctx
        | _ ->
            state
            |> none 2 "Qx"
            |> none 4 "Qy"
            |> noPrivateNumber
            |> pushInt32 (if publicKey.IsNone then 0 else -1) ctx

    let private getEcKeyParameters (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_GetECKeyParameters(const EC_KEY* key, int32_t includePrivate, const BIGNUM** qx,
        // int32_t* cbQx, const BIGNUM** qy, int32_t* cbQy, const BIGNUM** d, int32_t* cbD)`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePointer _
            ConcretePointer _
            ConcretePointer _
            ConcretePointer _
            ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_GetECKeyParameters"
            let handle = ecKeyArgument operation "key" instruction.Arguments.[0]
            let key = (OpenSslObjectTable.get operation handle state.EcKeys).Key
            giveOutEcNumbers ctx operation key (PrivateNumberOutput.OfKey handle) state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, int, nint*, int*, nint*, int*, nint*, int*)"

    /// The number a `const BIGNUM*` argument names, which is `None` for a null one.
    let private bigNumArgument
        (operation : string)
        (arg : CliType)
        (state : IlMachineState)
        : System.Numerics.BigInteger option
        =
        match openSslPointerArgument operation "a" arg with
        | OpenSslPointerArgument.Null -> None
        | OpenSslPointerArgument.Pointer (OpenSslPointer.BigNum handle) ->
            Some (OpenSslObjectTable.get operation handle state.BigNums)
        | OpenSslPointerArgument.Pointer (OpenSslPointer.EcKeyPrivateNumber handle) ->
            match (OpenSslObjectTable.get operation handle state.EcKeys).Key with
            | EcKeyContent.Private key -> Some (EcPrivateKey.number key)
            | EcKeyContent.Public _
            | EcKeyContent.OnlyCurve _ -> failwith $"logic error: %O{handle} had a private number, and has none now."
        | OpenSslPointerArgument.Pointer other ->
            failwith
                $"%s{operation}: a is %O{other} rather than a BIGNUM. Pass one from CryptoNative_GetECKeyParameters."

    let private bigNumDestroy (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `void CryptoNative_BigNumDestroy(BIGNUM* a)`: `BN_clear_free`, or nothing for a null `a`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ], MethodReturnType.Void ->
            let operation = "CryptoNative_BigNumDestroy"

            match openSslPointerArgument operation "a" instruction.Arguments.[0] with
            | OpenSslPointerArgument.Null -> state
            | OpenSslPointerArgument.Pointer (OpenSslPointer.BigNum handle) ->
                { state with
                    Handles =
                        { state.Handles with
                            BigNums = OpenSslObjectTable.remove operation handle state.BigNums
                        }
                }
            | OpenSslPointerArgument.Pointer other ->
                failwith
                    $"%s{operation}: a is %O{other}, which is not a BIGNUM for the guest to free. Real .NET would free memory that something else still uses."
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (nint)"

    let private getBigNumBytes (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_GetBigNumBytes(const BIGNUM* a)`: `BN_num_bytes`, or 0 for a null `a`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let length =
                bigNumArgument "CryptoNative_GetBigNumBytes" instruction.Arguments.[0] state
                |> Option.map (fun number -> (bigNumBytes number).Length)
                |> Option.defaultValue 0

            pushInt32 length ctx state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint)"

    let private bigNumToBinary (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_BigNumToBinary(const BIGNUM* a, uint8_t* to)`: `BN_bn2bin`, which answers how many
        // bytes it wrote, or 0 if either is null.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_BigNumToBinary"

            match NativeSystemNative.bufferPointerArgument operation "to" instruction.Arguments.[1] with
            // The number is not looked at then.
            | BufferPointer.RawAddress 0UL -> pushInt32 0 ctx state
            | destination ->

            match bigNumArgument operation instruction.Arguments.[0] state with
            | None -> pushInt32 0 ctx state
            | Some number ->
                let bytes = bigNumBytes number

                state
                |> NativeSystemNative.writeBytesThrough
                    ctx
                    operation
                    (NativeSystemNative.requireUnscreenedStorage operation "to" destination)
                    (ImmutableArray.CreateRange bytes)
                |> emptiedErrorQueue ctx
                |> pushInt32 bytes.Length ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*)"

    let private evpPkeyCreate (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `EVP_PKEY* CryptoNative_EvpPkeyCreate(void)`: `EVP_PKEY_new`.
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            state |> emptiedErrorQueue ctx |> answerNewPkey EvpPkeyContent.Empty ctx
        | _ -> NativeCall.refuseDeclaration ctx "nint ()"

    let private evpPkeySetEcKey (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpPkeySetEcKey(EVP_PKEY* pkey, EC_KEY* key)`: `EVP_PKEY_set1_EC_KEY`, after which
        // the `EVP_PKEY` has a reference to the `EC_KEY` too.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpPkeySetEcKey"
            let key = ecKeyArgument operation "key" instruction.Arguments.[1]

            let pkey =
                match screenedPkey operation "pkey" instruction.Arguments.[0] with
                | Some handle -> handle
                | None ->
                    failwith
                        $"%s{operation}: pkey is a null EVP_PKEY. CoreLib never passes one, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

            let object = OpenSslObjectTable.get operation pkey state.EvpPkeys

            match object.Content with
            | EvpPkeyContent.Empty -> ()
            | EvpPkeyContent.Rsa _
            | EvpPkeyContent.Ec _ ->
                failwith
                    $"%s{operation}: %O{pkey} has a key already. CoreLib gives one only to an EVP_PKEY that it has just made, so this is a hand-rolled P/Invoke, and PawPrint does not model it."

            let state = referToEcKey operation key state

            withPkeys
                (OpenSslObjectTable.set
                    operation
                    pkey
                    { object with
                        Content = EvpPkeyContent.Ec key
                    }
                    state.EvpPkeys)
                state
            |> emptiedErrorQueue ctx
            |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, nint)"

    let private evpPkeyGetEcKey (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `EC_KEY* CryptoNative_EvpPkeyGetEcKey(EVP_PKEY* pkey)`: `EVP_PKEY_get1_EC_KEY`, which answers the same
        // `EC_KEY` that the `EVP_PKEY` was given, with one more reference.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            let operation = "CryptoNative_EvpPkeyGetEcKey"

            match pkeyContent operation "pkey" instruction.Arguments.[0] state with
            | EvpPkeyContent.Ec key ->
                referToEcKey operation key state
                |> emptiedErrorQueue ctx
                |> pushNativeInt (NativeIntSource.OpenSslPtr (OpenSslPointer.EcKey key)) ctx
            | EvpPkeyContent.Empty -> refuseEmptyPkey operation "pkey"
            | EvpPkeyContent.Rsa _ ->
                failwith
                    $"%s{operation}: pkey is an RSA key. CoreLib calls this only for an elliptic curve key, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."
        | _ -> NativeCall.refuseDeclaration ctx "nint (nint)"

    /// `*destination = value` for the `int32_t* keySize` at the argument `index`, which may be null.
    let private writeKeySize
        (ctx : NativeCallContext)
        (operation : string)
        (index : int)
        (value : int)
        (state : IlMachineState)
        : IlMachineState
        =
        match NativeSystemNative.bufferPointerArgument operation "keySize" ctx.Instruction.Arguments.[index] with
        | BufferPointer.RawAddress 0UL -> state
        | destination ->
            writeInt32
                ctx
                operation
                (NativeSystemNative.requireUnscreenedStorage operation "keySize" destination)
                value
                state

    /// `*pkey = value`, for the `EVP_PKEY** pkey` that is the first argument.
    let private writePkey
        (ctx : NativeCallContext)
        (operation : string)
        (value : NativeIntSource)
        (state : IlMachineState)
        : IlMachineState
        =
        let destination =
            NativeSystemNative.bufferPointerArgument operation "pkey" ctx.Instruction.Arguments.[0]
            |> NativeSystemNative.requireUnscreenedStorage operation "pkey"

        writePointer ctx destination value state

    /// Writes an `EVP_PKEY*` for `key` to the first argument, and its size to the argument `keySizeIndex`, and
    /// answers 1.
    let private giveOutEcPkey
        (ctx : NativeCallContext)
        (operation : string)
        (keySizeIndex : int)
        (key : EcKeyContent)
        (state : IlMachineState)
        : NativeHandlerResult
        =
        let handle, state = makeEcKey key state
        let pkey, state = makePkey (EvpPkeyContent.Ec handle) state

        let writeKeySize =
            writeKeySize ctx operation keySizeIndex (EcCurve.bits (EcKeyContent.curve key))

        let writePkey = writePkey ctx operation pkey

        // The order matters if the two destinations overlap.
        if OpenSslVersion.hasProviders state.Kernel.OpenSslVersion then
            state |> writePkey |> writeKeySize
        else
            state |> writeKeySize |> writePkey
        |> pushInt32 1 ctx

    let private evpPKeyCreateByEcParameters (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpPKeyCreateByEcParameters(EVP_PKEY** pkey, const char* oid, const uint8_t* qx,
        // int32_t qxLength, const uint8_t* qy, int32_t qyLength, const uint8_t* d, int32_t dLength, int32_t*
        // keySize)`: 1, or 0 with a null `*pkey` and a `*keySize` of 0.
        | [ ConcretePointer _
            ConcretePointer _
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpPKeyCreateByEcParameters"
            let args = instruction.Arguments

            if argumentIsNull operation 0 "pkey" args || argumentIsNull operation 1 "oid" args then
                // The C asserts that they are not, which a release build does not check, and writes nothing.
                pushInt32 0 ctx state
            else

            // The C does this before it reads anything.
            let state = writePkey ctx operation nullPointer state |> emptiedErrorQueue ctx
            let curve = curveArgument ctx operation args.[1] state

            let key =
                if not (OpenSslVersion.hasProviders state.Kernel.OpenSslVersion) then
                    ecNumbersArguments ctx operation false state |> checkedEcKey curve
                else

                let refuse (what : string) : 'a =
                    failwith
                        $"%s{operation}: the key has %s{what}. Over this OpenSSL, .NET 11.0.0 makes a key of that all the same, which later goes wrong in its own way, and .NET 11.0.1 checks for it and throws. PawPrint models neither. Give a private number that is that of the public point, or a public point alone."

                let given = ecNumbersArguments ctx operation true state

                let checkedKey =
                    match given with
                    | GivenEcNumbers.Nothing -> refuse "no numbers"
                    | GivenEcNumbers.OnlyPrivate _ -> checkedEcKey curve given
                    | GivenEcNumbers.Point (x, y, d) ->
                        // The C has OpenSSL encode the point, which reduces its coordinates.
                        let prime = EcCurve.prime curve
                        checkedEcKey curve (GivenEcNumbers.Point (x % prime, y % prime, d))

                match checkedKey with
                | Ok _
                | Error EcKeyFault.PointNotOnCurve -> checkedKey
                | Error fault -> refuse $"numbers with the fault %O{fault}"

            match key with
            | Ok key -> giveOutEcPkey ctx operation 8 key state
            | Error fault ->
                state
                |> writeKeySize ctx operation 8 0
                |> failedWith (OpenSslError.InvalidEcKey fault) ctx
                |> pushInt32 0 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint*, byte*, byte*, int, byte*, int, byte*, int, int*)"

    let private evpPKeyGenerateByEcCurveOid (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpPKeyGenerateByEcCurveOid(EVP_PKEY** pkey, const char* oid, int32_t* keySize)`.
        | [ ConcretePointer _ ; ConcretePointer _ ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpPKeyGenerateByEcCurveOid"
            let args = instruction.Arguments

            if argumentIsNull operation 0 "pkey" args || argumentIsNull operation 1 "oid" args then
                // As for `CryptoNative_EvpPKeyCreateByEcParameters`.
                pushInt32 0 ctx state
            else

            // The C does this before it reads anything.
            let state = writePkey ctx operation nullPointer state |> emptiedErrorQueue ctx
            let curve = curveArgument ctx operation args.[1] state
            let key, state = generateEcKey operation curve ctx state
            giveOutEcPkey ctx operation 2 (EcKeyContent.Private key) state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint*, byte*, int*)"

    /// The elliptic curve key of an `EVP_PKEY*` argument, for an entry point that CoreLib calls only with one.
    let private ecPkeyArgument
        (operation : string)
        (argName : string)
        (arg : CliType)
        (state : IlMachineState)
        : EcKeyContent
        =
        match pkeyContent operation argName arg state with
        | EvpPkeyContent.Ec handle -> (OpenSslObjectTable.get operation handle state.EcKeys).Key
        | EvpPkeyContent.Empty -> refuseEmptyPkey operation argName
        | EvpPkeyContent.Rsa _ ->
            failwith
                $"%s{operation}: %s{argName} is an RSA key. CoreLib calls this only for an elliptic curve key, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

    let private evpPKeyGetEcKeyParameters (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpPKeyGetEcKeyParameters(EVP_PKEY* pkey, int32_t includePrivate, BIGNUM** qx,
        // int32_t* cbQx, BIGNUM** qy, int32_t* cbQy, BIGNUM** d, int32_t* cbD)`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePointer _
            ConcretePointer _
            ConcretePointer _
            ConcretePointer _
            ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpPKeyGetEcKeyParameters"

            let key = ecPkeyArgument operation "pkey" instruction.Arguments.[0] state

            let privateNumber =
                if OpenSslVersion.hasProviders state.Kernel.OpenSslVersion then
                    PrivateNumberOutput.CopyBeforePoint
                else
                    PrivateNumberOutput.CopyAfterPoint

            giveOutEcNumbers ctx operation key privateNumber state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, int, nint*, int*, nint*, int*, nint*, int*)"

    /// The curve of an `EVP_PKEY*` argument, or `None` for a null one or one that has some other key or none.
    let private curveOfPkeyArgument (operation : string) (arg : CliType) (state : IlMachineState) : EcCurve option =
        match screenedPkey operation "pkey" arg with
        | None -> None
        | Some handle ->
            match (OpenSslObjectTable.get operation handle state.EvpPkeys).Content with
            | EvpPkeyContent.Ec key -> Some (EcKeyContent.curve (OpenSslObjectTable.get operation key state.EcKeys).Key)
            | EvpPkeyContent.Rsa _
            | EvpPkeyContent.Empty -> None

    /// `int32_t operation(EVP_PKEY* pkey)`, which answers `ofCurve` for an elliptic curve key and `otherwise` for
    /// anything else.
    let private pkeyCurveQuery
        (operation : string)
        (ofCurve : EcCurve -> int)
        (otherwise : int)
        (ctx : NativeCallContext)
        : NativeHandlerResult
        =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let answer =
                match curveOfPkeyArgument operation instruction.Arguments.[0] state with
                | Some curve -> ofCurve curve
                | None -> otherwise

            pushInt32 answer ctx state
        | _ -> NativeCall.refuseDeclaration ctx "int (nint)"

    let private evpPKeyGetEcGroupNid (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpPKeyGetEcGroupNid(EVP_PKEY* pkey, int32_t* nidName)`: 1, or 0 with a `*nidName`
        // of 0 if it is not an elliptic curve key.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpPKeyGetEcGroupNid"

            match NativeSystemNative.bufferPointerArgument operation "nidName" instruction.Arguments.[1] with
            // The C looks for this first.
            | BufferPointer.RawAddress 0UL -> pushInt32 0 ctx state
            | destination ->

            let destination =
                NativeSystemNative.requireUnscreenedStorage operation "nidName" destination

            match curveOfPkeyArgument operation instruction.Arguments.[0] state with
            | None -> state |> writeInt32 ctx operation destination 0 |> pushInt32 0 ctx
            | Some curve ->
                let struct (_, _, nid) = namesOfCurve curve
                state |> writeInt32 ctx operation destination nid |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, int*)"

    /// The public half of an elliptic curve key that has numbers, and all of it if it has a private number.
    type private EcPkeyNumbers =
        {
            Public : EcPublicKey
            Private : EcPrivateKey option
        }

    /// As `ecPkeyArgument`, for an entry point that needs the key to have numbers.
    let private ecPkeyNumbersArgument
        (operation : string)
        (argName : string)
        (arg : CliType)
        (state : IlMachineState)
        : EcPkeyNumbers
        =
        match ecPkeyArgument operation argName arg state with
        | EcKeyContent.Public key ->
            {
                Public = key
                Private = None
            }
        | EcKeyContent.Private key ->
            {
                Public = EcPrivateKey.publicKey key
                Private = Some key
            }
        | EcKeyContent.OnlyCurve _ ->
            failwith
                $"%s{operation}: %s{argName} has a curve and no numbers. ImportParameters makes such a key from an ECParameters whose D has no bytes and whose Q has no coordinates, and PawPrint does not model what OpenSSL does with it. Give the key a private number or a public point."

    /// What `CryptoNative_EcDsaSignHash` and `CryptoNative_EcDsaVerifyHash` are given alike.
    type private EcdsaCall =
        {
            Key : EcPkeyNumbers
            /// Reads as much of the hash as counts.
            Hash : unit -> ImmutableArray<byte>
        }

    /// The arguments of `int32_t operation(EVP_PKEY* pkey, void* extraHandle, const uint8_t* hash, int32_t
    /// hashLen, <pointer>, <length>)`, less the last two. `None` if the call is declared otherwise.
    let private tryEcdsaCall (operation : string) (ctx : NativeCallContext) : EcdsaCall option =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let args = instruction.Arguments
            requireNoExtraHandle operation args.[1]

            for index, name in [ 3, "hashLen" ; 5, "the last argument" ] do
                let length = NativeCall.int32Argument operation args.[index]

                if length < 0 then
                    failwith
                        $"%s{operation}: %s{name} is %d{length}, which is negative. CoreLib passes a span's length, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

            let key = ecPkeyNumbersArgument operation "pkey" args.[0] state

            {
                Key = key
                Hash =
                    fun () ->
                        let hashLength = NativeCall.int32Argument operation args.[3]
                        let most = EcdsaSignature.hashLength (EcPublicKey.curve key.Public)
                        prefixArgument ctx operation "hash" args.[2] "hashLen" hashLength most state
            }
            |> Some
        | _ -> None

    let private ecDsaSignHash (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let operation = "CryptoNative_EcDsaSignHash"

        match tryEcdsaCall operation ctx with
        | None -> NativeCall.refuseDeclaration ctx "int (nint, nint, byte*, int, byte*, int)"
        | Some call ->

        // The last two are `uint8_t* destination, int32_t destinationLen`. It answers the signature's length, or
        // -1. The C empties the error queue first.
        let args = ctx.Instruction.Arguments
        let state = emptiedErrorQueue ctx state
        let maxLength = EcdsaSignature.maxLength (EcPublicKey.curve call.Key.Public)

        match NativeSystemNative.bufferPointerArgument operation "destination" args.[4] with
        // OpenSSL then only says how much room a signature may need, whatever else there is.
        | BufferPointer.RawAddress 0UL -> pushInt32 maxLength ctx state
        | destination ->

        let fail (failure : EcdsaSigningFailure) : NativeHandlerResult =
            state |> failedWith (OpenSslError.EcdsaSigning failure) ctx |> pushInt32 -1 ctx

        // In OpenSSL's order.
        if NativeCall.int32Argument operation args.[5] < maxLength then
            if OpenSslVersion.reportsShortSignatureBuffer state.Kernel.OpenSslVersion then
                fail EcdsaSigningFailure.BufferTooSmall
            else
                pushInt32 -1 ctx state
        else

        match call.Key.Private with
        | None -> fail EcdsaSigningFailure.NoPrivateKey
        | Some key ->

        let hash = call.Hash ()

        let rec sign (kernel : EmulatedKernel) : EcdsaSignature * EmulatedKernel =
            let random, kernel =
                LinuxGetRandom.fill operation ctx.Thread EcdsaSignature.nonceRandomLength 0u kernel

            let signature =
                EcdsaSignature.tryNonce key hash random
                |> Option.bind (fun nonce -> EcdsaSignature.trySign key nonce hash)

            match signature with
            | Some signature -> signature, kernel
            | None -> sign kernel

        let signature, kernel = sign state.Kernel
        let state = state.MapKernel (fun _ -> kernel)
        let signature = EcdsaSignature.toDer signature

        state
        |> NativeSystemNative.writeBytesThrough
            ctx
            operation
            (NativeSystemNative.requireUnscreenedStorage operation "destination" destination)
            signature
        |> pushInt32 signature.Length ctx

    let private ecDsaVerifyHash (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let operation = "CryptoNative_EcDsaVerifyHash"

        match tryEcdsaCall operation ctx with
        | None -> NativeCall.refuseDeclaration ctx "int (nint, nint, byte*, int, byte*, int)"
        | Some call ->

        // The last two are `const uint8_t* signature, int32_t signatureLen`. It answers 1, or 0 for whatever is
        // not a signature of the hash. What the error queue then holds depends on what was wrong, and CoreLib does
        // not look, so that is left as not modelled.
        let args = ctx.Instruction.Arguments

        let maxLength = EcdsaSignature.maxLength (EcPublicKey.curve call.Key.Public)

        // Of what is not DER, OpenSSL reads less than there is said to be, by rules that differ between versions.
        // That shows only if there is less than there is said to be, which is refused.
        let bytes =
            prefixArgument
                ctx
                operation
                "signature"
                args.[4]
                "signatureLen"
                (NativeCall.int32Argument operation args.[5])
                (maxLength + 1)
                state

        let signature =
            // One that is longer cannot be a good one.
            if bytes.Length > maxLength then
                None
            else
                EcdsaSignature.ofDer bytes

        match signature with
        // The hash is not read unless the signature could be one.
        | Some signature when
            EcdsaSignature.isInRange (EcPublicKey.curve call.Key.Public) signature
            && EcdsaSignature.verify call.Key.Public (call.Hash ()) signature
            ->
            state |> emptiedErrorQueue ctx |> pushInt32 1 ctx
        | _ -> pushInt32 0 ctx state

    let private evpPKeyDeriveSecretAgreement (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EvpPKeyDeriveSecretAgreement(EVP_PKEY* pkey, void* extraHandle, EVP_PKEY* peerKey,
        // uint8_t* secret, uint32_t secretLength)`: how many bytes it wrote, which is as much of the secret as there
        // is room for, or 0.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpPKeyDeriveSecretAgreement"
            let args = instruction.Arguments

            let secretLength = NativeCall.uint32Argument operation args.[4]

            if
                argumentIsNull operation 0 "pkey" args
                || argumentIsNull operation 2 "peerKey" args
                || secretLength = 0u
                || argumentIsNull operation 3 "secret" args
            then
                // The C looks for these before it touches the error queue.
                pushInt32 0 ctx state
            else

            requireNoExtraHandle operation args.[1]
            let state = emptiedErrorQueue ctx state
            let key = ecPkeyNumbersArgument operation "pkey" args.[0] state
            let peer = ecPkeyNumbersArgument operation "peerKey" args.[2] state

            let fail (failure : EcAgreementFailure) : NativeHandlerResult =
                state |> failedWith (OpenSslError.EcAgreement failure) ctx |> pushInt32 0 ctx

            // In OpenSSL's order.
            if EcPublicKey.curve key.Public <> EcPublicKey.curve peer.Public then
                fail EcAgreementFailure.DifferentCurves
            elif
                secretLength > uint32<int> System.Int32.MaxValue
                && not (OpenSslVersion.hasProviders state.Kernel.OpenSslVersion)
            then
                failwith
                    $"%s{operation}: secretLength is %d{secretLength}, which is above %d{System.Int32.MaxValue}. OpenSSL 1.1.1 then fails, however long the secret is. CoreLib passes 128, so this is a hand-rolled P/Invoke, and PawPrint does not model the error OpenSSL reports. Pass the length of the buffer."
            else

            match key.Private with
            | None -> fail EcAgreementFailure.NoPrivateKey
            | Some key ->

            let secret =
                match EcPrivateKey.agree key peer.Public with
                | Some secret -> secret
                | None -> failwith $"logic error: %s{operation}: the keys are on one curve, and share no secret"

            let written = min (uint32<int> secret.Length) secretLength |> int<uint32>

            let destination =
                NativeSystemNative.bufferPointerArgument operation "secret" args.[3]
                |> NativeSystemNative.requireUnscreenedStorage operation "secret"

            state
            |> NativeSystemNative.writeBytesThrough ctx operation destination (secret.Slice (0, written))
            |> pushInt32 written ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, nint, nint, byte*, uint)"

    let private objNid2Obj (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `const ASN1_OBJECT* CryptoNative_ObjNid2Obj(int32_t nid)`: `OBJ_nid2obj`.
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            let operation = "CryptoNative_ObjNid2Obj"
            let nid = NativeCall.int32Argument operation instruction.Arguments.[0]

            curves
            |> List.tryFind (fun curve ->
                let struct (_, _, ofCurve) = namesOfCurve curve
                ofCurve = nid
            )
            |> function
                | Some curve ->
                    state
                    |> emptiedErrorQueue ctx
                    |> pushNativeInt (NativeIntSource.OpenSslPtr (OpenSslPointer.Asn1ObjectOfCurve curve)) ctx
                | None ->
                    failwith
                        $"%s{operation}: nid is %d{nid}. PawPrint models only the objects for P-256, P-384 and P-521, which are 415, 715 and 716."
        | _ -> NativeCall.refuseDeclaration ctx "nint (int)"

    let private objObj2Txt (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_ObjObj2Txt(char* buf, int32_t buf_len, const ASN1_OBJECT* a)`: `OBJ_obj2txt` with
        // `no_name`, which writes as much of the object identifier as there is room for and a NUL, and answers
        // how long all of it is.
        | [ ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_ObjObj2Txt"

            let struct (_, oid, _) =
                match openSslPointerArgument operation "a" instruction.Arguments.[2] with
                | OpenSslPointerArgument.Pointer (OpenSslPointer.Asn1ObjectOfCurve curve) -> namesOfCurve curve
                | OpenSslPointerArgument.Pointer other ->
                    failwith
                        $"%s{operation}: a is %O{other} rather than an ASN1_OBJECT. Pass one from CryptoNative_ObjNid2Obj."
                | OpenSslPointerArgument.Null ->
                    failwith
                        $"%s{operation}: a is a null ASN1_OBJECT. CoreLib never passes one, so this is a hand-rolled P/Invoke, and PawPrint does not model OpenSSL's answer."

            let length = NativeCall.int32Argument operation instruction.Arguments.[1]

            if length < 1 then
                failwith
                    $"%s{operation}: buf_len is %d{length}. CoreLib passes 80 or more, so this is a hand-rolled P/Invoke, and PawPrint does not model it."

            let buf =
                NativeSystemNative.bufferPointerArgument operation "buf" instruction.Arguments.[0]
                |> NativeSystemNative.requireUnscreenedStorage operation "buf"

            let text =
                Encoding.ASCII.GetBytes (oid.Substring (0, min oid.Length (length - 1)) + "\000")

            state
            |> NativeSystemNative.writeBytesThrough ctx operation buf (ImmutableArray.CreateRange text)
            |> emptiedErrorQueue ctx
            |> pushInt32 oid.Length ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (byte*, int, nint)"

    /// Whether the instruction that runs once the native returns pops the answer, so that nothing can see it.
    let private answerIsDiscarded (ctx : NativeCallContext) : bool =
        match ctx.Instruction.ReturnState with
        | Some {
                   JumpTo = caller
                   Constructing = ConstructionState.NotConstructing
                   ReturnValueDisposition = ReturnValueDisposition.PushToCaller
               } ->
            let caller = IlMachineState.getFrame ctx.Thread caller ctx.State

            match caller.ExecutingMethod.Body with
            | MethodBody.Il body ->
                match body.Instructions.TryAtOffset caller.IlOpIndex with
                | ValueSome (IlOp.Nullary NullaryIlOp.Pop) -> true
                | _ -> false
            | _ -> false
        | _ -> false

    let private errClearError (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let signature = ctx.Instruction.ExecutingMethod.Signature
        let cleared = emptiedErrorQueue ctx state

        match signature.ParameterTypes, signature.ReturnType with
        // `void CryptoNative_ErrClearError(void)`: `ERR_clear_error`.
        | [], MethodReturnType.Void -> NativeHandlerResult.completed cleared
        // CoreLib declares it to return a `ulong`, which is whatever the C left in the register.
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt64) ->
            if not (answerIsDiscarded ctx) then
                failwith
                    "CryptoNative_ErrClearError: the caller keeps the answer. The C returns nothing, although CoreLib declares it to return a ulong, so there is no answer to give. PawPrint runs only a call whose answer the next instruction pops, as CoreLib's own are. Declare it to return void."

            cleared
            |> IlMachineState.pushToEvalStack' (EvalStackValue.Int64 (Int64Source.Verbatim 0L)) ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void () or ulong ()"

    let private errGetExceptionError (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `uint64_t CryptoNative_ErrGetExceptionError(int32_t* isAllocFailure)`: `ERR_peek_last_error`, whose
        // answer is 0 for an empty queue, and then `ERR_clear_error`. `isAllocFailure` may be null.
        | [ ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt64) ->
            let operation = "CryptoNative_ErrGetExceptionError"

            let code =
                match Map.tryFind ctx.Thread state.Kernel.OpenSslLastErrors with
                | None -> 0u
                | Some (OpenSslLastError.Error report) -> report.Code
                | Some (OpenSslLastError.NotModelled entryPoint) ->
                    failwith
                        $"%s{operation}: this thread's last call to OpenSSL was %s{entryPoint}, and PawPrint has no measurement of what error OpenSSL then reports, if any. CoreLib asks only once a call has failed. Have the handler for %s{entryPoint} record the failure as an OpenSslError, once real .NET has been seen to report it."

            let state =
                match NativeSystemNative.bufferPointerArgument operation "isAllocFailure" instruction.Arguments.[0] with
                | BufferPointer.RawAddress 0UL -> state
                | pointer ->
                    let storage =
                        NativeSystemNative.requireUnscreenedStorage operation "isAllocFailure" pointer

                    // No `OpenSslError` is an allocation that failed.
                    writeInt32 ctx operation storage 0 state

            state.MapKernel (EmulatedKernel.withOpenSslLastError ctx.Thread None)
            |> IlMachineState.pushToEvalStack'
                (EvalStackValue.Int64 (Int64Source.Verbatim (int64<uint32> code)))
                ctx.Thread
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "ulong (int*)"

    let private errErrorStringN (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `void CryptoNative_ErrErrorStringN(uint64_t e, char* buf, int32_t len)`: `ERR_error_string_n`,
        // which writes the text and a NUL, and no more of `buf`. It reads and changes no queue.
        | [ ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.UInt64
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32 ],
          MethodReturnType.Void ->
            let operation = "CryptoNative_ErrErrorStringN"

            let code =
                uint64<int64> (NativeCall.int64Argument operation instruction.Arguments.[0])

            let text =
                match OpenSslError.ofCode state.Kernel.OpenSslVersion code with
                | Some report -> report.Text
                | None ->
                    failwith
                        $"%s{operation}: e is 0x%08X{code}, which is not the code of an error PawPrint reports on OpenSSL %O{state.Kernel.OpenSslVersion}. CoreLib passes only what CryptoNative_ErrGetExceptionError answered, so this is a hand-rolled P/Invoke, and PawPrint does not know OpenSSL's text for any other code."

            let bytes = Encoding.ASCII.GetBytes (text + "\000")
            let len = NativeCall.int32Argument operation instruction.Arguments.[2]

            // Without a byte to spare, OpenSSL takes the text to have been cut off, and writes a shorter one.
            if len <= bytes.Length then
                failwith
                    $"%s{operation}: len is %d{len}, and the text needs %d{bytes.Length + 1} bytes. CoreLib gives it 1024 or more, so this is a hand-rolled P/Invoke, and PawPrint does not model the shorter text OpenSSL then gives."

            let buf =
                NativeSystemNative.bufferPointerArgument operation "buf" instruction.Arguments.[1]
                |> NativeSystemNative.requireUnscreenedStorage operation "buf"

            state
            |> NativeSystemNative.writeBytesThrough ctx operation buf (ImmutableArray.CreateRange bytes)
            |> NativeHandlerResult.completed
        | _ -> NativeCall.refuseDeclaration ctx "void (ulong, byte*, int)"

    /// The entry points that need no OpenSSL, and so answer before it has been loaded.
    let private withoutOpenSsl : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EnsureOpenSslInitialized"
            ),
            ensureOpenSslInitialized
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_GetMaxMdSize"),
            getMaxMdSize
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_OpenSslAvailable"),
            openSslAvailable
        ]

    /// The entry points that are about OpenSSL's error queue.
    let private overErrorQueue : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_ErrGetExceptionError"
            ),
            errGetExceptionError
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_ErrErrorStringN"),
            errErrorStringN
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_ErrClearError"),
            errClearError
        ]

    /// The entry points that call OpenSSL, and whose handlers say only what is in its error queue afterwards if
    /// they know.
    let private overOpenSsl : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpSha256"),
            evpMd (EvpMdAlgorithm.Digest DigestAlgorithm.Sha256)
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpMd5"),
            // On a FIPS-enforcing system too: the shim fetches MD5 with the property query `-fips`,
            // or on OpenSSL 1.x sets `EVP_MD_CTX_FLAG_NON_FIPS_ALLOW` (`pal_evp.c`).
            evpMd (EvpMdAlgorithm.Digest DigestAlgorithm.Md5)
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpSha1"),
            evpMd (EvpMdAlgorithm.Digest DigestAlgorithm.Sha1)
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpSha384"),
            evpMd (EvpMdAlgorithm.Digest DigestAlgorithm.Sha384)
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpSha512"),
            evpMd (EvpMdAlgorithm.Digest DigestAlgorithm.Sha512)
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpSha3_256"),
            evpMd (EvpMdAlgorithm.Digest DigestAlgorithm.Sha3_256)
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpSha3_384"),
            evpMd (EvpMdAlgorithm.Digest DigestAlgorithm.Sha3_384)
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpSha3_512"),
            evpMd (EvpMdAlgorithm.Digest DigestAlgorithm.Sha3_512)
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpShake128"),
            evpMd (EvpMdAlgorithm.Xof EvpXofAlgorithm.Shake128)
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpShake256"),
            evpMd (EvpMdAlgorithm.Xof EvpXofAlgorithm.Shake256)
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpMdSize"),
            evpMdSize
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpMdCtxCreate"),
            evpMdCtxCreate
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpMdCtxCopyEx"),
            evpMdCtxCopyEx
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpMdCtxDestroy"),
            evpMdCtxDestroy
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpDigestReset"),
            evpDigestReset
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpDigestUpdate"),
            evpDigestUpdate
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpDigestFinalEx"),
            evpDigestFinalEx
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpDigestCurrent"),
            evpDigestCurrent
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpDigestOneShot"),
            evpDigestOneShot
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpDigestFinalXOF"),
            evpDigestFinalXof
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EvpDigestCurrentXOF"
            ),
            evpDigestCurrentXof
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EvpDigestXOFOneShot"
            ),
            evpDigestXofOneShot
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpDigestSqueeze"),
            evpDigestSqueeze
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_HmacCreate"),
            hmacCreate
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_HmacDestroy"),
            hmacDestroy
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_HmacReset"),
            hmacReset
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_HmacUpdate"),
            hmacUpdate
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_HmacFinal"),
            hmacFinish "CryptoNative_HmacFinal" true
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_HmacCurrent"),
            hmacFinish "CryptoNative_HmacCurrent" false
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_HmacCopy"), hmacCopy
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_HmacOneShot"),
            hmacOneShot
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_Pbkdf2"), pbkdf2
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpKdfFetch"),
            evpKdfFetch
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpKdfFree"),
            evpKdfFree
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_HkdfDeriveKey"),
            hkdfDeriveKey
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_HkdfExpand"),
            hkdfExpand
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_HkdfExtract"),
            hkdfExtract
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_KbkdfHmacOneShot"),
            kbkdfHmacOneShot
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpAes128Ecb"),
            evpCipher (EvpCipherAlgorithm.Block (BlockCipher.Aes AesKeySize.Aes128, BlockCipherMode.Ecb))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpAes128Cbc"),
            evpCipher (EvpCipherAlgorithm.Block (BlockCipher.Aes AesKeySize.Aes128, BlockCipherMode.Cbc))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpAes128Cfb8"),
            evpCipher (EvpCipherAlgorithm.Block (BlockCipher.Aes AesKeySize.Aes128, BlockCipherMode.Cfb8))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpAes128Cfb128"),
            evpCipher (EvpCipherAlgorithm.Block (BlockCipher.Aes AesKeySize.Aes128, BlockCipherMode.CfbBlock))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpAes192Ecb"),
            evpCipher (EvpCipherAlgorithm.Block (BlockCipher.Aes AesKeySize.Aes192, BlockCipherMode.Ecb))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpAes192Cbc"),
            evpCipher (EvpCipherAlgorithm.Block (BlockCipher.Aes AesKeySize.Aes192, BlockCipherMode.Cbc))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpAes192Cfb8"),
            evpCipher (EvpCipherAlgorithm.Block (BlockCipher.Aes AesKeySize.Aes192, BlockCipherMode.Cfb8))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpAes192Cfb128"),
            evpCipher (EvpCipherAlgorithm.Block (BlockCipher.Aes AesKeySize.Aes192, BlockCipherMode.CfbBlock))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpAes256Ecb"),
            evpCipher (EvpCipherAlgorithm.Block (BlockCipher.Aes AesKeySize.Aes256, BlockCipherMode.Ecb))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpAes256Cbc"),
            evpCipher (EvpCipherAlgorithm.Block (BlockCipher.Aes AesKeySize.Aes256, BlockCipherMode.Cbc))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpAes256Cfb8"),
            evpCipher (EvpCipherAlgorithm.Block (BlockCipher.Aes AesKeySize.Aes256, BlockCipherMode.Cfb8))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpAes256Cfb128"),
            evpCipher (EvpCipherAlgorithm.Block (BlockCipher.Aes AesKeySize.Aes256, BlockCipherMode.CfbBlock))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpDes3Ecb"),
            evpCipher (EvpCipherAlgorithm.Block (BlockCipher.TripleDes, BlockCipherMode.Ecb))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpDes3Cbc"),
            evpCipher (EvpCipherAlgorithm.Block (BlockCipher.TripleDes, BlockCipherMode.Cbc))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpDes3Cfb8"),
            evpCipher (EvpCipherAlgorithm.Block (BlockCipher.TripleDes, BlockCipherMode.Cfb8))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpDes3Cfb64"),
            evpCipher (EvpCipherAlgorithm.Block (BlockCipher.TripleDes, BlockCipherMode.CfbBlock))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpCipherCreate2"),
            evpCipherCreate2
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpCipherDestroy"),
            evpCipherDestroy
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EvpCipherCtxSetPadding"
            ),
            evpCipherCtxSetPadding
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpCipherReset"),
            evpCipherReset
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpCipherUpdate"),
            evpCipherUpdate
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpCipherFinalEx"),
            evpCipherFinalEx
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpAes128Gcm"),
            evpCipher (EvpCipherAlgorithm.Aead (AeadCipher.AesGcm AesKeySize.Aes128))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpAes192Gcm"),
            evpCipher (EvpCipherAlgorithm.Aead (AeadCipher.AesGcm AesKeySize.Aes192))
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpAes256Gcm"),
            evpCipher (EvpCipherAlgorithm.Aead (AeadCipher.AesGcm AesKeySize.Aes256))
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_OpenSslVersionNumber"
            ),
            openSslVersionNumber
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EvpCipherCreatePartial"
            ),
            evpCipherCreatePartial
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EvpCipherSetKeyAndIV"
            ),
            evpCipherSetKeyAndIV
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EvpCipherSetGcmNonceLength"
            ),
            evpCipherSetGcmNonceLength
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpCipherGetGcmTag"),
            evpCipherGetTag "CryptoNative_EvpCipherGetGcmTag"
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpCipherSetGcmTag"),
            evpCipherSetTag "CryptoNative_EvpCipherSetGcmTag"
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EvpCipherGetAeadTag"
            ),
            evpCipherGetTag "CryptoNative_EvpCipherGetAeadTag"
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EvpCipherSetAeadTag"
            ),
            evpCipherSetTag "CryptoNative_EvpCipherSetAeadTag"
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EvpChaCha20Poly1305"
            ),
            evpCipher (EvpCipherAlgorithm.Aead AeadCipher.ChaCha20Poly1305)
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_DecodeSubjectPublicKeyInfo"
            ),
            decodePkey
                "CryptoNative_DecodeSubjectPublicKeyInfo"
                "SubjectPublicKeyInfo"
                (RsaPublicKey.tryOfSubjectPublicKeyInfo >> Option.map RsaKeyContent.Public)
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_DecodePkcs8PrivateKey"
            ),
            decodePkey
                "CryptoNative_DecodePkcs8PrivateKey"
                "PKCS#8 PrivateKeyInfo"
                (RsaPrivateKey.tryOfPkcs8 >> Option.map RsaKeyContent.Private)
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_RsaGenerateKey"),
            rsaGenerateKey
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpPkeyDestroy"),
            evpPkeyDestroy
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_UpRefEvpPkey"),
            upRefEvpPkey
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpPKeyBits"),
            evpPkeyBits
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpPKeyType"),
            evpPkeyType
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_GetPkcs8PrivateKeySize"
            ),
            getPkcs8PrivateKeySize
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EncodePkcs8PrivateKey"
            ),
            encodePkcs8PrivateKey
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_GetSubjectPublicKeyInfoSize"
            ),
            getSubjectPublicKeyInfoSize
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EncodeSubjectPublicKeyInfo"
            ),
            encodePkey
                "CryptoNative_EncodeSubjectPublicKeyInfo"
                (fun _ -> RsaKeyContent.publicKey >> RsaPublicKey.toSubjectPublicKeyInfo)
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_RsaSignHash"),
            rsaSignHash
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_RsaVerifyHash"),
            rsaVerifyHash
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_RsaEncrypt"),
            rsaEncrypt
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_RsaDecrypt"),
            rsaDecrypt
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EcDsaSignHash"),
            ecDsaSignHash
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EcDsaVerifyHash"),
            ecDsaVerifyHash
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_GetRandomBytes"),
            getRandomBytes
        ]

    /// Entry points that call OpenSSL, and whose handlers say themselves whatever they do to its error queue.
    let private mindingErrorQueue : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EcKeyCreateByOid"),
            ecKeyCreateByOid
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EcKeyCreateByKeyParameters"
            ),
            ecKeyCreateByKeyParameters
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EcKeyDestroy"),
            ecKeyDestroy
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EcKeyUpRef"),
            ecKeyUpRef
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EcKeyGenerateKey"),
            ecKeyGenerateKey
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EcKeyGetSize"),
            ecKeyCurveQuery "CryptoNative_EcKeyGetSize" "keySize" EcCurve.bits
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EcKeyGetCurveName2"),
            ecKeyCurveQuery
                "CryptoNative_EcKeyGetCurveName2"
                "nidName"
                (fun curve ->
                    let struct (_, _, nid) = namesOfCurve curve
                    nid
                )
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_BigNumDestroy"),
            bigNumDestroy
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_GetBigNumBytes"),
            getBigNumBytes
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_BigNumToBinary"),
            bigNumToBinary
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpPkeyCreate"),
            evpPkeyCreate
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EvpPKeyDeriveSecretAgreement"
            ),
            evpPKeyDeriveSecretAgreement
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_ObjNid2Obj"),
            objNid2Obj
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_ObjObj2Txt"),
            objObj2Txt
        ]

    /// As `mindingErrorQueue`, of those that .NET 11's shim does not have.
    let private mindingErrorQueueOnNet10 : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_GetECKeyParameters"),
            getEcKeyParameters
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpPkeySetEcKey"),
            evpPkeySetEcKey
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpPkeyGetEcKey"),
            evpPkeyGetEcKey
        ]

    /// As `mindingErrorQueue`, of those that .NET 10's shim does not have.
    let private mindingErrorQueueOnNet11 : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EvpPKeyGetEcKeySize"
            ),
            pkeyCurveQuery "CryptoNative_EvpPKeyGetEcKeySize" EcCurve.bits 0
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EvpPKeyGetEcGroupNid"
            ),
            evpPKeyGetEcGroupNid
            // Every curve that PawPrint models is a named one.
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EvpPKeyEcHasExplicitEncoding"
            ),
            pkeyCurveQuery "CryptoNative_EvpPKeyEcHasExplicitEncoding" (fun _ -> 0) -1
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EvpPKeyCreateByEcParameters"
            ),
            evpPKeyCreateByEcParameters
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EvpPKeyGenerateByEcCurveOid"
            ),
            evpPKeyGenerateByEcCurveOid
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EvpPKeyGetEcKeyParameters"
            ),
            evpPKeyGetEcKeyParameters
        ]

    let private entryPointName (identity : NativeIdentity) : string =
        match identity with
        | NativeIdentity.PInvoke (_, entryPoint) -> entryPoint
        | other -> $"%O{other}"

    /// `handler`, after which nothing is known of the calling thread's error queue but what `handler` says
    /// of it.
    let private changingErrorQueue
        (identity : NativeIdentity, handler : KeyedNativeHandler)
        : NativeIdentity * KeyedNativeHandler
        =
        let unknown = OpenSslLastError.NotModelled (entryPointName identity)

        let handler (ctx : NativeCallContext) : NativeHandlerResult =
            handler
                { ctx with
                    State = ctx.State.MapKernel (EmulatedKernel.withOpenSslLastError ctx.Thread (Some unknown))
                }

        identity, handler

    /// `handler`, refused until `CryptoNative_EnsureOpenSslInitialized` has been called.
    let private onceLoaded
        (identity : NativeIdentity, handler : KeyedNativeHandler)
        : NativeIdentity * KeyedNativeHandler
        =
        let name = entryPointName identity

        let handler (ctx : NativeCallContext) : NativeHandlerResult =
            if not ctx.State.Kernel.OpenSslLoaded then
                failwith
                    $"%s{name} was called before CryptoNative_EnsureOpenSslInitialized, which binds the shim to OpenSSL. Interop.Crypto's class constructor calls that first, so this is a hand-rolled P/Invoke. Most of the shim's entry points then call through a null pointer, and real .NET dies. Call CryptoNative_EnsureOpenSslInitialized first."

            handler ctx

        identity, handler

    /// The `libSystem.Security.Cryptography.Native.OpenSsl` entry points this module implements on every runtime,
    /// keyed by the native each implements.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        withoutOpenSsl
        @ List.map onceLoaded (overErrorQueue @ mindingErrorQueue @ List.map changingErrorQueue overOpenSsl)

    /// Those that it implements on .NET 10 besides.
    let net10Handlers : (NativeIdentity * KeyedNativeHandler) list =
        List.map onceLoaded mindingErrorQueueOnNet10

    /// Those that it implements on .NET 11 besides.
    let net11Handlers : (NativeIdentity * KeyedNativeHandler) list =
        List.map onceLoaded mindingErrorQueueOnNet11
