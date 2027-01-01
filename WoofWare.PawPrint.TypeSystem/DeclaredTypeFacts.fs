namespace WoofWare.PawPrint

open System.Runtime.InteropServices

/// <summary>
/// The facts about a declaring type that <c>CliValueType</c> construction needs: how its fields are
/// placed, how its strings marshal, and whether it is a CLR enum.
/// </summary>
/// <remarks>
/// <para>
/// These are bundled rather than passed individually because they all come from the same
/// <c>TypeInfo</c>, and every construction site needs all of them. Deriving them separately at each
/// site invites the sites to disagree: <c>TypeLayoutKind.applied</c> needs to know whether the type
/// is a value type, so a site that hard-codes that answer while its sibling computes it has already
/// diverged.
/// </para>
/// <para>
/// <c>IsEnum</c> is the reason this type exists at all. Enum-ness is nominal — the immediate base
/// type is <c>System.Enum</c> — so answering it needs metadata, and
/// <c>CliValueType.ClassifyPrimitiveLike</c> has none: it sees a <c>ConcreteTypeHandle</c> and a
/// field list. Guessing structurally from the CLR-reserved field name <c>value__</c> fails:
/// <c>struct Fake { public int value__; }</c> is legal C# that defeats the
/// guess (issue #996). The question cannot be answered lazily at construction either:
/// <c>IlMachineRuntimeMetadata.isEnumValueType</c> returns an updated machine state because
/// resolving a base type may load an assembly, and <c>CliValueType.OfFields</c> returns a bare
/// value with nowhere to put one. So the answer must be computed by a caller that holds the load
/// context, and handed in.
/// </para>
/// <para>
/// Prefer <c>ofTypeInfo</c> and <c>ofCorelibType</c> to a record literal: they are what make the
/// five facts consistent with each other. A literal cannot be prevented — F#'s <c>private</c> is
/// assembly-scoped — so <c>CliValueType.OfFields</c> additionally asserts that a value claiming
/// <c>IsEnum</c> really has an enum's field shape.
/// </para>
/// </remarks>
type DeclaredTypeFacts =
    {
        /// Whether the type derives from `System.ValueType` (and is not itself `ValueType` or
        /// `Enum`). Reference types reach `CliValueType` too: a heap object's field block is one.
        IsValueType : bool
        /// Whether the type's immediate base is `System.Enum`. False for `System.Enum` itself.
        IsEnum : bool
        /// The alignment CoreCLR stamps on this type *by name*, overriding the one its fields
        /// would imply; `None` for the overwhelming majority of types, whose demand is derived.
        /// See `DeclaredTypeFacts.nominalAlignment`.
        NominalAlignment : int option
        /// Which field-placement algorithm the type's metadata declares, before the promotion
        /// rule that can move a `Sequential` type onto the auto-layout path
        /// (`InstanceFieldPlacement.placeLevel`). Reference types report their declared kind just as
        /// value types do; layout is per-level (issue #994).
        LayoutKind : TypeLayoutKind
        /// The `ClassLayout` table's `Pack`/`Size` for the type, which only `Sequential` and
        /// `Explicit` placement read.
        Layout : Layout
        /// Marshalling string-encoding hint from `TypeAttributes.StringFormatMask`.
        CharSet : CharSet
    }

[<RequireQualifiedAccess>]
module DeclaredTypeFacts =

    /// The alignment CoreCLR stamps on a type by name, if any, when it is compiled for `architecture`.
    ///
    /// Almost every type's alignment demand is derived from its fields, but
    /// `MethodTableBuilder::CheckForSystemTypes` (methodtablebuilder.cpp) overwrites the derived
    /// answer for a handful of corelib types that correspond to fundamental ABI data types, such as
    /// `Int128` (`__int128`) and `Vector128<T>` (`__m128`). Their fields are `ulong`s, which would
    /// imply 8.
    ///
    /// Two things about that function matter:
    ///
    /// * it runs only when `GetModule()->IsSystem()`, so a guest assembly defining its own
    ///   `System.Int128` gets an ordinary struct;
    /// * it runs *after* the type's own size has been computed and does not recompute it, so this
    ///   changes what a *container* must do, not the type's own size.
    let nominalAlignment
        (architecture : NativeArchitecture)
        (bct : BaseClassTypes<DumpedAssembly>)
        (ti : TypeInfo<'generic, 'field>)
        : int option
        =
        if ti.AssemblyFullName <> bct.Corelib.DefinitionFullName then
            None
        else

        match ti.Namespace, ti.Name with
        | "System", ("Int128" | "UInt128") -> Some 16
        // .NET 11 and later.
        | "System.Numerics", "Decimal128" -> Some 16
        | "System.Runtime.Intrinsics", "Vector64`1" -> Some 8
        | "System.Runtime.Intrinsics", "Vector128`1" -> Some 16
        | "System.Runtime.Intrinsics", "Vector256`1" ->
            match architecture with
            | NativeArchitecture.X64 -> Some 32
            | NativeArchitecture.Arm64 -> Some 16
        | "System.Runtime.Intrinsics", "Vector512`1" ->
            match architecture with
            | NativeArchitecture.X64 -> Some 64
            | NativeArchitecture.Arm64 -> Some 16
        | _ -> None

    /// Derive every fact from one `TypeInfo`, given a load context that can resolve its base chain.
    ///
    /// The base walk is the same one `LoadedTypeInfo.isValueType` performs, and every call site
    /// that reaches here was already performing it, so this adds no new failure mode: a base type
    /// naming an assembly that is not loaded fails here exactly as it already failed there.
    ///
    /// Fails for an enum that PawPrint does not support (`EnumDefinition.trySupportedPrimitive`).
    let ofTypeInfo
        (bct : BaseClassTypes<DumpedAssembly>)
        (assemblies : LoadedAssemblies)
        (ti : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        : DeclaredTypeFacts
        =
        let isValueType = LoadedTypeInfo.isValueType bct assemblies ti

        let isEnum =
            match EnumDefinition.trySupportedPrimitive bct assemblies ti with
            | Ok underlying -> underlying.IsSome
            | Error failure -> failwith $"refusing to lay out an enum: %s{TypeBindingFailure.describe failure}"

        {
            IsValueType = isValueType
            IsEnum = isEnum
            NominalAlignment = nominalAlignment assemblies.NativeRuntime.Architecture bct ti
            LayoutKind = TypeLayoutKind.ofTypeAttributes ti.TypeAttributes
            Layout = ti.Layout
            CharSet = CharSetMetadata.ofTypeAttributes ti.TypeAttributes
        }

    /// Derive every fact for a type defined in corelib, without a load context.
    ///
    /// The handle registries build fixed BCL types (`RuntimeType`, `RuntimeFieldHandle`,
    /// `IntPtr`, ...) at sites that hold `BaseClassTypes` but no `LoadedAssemblies`. Corelib
    /// references no other assembly, so a corelib type's entire base chain is inside corelib and a
    /// one-assembly load context answers every question `ofTypeInfo` asks. The assertion is what
    /// keeps that reasoning true: pass a non-corelib type and this fails loudly rather than
    /// silently walking a base chain it cannot resolve.
    let ofCorelibType
        (bct : BaseClassTypes<DumpedAssembly>)
        (ti : TypeInfo<GenericParamFromMetadata, TypeDefn>)
        : DeclaredTypeFacts
        =
        if ti.AssemblyFullName <> bct.Corelib.DefinitionFullName then
            failwith
                $"DeclaredTypeFacts.ofCorelibType: %s{ti.Namespace}.%s{ti.Name} is defined in %s{ti.AssemblyFullName}, not in corelib (%s{bct.Corelib.DefinitionFullName}); its base chain may leave corelib, so it needs a full load context via ofTypeInfo"

        ofTypeInfo bct (LoadedAssemblies.ofAssemblies (NativeRuntimeMachine.ofCoreLib bct.Corelib) [ bct.Corelib ]) ti
