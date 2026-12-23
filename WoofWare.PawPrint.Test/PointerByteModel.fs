namespace WoofWare.PawPrint.Test

open WoofWare.PawPrint

/// What a load of storage holding pointers should answer, stated byte by byte rather than as
/// PawPrint computes it: the oracle the byte-view fixtures share.
[<RequireQualifiedAccess>]
module PointerByteModel =

    /// The eight bytes of a pointer: numbers for one of known bits, and names for any other.
    let bytesOf (pointer : CliRuntimePointer) : UInt8Source[] =
        let named (source : NativeIntSource) =
            Array.init 8 (fun i -> UInt8Source.NativeIntByte (source, i))

        match pointer with
        | CliRuntimePointer.Verbatim bits -> GuestBytes.GetBytes bits |> Array.map UInt8Source.Verbatim
        | CliRuntimePointer.Managed ManagedPointerSource.Null -> Array.create 8 (UInt8Source.Verbatim 0uy)
        | CliRuntimePointer.Managed (ManagedPointerSource.Byref byref) -> named (NativeIntSource.ManagedPointer byref)
        | CliRuntimePointer.FieldRegistryHandle handle -> named (NativeIntSource.FieldHandlePtr handle)
        | CliRuntimePointer.TypeHandlePtr target -> named (NativeIntSource.TypeHandlePtr target)
        | other -> failwith $"the model does not state the bytes of %O{other}"

    /// What a load of `template`'s shape over exactly these bytes gives, where it does not name a
    /// whole cell: the number they spell, the pointer with that number's bits, or the name of a
    /// single byte. `None` is a refusal, since PawPrint puts no value together from bytes it can
    /// only name.
    let load (template : CliType) (bytes : UInt8Source[]) : CliType option =
        match UInt8Source.tryValues bytes, template, bytes with
        | ValueSome numbers, CliType.RuntimePointer _, _ ->
            match System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian (System.ReadOnlySpan numbers) with
            | 0L -> CliRuntimePointer.Managed ManagedPointerSource.Null
            | bits -> CliRuntimePointer.Verbatim bits
            |> CliType.RuntimePointer
            |> Some
        | ValueSome numbers, _, _ -> Some (CliType.OfBytesLike template numbers)
        | ValueNone, CliType.Numeric (CliNumericType.UInt8 _), [| single |] ->
            Some (CliType.Numeric (CliNumericType.UInt8 single))
        | ValueNone, _, _ -> None
