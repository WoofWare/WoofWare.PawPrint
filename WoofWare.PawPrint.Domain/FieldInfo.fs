namespace WoofWare.PawPrint

#nowarn "9"

open System.Collections.Immutable
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop

/// A field's marshalling descriptor (ECMA-335 II.23.4) as CoreCLR's `MarshalInfo` (mlinfo.cpp) sees
/// it when laying the field out for marshalling. Only the cases the interpreter consumes are
/// decoded structurally; every other native type is stashed in `Other` so callers can reject
/// explicitly rather than silently treating a field as having no descriptor.
type FieldMarshalDescriptor =
    /// `[MarshalAs(UnmanagedType.ByValTStr, SizeConst = N)]`. Inline fixed-size character array
    /// whose unmanaged byte size depends on the declaring type's CharSet.
    | ByValTStr of sizeConst : int
    /// `[MarshalAs(UnmanagedType.ByValArray, SizeConst = N, ArraySubType = elementType)]`.
    /// Inline fixed-size array. The element `UnmanagedType` is `None` where `MarshalInfo` is left
    /// with `NATIVE_TYPE_DEFAULT`, and so picks the element's native type from the managed element
    /// type: when the blob stops after the size, when what follows it is not a well-formed
    /// compressed integer, and when it spells out `NATIVE_TYPE_DEFAULT` (0x50) itself.
    | ByValArray of sizeConst : int * elementType : UnmanagedType option
    /// Any other `UnmanagedType`. Preserved verbatim so callers can decide case-by-case.
    | Other of UnmanagedType
    /// A non-empty blob, led by this `NATIVE_TYPE_*` byte, which CoreCLR's `ParseNativeTypeInfo`
    /// refuses: a `ByValTStr` or `ByValArray` without a well-formed size, or a custom marshaler
    /// without all four of its strings. `MarshalInfo` then marks the field illegal to marshal, so
    /// `Marshal.SizeOf` of any struct containing it throws `ArgumentException`.
    | Malformed of nativeType : byte
    /// A `FieldMarshal` row whose blob is empty. CoreCLR's two readers of the blob disagree about
    /// it: `IsFieldBlittable` (fieldmarshaler.cpp) reads it as no descriptor, while
    /// `ParseNativeTypeInfo` refuses it. So `Marshal.SizeOf` answers the managed size when every
    /// field of the struct is blittable, because it then never lays the struct out for marshalling,
    /// and throws `ArgumentException` otherwise.
    | Empty

/// <summary>
/// Represents detailed information about a field in a .NET assembly.
/// This is a strongly-typed representation of FieldDefinition from System.Reflection.Metadata.
/// </summary>
type FieldInfo<'typeGeneric, 'fieldGeneric> =
    {
        /// <summary>
        /// The metadata token handle that uniquely identifies this field in the assembly.
        /// </summary>
        Handle : FieldDefinitionHandle

        /// <summary>The name of the field.</summary>
        Name : string

        /// <summary>
        /// The type that declares this field.
        /// </summary>
        DeclaringType : ConcreteType<'typeGeneric>

        /// <summary>
        /// The type of the field.
        /// </summary>
        Signature : 'fieldGeneric

        /// <summary>
        /// The header of the field's signature blob: FIELD, possibly with further bits set, which
        /// CoreCLR compares as well as the type when matching a field reference to this field.
        /// </summary>
        SignatureHeader : SignatureHeader

        /// <summary>
        /// The attributes applied to this field, including visibility, static/instance,
        /// literal, and other characteristics.
        /// </summary>
        Attributes : FieldAttributes

        /// The Offset column of the field's FieldLayout row (ECMA-335 II.22.16), raw, or `None` if the field
        /// has no row. The column is an unsigned four bytes, and every value is reported, those above
        /// `Int32.MaxValue` included; CoreCLR reflects it as a `FieldOffsetAttribute` whose `Value` is
        /// those bits as an `int`.
        ///
        /// A row is metadata, not a placement. CoreCLR places a field at its row only in an
        /// explicit-layout type, which refuses to load when an instance field has no row or an
        /// unusable one (`ExplicitFieldOffsets.place`); auto- and sequential-layout types load with
        /// rows of any value and ignore them.
        Offset : uint32 option

        /// The Relative Virtual Address for fields with the HasFieldRVA attribute.
        /// This points to the raw data in the PE image for fields used in array initialization, etc.
        RelativeVirtualAddress : int option

        /// Parsed `[MarshalAs(...)]` descriptor, or `None` if the field has no marshalling
        /// descriptor or one that spells out `NATIVE_TYPE_DEFAULT`, which CoreCLR treats
        /// identically. Drives unmanaged-size computation for `Marshal.SizeOf` and structure
        /// marshalling.
        MarshallingDescriptor : FieldMarshalDescriptor option

        /// True when this is a static field carrying `[System.ThreadStaticAttribute]`, i.e. one
        /// whose storage is per-thread rather than per-process. `[ThreadStatic]` is a custom
        /// attribute rather than a `FieldAttributes` flag, so it cannot be read off `Attributes`.
        ///
        /// The runtime ignores `[ThreadStatic]` on an instance field, and so do we: this is
        /// false for instance fields regardless of the attribute.
        IsThreadStatic : bool
    }

    member this.HasFieldRVA = this.Attributes.HasFlag FieldAttributes.HasFieldRVA
    member this.IsStatic = this.Attributes.HasFlag FieldAttributes.Static

    /// Whether this is a literal field that is not static, which ECMA-335 II.22.15 forbids. That alone
    /// does not stop CoreCLR from loading the type, and it gives the field no storage; PawPrint refuses to look
    /// at such a type's instance fields (`IsStoredPerInstance`).
    member this.IsInstanceLiteral : bool =
        not this.IsStatic && this.Attributes.HasFlag FieldAttributes.Literal

    override this.ToString () : string =
        let assembly = AssemblyDefinitionName.simpleName this.DeclaringType.AssemblyFullName

        $"%s{assembly}.{this.DeclaringType.Name}.%s{this.Name}"

    /// Why PawPrint refuses to look at the instance fields of the type declaring this field, for an
    /// `IsInstanceLiteral` field.
    member this.InstanceLiteralRefusal : string =
        $"%O{this} is a literal field that is not static, which ECMA-335 II.22.15 forbids. CoreCLR does not refuse its type for that alone, and gives the field no storage; PawPrint does not model that"

    /// Whether each instance of the declaring type holds this field, i.e. whether it is not static.
    /// Fails for an `IsInstanceLiteral` field.
    member this.IsStoredPerInstance : bool =
        if this.IsInstanceLiteral then
            failwith this.InstanceLiteralRefusal

        not this.IsStatic

[<RequireQualifiedAccess>]
module FieldMarshalDescriptor =
    /// The descriptor `MarshalInfo` reads from a field's MarshalSpec blob (ECMA-335 II.23.4):
    /// CoreCLR's `ParseNativeTypeInfo`, as `NativeTypeParamInfo.parse` reproduces it, projected onto
    /// the struct `MarshalInfo` starts from. `None` where that struct is left at
    /// `NATIVE_TYPE_DEFAULT`, i.e. where the blob's leading byte spells it out.
    let ofBlob (blob : ImmutableArray<byte>) : FieldMarshalDescriptor option =
        if blob.IsEmpty then
            Some FieldMarshalDescriptor.Empty
        else

        match NativeTypeParamInfo.parse blob with
        | None -> Some (FieldMarshalDescriptor.Malformed blob.[0])
        | Some info ->

        // `parse` writes the size of both fixed shapes whenever it succeeds on them.
        let sizeConst () : int =
            match info.Additive with
            | Some size -> int size
            | None ->
                failwith
                    $"NativeTypeParamInfo.parse succeeded on NATIVE_TYPE 0x%02x{info.NativeType} without writing its size"

        match info.NativeType with
        | NativeTypeParamInfo.NativeTypeDefault -> None
        | NativeTypeParamInfo.NativeTypeFixedSysString -> Some (FieldMarshalDescriptor.ByValTStr (sizeConst ()))
        | NativeTypeParamInfo.NativeTypeFixedArray ->
            let elementType =
                info.ArrayElementType
                |> Option.filter (fun elementType -> elementType <> uint32 NativeTypeParamInfo.NativeTypeDefault)
                |> Option.map (fun elementType -> (LanguagePrimitives.EnumOfValue (int elementType) : UnmanagedType))

            Some (FieldMarshalDescriptor.ByValArray (sizeConst (), elementType))
        | other -> Some (FieldMarshalDescriptor.Other (LanguagePrimitives.EnumOfValue (int other)))

    /// `ofBlob` of the blob at `handle`.
    let parse (mr : MetadataReader) (handle : BlobHandle) : FieldMarshalDescriptor option =
        ofBlob (mr.GetBlobContent handle)

[<RequireQualifiedAccess>]
module FieldInfo =
    /// Whether the FieldMarshal table (ECMA-335 II.22.17) has a row whose Parent is `parent`, a field
    /// or a parameter.
    /// System.Reflection.Metadata's `GetMarshallingDescriptor` answers a nil handle both for no row
    /// and for a row naming the empty blob at heap offset 0, which CoreCLR treats differently, so
    /// this reads the Parent column itself.
    let internal hasFieldMarshalRow (mr : MetadataReader) (parent : EntityHandle) : bool =
        let rows = mr.GetTableRowCount TableIndex.FieldMarshal

        if rows = 0 then
            false
        else

        // II.24.2.6: HasFieldMarshal spends one tag bit, so it is two bytes wide while both of the
        // tables it can index have fewer than 2^15 rows.
        let parentWidth =
            if max (mr.GetTableRowCount TableIndex.Field) (mr.GetTableRowCount TableIndex.Param) < 0x8000 then
                2
            else
                4

        let rowSize = mr.GetTableRowSize TableIndex.FieldMarshal
        let blobWidth = rowSize - parentWidth

        if blobWidth <> 2 && blobWidth <> 4 then
            failwith
                $"FieldMarshal row size %d{rowSize} leaves %d{blobWidth} bytes for the NativeType blob index after a %d{parentWidth}-byte Parent; ECMA-335 II.24.2.6 allows only 2 or 4"

        let target = CodedIndex.HasFieldMarshal parent

        let offset = mr.GetTableMetadataOffset TableIndex.FieldMarshal

        // `BlobReader` is a struct, so it must be mutable for its reads to advance it.
        let mutable reader =
            BlobReader (NativePtr.add mr.MetadataPointer offset, rows * rowSize)

        let parentOfRow (row : int) : int =
            reader.Offset <- row * rowSize

            if parentWidth = 2 then
                int (reader.ReadUInt16 ())
            else
                reader.ReadInt32 ()

        // II.22.17 requires the table sorted by Parent, which is also what CoreCLR's lookup and
        // System.Reflection.Metadata's own rely on, so this is a binary search for the least row
        // whose Parent is not below `target`.
        let mutable low = 0
        let mutable high = rows

        while low < high do
            let middle = low + (high - low) / 2

            if parentOfRow middle < target then
                low <- middle + 1
            else
                high <- middle

        low < rows && parentOfRow low = target

    /// The Offset column of `field`'s FieldLayout row (ECMA-335 II.22.16), raw, or `None` if it has
    /// no row. Fails if it has more than one, which II.22.16 forbids.
    ///
    /// System.Reflection.Metadata's `FieldDefinition.GetOffset` reports an offset above
    /// `Int32.MaxValue` as -1, its answer for no row, so this reads the table itself. CoreCLR reads
    /// the column as an unsigned four bytes.
    let private fieldLayoutOffset
        (mr : MetadataReader)
        (describeField : unit -> string)
        (field : FieldDefinitionHandle)
        : uint32 option
        =
        let rows = mr.GetTableRowCount TableIndex.FieldLayout

        if rows = 0 then
            None
        else

        // II.24.2.6: the Offset column is a 4-byte constant, and the Field column a simple index,
        // two bytes wide while the Field table has fewer than 2^16 rows.
        let fieldWidth =
            if mr.GetTableRowCount TableIndex.Field < 0x10000 then
                2
            else
                4

        let rowSize = mr.GetTableRowSize TableIndex.FieldLayout

        if rowSize <> 4 + fieldWidth then
            failwith
                $"FieldLayout row size %d{rowSize} disagrees with the ECMA-335 II.24.2.6 widths derived from the table row counts (4 + %d{fieldWidth})"

        let target =
            MetadataTokens.GetRowNumber (FieldDefinitionHandle.op_Implicit field : EntityHandle)

        let offset = mr.GetTableMetadataOffset TableIndex.FieldLayout

        // `BlobReader` is a struct, so it must be mutable for its reads to advance it.
        let mutable reader =
            BlobReader (NativePtr.add mr.MetadataPointer offset, rows * rowSize)

        let fieldOfRow (row : int) : int =
            reader.Offset <- row * rowSize + 4

            if fieldWidth = 2 then
                int (reader.ReadUInt16 ())
            else
                reader.ReadInt32 ()

        // II.22.16 requires the table sorted by Field, which is also what CoreCLR's lookup and
        // System.Reflection.Metadata's own rely on, so this is a binary search for the least row
        // whose Field is not below `target`.
        let mutable low = 0
        let mutable high = rows

        while low < high do
            let middle = low + (high - low) / 2

            if fieldOfRow middle < target then
                low <- middle + 1
            else
                high <- middle

        if low >= rows || fieldOfRow low <> target then
            None
        elif low + 1 < rows && fieldOfRow (low + 1) = target then
            failwith
                $"field %s{describeField ()} has more than one FieldLayout row, which ECMA-335 II.22.16 forbids; which one CoreCLR reports depends on how it searches the table"
        else
            reader.Offset <- low * rowSize
            Some (reader.ReadUInt32 ())

    /// Does this field carry `[System.ThreadStaticAttribute]`?
    ///
    /// Accepted risk (consistent with the existing precedent in `MethodInfo.isIntrinsicAttribute`,
    /// and inherited from `CustomAttribute.constructorParentName`): the match is on namespace+name
    /// strings and does not verify that the type resolves to corelib's
    /// `System.ThreadStaticAttribute`.
    let private hasThreadStaticAttribute
        (mr : MetadataReader)
        (describeField : unit -> string)
        (handle : FieldDefinitionHandle)
        : bool
        =
        let describeTarget () = $"field %s{describeField ()}"

        CustomAttribute.ofOwnerInRidOrder mr (FieldDefinitionHandle.op_Implicit handle)
        |> Seq.exists (fun handle ->
            let attr = mr.GetCustomAttribute handle

            match CustomAttribute.constructorParentName mr describeTarget attr.Constructor with
            | Some (ns, name) -> ns = "System" && name = "ThreadStaticAttribute"
            | None -> false
        )

    /// The field `handle`, whose row is `def`, of `mr`; `genericParamOwners` must have been built from
    /// `mr`.
    let make
        (mr : MetadataReader)
        (genericParamOwners : GenericParamOwnerIndex)
        (assembly : WoofWare.PawPrint.AssemblyDefinition)
        (handle : FieldDefinitionHandle)
        (def : FieldDefinition)
        : FieldInfo<GenericParamFromMetadata, TypeDefn>
        =
        let name = mr.GetString def.Name
        let fieldSig = def.DecodeSignature (TypeDefn.typeProvider assembly, ())
        let signatureHeader = mr.GetBlobReader(def.Signature).ReadSignatureHeader ()
        let declaringType = def.GetDeclaringType ()

        let decType = mr.GetTypeDefinition declaringType

        let typeGenerics =
            GenericParameter.readAll assembly mr genericParamOwners (GenericParamOwner.TypeDef declaringType)

        let declaringTypeNamespace = mr.GetString decType.Namespace
        let declaringTypeName = mr.GetString decType.Name

        let declaringType =
            ConcreteType.make assembly declaringType declaringTypeNamespace declaringTypeName typeGenerics

        let describeField () =
            $"%s{assembly.Name.Name}!%s{declaringTypeNamespace}.%s{declaringTypeName}::%s{name}"

        let offset = fieldLayoutOffset mr describeField handle

        let rva =
            let v = def.GetRelativeVirtualAddress ()
            if v = 0 then None else Some v

        // CoreCLR looks up the `FieldMarshal` row whatever the field's `HasFieldMarshal` flag says.
        let marshallingDescriptor =
            let blob = def.GetMarshallingDescriptor ()

            if
                blob.IsNil
                && not (hasFieldMarshalRow mr (FieldDefinitionHandle.op_Implicit handle : EntityHandle))
            then
                None
            else
                FieldMarshalDescriptor.parse mr blob

        // `[ThreadStatic]` is a custom attribute rather than a `FieldAttributes` flag, so it is
        // computed once here at parse time rather than re-walking metadata at each access.
        // The runtime ignores `[ThreadStatic]` on an instance field, and so must we; checking
        // staticness first also short-circuits the metadata walk for the common case.
        let isThreadStatic =
            def.Attributes.HasFlag FieldAttributes.Static
            && hasThreadStaticAttribute mr describeField handle

        {
            Name = name
            Signature = fieldSig
            SignatureHeader = signatureHeader
            DeclaringType = declaringType
            Handle = handle
            Attributes = def.Attributes
            Offset = offset
            RelativeVirtualAddress = rva
            MarshallingDescriptor = marshallingDescriptor
            IsThreadStatic = isThreadStatic
        }

    let mapTypeGenerics<'a, 'b, 'field> (f : int -> 'a -> 'b) (input : FieldInfo<'a, 'field>) : FieldInfo<'b, 'field> =
        let declaringType = input.DeclaringType |> ConcreteType.mapGeneric f

        {
            Handle = input.Handle
            Name = input.Name
            DeclaringType = declaringType
            Signature = input.Signature
            SignatureHeader = input.SignatureHeader
            Attributes = input.Attributes
            Offset = input.Offset
            RelativeVirtualAddress = input.RelativeVirtualAddress
            MarshallingDescriptor = input.MarshallingDescriptor
            IsThreadStatic = input.IsThreadStatic
        }
