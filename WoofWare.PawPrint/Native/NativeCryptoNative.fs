namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open System.Collections.Immutable

/// The `libSystem.Security.Cryptography.Native.OpenSsl` shim: the EVP digest entry points
/// `System.Security.Cryptography` reaches on Linux (`Interop.EVP.cs`,
/// `Interop.EVP.DigestAlgs.cs`), plus the `CryptoNative_EnsureOpenSslInitialized` call that
/// `Interop.CryptoInitializer`'s class constructor makes before any of them (every other
/// `Interop.Crypto` member is preceded by that class constructor), and
/// `CryptoNative_GetRandomBytes`, behind `RandomNumberGenerator`.
///
/// Only SHA-256 is modelled. Both of the opaque pointers OpenSSL hands out are tagged
/// `NativeIntSource` cases rather than numbers, so a guest cannot invent one: the `const
/// EVP_MD*` is `NativeIntSource.EvpMdPtr`, naming the algorithm and nothing else, and each
/// `EVP_MD_CTX` is a `NativeIntSource.EvpMdCtxPtr` naming an entry in
/// `IlMachineState.EvpDigests`.
///
/// The C side (`pal_evp.c`) is not in the pinned runtime checkout, so the contracts here are
/// OpenSSL's documented `EVP_Digest*` ones (1 on success, 0 on failure; `EVP_DigestFinal_ex`
/// writes the digest and its length; `EVP_MAX_MD_SIZE` is 64) and what the linux-x64 pack's
/// `LiteHash` and `OneShotHashProvider` IL actually does with the answers.
///
/// The OpenSSL under the shim is not pinned with the runtime. `opensslshim.c` `dlopen`s
/// whichever `libssl` the machine has: the version `DOTNET_OPENSSL_VERSION_OVERRIDE` names if
/// that loads, else `libssl.so.3`, then `1.1`, then older. Its version is therefore a fact about
/// the machine, as the C library's is, and can change under an unchanged runtime. PawPrint
/// models no OpenSSL version, so an entry point here answers only what every OpenSSL the shim
/// loads would answer, and refuses where they differ. Widening the runtime checkout can settle
/// what the shim's own C does, but never what OpenSSL does. An entry point whose answer is the
/// version itself, or depends on it, needs the version as explicit host data, as `CLibrary` is
/// for the C library, rather than a constant here. Examples are `CryptoNative_OpenSslVersionNumber`
/// and the error codes and strings `CryptoNative_ErrGetExceptionError` and
/// `CryptoNative_ErrErrorStringN` report, which differ between 1.1 and 3.x.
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

    /// What this shim will accept where OpenSSL takes an opaque pointer: one it handed out
    /// earlier, or a null.
    ///
    /// A number the guest invented is not one of those, however its bits compare: an `EVP_MD`
    /// and an `EVP_MD_CTX` are addresses of libcrypto's own allocations, and a `(nint)1` is not
    /// the address of anything.
    [<RequireQualifiedAccess>]
    type private EvpPointerArgument =
        | Null
        | Md of EvpDigestAlgorithm
        | MdCtx of EvpMdCtxHandle

    let private evpPointerArgument (operation : string) (argName : string) (arg : CliType) : EvpPointerArgument =
        match CliType.unwrapPrimitiveLikeDeep arg with
        | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.EvpMdPtr algorithm)) ->
            EvpPointerArgument.Md algorithm
        | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.EvpMdCtxPtr handle)) ->
            EvpPointerArgument.MdCtx handle
        | CliType.RuntimePointer (CliRuntimePointer.Managed ManagedPointerSource.Null) -> EvpPointerArgument.Null
        | CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L))
        | CliType.RuntimePointer (CliRuntimePointer.Verbatim 0L) -> EvpPointerArgument.Null
        | other ->
            failwith
                $"%s{operation}: %s{argName} is %O{other}, which is not a pointer this shim handed out. Pass the EVP_MD CryptoNative_EvpSha256 returns, or an EVP_MD_CTX from CryptoNative_EvpMdCtxCreate/CopyEx; libcrypto's allocations have no numeric address a guest can compute, so an invented one names nothing on a real run."

    /// The algorithm a `const EVP_MD*` argument names.
    let private algorithmOfEvpMd (operation : string) (argName : string) (arg : CliType) : EvpDigestAlgorithm =
        match evpPointerArgument operation argName arg with
        | EvpPointerArgument.Md algorithm -> algorithm
        | EvpPointerArgument.Null ->
            failwith
                $"%s{operation}: %s{argName} is a null EVP_MD. CoreLib never passes one: HashAlgorithmToEvp throws for a name it has no EVP_MD for, so this is a hand-rolled P/Invoke. Whether the shim screens a null type or hands it to EVP_DigestInit_ex -- which OpenSSL documents as reusing the context's existing digest -- is not decidable from the pinned source, since pal_evp.c is outside its sparse checkout; widen that checkout and answer this from the C rather than guessing. Pass the EVP_MD CryptoNative_EvpSha256 returns."
        | EvpPointerArgument.MdCtx handle ->
            failwith
                $"%s{operation}: %s{argName} is %O{handle}, which is an EVP_MD_CTX rather than an EVP_MD. Pass the EVP_MD CryptoNative_EvpSha256 returns."

    /// The context an `EVP_MD_CTX*` argument names, for an entry point that dereferences it.
    let private ctxHandleOfArgument (operation : string) (argName : string) (arg : CliType) : EvpMdCtxHandle =
        match evpPointerArgument operation argName arg with
        | EvpPointerArgument.MdCtx handle -> handle
        | EvpPointerArgument.Null ->
            failwith
                $"%s{operation}: %s{argName} is a null EVP_MD_CTX. CoreLib never marshals one: CheckValidOpenSslHandle rejects an invalid SafeEvpMdCtxHandle at creation, so this is a hand-rolled P/Invoke. Whether the shim screens the null or dereferences it is not decidable from the pinned source, since pal_evp.c is outside its sparse checkout; widen that checkout and answer this from the C rather than guessing."
        | EvpPointerArgument.Md algorithm ->
            failwith
                $"%s{operation}: %s{argName} is the EVP_MD for %O{algorithm} rather than an EVP_MD_CTX. Pass a context from CryptoNative_EvpMdCtxCreate/CopyEx."

    let private withRegistry (registry : EvpDigestRegistry) (state : IlMachineState) : IlMachineState =
        { state with
            Handles =
                { state.Handles with
                    EvpDigests = registry
                }
        }

    /// `*md = digest; *s = digest.Length`, as `EVP_DigestFinal_ex` leaves its two
    /// out-parameters.
    ///
    /// Both must name storage: `md` is written unconditionally by OpenSSL, and `s` by the shim
    /// on success. CoreLib always passes a pinned span and a local for them (both are `ref`
    /// parameters), so only a hand-rolled P/Invoke reaches here with a null. What the shim does
    /// with one is not decidable from the pinned source -- `pal_evp.c` is outside its sparse
    /// checkout -- so it is refused rather than guessed.
    let private writeDigest
        (ctx : NativeCallContext)
        (operation : string)
        (md : BufferPointer)
        (s : BufferPointer)
        (digest : ImmutableArray<byte>)
        (state : IlMachineState)
        : IlMachineState
        =
        let mdStorage = NativeSystemNative.requireUnscreenedStorage operation "md" md
        let sStorage = NativeSystemNative.requireUnscreenedStorage operation "s" s

        let size = Array.zeroCreate<byte> 4
        BinaryPrimitives.WriteUInt32LittleEndian (Span<byte> size, uint32 digest.Length)

        state
        |> NativeSystemNative.writeBytesThrough ctx operation mdStorage digest
        |> NativeSystemNative.writeBytesThrough ctx operation sStorage (ImmutableArray.CreateRange size)

    /// A digest algorithm accessor this shim does not model. Named, so that a guest asking for
    /// MD5 is told that MD5 is the gap rather than answered with SHA-256's `EVP_MD` or with a
    /// null one. A null is no safer a stand-in: `HashAlgorithmSupported` reports MD5, SHA-1,
    /// SHA-384 and SHA-512 as supported whatever these accessors answer, and
    /// `HashAlgorithmToEvp` passes the pointer on unchecked, so a null would surface as a
    /// failure somewhere further in rather than as "not supported on this platform".
    let private unmodelledAlgorithm (entryPoint : string) (algorithm : string) : NativeHandlerResult =
        failwith
            $"%s{entryPoint}: the %s{algorithm} digest is not modelled; only SHA-256 (CryptoNative_EvpSha256) is. Implement %s{algorithm} in EvpDigestRegistry.fs and NativeCryptoNative.fs."

    let private ensureOpenSslInitialized (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_EnsureOpenSslInitialized(void)`: libcrypto's threading and
        // error-string setup, run once by `Interop.CryptoInitializer`'s class constructor, which
        // throws `InvalidOperationException` on anything but 0. There is no libcrypto to set up.
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            pushInt32 0 ctx state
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

    let private evpSha256 (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `const EVP_MD* CryptoNative_EvpSha256(void)`: `EVP_sha256()`.
        | [], MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            pushNativeInt (NativeIntSource.EvpMdPtr EvpDigestAlgorithm.Sha256) ctx state
        | _ -> NativeCall.refuseDeclaration ctx "nint ()"

    let private evpMd5 (entryPoint : string) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns _ -> unmodelledAlgorithm entryPoint "MD5"
        | _ -> NativeCall.refuseDeclaration ctx "nint ()"

    let private evpSha1 (entryPoint : string) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns _ -> unmodelledAlgorithm entryPoint "SHA-1"
        | _ -> NativeCall.refuseDeclaration ctx "nint ()"

    let private evpSha384 (entryPoint : string) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns _ -> unmodelledAlgorithm entryPoint "SHA-384"
        | _ -> NativeCall.refuseDeclaration ctx "nint ()"

    let private evpSha512 (entryPoint : string) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns _ -> unmodelledAlgorithm entryPoint "SHA-512"
        | _ -> NativeCall.refuseDeclaration ctx "nint ()"

    let private evpSha3_256 (entryPoint : string) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns _ -> unmodelledAlgorithm entryPoint "SHA3-256"
        | _ -> NativeCall.refuseDeclaration ctx "nint ()"

    let private evpSha3_384 (entryPoint : string) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns _ -> unmodelledAlgorithm entryPoint "SHA3-384"
        | _ -> NativeCall.refuseDeclaration ctx "nint ()"

    let private evpSha3_512 (entryPoint : string) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns _ -> unmodelledAlgorithm entryPoint "SHA3-512"
        | _ -> NativeCall.refuseDeclaration ctx "nint ()"

    let private evpShake128 (entryPoint : string) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns _ -> unmodelledAlgorithm entryPoint "SHAKE128"
        | _ -> NativeCall.refuseDeclaration ctx "nint ()"

    let private evpShake256 (entryPoint : string) (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        | [], MethodReturnType.Returns _ -> unmodelledAlgorithm entryPoint "SHAKE256"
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
            let algorithm = algorithmOfEvpMd operation "md" instruction.Arguments.[0]
            pushInt32 (EvpDigestAlgorithm.digestSize algorithm) ctx state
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
            |> pushNativeInt (NativeIntSource.EvpMdCtxPtr handle) ctx
        | _ -> NativeCall.refuseDeclaration ctx "nint (nint)"

    let private evpMdCtxCopyEx (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `EVP_MD_CTX* CryptoNative_EvpMdCtxCopyEx(const EVP_MD_CTX* ctx)`: a fresh context
        // that `EVP_MD_CTX_copy_ex` has made a duplicate of `ctx`.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.IntPtr) ->
            let operation = "CryptoNative_EvpMdCtxCopyEx"
            let source = ctxHandleOfArgument operation "ctx" instruction.Arguments.[0]

            let handle, registry = EvpDigestRegistry.copy operation source state.EvpDigests

            withRegistry registry state
            |> pushNativeInt (NativeIntSource.EvpMdCtxPtr handle) ctx
        | _ -> NativeCall.refuseDeclaration ctx "nint (nint)"

    let private evpMdCtxDestroy (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `void CryptoNative_EvpMdCtxDestroy(EVP_MD_CTX* ctx)`: `EVP_MD_CTX_free`. Null is the
        // one argument here whose answer does not depend on the shim's unread C: OpenSSL
        // documents `EVP_MD_CTX_free(NULL)` as a no-op, so a null screen and a pass-through
        // agree.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ], MethodReturnType.Void ->
            let operation = "CryptoNative_EvpMdCtxDestroy"

            match evpPointerArgument operation "ctx" instruction.Arguments.[0] with
            | EvpPointerArgument.Null -> NativeHandlerResult.completed state
            | EvpPointerArgument.Md algorithm ->
                failwith
                    $"%s{operation}: ctx is the EVP_MD for %O{algorithm} rather than an EVP_MD_CTX. EVP_MD_CTX_free would free libcrypto's own static digest description."
            | EvpPointerArgument.MdCtx handle ->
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
                    $"%s{operation}: %O{handle} was given cnt %d{count}, which is negative. CoreLib passes a span's length, so this is a hand-rolled P/Invoke, and what the shim does with a negative count -- screen it, or widen it to a size_t and read that far -- is not decidable from the pinned source, since pal_evp.c is outside its sparse checkout."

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

            let s =
                NativeSystemNative.bufferPointerArgument operation "s" instruction.Arguments.[2]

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
        // keeps running.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes ; ConcretePointer _ ; ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpDigestCurrent"
            let handle = ctxHandleOfArgument operation "ctx" instruction.Arguments.[0]

            let md =
                NativeSystemNative.bufferPointerArgument operation "md" instruction.Arguments.[1]

            let s =
                NativeSystemNative.bufferPointerArgument operation "s" instruction.Arguments.[2]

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
        // context of its own.
        | [ ConcreteIntPtr state.TypeSystem.ConcreteTypes
            ConcretePointer _
            ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32
            ConcretePointer _
            ConcretePointer _ ],
          MethodReturnType.Returns (ConcretePrimitive state.TypeSystem.ConcreteTypes PrimitiveType.Int32) ->
            let operation = "CryptoNative_EvpDigestOneShot"
            let algorithm = algorithmOfEvpMd operation "type" instruction.Arguments.[0]
            let sourceSize = NativeCall.int32Argument operation instruction.Arguments.[2]

            if sourceSize < 0 then
                failwith
                    $"%s{operation}: sourceSize %d{sourceSize} is negative. CoreLib passes a span's length, so this is a hand-rolled P/Invoke, and what the shim answers for it is not decidable from the pinned source, since pal_evp.c is outside its sparse checkout."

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

            let md =
                NativeSystemNative.bufferPointerArgument operation "md" instruction.Arguments.[3]

            let mdSize =
                NativeSystemNative.bufferPointerArgument operation "mdSize" instruction.Arguments.[4]

            let digest =
                EvpDigestState.fresh algorithm
                |> EvpDigestState.update bytes
                |> EvpDigestState.digest

            state |> writeDigest ctx operation md mdSize digest |> pushInt32 1 ctx
        | _ -> NativeCall.refuseDeclaration ctx "int (nint, byte*, int, byte*, uint*)"

    let private getRandomBytes (ctx : NativeCallContext) : NativeHandlerResult =
        let state = ctx.State
        let instruction = ctx.Instruction
        let signature = instruction.ExecutingMethod.Signature

        match signature.ParameterTypes, signature.ReturnType with
        // `int32_t CryptoNative_GetRandomBytes(uint8_t* buf, int32_t num)`: `ERR_clear_error();
        // return RAND_bytes(buf, num) == 1;` (`openssl.c`). No OpenSSL error queue is modelled, so
        // there is nothing to clear.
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
                    $"%s{operation}: num is %d{num}. CoreLib asks only for a non-empty span's length, so this is a hand-rolled P/Invoke, and what RAND_bytes answers for a count that is not positive depends on the OpenSSL version the shim links, which PawPrint does not model."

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

    /// The `libSystem.Security.Cryptography.Native.OpenSsl` entry points this module implements, keyed by the native each implements.
    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        [
            NativeIdentity.PInvoke (
                "libSystem.Security.Cryptography.Native.OpenSsl",
                "CryptoNative_EnsureOpenSslInitialized"
            ),
            ensureOpenSslInitialized
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_GetMaxMdSize"),
            getMaxMdSize
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpSha256"),
            evpSha256
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpMd5"),
            evpMd5 "CryptoNative_EvpMd5"
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpSha1"),
            evpSha1 "CryptoNative_EvpSha1"
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpSha384"),
            evpSha384 "CryptoNative_EvpSha384"
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpSha512"),
            evpSha512 "CryptoNative_EvpSha512"
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpSha3_256"),
            evpSha3_256 "CryptoNative_EvpSha3_256"
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpSha3_384"),
            evpSha3_384 "CryptoNative_EvpSha3_384"
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpSha3_512"),
            evpSha3_512 "CryptoNative_EvpSha3_512"
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpShake128"),
            evpShake128 "CryptoNative_EvpShake128"
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_EvpShake256"),
            evpShake256 "CryptoNative_EvpShake256"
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
            NativeIdentity.PInvoke ("libSystem.Security.Cryptography.Native.OpenSsl", "CryptoNative_GetRandomBytes"),
            getRandomBytes
        ]
