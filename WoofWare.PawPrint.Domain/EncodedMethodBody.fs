namespace WoofWare.PawPrint

open System.Collections.Immutable
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable

/// One clause of a method body's exception section (ECMA-335 II.25.4.6).
type EncodedExceptionClause =
    {
        Kind : ExceptionRegionKind
        TryOffset : int
        TryLength : int
        HandlerOffset : int
        HandlerLength : int
        /// The clause's last column: a filter's offset, and otherwise the class token. Only a catch
        /// gives the token a meaning; a finally or a fault holds whatever its compiler wrote.
        ClassTokenOrFilterOffset : int
    }

/// A method body as its image encodes it (ECMA-335 II.25.4): the header's columns, the code and the
/// exception clauses, with every token as the image spells it. <see cref="MethodInstructions"/> is the
/// same body decoded for running.
type EncodedMethodBody =
    {
        /// 8 for a tiny header, which declares none.
        MaxStack : int
        LocalsInit : bool
        /// The token of the StandAloneSig row holding the local signature, or 0 for none.
        LocalSignatureToken : int
        Code : ImmutableArray<byte>
        /// In the order of the section, which is the order handlers are searched in.
        Clauses : ImmutableArray<EncodedExceptionClause>
    }

[<RequireQualifiedAccess>]
module EncodedMethodBody =
    /// The class token or filter offset of each clause in the exception section of a body of `size`
    /// bytes at `rva`, whose code is `codeLength` bytes. `MetadataReader` does not expose this column
    /// for a finally or a fault.
    let private classTokensOrFilterOffsets
        (peReader : PEReader)
        (rva : int)
        (size : int)
        (codeLength : int)
        (clauseCount : int)
        : int list
        =
        // A body with an exception section has a fat header, of 12 bytes, and the section starts at the
        // next 4-byte boundary after the code. `PEReader.GetMethodBody` refuses any other header size.
        let mutable reader = (peReader.GetSectionData rva).GetReader (0, size)
        let sectionStart = (12 + codeLength + 3) &&& ~~~3
        reader.Offset <- sectionStart

        // `CorILMethod_Sect_FatFormat`.
        let isFat = reader.ReadByte () &&& 0x40uy <> 0uy

        // The section's own header is 4 bytes in either format, and the column is each clause's last.
        let clauseSize = if isFat then 24 else 12

        List.init
            clauseCount
            (fun index ->
                reader.Offset <- sectionStart + 4 + clauseSize * (index + 1) - 4
                reader.ReadInt32 ()
            )

    /// CoreCLR's `validateOneArg` (utilcode/util.cpp): read one type of a local signature, or call
    /// `reject`, which must throw, where CoreCLR rejects it. A type that runs out of bytes throws
    /// `BadImageFormatException`, and CoreCLR rejects that too.
    ///
    /// This reproduces what CoreCLR checks, which is not what ECMA-335 asks for: any byte with 0x40 set
    /// (`pinned` is one) is passed over as a modifier, and a generic function pointer's arity is read as
    /// its argument count.
    let rec private validateType
        (rowCount : TableIndex -> int)
        (reject : string -> unit)
        (admitsVoid : bool)
        (blob : byref<BlobReader>)
        : unit
        =
        let mutable elementType = blob.ReadByte ()

        // `ELEMENT_TYPE_MODIFIER`.
        while elementType &&& 0x40uy <> 0uy do
            if elementType = 0x41uy then
                reject "a vararg sentinel"

            elementType <- blob.ReadByte ()

        // The `TypeDefOrRefOrSpecEncoded` token (ECMA-335 II.23.2.8) of a class, a value type or a custom
        // modifier.
        let validateToken (coded : int) : unit =
            let rid = coded >>> 2

            let table =
                match coded &&& 3 with
                | 0 -> Some TableIndex.TypeDef
                | 1 -> Some TableIndex.TypeRef
                | 2 -> Some TableIndex.TypeSpec
                | _ -> None

            match table with
            | Some table when rid > 0 && rid <= rowCount table -> ()
            | Some _
            | None -> reject $"the coded type token 0x%x{coded}, which names no row"

        match elementType with
        // `void`.
        | 0x01uy ->
            if not admitsVoid then
                reject "a void where a type is needed"
        // `bool` to `string`, `typedref`, `native int`, `native uint` and `object`.
        | t when
            (t >= 0x02uy && t <= 0x0Euy)
            || t = 0x16uy
            || t = 0x18uy
            || t = 0x19uy
            || t = 0x1Cuy
            ->
            ()
        // A pointer.
        | 0x0Fuy -> validateType rowCount reject true &blob
        // A byref, and a vector.
        | 0x10uy
        | 0x1Duy -> validateType rowCount reject false &blob
        // A value type, and a class.
        | 0x11uy
        | 0x12uy -> validateToken (blob.ReadCompressedInteger ())
        // `modreq` and `modopt`, before the type they modify.
        | 0x1Fuy
        | 0x20uy ->
            validateToken (blob.ReadCompressedInteger ())
            validateType rowCount reject admitsVoid &blob
        // A type variable, and a method variable.
        | 0x13uy
        | 0x1Euy -> blob.ReadCompressedInteger () |> ignore<int>
        // An array: its element, rank, sizes and lower bounds, the last two absent for a rank of 0.
        | 0x14uy ->
            validateType rowCount reject false &blob

            if blob.ReadCompressedInteger () <> 0 then
                for _ in 1..2 do
                    for _ in 1 .. blob.ReadCompressedInteger () do
                        blob.ReadCompressedInteger () |> ignore<int>
        // A generic instantiation.
        | 0x15uy ->
            validateType rowCount reject false &blob

            for _ in 1 .. blob.ReadCompressedInteger () do
                validateType rowCount reject false &blob
        // A function pointer.
        | 0x1Buy ->
            let callingConvention = blob.ReadByte ()

            // `IMAGE_CEE_CS_CALLCONV_MAX`, then `EXPLICITTHIS` without `HASTHIS`.
            if callingConvention &&& 0x0Fuy >= 0x0Duy || callingConvention &&& 0x60uy = 0x40uy then
                reject $"a function pointer of calling convention 0x%02x{callingConvention}"

            let argumentCount = blob.ReadCompressedInteger ()
            validateType rowCount reject true &blob

            for _ in 1..argumentCount do
                validateType rowCount reject false &blob
        | other -> reject $"element type 0x%02x{other}"

    /// Refuse a local signature CoreCLR's `COR_ILMETHOD_DECODER` rejects, so that `GetMethodBody` throws
    /// and no call of the method runs.
    let private checkLocalSignature
        (describe : unit -> string)
        (reader : MetadataReader)
        (handle : StandaloneSignatureHandle)
        : unit
        =
        let mutable blob =
            reader.GetBlobReader (reader.GetStandaloneSignature(handle).Signature)

        // `IMAGE_CEE_CS_CALLCONV_LOCAL_SIG`, compared with the whole byte; a `SignatureHeader` separates
        // the flags in the top bits from the kind.
        let first = blob.ReadByte ()

        if first <> 0x07uy then
            failwith $"%s{describe ()} has a local signature whose first byte is 0x%02x{first}, which CoreCLR rejects"

        // `validateTokenSig` counts a local signature's types from 1, so it never reaches the last.
        for index in 0 .. blob.ReadCompressedInteger () - 2 do
            let reject (reason : string) : unit =
                failwith $"%s{describe ()} has a local signature CoreCLR rejects: local %d{index} has %s{reason}"

            validateType reader.GetTableRowCount reject false &blob

    /// The body of the method `handle` of the image `peReader` reads, or `None` for a method whose row
    /// names no body (its RVA is 0).
    ///
    /// Throws `BadImageFormatException` for a malformed body, and otherwise refuses one CoreCLR does not
    /// decode: a fat header that is not 4-byte aligned, a local signature token naming row 0, or a
    /// local signature CoreCLR's `validateTokenSig` rejects.
    let read (peReader : PEReader) (handle : MethodDefinitionHandle) : EncodedMethodBody option =
        let reader = peReader.GetMetadataReader ()
        let rva = reader.GetMethodDefinition(handle).RelativeVirtualAddress

        if rva = 0 then
            None
        else

        let block = peReader.GetMethodBody rva

        let describe () : string =
            $"the body of MethodDef 0x%08x{MetadataTokens.GetToken (MethodDefinitionHandle.op_Implicit handle : EntityHandle)} at RVA 0x%x{rva}"

        let mutable header = (peReader.GetSectionData rva).GetReader (0, block.Size)

        // The header's own column: `MetadataReader` reads any token naming row 0 as nil, as it does the
        // 0 of a body with no local signature.
        let localSignatureToken =
            // `CorILMethod_FormatMask` and `CorILMethod_FatFormat`.
            if header.ReadByte () &&& 3uy <> 3uy then
                0
            elif rva &&& 3 <> 0 then
                failwith $"%s{describe ()} has a fat header that is not 4-byte aligned, which CoreCLR does not decode"
            else
                header.Offset <- 8
                header.ReadInt32 ()

        if localSignatureToken <> 0 then
            if block.LocalSignature.IsNil then
                failwith
                    $"%s{describe ()} has local signature token 0x%08x{localSignatureToken}, which names no row; CoreCLR rejects it"

            checkLocalSignature describe reader block.LocalSignature

        let code = block.GetILContent ()
        let regions = block.ExceptionRegions

        let clauses =
            if regions.IsEmpty then
                ImmutableArray.Empty
            else
                classTokensOrFilterOffsets peReader rva block.Size code.Length regions.Length
                |> Seq.zip regions
                |> Seq.map (fun (region, classTokenOrFilterOffset) ->
                    {
                        Kind = region.Kind
                        TryOffset = region.TryOffset
                        TryLength = region.TryLength
                        HandlerOffset = region.HandlerOffset
                        HandlerLength = region.HandlerLength
                        ClassTokenOrFilterOffset = classTokenOrFilterOffset
                    }
                )
                |> ImmutableArray.CreateRange

        Some
            {
                MaxStack = block.MaxStack
                LocalsInit = block.LocalVariablesInitialized
                LocalSignatureToken = localSignatureToken
                Code = code
                Clauses = clauses
            }
