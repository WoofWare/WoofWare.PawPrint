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
    /// whole cell: the number they spell, the pointer with that number's bits, the name of a single
    /// byte, or the pointer all eight of whose bytes they name, in the shape of `template`. `None`
    /// is a refusal: some byte has only a name, and they are not all of one pointer.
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
        | ValueNone, _, [| UInt8Source.NativeIntByte (source, 0) ; _ ; _ ; _ ; _ ; _ ; _ ; _ |] when
            bytes = Array.init 8 (fun i -> UInt8Source.NativeIntByte (source, i))
            ->
            match template with
            | CliType.Numeric (CliNumericType.NativeInt _) -> Some (CliType.Numeric (CliNumericType.NativeInt source))
            | CliType.Numeric (CliNumericType.Int64 _) ->
                Some (CliType.Numeric (CliNumericType.Int64 (Int64Source.WidenedNativeInt (source, true))))
            | CliType.RuntimePointer _ ->
                match source with
                | NativeIntSource.ManagedPointer byref -> CliRuntimePointer.Managed (ManagedPointerSource.Byref byref)
                | NativeIntSource.FieldHandlePtr handle -> CliRuntimePointer.FieldRegistryHandle handle
                | NativeIntSource.TypeHandlePtr target -> CliRuntimePointer.TypeHandlePtr target
                | other -> failwith $"the model does not state the pointer with the bytes of %O{other}"
                |> CliType.RuntimePointer
                |> Some
            | _ -> None
        | ValueNone, _, _ -> None
