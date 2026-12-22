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

    /// The body of the method `handle` of the image `peReader` reads, or `None` for a method whose row
    /// names no body (its RVA is 0).
    ///
    /// Throws `BadImageFormatException` for a malformed body, and refuses a fat header that is not
    /// 4-byte aligned, which CoreCLR does not decode.
    let read (peReader : PEReader) (handle : MethodDefinitionHandle) : EncodedMethodBody option =
        let rva =
            (peReader.GetMetadataReader ()).GetMethodDefinition(handle).RelativeVirtualAddress

        if rva = 0 then
            None
        else

        let block = peReader.GetMethodBody rva

        // `CorILMethod_FormatMask` and `CorILMethod_FatFormat`.
        let isFat = (peReader.GetSectionData rva).GetReader(0, 1).ReadByte () &&& 3uy = 3uy

        if isFat && rva &&& 3 <> 0 then
            failwith
                $"the body of MethodDef 0x%08x{MetadataTokens.GetToken (MethodDefinitionHandle.op_Implicit handle : EntityHandle)} has a fat header at RVA 0x%x{rva}, which is not 4-byte aligned; CoreCLR does not decode such a header"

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
                LocalSignatureToken =
                    if block.LocalSignature.IsNil then
                        0
                    else
                        MetadataTokens.GetToken (
                            StandaloneSignatureHandle.op_Implicit block.LocalSignature : EntityHandle
                        )
                Code = code
                Clauses = clauses
            }
