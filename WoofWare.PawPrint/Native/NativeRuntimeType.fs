namespace WoofWare.PawPrint

[<RequireQualifiedAccess>]
module NativeRuntimeType =
    let getOrAllocateNonGenericRuntimeType =
        NativeRuntimeTypeHelpers.getOrAllocateNonGenericRuntimeType

    let getOrAllocateRuntimeAssembly =
        NativeRuntimeTypeHelpers.getOrAllocateRuntimeAssembly

    let getOrAllocateRuntimeModule = NativeRuntimeTypeHelpers.getOrAllocateRuntimeModule

    let handlers : (NativeIdentity * KeyedNativeHandler) list =
        NativeRuntimeTypeFCall.handlers @ NativeRuntimeTypeQCall.handlers
