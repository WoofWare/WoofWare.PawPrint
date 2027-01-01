namespace WoofWare.PawPrint

open System.Collections.Immutable
open System.Reflection.Metadata
open Microsoft.Extensions.Logging

/// How one field's managed value becomes its unmanaged form.
///
/// CoreCLR decides this in `MarshalInfo::MarshalInfo` (mlinfo.cpp) and emits one IL marshaller
/// per field into the synthesised struct stub. PawPrint has no IL synthesis, so the decision is
/// data and `StructMarshalStub.executeStubCall` is its interpreter.
[<RequireQualifiedAccess>]
type StructMarshalFieldKind =
    /// The managed value's byte image *is* the native image: emit it unchanged. This is the
    /// per-field equivalent of the whole-struct blittable memmove path.
    | CopyBytes
    /// CoreCLR's `MARSHAL_TYPE_DATE` (mlinfo.cpp:1747): a `System.DateTime` field becomes an
    /// 8-byte little-endian IEEE-754 double holding `dt.ToOADate()`, *not* the managed
    /// `ulong _dateData` image. The conversion is `ILDateMarshaler::EmitConvertContentsCLRToNative`
    /// (ilmarshalers.cpp:1241), which calls managed `StubHelpers.DateMarshaler.ConvertToNative`;
    /// its inverse (ilmarshalers.cpp:1251) calls `DateMarshaler.ConvertToManaged` and constructs the
    /// field with `DateTime(long ticks)`, so a round trip keeps only whole milliseconds and always
    /// comes back with `DateTimeKind.Unspecified`.
    | OADate
    /// CoreCLR's `MARSHAL_TYPE_WINBOOL`: a `bool` field becomes a four-byte `BOOL`, 1 for true and
    /// 0 for false whatever non-zero byte the managed `bool` holds, and any non-zero `BOOL` comes
    /// back as a `bool` holding 1. `ILBoolMarshaler` (ilmarshalers.cpp:187) does both with `ceq`.
    | WinBool
    /// CoreCLR's `MARSHAL_TYPE_CBOOL`: as `WinBool`, but the native form is a single byte.
    | CBool
    /// CoreCLR's `MARSHAL_TYPE_ANSICHAR`: a `char` field becomes one byte, by
    /// `StubHelpers.AnsiCharMarshaler.ConvertToNative(char, bestFit, throwOnUnmappableChar)` on
    /// the way out and `ConvertToManaged(byte)` on the way back (ilmarshalers.cpp:1448). Both are
    /// the guest CoreLib's own code; the flags are the struct's `BestFitMappingAttribute`, as
    /// `StructMarshalStub.bestFitFlags` reads it.
    | AnsiChar of bestFit : bool * throwOnUnmappableChar : bool
    /// CoreCLR's `MARSHAL_TYPE_FIXED_CSTR`: a `[MarshalAs(ByValTStr, SizeConst = length)] string`
    /// field becomes `length` bytes inline, by `StubHelpers.CSTRMarshaler.ConvertFixedToNative` on
    /// the way out and `ConvertFixedToManaged` on the way back (ilmarshalers.cpp:1904, :1920). The
    /// flags are as for `AnsiChar`.
    | FixedAnsiString of length : int * bestFit : bool * throwOnUnmappableChar : bool
    /// CoreCLR's `MARSHAL_TYPE_FIXED_WSTR`: as `FixedAnsiString`, but `length` UTF-16 code units, by
    /// `StubHelpers.FixedWSTRMarshaler` (ilmarshalers.cpp:1881, :1894).
    | FixedUtf16String of length : int
    /// CoreCLR's `MARSHAL_TYPE_LPSTR`: a `string` field becomes a pointer to a null-terminated ANSI
    /// copy of it, which `StubHelpers.CSTRMarshaler.ConvertToNative` allocates with
    /// `Marshal.AllocCoTaskMem` and the stub's `Cleanup` frees with `Marshal.FreeCoTaskMem`
    /// (ilmarshalers.cpp:2024, :483). `CSTRMarshaler.ConvertToManaged` reads it back
    /// (ilmarshalers.cpp:2094). A null string is a null pointer, both ways. The flags are as for
    /// `AnsiChar`.
    | AnsiStringPointer of bestFit : bool * throwOnUnmappableChar : bool
    /// CoreCLR's `MARSHAL_TYPE_LPWSTR`: as `AnsiStringPointer`, but a copy of the string's own UTF-16
    /// code units, made by the stub itself (ilmarshalers.cpp:336, :300). It ends with whatever the
    /// string holds after its last character, which is a null unless unsafe code has overwritten it.
    | Utf16StringPointer
    /// CoreCLR's `MARSHAL_TYPE_LPUTF8STR`: as `AnsiStringPointer`, but by
    /// `Utf8StringMarshaller.ConvertToUnmanaged` and `ConvertToManaged` (ilmarshalers.cpp:1948,
    /// :1992).
    | Utf8StringPointer

    /// Whether marshalling a field this way allocates native memory, whose address is then the
    /// field's native form, and which the stub's `Cleanup` frees.
    member this.AllocatesNativeMemory : bool =
        match this with
        | StructMarshalFieldKind.AnsiStringPointer _
        | StructMarshalFieldKind.Utf16StringPointer
        | StructMarshalFieldKind.Utf8StringPointer -> true
        | StructMarshalFieldKind.CopyBytes
        | StructMarshalFieldKind.OADate
        | StructMarshalFieldKind.WinBool
        | StructMarshalFieldKind.CBool
        | StructMarshalFieldKind.AnsiChar _
        | StructMarshalFieldKind.FixedAnsiString _
        | StructMarshalFieldKind.FixedUtf16String _ -> false

/// One field's contribution to the unmanaged image: where it goes, how it gets there, and the
/// managed value it starts from.
type StructMarshalStep =
    {
        Placement : MarshalFieldPlacement
        Kind : StructMarshalFieldKind
        /// The field's *effective* managed value, resolved through the containing value type
        /// rather than read off `Placement.Field.Contents`.
        ///
        /// The two differ under explicit layout. Assigning one of a set of overlapping fields
        /// deliberately leaves its siblings' stored `Contents` stale — `WithFieldSetById` says so
        /// — and it is `DereferenceFieldById` that resolves which write actually covers a given
        /// range. Marshalling the stored contents would emit the stale sibling.
        Value : CliType
    }

/// Everything needed to write a struct's unmanaged image, derived once from the struct's value.
type StructMarshalPlan =
    {
        NativeSize : SizeofResult
        Steps : StructMarshalStep list
    }

/// The runtime-synthesised struct-marshalling stub that CoreCLR's
/// `MarshalNative_TryGetStructMarshalStub` (marshalnative.cpp:118) returns for a type that has
/// layout but is not blittable.
///
/// CoreCLR emits IL and hands CoreLib the entry address; CoreLib invokes it with `calli` through
/// `delegate*&lt;ref byte, byte*, int, ref CleanupWorkListElement?, void&gt;`. PawPrint has no IL
/// synthesis, but it does not need any: the stub is a `MethodInfo.Synthesised` carrying
/// `RuntimeBehaviour.StructMarshalStub`, so an ordinary
/// `NativeIntSource.FunctionPointer (FunctionPointerTarget.Managed …)` holds it, `calli` needs no
/// special case, and `AbstractMachine` dispatches it beside the delegate constructor and `Invoke`.
///
/// `MARSHAL_TYPE_DATE` needs `DateTime.ToOADate` one way and `DateTime.DoubleDateToTicks` and
/// `DateTime(long)` the other, whose behaviour (a zero special case, a VB compatibility fixup, and
/// guest-visible exceptions for dates outside the OLE Automation range) belongs to the guest's
/// CoreLib — so the stub calls the guest's own `StubHelpers.DateMarshaler` and `DateTime`
/// constructor, once per conversion field, by pushing each as a callee and not returning its own
/// frame; the result lands on the stub's own evaluation stack. `MARSHAL_TYPE_ANSICHAR` is the same:
/// what a `char` becomes as an ANSI byte, and back, is the guest CoreLib's
/// `StubHelpers.AnsiCharMarshaler`, not something the stub decides. So are the strings, whose native
/// copies the guest's CoreLib also allocates and frees.
[<RequireQualifiedAccess>]
module StructMarshalStub =

    /// The `bestFit` and `throwOnUnmappableChar` flags CoreCLR builds `typeHandle`'s struct stub
    /// with (`CreateStructMarshalILStub`, dllimport.cpp:5312): `ReadBestFitCustomAttribute`
    /// (interoputil.cpp:817), where a `BestFitMappingAttribute` on the type overrides one on its
    /// assembly, and with neither best-fit mapping is on and throwing is off.
    let bestFitFlags
        (concreteTypes : AllConcreteTypes)
        (assemblies : LoadedAssemblies)
        (typeHandle : ConcreteTypeHandle)
        : bool * bool
        =
        let concreteType =
            AllConcreteTypes.lookup typeHandle concreteTypes
            |> Option.defaultWith (fun () ->
                failwith $"StructMarshalStub.bestFitFlags: %O{typeHandle} is not a registered concrete type"
            )

        let assembly = assemblies.ByDefinitionName concreteType.AssemblyFullName

        let mr =
            System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader assembly.PeReader

        let describe () = $"type %O{typeHandle}"

        let readFrom
            (attributes : System.Reflection.Metadata.CustomAttributeHandle list)
            (flags : bool * bool)
            : bool * bool
            =
            let blob =
                attributes
                |> Seq.map mr.GetCustomAttribute
                |> Seq.tryFind (fun attr ->
                    CustomAttribute.constructorParentName mr describe attr.Constructor = Some (
                        "System.Runtime.InteropServices",
                        "BestFitMappingAttribute"
                    )
                )
                |> Option.map (fun attr -> mr.GetBlobBytes attr.Value)

            // CoreCLR reads the blob at fixed offsets rather than parsing it: the constructor's
            // `bool` follows the two-byte prolog, and a blob exactly long enough to carry the
            // `ThrowOnUnmappableChar` named argument ends with that argument's value.
            match blob with
            | Some bytes when bytes.Length > 4 && bytes.[0] = 1uy && bytes.[1] = 0uy ->
                let throwOnUnmappableChar =
                    if bytes.Length = 30 then bytes.[29] <> 0uy else snd flags

                bytes.[2] <> 0uy, throwOnUnmappableChar
            | _ -> flags

        (true, false)
        |> readFrom (
            CustomAttribute.ofOwnerInRidOrder
                mr
                (System.Reflection.Metadata.AssemblyDefinitionHandle.op_Implicit
                    System.Reflection.Metadata.EntityHandle.AssemblyDefinition)
        )
        |> readFrom (
            CustomAttribute.ofOwnerInRidOrder
                mr
                (System.Reflection.Metadata.TypeDefinitionHandle.op_Implicit concreteType.Definition.Get)
        )

    /// The name of the first field of `placements` that is a string sharing a native byte with another
    /// field, and a predicate of it saying why PawPrint does not marshal the two. `charSet` is that of
    /// the type which declares the fields.
    let private tryFindOverlappedString
        (concreteTypes : AllConcreteTypes)
        (assemblies : LoadedAssemblies)
        (corelib : BaseClassTypes<DumpedAssembly>)
        (charSet : System.Runtime.InteropServices.CharSet)
        (placements : MarshalFieldPlacement list)
        : (string * string) option
        =
        let indexed = List.indexed placements

        indexed
        |> List.tryPick (fun (i, placement) ->
            let overlapping (describe : string -> string) : (string * string) option =
                indexed
                |> List.tryPick (fun (j, other) ->
                    if
                        i <> j
                        && placement.NativeOffset < other.NativeOffset + other.NativeSize.Size
                        && other.NativeOffset < placement.NativeOffset + placement.NativeSize.Size
                    then
                        Some (placement.Field.Name, describe other.Field.Name)
                    else
                        None
                )

            match placement.Field.MarshallingDescriptor with
            | Some (FieldMarshalDescriptor.ByValTStr _) ->
                overlapping (fun other ->
                    $"is a ByValTStr whose native bytes overlap those of field %s{other}; CoreCLR writes such a string only as far as its terminator, leaving the other field's bytes after it, and PawPrint writes the whole of it"
                )
            | descriptor ->

            match
                CliValueType.TryStringPointerFieldMarshal
                    concreteTypes
                    assemblies
                    corelib
                    charSet
                    descriptor
                    placement.Field.Type
            with
            | Some _ ->
                overlapping (fun other ->
                    $"is a string whose native pointer overlaps the bytes of field %s{other}; CoreCLR's Cleanup frees whatever pointer those bytes hold, which need not be one it allocated"
                )
            | None -> None
        )

    /// Derive the write plan for `value`'s unmanaged image, or say why we can't.
    ///
    /// The offsets come from `CliValueType.TryComputeNativeLayout`, i.e. from the same walk that
    /// answers `Marshal.SizeOf`, so a field cannot land in one place for sizing and another for
    /// writing. Only the *classification* is added here.
    ///
    /// `NotMarshalable` means CoreCLR fails to build the type's struct stub, because a field of the
    /// type, or of a value type nested in it at any depth, is illegal (`MarshalFieldNative.Illegal`).
    /// The reason names the first such field depth-first, which is the one CoreCLR names.
    let tryComputePlan
        (concreteTypes : AllConcreteTypes)
        (assemblies : LoadedAssemblies)
        (corelib : BaseClassTypes<DumpedAssembly>)
        (value : CliType)
        : Result<StructMarshalPlan, MarshalSizeError>
        =
        match value with
        | CliType.ValueType vt ->
            match vt._Storage with
            | CliValueTypeStorage.RawBytes _ ->
                // `TryComputeNativeLayout` reports no placements for raw-byte storage because
                // there are no declared fields — which is not the same as "nothing to write".
                MarshalSizeError.NotImplemented
                    "the type has raw-byte storage rather than declared fields, so there are no per-field placements to marshal"
                |> Result.Error
            | CliValueTypeStorage.Fields _ ->

            match CliValueType.TryComputeNativeLayout concreteTypes assemblies corelib vt with
            | Result.Error err -> Result.Error err
            | Result.Ok layout ->

            // Building the stub builds each nested value type's stub as it reaches that field
            // (ilmarshalers.cpp:1111), so an illegal field at any depth fails it, whatever else the
            // type holds.
            match layout.FirstIllegalFieldAnywhere with
            | Some (path, reason) ->
                (path, MarshalSizeError.NotMarshalable reason)
                ||> List.foldBack MarshalSizeError.prefixField
                |> Result.Error
            | None ->

            let nativeSize, placements = layout.Size, layout.Placements

            // Before any field's value is read: two strings at one offset have no readable values.
            match tryFindOverlappedString concreteTypes assemblies corelib vt.CharSet placements with
            | Some (name, reason) -> MarshalSizeError.NotImplemented $"field %s{name} %s{reason}" |> Result.Error
            | None ->

            // A `CopyBytes` step writes the managed value itself at the native offset, which is
            // sound only when the managed image of that value *is* its native image. Definitional
            // for a primitive. For a composite it is a claim about the interior, and the managed
            // layout walk (`CliValueType.SizeOf`) is not the marshal layout walk
            // (`TryComputeNativeLayout`) — CoreCLR repositions some fields between the two
            // forms. So accept composites only where the interior is trivial: a primitive-like
            // wrapper (an enum, `IntPtr`, …) is a single field at offset 0, whose image is that
            // field's image under either walk. Anything else needs a recursive plan.
            //
            // `System.Decimal` is the one composite whose interior is trivial by definition rather
            // than by shape. CoreCLR marshals a Decimal field with `ILDecimalMarshaler`
            // (`ILCopyMarshalerKnownStruct<CLASS__DECIMAL, DECIMAL>`, ilmarshalers.h:1788), a copy
            // marshaler whose native type *is* `System.Decimal`: the stub `ldobj`s the managed
            // value and `stobj`s it at the field's native offset. `isBlittableField` still says no,
            // because the *outer* struct is not blittable when it holds one — a Decimal's native
            // placement is decided by the native layout walk, not the managed one.
            //
            // Only a field with no `[MarshalAs]` descriptor reaches this (see below), so the
            // descriptor it is judged under is `None`.
            let isBlittableUndescribed (fieldType : ConcreteTypeHandle) (contents : CliType) : bool =
                Blittability.isBlittableField concreteTypes assemblies corelib vt.CharSet None fieldType contents

            let isCopyableVerbatim (fieldType : ConcreteTypeHandle) (contents : CliType) : bool =
                match contents with
                | CliType.ValueType vt when CliValueType.IsHostKnownDecimal concreteTypes assemblies corelib vt -> true
                | CliType.ValueType vt -> vt.PrimitiveLikeKind.IsSome && isBlittableUndescribed fieldType contents
                | _ -> isBlittableUndescribed fieldType contents

            let bestFit = lazy (bestFitFlags concreteTypes assemblies vt._Declared)

            let steps =
                placements
                |> List.map (fun placement ->
                    // Known limitation (#802): when two or more fields overlap this range,
                    // `DereferenceFieldById` answers by byte-rendering the storage, which a
                    // pointer cell has no rendering for. So an overlapped `IntPtr` field throws
                    // from here rather than marshalling. The single-covering-field case — every
                    // sequential layout, and most explicit ones — returns the cell directly and
                    // is unaffected.
                    let contents = CliValueType.DereferenceFieldById placement.Field.Id vt

                    match
                        CliValueType.TryBoolCharFieldMarshal vt.CharSet placement.Field.MarshallingDescriptor contents
                    with
                    | Some (Result.Error err) -> Result.Error (MarshalSizeError.prefixField placement.Field.Name err)
                    | Some (Result.Ok marshal) ->
                        let kind =
                            match marshal with
                            | BoolCharMarshal.WinBool -> StructMarshalFieldKind.WinBool
                            | BoolCharMarshal.CBool -> StructMarshalFieldKind.CBool
                            | BoolCharMarshal.AnsiChar -> StructMarshalFieldKind.AnsiChar bestFit.Value
                            // A UTF-16 code unit's managed image is its native image.
                            | BoolCharMarshal.Utf16Char -> StructMarshalFieldKind.CopyBytes

                        Result.Ok
                            {
                                Placement = placement
                                Kind = kind
                                Value = contents
                            }
                    | None ->

                    match
                        CliValueType.TryStringPointerFieldMarshal
                            concreteTypes
                            assemblies
                            corelib
                            vt.CharSet
                            placement.Field.MarshallingDescriptor
                            placement.Field.Type
                    with
                    | Some (Result.Error err) -> Result.Error (MarshalSizeError.prefixField placement.Field.Name err)
                    | Some (Result.Ok marshal) ->
                        let kind =
                            match marshal with
                            | StringPointerMarshal.Ansi -> StructMarshalFieldKind.AnsiStringPointer bestFit.Value
                            | StringPointerMarshal.Utf16 -> StructMarshalFieldKind.Utf16StringPointer
                            | StringPointerMarshal.Utf8 -> StructMarshalFieldKind.Utf8StringPointer

                        Result.Ok
                            {
                                Placement = placement
                                Kind = kind
                                Value = contents
                            }
                    | None ->

                    match placement.Field.MarshallingDescriptor with
                    | Some (FieldMarshalDescriptor.ByValTStr length) ->
                        // The layout has refused this descriptor on a field that is not a string, and
                        // a length that is not positive.
                        NativeCharSet.ofCharSet vt.CharSet
                        |> Result.mapError (MarshalSizeError.prefixField placement.Field.Name)
                        |> Result.map (fun charSet ->
                            let kind =
                                match charSet with
                                | NativeCharSet.Ansi ->
                                    let bestFit, throwOnUnmappableChar = bestFit.Value
                                    StructMarshalFieldKind.FixedAnsiString (length, bestFit, throwOnUnmappableChar)
                                | NativeCharSet.Unicode -> StructMarshalFieldKind.FixedUtf16String length

                            {
                                Placement = placement
                                Kind = kind
                                Value = contents
                            }
                        )
                    | _ ->

                    // A `[MarshalAs]` descriptor selects the field's native type, and CoreCLR
                    // rejects most pairings outright: `Int32` admits only `I4`/`U4`
                    // (`IDS_EE_BADMARSHAL_*`), and a `DateTime` field admits only DEFAULT and
                    // STRUCT (mlinfo.cpp:1747-1754, `IDS_EE_BADMARSHAL_DATETIME`). Width alone
                    // does not separate the legal pairings from the illegal ones —
                    // `[MarshalAs(UnmanagedType.R4)] int` is four bytes either way, and
                    // `[MarshalAs(UnmanagedType.I8)] DateTime` is eight — so classifying on
                    // width would silently marshal types the real runtime refuses to load.
                    // Refuse the lot until a motivating test makes it worth modelling which
                    // pairings CoreCLR accepts and what each one writes.
                    if placement.Field.MarshallingDescriptor.IsSome then
                        MarshalSizeError.NotImplemented
                            $"field %s{placement.Field.Name} carries a [MarshalAs] descriptor, and PawPrint does not model which native types a field's declared type may legally pair with, nor what each pairing writes"
                        |> Result.Error

                    // Necessary condition on top of the shape restriction above: a field
                    // whose native width differs from its managed one cannot be written by
                    // copying the managed value, whatever its interior looks like.
                    else if isCopyableVerbatim placement.Field.Type contents then
                        let managedSize = CliType.SizeOf contents

                        if managedSize.Size <> placement.NativeSize.Size then
                            MarshalSizeError.NotImplemented
                                $"field %s{placement.Field.Name} occupies %d{managedSize.Size} managed byte(s) but %d{placement.NativeSize.Size} native one(s), so its managed image cannot be copied verbatim"
                            |> Result.Error
                        else
                            Result.Ok
                                {
                                    Placement = placement
                                    Kind = StructMarshalFieldKind.CopyBytes
                                    // Unwrap primitive-like wrappers. The native image has no
                                    // notion of `System.IntPtr`-the-struct — it holds a
                                    // pointer-sized value, which is what a guest's own
                                    // pointer-typed store there leaves.
                                    // Composites reach this arm only when they are primitive-like
                                    // (see `isCopyableVerbatim`), so this unwraps exactly the
                                    // cases that need it.
                                    Value = CliType.unwrapPrimitiveLikeDeep contents
                                }
                    else

                    match contents with
                    | CliType.ValueType fieldVt when
                        CliValueType.IsHostKnownDateTime concreteTypes assemblies corelib fieldVt
                        ->
                        Result.Ok
                            {
                                Placement = placement
                                Kind = StructMarshalFieldKind.OADate
                                Value = contents
                            }
                    | _ when isBlittableUndescribed placement.Field.Type contents ->
                        MarshalSizeError.NotImplemented
                            $"field %s{placement.Field.Name} is a nested composite whose fields are individually blittable, but writing it verbatim would assume its managed and unmanaged interiors coincide; that needs a recursive marshal plan"
                        |> Result.Error
                    | _ ->
                        MarshalSizeError.NotImplemented
                            $"field %s{placement.Field.Name} is neither blittable nor a marshalling case PawPrint implements (contents %O{contents})"
                        |> Result.Error
                )

            let failures =
                steps
                |> List.choose (fun step ->
                    match step with
                    | Result.Error err -> Some err
                    | Result.Ok _ -> None
                )

            match failures with
            | err :: _ -> Result.Error err
            | [] ->

            let steps =
                steps
                |> List.map (fun step ->
                    match step with
                    | Result.Ok step -> step
                    | Result.Error err -> failwith $"unreachable: %s{err.Reason}"
                )

            Result.Ok
                {
                    NativeSize = nativeSize
                    Steps = steps
                }
        | _ ->
            MarshalSizeError.NotImplemented $"only value types have a struct-marshal plan; got %O{value}"
            |> Result.Error

    /// The synthesised method that *is* a type's struct-marshal stub.
    ///
    /// CoreCLR builds a real `MethodDesc` over synthesised IL here (`CreateStructMarshalILStub`,
    /// dllimport.cpp:5289) and hands CoreLib its entry address. This is PawPrint's equivalent: a
    /// `MethodInfo.Synthesised` carrying `RuntimeBehaviour.StructMarshalStub`, which
    /// `FunctionPointerTarget.Managed` can hold like any other managed method, so `calli`
    /// needs no special case and the stub gets an ordinary frame — its own evaluation stack, its
    /// own locals, and the existing re-entry machinery.
    ///
    /// The declaring type is the type being marshalled. That gives the stub a real
    /// `ConcreteTypeHandle` (so `loadClass` and every diagnostic have something true to say) and
    /// makes its identity per-marshalled-type, which is exactly the per-MethodTable identity
    /// CoreCLR's stub cache has: `MethodInfo.NominallyEqual` compares declaring type plus
    /// synthesised kind, so two stubs for one type are one method.
    let synthesise
        (operation : string)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        (typeHandle : ConcreteTypeHandle)
        : MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>
        =
        let declaringType =
            AllConcreteTypes.lookup typeHandle state.TypeSystem.ConcreteTypes
            |> Option.defaultWith (fun () ->
                failwith $"%s{operation}: type %O{typeHandle} is not registered in AllConcreteTypes"
            )

        let handleOf (ty : TypeInfo<GenericParamFromMetadata, TypeDefn>) : ConcreteTypeHandle =
            AllConcreteTypes.findExistingNonGenericConcreteType state.TypeSystem.ConcreteTypes ty.Identity
            |> Option.defaultWith (fun () -> failwith $"%s{operation}: %s{ty.Name} is not concretized")

        // CoreLib invokes the stub through
        // `delegate*<ref byte, byte*, int, ref CleanupWorkListElement?, void>`. `callMethod`
        // coerces each popped argument to the zero of its declared parameter type, so declaring
        // the byrefs as `IntPtr` would deliver them wrapped in the `System.IntPtr` struct.
        // `Byref`/`Pointer` handles are structural and need no registration in
        // `AllConcreteTypes`.
        let byteHandle = handleOf baseClassTypes.Byte
        let refByte = ConcreteTypeHandle.Byref byteHandle
        let bytePtr = ConcreteTypeHandle.Pointer byteHandle
        let int32Handle = handleOf baseClassTypes.Int32

        // The cleanup work list is a reference type the stub only ever passes along, and PawPrint
        // supports no field kind that registers cleanup work, so its element type is never
        // dereferenced. Declare it as a byref to `System.Object`: right shape, and honest that we
        // do not model `CleanupWorkListElement` itself.
        let refCleanup = ConcreteTypeHandle.Byref (handleOf baseClassTypes.Object)

        MethodInfo.Synthesised (
            {
                Owner = MethodOwner.DeclaredOn declaringType
                Name = "<StructMarshalStub>"
                Body = MethodBody.RuntimeProvided RuntimeBehaviour.StructMarshalStub
                Generics = ImmutableArray.Empty
                Signature =
                    {
                        Header =
                            ComparableSignatureHeader.Make (
                                SignatureHeader (
                                    SignatureKind.Method,
                                    SignatureCallingConvention.Default,
                                    SignatureAttributes.None
                                )
                            )
                        ParameterTypes = [ refByte ; bytePtr ; int32Handle ; refCleanup ]
                        GenericParameterCount = 0
                        RequiredParameterCount = 4
                        ReturnType = MethodReturnType.Void
                    }
                IsStatic = true
            },
            SynthesisedMethod.StructMarshalStub
        )

    /// Which of CoreCLR's struct-marshalling bodies a frame runs.
    [<RequireQualifiedAccess>]
    type private StubKind =
        /// .NET 10's stub, which `MarshalNative_TryGetStructMarshalStub` mints and CoreLib calls
        /// through `delegate*<ref byte, byte*, int, ref CleanupWorkListElement?, void>`. It zeroes
        /// the whole unmanaged image at the start of `Marshal` and the end of `Cleanup`.
        | MarshalStub
        /// The body .NET 11's VM gives one of `StructureMarshaler<T>`'s methods, of signature
        /// `(ref T, byte*, ref CleanupWorkListElement?)`. It touches only the fields' bytes:
        /// `StructureMarshaler<T>.ConvertToUnmanaged` and `Free` zero the image around it.
        | StructureMarshalerBody

    /// What a struct-marshalling frame was called to do.
    type private StubCall =
        {
            Kind : StubKind
            /// The struct marshalled.
            StructType : ConcreteTypeHandle
            Operation : StructMarshalOperation
            /// The managed struct. Null where `Operation` is `Cleanup` and the caller has no
            /// struct to name.
            Managed : ManagedPointerSource
            /// The unmanaged image.
            Native : ManagedPointerSource
        }

    /// The conversion results a part-way-through `Marshal` invocation of the stub has accumulated.
    ///
    /// Each conversion the stub needs pushes a managed callee and leaves the program counter put,
    /// so the stub is re-entered when that callee returns with its result on the stub's *own*
    /// evaluation stack, which starts empty and which nothing but this code pushes to. Same
    /// marker idiom as `NativeRuntimeTypeQCall`.
    ///
    /// A conversion helper that returns *void* pushes nothing, so the stub pushes that conversion's
    /// result itself, before the call: a fixed string's helper writes through a pointer, and its
    /// result is the address of the scratch memory it was given to write to.
    ///
    /// Result *i* is attributed to conversion *i* of a plan that is recomputed on every pass, so
    /// the attribution is sound only while the plan's step order is a deterministic function of
    /// inputs that cannot change between passes. It is: the order comes from the type's field
    /// layout (assembly loads and concretizations only extend, never reorder) and from the source
    /// box, which no conversion helper is given a reference to.
    ///
    /// Each result is checked against the conversion it answers when it is consumed, not here.
    let private completedConversions (frame : MethodState) : EvalStackValue list =
        frame.EvaluationStack.Values |> List.rev

    /// `MarshalOperation` (stubgen.h:26): the third argument CoreLib passes to .NET 10's stub.
    let private operationOf (operation : string) (value : EvalStackValue) : StructMarshalOperation =
        match value with
        | EvalStackValue.Int32 (Int32Source.Verbatim 0) -> StructMarshalOperation.Marshal
        | EvalStackValue.Int32 (Int32Source.Verbatim 1) -> StructMarshalOperation.Unmarshal
        | EvalStackValue.Int32 (Int32Source.Verbatim 2) -> StructMarshalOperation.Cleanup
        | other ->
            failwith
                $"%s{operation}: expected a MarshalOperation (0=Marshal, 1=Unmarshal, 2=Cleanup) as the third argument, got %O{other}"

    let private managedPointerOf (operation : string) (what : string) (value : EvalStackValue) : ManagedPointerSource =
        match value with
        | EvalStackValue.ManagedPointer src -> src
        | EvalStackValue.NativeInt (NativeIntSource.ManagedPointer src) -> ManagedPointerSource.Byref src
        | other -> failwith $"%s{operation}: expected %s{what} to be a managed pointer, got %O{other}"

    /// What the struct-marshalling frame `instruction` was called to do, read from its body and
    /// arguments.
    let private stubCallOf (operation : string) (state : IlMachineState) (instruction : MethodState) : StubCall =
        let executing = instruction.ExecutingMethod

        match executing.Body with
        | MethodBody.RuntimeProvided RuntimeBehaviour.StructMarshalStub ->
            if instruction.Arguments.Length <> 4 then
                failwith
                    $"%s{operation}: expected the four arguments of `delegate*<ref byte, byte*, int, ref CleanupWorkListElement?, void>`, got %d{instruction.Arguments.Length}"

            let structType =
                AllConcreteTypes.findExistingConcreteType
                    state.TypeSystem.ConcreteTypes
                    executing.RequiredDeclaringType.Identity
                    executing.DeclaringTypeGenerics
                |> Option.defaultWith (fun () ->
                    failwith
                        $"%s{operation}: declaring type %s{MethodOwner.describe executing.Owner} is not registered in AllConcreteTypes"
                )

            {
                Kind = StubKind.MarshalStub
                StructType = structType
                Operation = operationOf operation (EvalStackValue.ofCliType instruction.Arguments.[2])
                Managed =
                    managedPointerOf
                        operation
                        "the managed struct reference"
                        (EvalStackValue.ofCliType instruction.Arguments.[0])
                Native =
                    managedPointerOf
                        operation
                        "the native image pointer"
                        (EvalStackValue.ofCliType instruction.Arguments.[1])
            }
        | MethodBody.RuntimeProvided (RuntimeBehaviour.StructureMarshalerBody op) ->
            if instruction.Arguments.Length <> 3 then
                failwith
                    $"%s{operation}: expected the three arguments `(ref T, byte*, ref CleanupWorkListElement?)`, got %d{instruction.Arguments.Length}"

            let structType =
                match List.ofSeq executing.DeclaringTypeGenerics with
                | [ structType ] -> structType
                | generics ->
                    failwith
                        $"%s{operation}: StructureMarshaler<T> has one type argument, but this instantiation has %d{generics.Length}"

            {
                Kind = StubKind.StructureMarshalerBody
                StructType = structType
                Operation = op
                Managed =
                    managedPointerOf operation "the managed struct" (EvalStackValue.ofCliType instruction.Arguments.[0])
                Native =
                    managedPointerOf
                        operation
                        "the unmanaged image"
                        (EvalStackValue.ofCliType instruction.Arguments.[1])
            }
        | other -> failwith $"%s{operation}: a frame whose body is %O{other} is not a struct-marshalling body"

    /// `System.Byte` as a concrete type, for forming byte-view byrefs into the native image. Same
    /// derivation as `CellAwareMemOps`, whose own copy is private.
    let private byteType
        (operation : string)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        : ConcreteTypeHandle
        =
        AllConcreteTypes.findExistingNonGenericConcreteType state.TypeSystem.ConcreteTypes baseClassTypes.Byte.Identity
        |> Option.defaultWith (fun () -> failwith $"%s{operation}: System.Byte is not concretized")

    /// The one static method of the guest's CoreLib with this namespace, class, name and arity.
    let private corelibStaticMethod
        (operation : string)
        (ns : string)
        (className : string)
        (name : string)
        (arity : int)
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        : IlMachineState * MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>
        =
        let declaringType =
            baseClassTypes.Corelib.TypeDefs
            |> Seq.tryPick (fun (KeyValue (_, v)) ->
                if v.Namespace = ns && v.Name = className then
                    Some v
                else
                    None
            )
            |> Option.defaultWith (fun () -> failwith $"%s{operation}: %s{ns}.%s{className} not found in corelib")

        let method =
            match
                declaringType.Methods
                |> List.filter (fun m -> m.Name = name && m.IsStatic && MethodInfo.arity m = arity)
            with
            | [ method ] -> method
            | candidates ->
                failwith
                    $"%s{operation}: expected one static %s{ns}.%s{className}.%s{name} of %d{arity} argument(s), found %d{candidates.Length}"

        let state, concretizedResult =
            ExecutionConcretization.concretizeMethodWithAllGenerics
                loggerFactory
                baseClassTypes
                ImmutableArray.Empty
                method
                ImmutableArray.Empty
                state

        let concretized, _ = BindingStop.bound concretizedResult

        state, concretized

    /// One of the guest's static `System.StubHelpers` conversions, by class, name and arity:
    ///
    /// - `DateMarshaler.ConvertToNative(DateTime) -> double`, which CoreCLR's date marshaller calls
    ///   on the way out (ilmarshalers.cpp:1247), and `DateMarshaler.ConvertToManaged(double) -> long`,
    ///   which it calls on the way back (ilmarshalers.cpp:1260);
    /// - `AnsiCharMarshaler.ConvertToNative(char, bool, bool) -> byte` and
    ///   `AnsiCharMarshaler.ConvertToManaged(byte) -> char`, likewise for its ANSI `char`
    ///   marshaller (ilmarshalers.cpp:1448, :1459);
    /// - `CSTRMarshaler.ConvertFixedToNative(int, string, IntPtr, int)` and
    ///   `CSTRMarshaler.ConvertFixedToManaged(IntPtr, int) -> string`, for its ANSI fixed-string
    ///   marshaller, and `FixedWSTRMarshaler.ConvertToNative(string, IntPtr, int)` and
    ///   `FixedWSTRMarshaler.ConvertToManaged(IntPtr, int) -> string` for its UTF-16 one;
    /// - `CSTRMarshaler.ConvertToNative(int, string, IntPtr) -> IntPtr` and
    ///   `CSTRMarshaler.ConvertToManaged(IntPtr) -> string`, for its ANSI string marshaller.
    let private stubHelperMethod
        (operation : string)
        (className : string)
        (name : string)
        (arity : int)
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        : IlMachineState * MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>
        =
        corelibStaticMethod operation "System.StubHelpers" className name arity loggerFactory baseClassTypes state

    /// One of the guest's static `System.Runtime.InteropServices.Marshal` methods of one argument.
    let private marshalMethod
        (operation : string)
        (name : string)
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        : IlMachineState * MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>
        =
        corelibStaticMethod
            operation
            "System.Runtime.InteropServices"
            "Marshal"
            name
            1
            loggerFactory
            baseClassTypes
            state

    /// One of the guest's static `Utf8StringMarshaller` methods of one argument.
    let private utf8StringMarshallerMethod
        (operation : string)
        (name : string)
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        : IlMachineState * MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>
        =
        corelibStaticMethod
            operation
            "System.Runtime.InteropServices.Marshalling"
            "Utf8StringMarshaller"
            name
            1
            loggerFactory
            baseClassTypes
            state

    /// The guest's `System.DateTime::.ctor(long ticks)`, which CoreCLR's date marshaller calls on
    /// the field's managed home with the tick count `DateMarshaler.ConvertToManaged` produced
    /// (`METHOD__DATE_TIME__LONG_CTOR`, ilmarshalers.cpp:1262).
    let private dateTimeTicksCtor
        (operation : string)
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (state : IlMachineState)
        : IlMachineState * MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>
        =
        let method =
            baseClassTypes.DateTime.Methods
            |> List.tryFind (fun m ->
                m.Name = ".ctor"
                && not m.IsStatic
                && (MethodInfo.requireRawSignature operation m).ParameterTypes = [
                    TypeDefn.PrimitiveType PrimitiveType.Int64
                ]
            )
            |> Option.defaultWith (fun () -> failwith $"%s{operation}: System.DateTime::.ctor(long) not found")

        let state, concretizedResult =
            ExecutionConcretization.concretizeMethodWithAllGenerics
                loggerFactory
                baseClassTypes
                ImmutableArray.Empty
                method
                ImmutableArray.Empty
                state

        let concretized, _ = BindingStop.bound concretizedResult

        state, concretized

    /// Whether a byref's projection chain addresses the whole of its root's value: the empty
    /// chain, or a type view over the whole payload — optionally with an explicit zero byte
    /// offset, which is the same address.
    let private addressesWholeValue (projections : ByrefProjection list) : bool =
        match List.rev projections with
        | []
        | [ ByrefProjection.ReinterpretAs _ ]
        | [ ByrefProjection.ByteOffset 0 ; ByrefProjection.ReinterpretAs _ ] -> true
        | _ -> false

    /// Read the struct the stub is to marshal, given the byref CoreLib passed as the stub's first
    /// argument.
    ///
    /// That byref is always `RuntimeHelpers.GetRawData(box)` — `Marshal.StructureToPtr` boxes its
    /// argument and hands the stub a `ref byte` onto the box's payload (Marshal.CoreCLR.cs:264,
    /// :275) — so the value wanted is the boxed payload itself, read *structurally*.
    ///
    /// Reading through the `ref byte` view flattens every cell to bytes, and a struct may legally
    /// hold a value that has no byte rendering: an `IntPtr` field assigned from
    /// `Marshal.AllocHGlobal` is a managed pointer with provenance, which `CliNumericType.ToBytes`
    /// refuses. Such a struct marshals fine — the destination write preserves the pointer cell —
    /// but only if the read does not destroy it first. Only the *destination* is bytes; the source
    /// is a value.
    ///
    /// Any other byref shape falls back to the byte-image read. Nothing produces one today; the
    /// fallback exists so an unforeseen shape gets a typed read rather than a match failure.
    let private readSource
        (operation : string)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (typeHandle : ConcreteTypeHandle)
        (source : ManagedPointerSource)
        (state : IlMachineState)
        : CliType
        =
        match source with
        | ManagedPointerSource.Byref {
                                         Root = ByrefRoot.HeapValue addr
                                         Projections = projections
                                     } when addressesWholeValue projections ->
            CliType.ValueType (ManagedHeap.get addr state.ManagedHeap).Contents
        | _ ->
            let template, _ = IlMachineState.cliTypeZeroOfHandle state baseClassTypes typeHandle

            IlMachineState.readManagedByrefBytesAs
                baseClassTypes
                state
                (ManagedPointerSource.requireAddressed source)
                template

    /// Run (or resume) a struct-marshal stub frame.
    ///
    /// This is dispatched from `AbstractMachine.executeOneStep` exactly as the delegate
    /// constructor and `Invoke` are, so by the time it runs the stub has an ordinary frame: its
    /// four arguments are in `Arguments`, its evaluation stack is its own, and returning is
    /// `returnStackFrame`.
    ///
    /// A conversion field is handled by pushing the guest's own marshaller as a callee and
    /// *not* returning the frame. The dispatch loop runs the callee, whose result lands on this
    /// frame's evaluation stack, and re-enters here on a later step with one more result in hand.
    /// `Marshal` writes nothing to the native image until every conversion has completed, so a
    /// resumption never observes a half-written image. `Cleanup` frees each native string by calling
    /// the guest in the same way, and zeroes the image after the last. `Unmarshal` stores each field into the box
    /// as it goes, in declaration order, which is what CoreCLR's stub does too; the box is the
    /// fresh one `Marshal.PtrToStructure` allocated, and it is dropped unseen if a conversion
    /// throws.
    let executeStubCall
        (loggerFactory : ILoggerFactory)
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (thread : ThreadId)
        (instruction : MethodState)
        (state : IlMachineState)
        : ExecutionResult
        =
        let operation =
            match instruction.ExecutingMethod.Body with
            | MethodBody.RuntimeProvided RuntimeBehaviour.StructMarshalStub -> "struct-marshal stub"
            | _ -> Intrinsics.formatMethodKey (Intrinsics.methodKey state instruction.ExecutingMethod)

        let call = stubCallOf operation state instruction
        let typeHandle = call.StructType
        let frameId = state.ThreadState.[thread].ActiveMethodState

        // The managed struct and its native image. Which is read and which written depends on the
        // operation.
        let managed = call.Managed
        let nativeImage = call.Native

        /// The stub's work is done: pop its frame and hand control back to CoreLib. The stub returns
        /// void, so its evaluation stack must be empty by now, which `returnStackFrame` checks.
        let finish (state : IlMachineState) : ExecutionResult =
            match IlMachineState.returnStackFrame loggerFactory baseClassTypes thread state with
            | ReturnFrameResult.NormalReturn state -> ExecutionResult.stepped (state, WhatWeDid.Executed)
            | result -> failwith $"%s{operation}: unexpected ReturnFrameResult returning from stub frame: %A{result}"

        /// Call a guest method whose arguments are already on this frame's evaluation stack, without
        /// returning this frame. The dispatch loop runs the callee, whose result (if any) lands on
        /// this frame's evaluation stack, and then re-enters the stub.
        ///
        /// `callMethodWithCommitment` arms the callee's class initialiser on the callee's frame; the
        /// dispatch loop runs it as that frame's prologue.
        let callGuest
            (callee : MethodInfo<ConcreteTypeHandle, ConcreteTypeHandle, ConcreteTypeHandle>)
            (state : IlMachineState)
            : ExecutionResult
            =
            let threadState = state.ThreadState.[thread]

            let state, commitment =
                IlMachineStateExecution.callMethodWithCommitment
                    loggerFactory
                    baseClassTypes
                    None
                    ConstructionState.NotConstructing
                    IlMachineStateExecution.CallDispatch.Direct
                    false
                    false // this frame has no program counter to advance
                    IlMachineStateExecution.CallSiteTransition.StaysCooperative
                    callee.Generics
                    callee
                    thread
                    threadState
                    None
                    ReturnValueDisposition.PushToCaller
                    ExceptionEscape.Propagate
                    None
                    state

            match commitment with
            | IlMachineStateExecution.CallCommitment.Aborted fatal ->
                ExecutionResult.stepped (state, WhatWeDid.Aborted fatal)
            | IlMachineStateExecution.CallCommitment.Committed
            | IlMachineStateExecution.CallCommitment.Raised ->
                // Either a callee frame or an exception constructor is now on top of us; in both
                // cases our frame stays put and the dispatch loop takes it from here.
                ExecutionResult.stepped (state, WhatWeDid.SuspendedForManagedCall)

        /// The plan for the stub's type, derived from `value`. Callers that need only the plan's
        /// shape pass the type's zero.
        let planFor (value : CliType) : StructMarshalPlan =
            match
                tryComputePlan state.TypeSystem.ConcreteTypes state.TypeSystem._LoadedAssemblies baseClassTypes value
            with
            | Result.Ok plan -> plan
            | Result.Error reason ->

            match call.Kind, reason with
            | StubKind.MarshalStub, _ ->
                // Unreachable in practice: the QCall only mints a stub pointer for a type whose
                // plan it has already computed, from that type's zero value. Reaching it means
                // the plan is not a function of the type alone, which would be a bug worth
                // seeing.
                failwith
                    $"%s{operation}: type %O{typeHandle} has no marshal plan at stub-execution time, though the QCall minted a stub for it: %s{reason.Reason}"
            // The VM gives a `StructureMarshaler<T>` method this body without consulting PawPrint,
            // so this is where a struct PawPrint cannot marshal is first refused.
            | StubKind.StructureMarshalerBody, MarshalSizeError.NotMarshalable why ->
                failwith
                    $"TODO: CoreCLR's VM replaces the body of %s{operation} with one that marshals %s{AllConcreteTypes.describe state.TypeSystem._LoadedAssemblies state.TypeSystem.ConcreteTypes typeHandle} field by field, but refuses to build it: %s{why}. PawPrint does not yet raise the exception CoreCLR does for this"
            | StubKind.StructureMarshalerBody, MarshalSizeError.NotImplemented why ->
                failwith
                    $"TODO: CoreCLR's VM replaces the body of %s{operation} with one that marshals %s{AllConcreteTypes.describe state.TypeSystem._LoadedAssemblies state.TypeSystem.ConcreteTypes typeHandle} field by field, since that struct is not blittable, and PawPrint has not implemented its marshalling: %s{why}"

        // Whatever the operation, a struct with no plan is refused before anything is touched.
        let typeZero, state =
            IlMachineState.cliTypeZeroOfHandle state baseClassTypes typeHandle

        let typePlan = planFor typeZero

        let byteView = byteType operation baseClassTypes state

        /// The address of byte `nativeOffset` of the native image, as a byte-view byref — the same
        /// shape the guest's own pointer arithmetic produces before a `stind` or `ldind`.
        let addressOf (nativeOffset : int) (state : IlMachineState) : ManagedPointerSource =
            ManagedPointerByteView.addByteOffset state byteView nativeOffset nativeImage

        /// The native image is a raw buffer the guest sized from `Marshal.SizeOf`, so the plan's
        /// own total is the only bound we can check a field against. A step that ran past it would
        /// touch memory outside what the guest allocated.
        let checkInsideImage (plan : StructMarshalPlan) : unit =
            for step in plan.Steps do
                if step.Placement.NativeOffset + step.Placement.NativeSize.Size > plan.NativeSize.Size then
                    failwith
                        $"%s{operation}: field %s{step.Placement.Field.Name} occupies offset %d{step.Placement.NativeOffset} for %d{step.Placement.NativeSize.Size} byte(s), past the %d{plan.NativeSize.Size}-byte unmanaged image of %O{typeHandle}"

        let writeAt (nativeOffset : int) (value : CliType) (state : IlMachineState) : IlMachineState =
            IlMachineState.writeManagedByrefWithBase
                baseClassTypes
                state
                (ManagedPointerSource.requireAddressed (addressOf nativeOffset state))
                value

        /// Write the unmanaged image: `writeStep` writes each step's native form at its placement,
        /// and for .NET 10's stub every byte not covered by a step is zeroed.
        ///
        /// The gaps have to be zeroed because .NET 10's stub does the equivalent with `initblk`
        /// over the whole image — at the top of its Marshal stream (dllimport.cpp:1290, "so we can
        /// do a partial cleanup if marshalling fails") and at the end of its Cleanup stream
        /// (:1319) — and a guest reading the buffer can see the difference.
        ///
        /// The field ranges are not zeroed first, since writing each field slot as a typed value
        /// replaces whatever it covers.
        ///
        /// Known limitation (#801): `CellAwareMemOps.clear` replaces a pointer cell only when the
        /// cleared range covers all of it. Reuse one buffer for two different struct layouts —
        /// `{ IntPtr; DateTime }` then `{ int; DateTime }` — and the second layout's padding at
        /// bytes 4..7 lands inside the first's pointer cell, whose bytes 0..3 have no value to
        /// keep, so the gap clear throws. CoreCLR's `initblk` has no notion of cells and so has no
        /// such trouble.
        let writeImage
            (plan : StructMarshalPlan)
            (writeStep : StructMarshalStep -> IlMachineState -> IlMachineState)
            (state : IlMachineState)
            : IlMachineState
            =
            let mutable state = state
            let mutable cursor = 0

            // Placements ascend for sequential layout but not for explicit layout, and explicit
            // fields may overlap; ordering by offset makes the gap walk correct for both, and
            // `max` keeps an overlapped range from being re-zeroed as if it were a gap.
            //
            // .NET 11's body writes the fields alone, into an image its caller has zeroed.
            let zeroesGaps =
                match call.Kind with
                | StubKind.MarshalStub -> true
                | StubKind.StructureMarshalerBody -> false

            if zeroesGaps then
                for step in plan.Steps |> List.sortBy (fun s -> s.Placement.NativeOffset) do
                    let offset = step.Placement.NativeOffset

                    if offset > cursor then
                        state <-
                            CellAwareMemOps.clear
                                baseClassTypes
                                operation
                                state
                                (addressOf cursor state)
                                (offset - cursor)

                    cursor <- max cursor (offset + step.Placement.NativeSize.Size)

                if cursor < plan.NativeSize.Size then
                    state <-
                        CellAwareMemOps.clear
                            baseClassTypes
                            operation
                            state
                            (addressOf cursor state)
                            (plan.NativeSize.Size - cursor)

            // Fields last, and in declaration order: under explicit layout two fields may cover
            // the same bytes, and CoreCLR marshals them in declaration order, so the later one
            // wins.
            for step in plan.Steps do
                state <- writeStep step state

            state

        /// The zero of a step's *native* form, where that is a single value; `None` for a fixed
        /// string, which is a run of characters. Not the zero of its managed form: an `OADate`
        /// step's native cell is a `double`, and installing a zeroed `DateTime` there would leave
        /// the destination holding a managed-shaped cell.
        let nativeZero (step : StructMarshalStep) : CliType option =
            match step.Kind with
            | StructMarshalFieldKind.OADate -> Some (CliType.Numeric (CliNumericType.Float64 0.0))
            | StructMarshalFieldKind.WinBool -> Some (CliType.Numeric (CliNumericType.Int32 0))
            | StructMarshalFieldKind.CBool
            | StructMarshalFieldKind.AnsiChar _ ->
                Some (CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim 0uy)))
            | StructMarshalFieldKind.AnsiStringPointer _
            | StructMarshalFieldKind.Utf16StringPointer
            | StructMarshalFieldKind.Utf8StringPointer ->
                Some (CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L)))
            | StructMarshalFieldKind.CopyBytes -> Some (CliType.ZeroLike step.Value)
            | StructMarshalFieldKind.FixedAnsiString _
            | StructMarshalFieldKind.FixedUtf16String _ -> None

        let clearImage (plan : StructMarshalPlan) (state : IlMachineState) : IlMachineState =
            let clearStep (step : StructMarshalStep) (state : IlMachineState) : IlMachineState =
                match nativeZero step with
                | Some zero -> writeAt step.Placement.NativeOffset zero state
                | None ->
                    CellAwareMemOps.clear
                        baseClassTypes
                        operation
                        state
                        (addressOf step.Placement.NativeOffset state)
                        step.Placement.NativeSize.Size

            writeImage plan clearStep state

        /// Read the native value of a step whose native form is a single value.
        let readNativeScalar
            (step : StructMarshalStep)
            (native : ManagedPointerSource)
            (state : IlMachineState)
            : CliType
            =
            match nativeZero step with
            | Some zero ->
                IlMachineState.readManagedByrefAs
                    baseClassTypes
                    state
                    zero
                    (ManagedPointerSource.requireAddressed native)
            | None ->
                failwith $"%s{operation}: field %s{step.Placement.Field.Name} has no scalar native form: %O{step.Kind}"

        let pushInt32 (value : int) (state : IlMachineState) : IlMachineState =
            IlMachineState.pushToEvalStack (CliType.Numeric (CliNumericType.Int32 value)) thread state

        /// Push an address as the `IntPtr` a string helper takes.
        let pushNativeAddress (address : ManagedPointerSource) (state : IlMachineState) : IlMachineState =
            IlMachineState.pushToEvalStack'
                (EvalStackValue.NativeInt (NativeIntSource.ofManagedPointer address))
                thread
                state

        match call.Operation with
        | StructMarshalOperation.Cleanup ->
            // CoreLib calls the stub with `Cleanup` before `Marshal` when `fDeleteOld` is set, and
            // from `DestroyStructure`, to release what the image owns: the native string each
            // string pointer names, which CoreCLR frees in declaration order with
            // `Marshal.FreeCoTaskMem` (ilmarshalers.cpp:483), or with `Utf8StringMarshaller.Free`,
            // which calls it. A null pointer is passed to it too. Every other field kind lives
            // entirely inside the image.
            //
            // The stub is re-entered after each call. This frame's evaluation stack holds how many
            // strings have been freed, or nothing before the first.
            //
            // The zeroing is not optional: .NET 10's stub clears the native image after the
            // per-field release "so we don't leave anything dangling", and a guest calling
            // `DestroyStructure` and then reading the buffer sees that. On .NET 11,
            // `StructureMarshaler<T>.Free` clears it after this body returns.
            checkInsideImage typePlan

            let owned =
                typePlan.Steps
                |> List.filter (fun step -> step.Kind.AllocatesNativeMemory)
                |> Array.ofList

            let freed, state =
                match (IlMachineState.getFrame thread frameId state).EvaluationStack.Values with
                | [] -> 0, state
                | [ EvalStackValue.Int32 (Int32Source.Verbatim k) ] when 0 < k && k <= owned.Length ->
                    let _, state = IlMachineState.popEvalStack thread state
                    k, state
                | other ->
                    failwith
                        $"%s{operation}: cleaning up %O{typeHandle}, expected this frame's evaluation stack to hold the count of strings freed, but it holds %O{other}"

            if freed < owned.Length then
                let step = owned.[freed]

                let native =
                    readNativeScalar step (addressOf step.Placement.NativeOffset state) state

                let state, free =
                    marshalMethod operation "FreeCoTaskMem" loggerFactory baseClassTypes state

                state
                |> pushInt32 (freed + 1)
                |> IlMachineState.pushToEvalStack native thread
                |> callGuest free
            else

            match call.Kind with
            | StubKind.MarshalStub -> finish (clearImage typePlan state)
            | StubKind.StructureMarshalerBody -> finish state
        | StructMarshalOperation.Unmarshal ->
            // CoreCLR's Unmarshal stream converts each field from its native form and stores it
            // into the field's managed home, in declaration order, so that under explicit layout
            // a later-declared field overwrites an earlier one it overlaps. The managed homes are
            // the fields of the box `Marshal.PtrToStructure` allocated, whose payload CoreLib
            // hands over as a byref.
            //
            // A `CopyBytes` field is a load of its native bytes and a store to its home, and a
            // `WinBool` or `CBool` field the same with a comparison against zero between. An
            // `OADate` field is `ldflda home; ldind.r8 native; call DateMarshaler.ConvertToManaged;
            // call DateTime::.ctor(long)` (ilmarshalers.cpp:1251), so each takes two guest calls,
            // and an `AnsiChar` field is `ldind.u1 native; call AnsiCharMarshaler.ConvertToManaged`
            // and a store (ilmarshalers.cpp:1459), so one, as is a string's: a fixed string's helper
            // takes the native address and the field's length, and any other string's takes the
            // pointer the field holds. The stub is re-entered after each call.
            // Progress is kept on this frame's evaluation stack, which nothing but this code pushes
            // to. Top first, it holds one of:
            //
            //   (empty)                       no field has been unmarshalled yet;
            //   k                             fields 0..k-1 have been unmarshalled;
            //   ticks; &home; k               field k-1 is a DateTime whose tick count is in hand,
            //                                 and whose constructor is next;
            //   v; k                          field k-1 is an ANSI char or a string, converted to
            //                                 `v`, which is yet to be stored.
            //
            // The counter is sound only while the plan's step order is a deterministic function
            // of the type, which `typePlan` is: it is computed from the type's zero, never from
            // the box's current contents.
            let box =
                match managed with
                | ManagedPointerSource.Byref {
                                                 Root = ByrefRoot.HeapValue addr
                                                 Projections = projections
                                             } when addressesWholeValue projections -> addr
                | other ->
                    failwith
                        $"%s{operation}: expected the managed struct reference to address a whole box, which is what `RuntimeHelpers.GetRawData` produces, but got %O{other}"

            match (ManagedHeap.get box state.ManagedHeap).Contents with
            | boxed when boxed.Declared = typeHandle -> ()
            | boxed ->
                failwith
                    $"%s{operation}: expected the managed struct reference to address a box of %O{typeHandle}, which is the type the stub was minted for, but it holds a %O{boxed.Declared}"

            let plan = typePlan
            checkInsideImage plan
            let steps = Array.ofList plan.Steps

            let homeOf (step : StructMarshalStep) : ManagedPointerSource =
                ManagedPointerSource.Byref
                    {
                        Root = ByrefRoot.HeapValue box
                        Projections = [ ByrefProjection.Field step.Placement.Field.Id ]
                    }

            let rec unmarshalFrom (index : int) (state : IlMachineState) : ExecutionResult =
                if index = steps.Length then
                    finish state
                else

                let step = steps.[index]
                let native = addressOf step.Placement.NativeOffset state

                match step.Kind with
                | StructMarshalFieldKind.CopyBytes ->
                    // CoreCLR's copy marshaler is an `ldobj` and `stobj` of the field's own type,
                    // so read as that type rather than as the plan's value, which the Marshal
                    // direction unwraps (an `IntPtr` field's step holds a bare native int), and
                    // coerce to it as `stobj` does. The coercion is not redundant: over a pointer
                    // cell with provenance, `readManagedByrefAs` hands back the bare cell whatever
                    // the template, and storing that would leave the field of type `IntPtr`
                    // holding something that is not one.
                    let template = CliType.ZeroLike step.Placement.Field.Contents

                    let value =
                        IlMachineState.readManagedByrefAs
                            baseClassTypes
                            state
                            template
                            (ManagedPointerSource.requireAddressed native)
                        |> EvalStackValue.ofCliType
                        |> EvalStackValue.toCliTypeCoerced template

                    let state =
                        IlMachineState.writeManagedByrefWithBase
                            baseClassTypes
                            state
                            (ManagedPointerSource.requireAddressed (homeOf step))
                            value

                    unmarshalFrom (index + 1) state
                | StructMarshalFieldKind.OADate ->
                    let oaDate =
                        IlMachineState.readManagedByrefAs
                            baseClassTypes
                            state
                            (CliType.Numeric (CliNumericType.Float64 0.0))
                            (ManagedPointerSource.requireAddressed native)

                    let state, convertToManaged =
                        stubHelperMethod
                            operation
                            "DateMarshaler"
                            "ConvertToManaged"
                            1
                            loggerFactory
                            baseClassTypes
                            state

                    state
                    |> pushInt32 (index + 1)
                    |> IlMachineState.pushToEvalStack' (EvalStackValue.ManagedPointer (homeOf step)) thread
                    |> IlMachineState.pushToEvalStack oaDate thread
                    |> callGuest convertToManaged
                | StructMarshalFieldKind.WinBool
                | StructMarshalFieldKind.CBool ->
                    let isTrue =
                        match step.Kind, readNativeScalar step native state with
                        | StructMarshalFieldKind.WinBool, CliType.Numeric (CliNumericType.Int32 v) -> v <> 0
                        | StructMarshalFieldKind.CBool, CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim v)) ->
                            v <> 0uy
                        | _, other ->
                            failwith
                                $"%s{operation}: unmarshalling field %s{step.Placement.Field.Name} of %O{typeHandle}, the native bool read back as %O{other}"

                    IlMachineState.writeManagedByrefWithBase
                        baseClassTypes
                        state
                        (ManagedPointerSource.requireAddressed (homeOf step))
                        (CliType.ofBool isTrue)
                    |> unmarshalFrom (index + 1)
                | StructMarshalFieldKind.AnsiChar _ ->
                    let nativeByte = readNativeScalar step native state

                    let state, convertToManaged =
                        stubHelperMethod
                            operation
                            "AnsiCharMarshaler"
                            "ConvertToManaged"
                            1
                            loggerFactory
                            baseClassTypes
                            state

                    state
                    |> pushInt32 (index + 1)
                    |> IlMachineState.pushToEvalStack nativeByte thread
                    |> callGuest convertToManaged
                | StructMarshalFieldKind.FixedAnsiString (length, _, _) ->
                    let state, convertToManaged =
                        stubHelperMethod
                            operation
                            "CSTRMarshaler"
                            "ConvertFixedToManaged"
                            2
                            loggerFactory
                            baseClassTypes
                            state

                    state
                    |> pushInt32 (index + 1)
                    |> pushNativeAddress native
                    |> pushInt32 length
                    |> callGuest convertToManaged
                | StructMarshalFieldKind.FixedUtf16String length ->
                    let state, convertToManaged =
                        stubHelperMethod
                            operation
                            "FixedWSTRMarshaler"
                            "ConvertToManaged"
                            2
                            loggerFactory
                            baseClassTypes
                            state

                    state
                    |> pushInt32 (index + 1)
                    |> pushNativeAddress native
                    |> pushInt32 length
                    |> callGuest convertToManaged
                | StructMarshalFieldKind.AnsiStringPointer _
                | StructMarshalFieldKind.Utf16StringPointer
                | StructMarshalFieldKind.Utf8StringPointer ->
                    let nativeString = readNativeScalar step native state

                    let state, convertToManaged =
                        match step.Kind with
                        | StructMarshalFieldKind.Utf8StringPointer ->
                            utf8StringMarshallerMethod operation "ConvertToManaged" loggerFactory baseClassTypes state
                        | StructMarshalFieldKind.Utf16StringPointer ->
                            // CoreCLR emits this method's body inline: null for a null pointer, and
                            // otherwise `new string (char*)`.
                            marshalMethod operation "PtrToStringUni" loggerFactory baseClassTypes state
                        | _ ->
                            stubHelperMethod
                                operation
                                "CSTRMarshaler"
                                "ConvertToManaged"
                                1
                                loggerFactory
                                baseClassTypes
                                state

                    state
                    |> pushInt32 (index + 1)
                    |> IlMachineState.pushToEvalStack nativeString thread
                    |> callGuest convertToManaged

            let frame = IlMachineState.getFrame thread frameId state

            match frame.EvaluationStack.Values with
            | [ EvalStackValue.Int64 _
                EvalStackValue.ManagedPointer home
                EvalStackValue.Int32 (Int32Source.Verbatim k) ] ->
                let inProgress =
                    if 0 < k && k <= steps.Length then
                        Some steps.[k - 1]
                    else
                        None

                match inProgress with
                | Some step when step.Kind = StructMarshalFieldKind.OADate && home = homeOf step -> ()
                | _ ->
                    failwith
                        $"%s{operation}: unmarshalling %O{typeHandle}, found a tick count for field %d{k - 1} addressed at %O{home}, which is not the home of a DateTime field of that index"

                let state, ctor = dateTimeTicksCtor operation loggerFactory baseClassTypes state
                callGuest ctor state
            | [ converted ; EvalStackValue.Int32 (Int32Source.Verbatim k) ] ->
                let step =
                    if 0 < k && k <= steps.Length then
                        Some steps.[k - 1]
                    else
                        None

                let convertedField =
                    match step, converted with
                    | Some step, EvalStackValue.Int32 _ ->
                        match step.Kind with
                        | StructMarshalFieldKind.AnsiChar _ -> Some (step, CliType.Char (0uy, 0uy))
                        | _ -> None
                    | Some step, EvalStackValue.ObjectRef _ ->
                        match step.Kind with
                        | StructMarshalFieldKind.FixedAnsiString _
                        | StructMarshalFieldKind.FixedUtf16String _ -> Some (step, CliType.ObjectRef None)
                        | kind when kind.AllocatesNativeMemory -> Some (step, CliType.ObjectRef None)
                        | _ -> None
                    // Only a string that was a null pointer comes back null.
                    | Some step, EvalStackValue.NullObjectRef when step.Kind.AllocatesNativeMemory ->
                        Some (step, CliType.ObjectRef None)
                    | _, _ -> None

                match convertedField with
                | Some (step, template) ->
                    let _, state = IlMachineState.popEvalStack thread state
                    let _, state = IlMachineState.popEvalStack thread state
                    let value = EvalStackValue.toCliTypeCoerced template converted

                    IlMachineState.writeManagedByrefWithBase
                        baseClassTypes
                        state
                        (ManagedPointerSource.requireAddressed (homeOf step))
                        value
                    |> unmarshalFrom k
                | _ ->
                    failwith
                        $"%s{operation}: unmarshalling %O{typeHandle}, found a converted value %O{converted} for field %d{k - 1}, which no conversion of that field produces"
            | stack ->

            let resumeAt, state =
                match stack with
                | [] -> 0, state
                | [ EvalStackValue.Int32 (Int32Source.Verbatim k) ] when 0 < k && k <= steps.Length ->
                    let _, state = IlMachineState.popEvalStack thread state
                    k, state
                | other ->
                    failwith
                        $"%s{operation}: unmarshalling %O{typeHandle}, expected this frame's evaluation stack to hold the stub's own progress record, but it holds %O{other}"

            unmarshalFrom resumeAt state
        | StructMarshalOperation.Marshal ->

        let completed = completedConversions (IlMachineState.getFrame thread frameId state)
        let completedCount = List.length completed
        let sourceValue = readSource operation baseClassTypes typeHandle managed state

        match sourceValue with
        | CliType.ValueType vt when vt.Declared = typeHandle -> ()
        | other ->
            failwith
                $"%s{operation}: expected the source reference to address a value of type %O{typeHandle}, which is the type the stub was minted for, but read %O{other}"

        let plan = planFor sourceValue

        // .NET 10's stub opens its Marshal stream by zeroing the whole native image
        // (dllimport.cpp:1290, "so we can do a partial cleanup if marshalling fails"), and only
        // then writes fields. We must too, or padding — bytes 12..15 of
        // `{DateTime; int; DateTime}`, say — keeps whatever the guest's buffer held before, which a
        // guest reading the image can see. .NET 11's body leaves that to
        // `StructureMarshaler<T>.ConvertToUnmanaged`, which zeroes the image before calling it and
        // again, through `Free`, if it throws.
        //
        // This runs on *every* pass of the re-executing `calli`, not just the first. Zeroing is
        // idempotent and nothing else can write to the buffer in between, so the repetition costs
        // only time — and it is what makes a throwing conversion agree with CoreCLR. There, a
        // conversion that throws part way lands in the catch trampoline, which branches to the
        // Cleanup stream and re-zeroes (dllimport.cpp:1319); here, the buffer was zeroed on the
        // pass that pushed the conversion and we never write on the pass that throws. Both leave
        // a zeroed image, including when the guest handed us a dirty buffer.
        let state =
            match call.Kind with
            | StubKind.MarshalStub -> clearImage plan state
            | StubKind.StructureMarshalerBody -> state

        // The conversions that allocate native memory go last, though CoreCLR converts in declaration
        // order. If a conversion throws, CoreCLR's Cleanup stream frees what the earlier ones
        // allocated, and nothing here would: this frame has no handler, and the image, which is all
        // that .NET 11's caller could free from, has not been written. Once the first of the
        // allocating ones has begun, none can throw, since `requireConvertible` has refused any
        // string long enough that converting it would.
        let conversions =
            let needsCall =
                plan.Steps
                |> List.filter (fun step ->
                    match step.Kind with
                    | StructMarshalFieldKind.OADate
                    | StructMarshalFieldKind.AnsiChar _
                    | StructMarshalFieldKind.FixedAnsiString _
                    | StructMarshalFieldKind.FixedUtf16String _
                    | StructMarshalFieldKind.AnsiStringPointer _
                    | StructMarshalFieldKind.Utf8StringPointer -> true
                    // Allocated and copied when the image is written, by which time nothing can throw.
                    | StructMarshalFieldKind.Utf16StringPointer
                    | StructMarshalFieldKind.CopyBytes
                    | StructMarshalFieldKind.WinBool
                    | StructMarshalFieldKind.CBool -> false
                )

            let allocating, others =
                needsCall |> List.partition (fun step -> step.Kind.AllocatesNativeMemory)

            others @ allocating

        let stringContents (step : StructMarshalStep) (addr : ManagedHeapAddress) : string =
            match ManagedHeap.getStringContents addr state.ManagedHeap with
            | Some contents -> contents
            | None ->
                failwith
                    $"%s{operation}: field %s{step.Placement.Field.Name} of %O{typeHandle} marshals as a string, but the object at %O{addr} has no string contents"

        /// Refuse a string for which a conversion that allocates might throw. The ANSI one first
        /// converts into a managed array of three bytes a character, with room for one more
        /// character. The UTF-8 one allocates no more than that, so the same limit is enough for it.
        let requireConvertible (step : StructMarshalStep) : unit =
            match step.Kind, step.Value with
            | (StructMarshalFieldKind.AnsiStringPointer _ | StructMarshalFieldKind.Utf8StringPointer),
              CliType.ObjectRef (Some addr) ->
                let contents = stringContents step addr

                if 3L * (int64 contents.Length + 1L) > int64 SzArrayAllocation.maxLength then
                    failwith
                        $"TODO: %s{operation}: field %s{step.Placement.Field.Name} of %O{typeHandle} is a string of %d{contents.Length} characters, and converting one that long can throw; PawPrint does not yet free the native strings already allocated when a conversion throws"
            | _ -> ()

        plan.Steps |> List.iter requireConvertible

        if completedCount > List.length conversions then
            failwith
                $"%s{operation}: %d{completedCount} conversion result(s) are on the evaluation stack but type %O{typeHandle} has only %d{List.length conversions} conversion field(s)"

        if completedCount < List.length conversions then
            // Convert the next field by calling the guest's own marshaller. We do not return this
            // frame, so the dispatch loop runs the callee and then re-enters us with its result on
            // our evaluation stack.
            let next = conversions.[completedCount]

            // A fixed string's helper writes through a pointer, which in CoreCLR is into the image.
            // Here it writes to zeroed memory of the stub's own, copied into the image once every
            // conversion has completed. So a helper that throws after writing part of the string
            // leaves the image zeroed, as CoreCLR's Cleanup stream does.
            let pushScratch (state : IlMachineState) : ManagedPointerSource * IlMachineState =
                let scratch, state =
                    IlMachineState.allocateStackMemory
                        thread
                        MemoryBlockInitialization.ZeroInitialized
                        next.Placement.NativeSize.Size
                        state

                scratch, pushNativeAddress scratch state

            /// The flags `CSTRMarshaler`'s conversions to native take (ilmarshalers.cpp:2028).
            let ansiFlags (bestFit : bool) (throwOnUnmappableChar : bool) : int =
                (if bestFit then 1 else 0) ||| (if throwOnUnmappableChar then 1 <<< 8 else 0)

            match next.Kind with
            | StructMarshalFieldKind.OADate ->
                let state, convertToNative =
                    stubHelperMethod operation "DateMarshaler" "ConvertToNative" 1 loggerFactory baseClassTypes state

                state
                |> IlMachineState.pushToEvalStack next.Value thread
                |> callGuest convertToNative
            | StructMarshalFieldKind.AnsiChar (bestFit, throwOnUnmappableChar) ->
                let state, convertToNative =
                    stubHelperMethod
                        operation
                        "AnsiCharMarshaler"
                        "ConvertToNative"
                        3
                        loggerFactory
                        baseClassTypes
                        state

                state
                |> IlMachineState.pushToEvalStack next.Value thread
                |> IlMachineState.pushToEvalStack (CliType.ofBool bestFit) thread
                |> IlMachineState.pushToEvalStack (CliType.ofBool throwOnUnmappableChar) thread
                |> callGuest convertToNative
            | StructMarshalFieldKind.FixedAnsiString (length, bestFit, throwOnUnmappableChar) ->
                let state, convertToNative =
                    stubHelperMethod
                        operation
                        "CSTRMarshaler"
                        "ConvertFixedToNative"
                        4
                        loggerFactory
                        baseClassTypes
                        state

                let scratch, state = pushScratch state

                state
                |> pushInt32 (ansiFlags bestFit throwOnUnmappableChar)
                |> IlMachineState.pushToEvalStack next.Value thread
                |> pushNativeAddress scratch
                |> pushInt32 length
                |> callGuest convertToNative
            | StructMarshalFieldKind.FixedUtf16String length ->
                let state, convertToNative =
                    stubHelperMethod
                        operation
                        "FixedWSTRMarshaler"
                        "ConvertToNative"
                        3
                        loggerFactory
                        baseClassTypes
                        state

                let scratch, state = pushScratch state

                state
                |> IlMachineState.pushToEvalStack next.Value thread
                |> pushNativeAddress scratch
                |> pushInt32 length
                |> callGuest convertToNative
            | StructMarshalFieldKind.AnsiStringPointer (bestFit, throwOnUnmappableChar) ->
                let state, convertToNative =
                    stubHelperMethod operation "CSTRMarshaler" "ConvertToNative" 3 loggerFactory baseClassTypes state

                // The null is the caller's buffer, of which a field has none, so the helper allocates.
                state
                |> pushInt32 (ansiFlags bestFit throwOnUnmappableChar)
                |> IlMachineState.pushToEvalStack next.Value thread
                |> pushNativeAddress ManagedPointerSource.Null
                |> callGuest convertToNative
            | StructMarshalFieldKind.Utf8StringPointer ->
                let state, convertToNative =
                    utf8StringMarshallerMethod operation "ConvertToUnmanaged" loggerFactory baseClassTypes state

                state
                |> IlMachineState.pushToEvalStack next.Value thread
                |> callGuest convertToNative
            | StructMarshalFieldKind.Utf16StringPointer
            | StructMarshalFieldKind.CopyBytes
            | StructMarshalFieldKind.WinBool
            | StructMarshalFieldKind.CBool ->
                failwith $"unreachable: %O{next.Kind} is not a conversion kind, but was filtered in as one"
        else

        // Every conversion has completed. Only now do we touch the destination with real values,
        // so a retry can never have observed a partially-written image.
        checkInsideImage plan

        let conversionResults = List.zip conversions completed

        let conversionResult (step : StructMarshalStep) : EvalStackValue =
            conversionResults
            |> List.tryPick (fun (converted, result) ->
                if converted.Placement.Field.Id = step.Placement.Field.Id then
                    Some result
                else
                    None
            )
            |> Option.defaultWith (fun () ->
                failwith $"%s{operation}: no conversion was made for field %s{step.Placement.Field.Name}"
            )

        let managedBool (step : StructMarshalStep) : bool =
            match step.Value with
            | CliType.Bool b -> b <> 0uy
            | other ->
                failwith $"%s{operation}: field %s{step.Placement.Field.Name} marshals as a bool, but holds %O{other}"

        let writeStep (step : StructMarshalStep) (state : IlMachineState) : IlMachineState =
            let writeValue (value : CliType) : IlMachineState =
                writeAt step.Placement.NativeOffset value state

            match step.Kind with
            | StructMarshalFieldKind.CopyBytes -> writeValue step.Value
            | StructMarshalFieldKind.WinBool ->
                writeValue (CliType.Numeric (CliNumericType.Int32 (if managedBool step then 1 else 0)))
            | StructMarshalFieldKind.CBool ->
                CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim (if managedBool step then 1uy else 0uy)))
                |> writeValue
            | StructMarshalFieldKind.OADate ->
                match conversionResult step with
                | EvalStackValue.Float (EvalStackFloat.Double f) ->
                    writeValue (CliType.Numeric (CliNumericType.Float64 f))
                | other ->
                    failwith
                        $"%s{operation}: expected DateMarshaler.ConvertToNative's double for field %s{step.Placement.Field.Name}, found %O{other}"
            | StructMarshalFieldKind.AnsiChar _ ->
                match conversionResult step with
                | EvalStackValue.Int32 (Int32Source.Verbatim b) when 0 <= b && b <= 255 ->
                    writeValue (CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim (byte b))))
                | other ->
                    failwith
                        $"%s{operation}: expected AnsiCharMarshaler.ConvertToNative's byte for field %s{step.Placement.Field.Name}, found %O{other}"
            | StructMarshalFieldKind.FixedAnsiString _
            | StructMarshalFieldKind.FixedUtf16String _ ->
                let scratch =
                    managedPointerOf
                        operation
                        $"the converted string for field %s{step.Placement.Field.Name}"
                        (conversionResult step)

                CellAwareMemOps.copy
                    baseClassTypes
                    operation
                    CellAwareCopyPolicy.CpblkForward
                    state
                    (addressOf step.Placement.NativeOffset state)
                    scratch
                    step.Placement.NativeSize.Size
            | StructMarshalFieldKind.AnsiStringPointer _
            | StructMarshalFieldKind.Utf8StringPointer ->
                match conversionResult step with
                | EvalStackValue.NativeInt _
                | EvalStackValue.ManagedPointer _ as nativeString ->
                    nativeString
                    |> EvalStackValue.toCliTypeCoerced (
                        CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L))
                    )
                    |> writeValue
                | other ->
                    failwith
                        $"%s{operation}: expected the address of the native string for field %s{step.Placement.Field.Name}, found %O{other}"
            | StructMarshalFieldKind.Utf16StringPointer ->
                match step.Value with
                | CliType.ObjectRef (Some addr) ->
                    // The characters and the one after them, which is not always a zero terminator:
                    // unsafe code can have overwritten it, and CoreCLR copies what is there.
                    let byteCount = Checked.(*) 2 ((stringContents step addr).Length + 1)

                    // CoreCLR calls `Marshal.AllocCoTaskMem`, which off Windows is `malloc`.
                    let native, state =
                        IlMachineState.allocateNativeMemory
                            MemoryBlockInitialization.Uninitialized
                            NativeBlockAlignment.malloc
                            byteCount
                            state

                    let characters =
                        ManagedPointerSource.Byref
                            {
                                Root = ByrefRoot.StringCharAt (addr, 0)
                                Projections = []
                            }

                    CellAwareMemOps.copy
                        baseClassTypes
                        operation
                        CellAwareCopyPolicy.CpblkForward
                        state
                        native
                        characters
                        byteCount
                    |> writeAt
                        step.Placement.NativeOffset
                        (EvalStackValue.ManagedPointer native
                         |> EvalStackValue.toCliTypeCoerced (
                             CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L))
                         ))
                | CliType.ObjectRef None ->
                    writeValue (CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L)))
                | other ->
                    failwith
                        $"%s{operation}: field %s{step.Placement.Field.Name} marshals as a string, but holds %O{other}"

        let state = writeImage plan writeStep state

        // The conversion results are this frame's scratch state and must go before it returns.
        let mutable state = state

        for _ in 1..completedCount do
            let _, next = IlMachineState.popEvalStack thread state
            state <- next

        finish state
