namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PawPrint.Test.EmitScopeGen

/// `EmitScopeExtension.violations`, judged by what the two scopes' images read back: the check must
/// pass exactly the replacements under which nothing the runtime has read from the earlier image
/// changes.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestEmitScopeExtension =

    let private created (scope : EmitScope) (choices : int list) : ImmutableHashSet<TypeDefRid> =
        let count = (EmitScope.typeDefs scope).Count

        choices
        |> Seq.map (fun c -> TypeDefRid (c % count + 1))
        |> ImmutableHashSet.CreateRange

    let private rowNumber (handle : EntityHandle) : int = MetadataTokens.GetRowNumber handle

    /// An owner's custom attributes as the image holds them, in RID order: each row's RID, which is its token, its
    /// constructor and its blob.
    let private attributesView (reader : MetadataReader) (owner : EntityHandle) =
        [
            for handle in CustomAttribute.ofOwnerInRidOrder reader owner do
                let row = reader.GetCustomAttribute handle

                yield
                    rowNumber (CustomAttributeHandle.op_Implicit handle),
                    token row.Constructor,
                    List.ofArray (reader.GetBlobBytes row.Value)
        ]

    /// A type's or method's generic parameters as the image holds them: each row's RID, which is its
    /// token, its columns, and its constraints, each constraint row's RID and the type it names.
    let private genericParamsView
        (reader : MetadataReader)
        (index : GenericParamOwnerIndex)
        (owner : GenericParamOwner)
        =
        let parameters = GenericParamOwnerIndex.parametersOf reader owner index

        [
            for p in parameters do
                let row = reader.GetGenericParameter p

                let constraints =
                    [
                        for c in row.GetConstraints () do
                            yield
                                rowNumber (GenericParameterConstraintHandle.op_Implicit c),
                                token (reader.GetGenericParameterConstraint c).Type
                    ]

                yield
                    rowNumber (GenericParameterHandle.op_Implicit p),
                    row.Index,
                    row.Attributes,
                    row.Name,
                    constraints,
                    attributesView reader (GenericParameterHandle.op_Implicit p)
        ]

    /// Everything a created type's `MethodTable` is built from, and what its methods run: its parent, its flags, its
    /// custom attributes and its members', the constants of its fields, parameters and properties, its
    /// generic parameters, its methods with their flags, implementation flags, parameters, generic parameters
    /// and bodies, and its fields, as handles into the image, with each member's flags, and its interface
    /// implementations and method impls in table order; and its properties and events, each with its
    /// accessors in table order. The interface, method impl and accessor tables are sorted, so their RIDs
    /// move as rows of lower classes, properties or events are added; the runtime keeps no handle into
    /// them, only what each row names.
    let private typeView (pe : PEReader) (reader : MetadataReader) (typeDef : TypeDefRid) =
        let handle = MetadataTokens.TypeDefinitionHandle typeDef.Rid
        let definition = reader.GetTypeDefinition handle

        let genericParamOwners =
            match GenericParamOwnerIndex.ofReader reader with
            | Ok index -> index
            | Error error -> failwith $"the image's generic parameters are misnumbered: %A{error}"

        let methods =
            [
                for m in definition.GetMethods () do
                    let parameters =
                        [
                            for p in (reader.GetMethodDefinition m).GetParameters () do
                                let rid = rowNumber (ParameterHandle.op_Implicit p)

                                yield
                                    rid,
                                    (reader.GetParameter p).Attributes,
                                    attributesView reader (ParameterHandle.op_Implicit p),
                                    imageConstant reader (HasConstant.Param (ParamRid rid))
                        ]

                    // A body moves as bodies before it are filled in, so it is compared by content.
                    let body =
                        match (reader.GetMethodDefinition m).RelativeVirtualAddress with
                        | 0 -> None
                        | rva ->
                            let block = System.Reflection.Metadata.PEReaderExtensions.GetMethodBody (pe, rva)

                            Some (
                                List.ofArray (block.GetILBytes ()),
                                block.MaxStack,
                                block.LocalVariablesInitialized,
                                token (StandaloneSignatureHandle.op_Implicit block.LocalSignature)
                            )

                    yield
                        rowNumber (MethodDefinitionHandle.op_Implicit m),
                        (reader.GetMethodDefinition m).Attributes,
                        (reader.GetMethodDefinition m).ImplAttributes,
                        parameters,
                        genericParamsView reader genericParamOwners (GenericParamOwner.MethodDef m),
                        body,
                        attributesView reader (MethodDefinitionHandle.op_Implicit m)
            ]

        let fields =
            [
                for f in definition.GetFields () do
                    let rid = rowNumber (FieldDefinitionHandle.op_Implicit f)

                    yield
                        rid,
                        (reader.GetFieldDefinition f).Attributes,
                        attributesView reader (FieldDefinitionHandle.op_Implicit f),
                        imageConstant reader (HasConstant.Field (FieldRid rid))
            ]

        let interfaces =
            [
                for i in definition.GetInterfaceImplementations () do
                    yield token (reader.GetInterfaceImplementation i).Interface
            ]

        let impls =
            [
                for i in definition.GetMethodImplementations () do
                    let row = reader.GetMethodImplementation i
                    yield token row.MethodBody, token row.MethodDeclaration
            ]

        let semantics = methodSemanticsRows pe reader

        let properties =
            [
                for p in definition.GetProperties () do
                    let rid = rowNumber (PropertyDefinitionHandle.op_Implicit p)
                    let association = (rid <<< 1) ||| 1

                    yield
                        rid,
                        (reader.GetPropertyDefinition p).Attributes,
                        attributesView reader (PropertyDefinitionHandle.op_Implicit p),
                        imageConstant reader (HasConstant.Property (PropertyRid rid)),
                        semantics
                        |> List.filter (fun (_, _, a) -> a = association)
                        |> List.map (fun (s, m, _) -> s, m)
            ]

        let events =
            [
                for e in definition.GetEvents () do
                    let rid = rowNumber (EventDefinitionHandle.op_Implicit e)
                    let association = rid <<< 1

                    yield
                        rid,
                        (reader.GetEventDefinition e).Attributes,
                        attributesView reader (EventDefinitionHandle.op_Implicit e),
                        semantics
                        |> List.filter (fun (_, _, a) -> a = association)
                        |> List.map (fun (s, m, _) -> s, m)
            ]

        token definition.BaseType,
        definition.Attributes,
        attributesView reader (TypeDefinitionHandle.op_Implicit handle),
        genericParamsView reader genericParamOwners (GenericParamOwner.TypeDef handle),
        methods,
        fields,
        interfaces,
        impls,
        properties,
        events

    let private createdTypeNamed (violation : EmitScopeExtensionViolation) : TypeDefRid option =
        match violation with
        | EmitScopeExtensionViolation.AddedToCreatedType (_, _, createdType)
        | EmitScopeExtensionViolation.FilledInCreatedType (_, _, createdType) -> Some createdType
        | EmitScopeExtensionViolation.RowChanged _
        | EmitScopeExtensionViolation.HeapEntryChanged _ -> None

    [<Test>]
    let ``a scope extends itself`` () : unit =
        let property (scope : EmitScope) (choices : int list) : unit =
            EmitScopeExtension.violations (created scope choices) scope scope
            |> shouldEqual []

        Check.One (
            Config.QuickThrowOnFailure.WithMaxTest 100,
            Prop.forAll
                (Arb.fromGen (Gen.zip genScope (Gen.listOf choice |> Gen.map List.ofSeq)))
                (fun (scope, choices) -> property scope choices)
        )

    /// What one extension of a scope did to its created types.
    [<RequireQualifiedAccess>]
    type private ExtensionOutcome =
        /// The extension changed no created type.
        | Unchanged
        /// The extension changed some created type.
        | Changed
        /// A violation: a row added to a created type.
        | Added
        /// A violation: a column of a created type's row filled in.
        | Filled

    [<Test>]
    let ``appending to a scope is refused exactly for the created types it changes`` () : unit =
        let property
            (cover : ExtensionOutcome -> unit)
            (mvid : Guid)
            (ops : Op list)
            (extra : Op list)
            (choices : int list)
            : unit
            =
            let before = apply mvid ops
            let after = apply mvid (ops @ extra)
            let created = created before choices
            let violations = EmitScopeExtension.violations created before after

            // `after` appends to `before`, or fills in a column of one of its rows, so every row and
            // heap entry of `before` is still there.
            violations |> List.filter (createdTypeNamed >> Option.isNone) |> shouldEqual []

            let beforePe, beforeReader = readImage (EmitScopeImage.write before)
            use _ = beforePe
            let afterPe, afterReader = readImage (EmitScopeImage.write after)
            use _ = afterPe

            let changedTypes =
                created
                |> Seq.filter (fun t -> typeView beforePe beforeReader t <> typeView afterPe afterReader t)
                |> Seq.map (fun t -> t.Rid)
                |> Set.ofSeq

            violations
            |> List.choose createdTypeNamed
            |> List.map (fun t -> t.Rid)
            |> Set.ofList
            |> shouldEqual changedTypes

            if changedTypes.IsEmpty then
                cover ExtensionOutcome.Unchanged
            else
                cover ExtensionOutcome.Changed

            for violation in violations do
                match violation with
                | EmitScopeExtensionViolation.AddedToCreatedType _ -> cover ExtensionOutcome.Added
                | EmitScopeExtensionViolation.FilledInCreatedType _ -> cover ExtensionOutcome.Filled
                | EmitScopeExtensionViolation.RowChanged _
                | EmitScopeExtensionViolation.HeapEntryChanged _ -> ()

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 300)
                (Arb.fromGen (
                    gen {
                        let! mvid = genGuid
                        let! ops = genOps
                        let! extra = genOps
                        // A few created types, so that many extensions change none of them.
                        let! choices = Gen.choose (0, 3) |> Gen.bind (fun n -> Gen.listOfLength n choice)
                        return mvid, ops, extra, List.ofSeq choices
                    }
                ))
                (fun cover (mvid, ops, extra, choices) -> property cover mvid ops extra choices)

        // Both answers, and every reason for refusing, must be common enough to be tested.
        coverage.Count ExtensionOutcome.Unchanged |> shouldBeGreaterThan 30
        coverage.Count ExtensionOutcome.Changed |> shouldBeGreaterThan 30
        coverage.Count ExtensionOutcome.Added |> shouldBeGreaterThan 30
        coverage.Count ExtensionOutcome.Filled |> shouldBeGreaterThan 10

    /// Rows appended for `<Module>`, the lowest TypeDef, sort before every other type's rows in
    /// `InterfaceImpl` and `MethodImpl`, so they move every created type's rows of those tables in the
    /// image while changing nothing about the type.
    [<Test>]
    let ``a created type's rows of a sorted table may move`` () : unit =
        // `cover` is called for a sample that moves a created type's rows.
        let property (cover : unit -> unit) (mvid : Guid) (ops : Op list) (choices : int list) : unit =
            let before = apply mvid ops
            let created = (created before choices).Remove (TypeDefRid 1)

            let after =
                (before, created)
                ||> Seq.fold (fun scope createdType ->
                    let scope =
                        EmitScope.addInterfaceImpl
                            {
                                Class = TypeDefRid 1
                                Interface = TypeDefOrRef.TypeDef createdType
                            }
                            scope

                    if (EmitScope.methodDefs scope).Count = 0 then
                        scope
                    else
                        EmitScope.addMethodImpl
                            {
                                Class = TypeDefRid 1
                                Body = MethodDefOrRef.MethodDef (MethodDefRid 1)
                                Declaration = MethodDefOrRef.MethodDef (MethodDefRid 1)
                            }
                            scope
                )

            EmitScopeExtension.violations created before after |> shouldEqual []

            let beforePe, beforeReader = readImage (EmitScopeImage.write before)
            use _ = beforePe
            let afterPe, afterReader = readImage (EmitScopeImage.write after)
            use _ = afterPe

            for t in created do
                typeView afterPe afterReader t |> shouldEqual (typeView beforePe beforeReader t)

            let movedIn
                (classes : TypeDefRid seq)
                (beforeRids : ImmutableArray<int>)
                (afterRids : ImmutableArray<int>)
                =
                Seq.zip3 classes beforeRids afterRids
                |> Seq.exists (fun (cls, b, a) -> created.Contains cls && b <> a)

            if
                movedIn
                    (EmitScope.interfaceImpls before |> Seq.map (fun row -> row.Class))
                    (EmitScopeImage.interfaceImplRids before)
                    (EmitScopeImage.interfaceImplRids after)
                || movedIn
                    (EmitScope.methodImpls before |> Seq.map (fun row -> row.Class))
                    (EmitScopeImage.methodImplRids before)
                    (EmitScopeImage.methodImplRids after)
            then
                cover ()

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 300)
                (Arb.fromGen (
                    gen {
                        let! mvid = genGuid
                        let! ops = genOps
                        let! choices = Gen.choose (1, 3) |> Gen.bind (fun n -> Gen.listOfLength n choice)
                        return mvid, ops, List.ofSeq choices
                    }
                ))
                (fun cover (mvid, ops, choices) -> property cover mvid ops choices)

        // Most samples must move a created type's rows, or the property barely tests the admission.
        coverage.Count () |> shouldBeGreaterThan 100

    /// What reading `after`'s image where `before`'s was read shows to have changed, each as a
    /// requirement on the violations reported: a category, for counting, and whether the violations
    /// meet it.
    let private differencesSeen
        (before : EmitScope)
        (after : EmitScope)
        : (string * (EmitScopeExtensionViolation list -> bool)) list
        =
        let beforePe, beforeReader = readImage (EmitScopeImage.write before)
        use _ = beforePe
        let afterPe, afterReader = readImage (EmitScopeImage.write after)
        use _ = afterPe

        let has (violation : EmitScopeExtensionViolation) (violations : EmitScopeExtensionViolation list) =
            List.contains violation violations

        // A heap entry reads back differently only if it, or an entry interned before it, changed.
        let heapEntryAtOrBefore (heap : HeapIndex) (entry : int) (violations : EmitScopeExtensionViolation list) =
            violations
            |> List.exists (fun v ->
                match v with
                | EmitScopeExtensionViolation.HeapEntryChanged (h, e) -> h = heap && e <= entry
                | _ -> false
            )

        let reads (f : unit -> 'a) : 'a option =
            try
                Some (f ())
            with _ ->
                None

        [
            // A row reads back differently only if the scope's row at that RID changed. Nothing is
            // created, so what the emitter fills in may differ.
            let afterRows = describeRows afterReader

            for KeyValue ((table, rid), row) in describeRows beforeReader do
                match afterRows.TryFind (table, rid) with
                | Some later when filledIn table row later -> ()
                | later ->
                    if later <> Some row then
                        yield "row", has (EmitScopeExtensionViolation.RowChanged (table, rid))

            for entry, value in Seq.indexed (EmitScope.strings before) do
                let offset = EmitScope.internString value before |> fst

                if
                    reads (fun () -> afterReader.GetString (MetadataTokens.StringHandle offset.Offset))
                    <> Some value
                then
                    yield "string", heapEntryAtOrBefore HeapIndex.String (entry + 1)

            for entry, value in Seq.indexed (EmitScope.blobs before) do
                let offset = EmitScope.internBlob value before |> fst

                let read =
                    reads (fun () ->
                        afterReader.GetBlobBytes (MetadataTokens.BlobHandle offset.Offset)
                        |> List.ofArray
                    )

                if read <> Some (List.ofSeq value) then
                    yield "blob", heapEntryAtOrBefore HeapIndex.Blob (entry + 1)

            for entry, value in Seq.indexed (EmitScope.guids before) do
                if
                    reads (fun () -> afterReader.GetGuid (MetadataTokens.GuidHandle (entry + 1)))
                    <> Some value
                then
                    yield "guid", has (EmitScopeExtensionViolation.HeapEntryChanged (HeapIndex.Guid, entry + 1))

            let assemblyRow (reader : MetadataReader) =
                let a = reader.GetAssemblyDefinition ()

                a.Version,
                a.Flags,
                a.HashAlgorithm,
                MetadataTokens.GetHeapOffset a.PublicKey,
                MetadataTokens.GetHeapOffset a.Name,
                MetadataTokens.GetHeapOffset a.Culture

            if assemblyRow beforeReader <> assemblyRow afterReader then
                yield "assembly", has (EmitScopeExtensionViolation.RowChanged (TableIndex.Assembly, 1))

            // An owner loses its constant only if the scope's Constant rows changed: a row's type and value are filled
            // in, which is admitted while nothing is created, but a row stays with its owner.
            let constantRowChanged (violations : EmitScopeExtensionViolation list) =
                violations
                |> List.exists (fun v ->
                    match v with
                    | EmitScopeExtensionViolation.RowChanged (table, _) -> table = TableIndex.Constant
                    | _ -> false
                )

            for owner in constantOwners before do
                if (imageConstant beforeReader owner).IsSome then
                    let stillOwned =
                        List.contains owner (constantOwners after)
                        && (imageConstant afterReader owner).IsSome

                    if not stillOwned then
                        yield "constant", constantRowChanged

            // A class's rows in a sorted table, in image order, gain rows only at the end, unless the
            // scope's rows of that table changed.
            let rowOfTable (table : TableIndex) (violations : EmitScopeExtensionViolation list) =
                violations
                |> List.exists (fun v ->
                    match v with
                    | EmitScopeExtensionViolation.RowChanged (t, _) -> t = table
                    | _ -> false
                )

            let perClass (reader : MetadataReader) (t : int) =
                let definition = reader.GetTypeDefinition (MetadataTokens.TypeDefinitionHandle t)

                let interfaces =
                    [
                        for i in definition.GetInterfaceImplementations () do
                            yield token (reader.GetInterfaceImplementation i).Interface
                    ]

                let impls =
                    [
                        for i in definition.GetMethodImplementations () do
                            let row = reader.GetMethodImplementation i
                            yield token row.MethodBody, token row.MethodDeclaration
                    ]

                interfaces, impls

            for t in 1 .. min (EmitScope.typeDefs before).Count (EmitScope.typeDefs after).Count do
                let beforeInterfaces, beforeImpls = perClass beforeReader t
                let afterInterfaces, afterImpls = perClass afterReader t

                if List.truncate beforeInterfaces.Length afterInterfaces <> beforeInterfaces then
                    yield "sorted", rowOfTable TableIndex.InterfaceImpl

                if List.truncate beforeImpls.Length afterImpls <> beforeImpls then
                    yield "sorted", rowOfTable TableIndex.MethodImpl
        ]

    [<Test>]
    let ``rewriting a scope's history is refused for everything its image would read back differently`` () : unit =
        let seen = Collections.Generic.Dictionary<string, int> ()

        let property
            (mvid : Guid)
            (otherMvid : Guid option)
            (ops : Op list)
            (index : int)
            (replacement : Op)
            (suffix : int)
            : unit
            =
            if not ops.IsEmpty then
                let i = index % ops.Length
                let before = apply mvid ops
                // The rewritten history, perhaps cut short, and perhaps of another module.
                let rewritten =
                    List.updateAt i replacement ops |> List.truncate (i + 1 + suffix % ops.Length)

                let after = apply (Option.defaultValue mvid otherMvid) rewritten

                let violations = EmitScopeExtension.violations ImmutableHashSet.Empty before after

                for category, met in differencesSeen before after do
                    seen.[category] <-
                        (match seen.TryGetValue category with
                         | true, n -> n
                         | false, _ -> 0)
                        + 1

                    if not (met violations) then
                        failwith $"a %s{category} difference is not among the violations %A{violations}"

                // Nothing is created, so nothing can be added to or filled in a created type.
                violations |> List.choose createdTypeNamed |> shouldEqual []

        Check.One (
            Config.QuickThrowOnFailure.WithMaxTest 300,
            Prop.forAll
                (Arb.fromGen (
                    gen {
                        let! mvid = genGuid
                        let! otherMvid = Gen.frequency [ 3, Gen.constant None ; 1, Gen.map Some genGuid ]
                        let! ops = genOps
                        let! index = choice
                        let! replacement = genOp
                        let! suffix = choice
                        return mvid, otherMvid, ops, index, replacement, suffix
                    }
                ))
                (fun (mvid, otherMvid, ops, index, replacement, suffix) ->
                    property mvid otherMvid ops index replacement suffix
                )
        )

        for category in [ "row" ; "string" ; "blob" ; "guid" ; "sorted" ; "constant" ] do
            let count =
                match seen.TryGetValue category with
                | true, n -> n
                | false, _ -> 0

            if count < 20 then
                failwith $"only %d{count} %s{category} differences were generated; the property barely tests them"

    /// The one way two modules' scopes differ in the `Module` row alone: the empty name is at offset 0,
    /// and `<Module>`, which every scope interns next, is then at the offset the other name has.
    [<Test>]
    let ``a scope of another module is refused`` () : unit =
        let before = EmitScope.create "" Guid.Empty
        let after = EmitScope.create "<Module>" Guid.Empty

        EmitScope.strings after
        |> List.ofSeq
        |> shouldEqual (List.ofSeq (EmitScope.strings before))

        EmitScopeExtension.violations ImmutableHashSet.Empty before after
        |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (TableIndex.Module, 1) ]

    [<Test>]
    let ``a changed row is reported at its RID`` () : unit =
        let scope = apply Guid.Empty []
        let first, scope = EmitScope.internString "First" scope
        let second, scope = EmitScope.internString "Second" scope

        let typeDef (name : StringOffset) : TypeDefRow =
            {
                Flags = Reflection.TypeAttributes.Public
                Name = name
                Namespace = StringOffset 0
                Extends = None
            }

        let before = EmitScope.addTypeDef (typeDef first) scope |> snd
        let after = EmitScope.addTypeDef (typeDef second) scope |> snd

        EmitScopeExtension.violations ImmutableHashSet.Empty before after
        |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (TableIndex.TypeDef, 2) ]

        EmitScopeExtension.violations ImmutableHashSet.Empty before scope
        |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (TableIndex.TypeDef, 2) ]

    [<Test>]
    let ``a changed method body is reported only for a created type`` () : unit =
        let scope = apply Guid.Empty []
        let name, scope = EmitScope.internString "M" scope

        let signature, scope =
            EmitScope.internBlob (ImmutableArray.Create<byte> [| 0uy ; 0uy ; 1uy |]) scope

        let method (code : byte) : MethodDefRow =
            {
                Owner = TypeDefRid 1
                Body = Some (ImmutableArray.Create<byte> [| 0x06uy ; code |])
                ImplFlags = Reflection.MethodImplAttributes.IL
                Flags = Reflection.MethodAttributes.Public ||| Reflection.MethodAttributes.Static
                Name = name
                Signature = signature
            }

        let before = EmitScope.addMethodDef (method 0x2Auy) scope |> snd
        let same = EmitScope.addMethodDef (method 0x2Auy) scope |> snd
        let after = EmitScope.addMethodDef (method 0x00uy) scope |> snd

        EmitScopeExtension.violations ImmutableHashSet.Empty before same
        |> shouldEqual []

        // `SetMethodIL` gives a method its body again when `CreateType` is retried, so a different body
        // is a fill, which only a created type refuses.
        EmitScopeExtension.violations ImmutableHashSet.Empty before after
        |> shouldEqual []

        EmitScopeExtension.violations (ImmutableHashSet.Create (TypeDefRid 1)) before after
        |> shouldEqual
            [
                EmitScopeExtensionViolation.FilledInCreatedType (TableIndex.MethodDef, 1, TypeDefRid 1)
            ]

    [<Test>]
    let ``only a method's implementation flags may be filled in, and only while its type is not created`` () : unit =
        let scope = apply Guid.Empty []
        let name, scope = EmitScope.internString "M" scope

        let signature, scope =
            EmitScope.internBlob (ImmutableArray.Create<byte> [| 0uy ; 0uy ; 1uy |]) scope

        let method (flags : Reflection.MethodAttributes) : MethodDefRow =
            {
                Owner = TypeDefRid 1
                Body = None
                ImplFlags = Reflection.MethodImplAttributes.IL
                Flags = flags
                Name = name
                Signature = signature
            }

        let publicStatic =
            Reflection.MethodAttributes.Public ||| Reflection.MethodAttributes.Static

        let privateStatic =
            Reflection.MethodAttributes.Private ||| Reflection.MethodAttributes.Static

        let before = EmitScope.addMethodDef (method publicStatic) scope |> snd

        let fill (scope : EmitScope) =
            EmitScope.setMethodImplFlags (MethodDefRid 1) Reflection.MethodImplAttributes.NoInlining scope

        let filled = fill before
        let reflagged = EmitScope.addMethodDef (method privateStatic) scope |> snd
        let both = fill reflagged
        let created = ImmutableHashSet.Create (TypeDefRid 1)

        EmitScopeExtension.violations ImmutableHashSet.Empty before filled
        |> shouldEqual []

        EmitScopeExtension.violations created before filled
        |> shouldEqual
            [
                EmitScopeExtensionViolation.FilledInCreatedType (TableIndex.MethodDef, 1, TypeDefRid 1)
            ]

        // Any other column is fixed once the row is added, filled in alongside or not.
        for after in [ reflagged ; both ] do
            for createdTypes in [ ImmutableHashSet.Empty ; created ] do
                EmitScopeExtension.violations createdTypes before after
                |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (TableIndex.MethodDef, 1) ]

    [<Test>]
    let ``only a type's parent may be filled in, and only while it is not created`` () : unit =
        let scope = apply Guid.Empty []
        let first, scope = EmitScope.internString "First" scope
        let second, scope = EmitScope.internString "Second" scope

        let typeDef (name : StringOffset) (flags : Reflection.TypeAttributes) : TypeDefRow =
            {
                Flags = flags
                Name = name
                Namespace = StringOffset 0
                Extends = None
            }

        let firstType, scope =
            EmitScope.addTypeDef (typeDef first Reflection.TypeAttributes.Public) scope

        let before, secondType =
            let secondType, scope =
                EmitScope.addTypeDef (typeDef second Reflection.TypeAttributes.Public) scope

            scope, secondType

        let filled =
            EmitScope.setTypeDefExtends secondType (TypeDefOrRef.TypeDef firstType) before

        let reflagged =
            EmitScope.addTypeDef (typeDef second Reflection.TypeAttributes.Sealed) scope
            |> snd

        let both =
            EmitScope.setTypeDefExtends secondType (TypeDefOrRef.TypeDef firstType) reflagged

        let created = ImmutableHashSet.Create secondType

        EmitScopeExtension.violations ImmutableHashSet.Empty before filled
        |> shouldEqual []

        // Another type's being created does not fix this one's parent.
        EmitScopeExtension.violations (ImmutableHashSet.Create firstType) before filled
        |> shouldEqual []

        EmitScopeExtension.violations created before filled
        |> shouldEqual
            [
                EmitScopeExtensionViolation.FilledInCreatedType (TableIndex.TypeDef, secondType.Rid, secondType)
            ]

        // Any other column is fixed once the row is added, filled in alongside or not.
        for after in [ reflagged ; both ] do
            for createdTypes in [ ImmutableHashSet.Empty ; created ] do
                EmitScopeExtension.violations createdTypes before after
                |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (TableIndex.TypeDef, secondType.Rid) ]

    [<Test>]
    let ``a method's body may be filled in, and only while its type is not created`` () : unit =
        let scope = apply Guid.Empty []
        let name, scope = EmitScope.internString "M" scope

        let signature, scope =
            EmitScope.internBlob (ImmutableArray.Create<byte> [| 0uy ; 0uy ; 1uy |]) scope

        let before =
            EmitScope.addMethodDef
                {
                    Owner = TypeDefRid 1
                    Body = None
                    ImplFlags = Reflection.MethodImplAttributes.IL
                    Flags = Reflection.MethodAttributes.Public ||| Reflection.MethodAttributes.Static
                    Name = name
                    Signature = signature
                }
                scope
            |> snd

        let body (code : byte) =
            ImmutableArray.Create<byte> [| 0x06uy ; code |]

        let filled = EmitScope.setMethodBody (MethodDefRid 1) (body 0x2Auy) before
        let created = ImmutableHashSet.Create (TypeDefRid 1)

        EmitScopeExtension.violations ImmutableHashSet.Empty before filled
        |> shouldEqual []

        EmitScopeExtension.violations created before filled
        |> shouldEqual
            [
                EmitScopeExtensionViolation.FilledInCreatedType (TableIndex.MethodDef, 1, TypeDefRid 1)
            ]

        // A `CreateType` retried after failing partway gives a method its body again.
        let refilled = EmitScope.setMethodBody (MethodDefRid 1) (body 0x00uy) filled

        EmitScopeExtension.violations ImmutableHashSet.Empty filled refilled
        |> shouldEqual []

        EmitScopeExtension.violations created filled refilled
        |> shouldEqual
            [
                EmitScopeExtensionViolation.FilledInCreatedType (TableIndex.MethodDef, 1, TypeDefRid 1)
            ]

    /// A scope with a type, `Owner` (TypeDef 2, coded index 4), two methods of it (MethodDef 1 and 2,
    /// coded indexes 3 and 5), and one generic parameter of the type with these flags; and a second
    /// parameter of the type, and a first of MethodDef 2, either of which the scope admits next.
    let private withGenericParam
        (flags : Reflection.GenericParameterAttributes)
        (constraints : TypeDefOrRef list)
        : EmitScope * GenericParamRow * GenericParamRow
        =
        let scope = apply Guid.Empty []
        let name, scope = EmitScope.internString "Owner" scope

        let owner, scope =
            EmitScope.addTypeDef
                {
                    Flags = Reflection.TypeAttributes.Public
                    Name = name
                    Namespace = StringOffset 0
                    Extends = None
                }
                scope

        let signature, scope =
            EmitScope.internBlob (ImmutableArray.Create<byte> [| 0uy ; 0uy ; 1uy |]) scope

        let method : MethodDefRow =
            {
                Owner = owner
                Body = None
                ImplFlags = Reflection.MethodImplAttributes.IL
                Flags = Reflection.MethodAttributes.Public ||| Reflection.MethodAttributes.Static
                Name = name
                Signature = signature
            }

        let _, scope = EmitScope.addMethodDef method scope
        let second, scope = EmitScope.addMethodDef method scope

        let parameter (owner : TypeOrMethodDef) (number : uint16) : GenericParamRow =
            {
                Number = number
                Flags = Reflection.GenericParameterAttributes.None
                Owner = owner
                Name = name
            }

        let scope =
            EmitScope.addGenericParam
                { parameter (TypeOrMethodDef.TypeDef owner) 0us with
                    Flags = flags
                }
                constraints
                scope
            |> snd

        scope, parameter (TypeOrMethodDef.MethodDef second) 0us, parameter (TypeOrMethodDef.TypeDef owner) 1us

    [<Test>]
    let ``a generic parameter added to a created type or one of its methods is refused`` () : unit =
        let before, ofMethod, ofType =
            withGenericParam Reflection.GenericParameterAttributes.None []

        let owner = TypeDefRid 2
        let created = ImmutableHashSet.Create owner
        let toMethod = EmitScope.addGenericParam ofMethod [] before |> snd
        let toType = EmitScope.addGenericParam ofType [] before |> snd

        EmitScopeExtension.violations ImmutableHashSet.Empty before toType
        |> shouldEqual []

        EmitScopeExtension.violations ImmutableHashSet.Empty before toMethod
        |> shouldEqual []

        // Another type's being created does not fix this one's parameters.
        EmitScopeExtension.violations (ImmutableHashSet.Create (TypeDefRid 1)) before toType
        |> shouldEqual []

        EmitScopeExtension.violations created before toType
        |> shouldEqual
            [
                EmitScopeExtensionViolation.AddedToCreatedType (TableIndex.GenericParam, 2, owner)
            ]

        // A method's parameter belongs to the method's declaring type.
        EmitScopeExtension.violations created before toMethod
        |> shouldEqual
            [
                EmitScopeExtensionViolation.AddedToCreatedType (TableIndex.GenericParam, 2, owner)
            ]

    [<Test>]
    let ``a generic parameter added out of owner order is an extension unless its type is created`` () : unit =
        // MethodDef 1 (coded index 3) sorts before `Owner` (TypeDef 2, coded index 4), which owns the
        // scope's only row, so the new row is out of owner order, at RID 2 as CoreCLR numbers it.
        let before, ofMethod, _ =
            withGenericParam Reflection.GenericParameterAttributes.None []

        let owner = TypeDefRid 2

        let outOfOrder =
            { ofMethod with
                Owner = TypeOrMethodDef.MethodDef (MethodDefRid 1)
            }

        outOfOrder.Owner.CodedIndex
        |> shouldBeSmallerThan (EmitScope.genericParams before).[0].Owner.CodedIndex

        let rid, after =
            EmitScope.addGenericParam outOfOrder [ TypeDefOrRef.TypeDef (TypeDefRid 1) ] before

        rid |> shouldEqual (GenericParamRid 2)

        EmitScopeExtension.violations ImmutableHashSet.Empty before after
        |> shouldEqual []

        EmitScopeExtension.violations (ImmutableHashSet.Create (TypeDefRid 1)) before after
        |> shouldEqual []

        EmitScopeExtension.violations (ImmutableHashSet.Create owner) before after
        |> shouldEqual
            [
                EmitScopeExtensionViolation.AddedToCreatedType (TableIndex.GenericParam, 2, owner)
                EmitScopeExtensionViolation.AddedToCreatedType (TableIndex.GenericParamConstraint, 1, owner)
            ]

    [<Test>]
    let ``a changed generic parameter is reported at its RID`` () : unit =
        let before, _, _ = withGenericParam Reflection.GenericParameterAttributes.None []

        let after, _, _ =
            withGenericParam Reflection.GenericParameterAttributes.Covariant []

        for createdTypes in [ ImmutableHashSet.Empty ; ImmutableHashSet.Create (TypeDefRid 2) ] do
            EmitScopeExtension.violations createdTypes before after
            |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (TableIndex.GenericParam, 1) ]

    [<Test>]
    let ``a constraint added with a parameter of a created type or one of its methods is refused`` () : unit =
        // One constraint row before, so that the new rows are at positions 2 and 3.
        let before, ofMethod, ofType =
            withGenericParam Reflection.GenericParameterAttributes.None [ TypeDefOrRef.TypeDef (TypeDefRid 1) ]

        let owner = TypeDefRid 2
        let created = ImmutableHashSet.Create owner

        let constraints =
            [ TypeDefOrRef.TypeDef owner ; TypeDefOrRef.TypeDef (TypeDefRid 1) ]

        let toMethod = EmitScope.addGenericParam ofMethod constraints before |> snd
        let toType = EmitScope.addGenericParam ofType constraints before |> snd

        for after in [ toType ; toMethod ] do
            EmitScopeExtension.violations ImmutableHashSet.Empty before after
            |> shouldEqual []

            // Another type's being created does not fix this one's parameters' constraints.
            EmitScopeExtension.violations (ImmutableHashSet.Create (TypeDefRid 1)) before after
            |> shouldEqual []

            // A method's parameter's constraint belongs to the method's declaring type.
            EmitScopeExtension.violations created before after
            |> shouldEqual
                [
                    EmitScopeExtensionViolation.AddedToCreatedType (TableIndex.GenericParam, 2, owner)
                    EmitScopeExtensionViolation.AddedToCreatedType (TableIndex.GenericParamConstraint, 2, owner)
                    EmitScopeExtensionViolation.AddedToCreatedType (TableIndex.GenericParamConstraint, 3, owner)
                ]

    [<Test>]
    let ``a changed constraint is reported at its RID`` () : unit =
        let constrained (targets : TypeDefOrRef list) =
            let scope, _, _ =
                withGenericParam Reflection.GenericParameterAttributes.None targets

            scope

        let before =
            constrained [ TypeDefOrRef.TypeDef (TypeDefRid 1) ; TypeDefOrRef.TypeDef (TypeDefRid 2) ]

        let changed =
            constrained [ TypeDefOrRef.TypeDef (TypeDefRid 1) ; TypeDefOrRef.TypeDef (TypeDefRid 1) ]

        let dropped = constrained [ TypeDefOrRef.TypeDef (TypeDefRid 1) ]

        for createdTypes in [ ImmutableHashSet.Empty ; ImmutableHashSet.Create (TypeDefRid 2) ] do
            EmitScopeExtension.violations createdTypes before changed
            |> shouldEqual
                [
                    EmitScopeExtensionViolation.RowChanged (TableIndex.GenericParamConstraint, 2)
                ]

            EmitScopeExtension.violations createdTypes before dropped
            |> shouldEqual
                [
                    EmitScopeExtensionViolation.RowChanged (TableIndex.GenericParamConstraint, 2)
                ]

    [<Test>]
    let ``a user string added is an extension, and one rewritten is refused`` () : unit =
        let scope = EmitScope.create "M" Guid.Empty
        let _, before = EmitScope.internUserString "first" scope
        let _, appended = EmitScope.internUserString "second" before
        let _, rewritten = EmitScope.internUserString "other" scope

        EmitScopeExtension.violations ImmutableHashSet.Empty before appended
        |> shouldEqual []

        // Entries count from the first the scope interned, after the space every heap starts with.
        EmitScopeExtension.violations ImmutableHashSet.Empty before rewritten
        |> shouldEqual [ EmitScopeExtensionViolation.HeapEntryChanged (HeapIndex.UserString, 1) ]

    /// `<Module>`, then `First` (TypeDef 2) and `Second` (TypeDef 3), each with one method (MethodDefs 1 and
    /// 2) and one property (Properties 1 and 2).
    let private withProperties () : EmitScope * PropertyRid * PropertyRid =
        let define (name : string) (scope : EmitScope) : TypeDefRid * EmitScope =
            match EmitScopeDefinitions.defineTopLevelTypeDef name Reflection.TypeAttributes.Public None [] scope with
            | TypeDefDefinition.Defined (rid, scope) -> rid, scope
            | TypeDefDefinition.Duplicate _ -> failwith $"%s{name} is defined twice"

        let signature = ImmutableArray.Create<byte> [| 0x20uy ; 0x00uy ; 0x08uy |]
        let propertySignature = ImmutableArray.Create<byte> [| 0x08uy ; 0x00uy ; 0x08uy |]
        let scope = EmitScope.create "Props" Guid.Empty
        let first, scope = define "First" scope
        let second, scope = define "Second" scope

        let _, scope =
            EmitScopeDefinitions.defineMethod first "get_A" signature Reflection.MethodAttributes.Public scope

        let _, scope =
            EmitScopeDefinitions.defineMethod second "get_B" signature Reflection.MethodAttributes.Public scope

        let a, scope =
            EmitScopeDefinitions.defineProperty first "A" propertySignature 0 scope

        let b, scope =
            EmitScopeDefinitions.defineProperty second "B" propertySignature 0 scope

        scope, a, b

    [<Test>]
    let ``a property added to a created type is refused`` () : unit =
        let before, _, _ = withProperties ()

        let after =
            EmitScopeDefinitions.defineProperty
                (TypeDefRid 2)
                "Late"
                (ImmutableArray.Create<byte> [| 0x08uy ; 0x00uy ; 0x08uy |])
                0
                before
            |> snd

        EmitScopeExtension.violations (ImmutableHashSet.Create (TypeDefRid 3)) before after
        |> shouldEqual []

        EmitScopeExtension.violations (ImmutableHashSet.Create (TypeDefRid 2)) before after
        |> shouldEqual
            [
                EmitScopeExtensionViolation.AddedToCreatedType (TableIndex.Property, 3, TypeDefRid 2)
            ]

    [<Test>]
    let ``an accessor is refused exactly when its property's type is created`` () : unit =
        let before, a, _ = withProperties ()

        // `Second`'s method as an accessor of `First`'s property: CoreCLR checks only the property's type.
        let after =
            EmitScopeDefinitions.defineMethodSemantics
                (HasSemantics.Property a)
                Reflection.MethodSemanticsAttributes.Getter
                (MethodDefRid 2)
                before

        EmitScopeExtension.violations (ImmutableHashSet.Create (TypeDefRid 3)) before after
        |> shouldEqual []

        EmitScopeExtension.violations (ImmutableHashSet.Create (TypeDefRid 2)) before after
        |> shouldEqual
            [
                EmitScopeExtensionViolation.AddedToCreatedType (TableIndex.MethodSemantics, 1, TypeDefRid 2)
            ]

    [<Test>]
    let ``a created type's accessor rows may move`` () : unit =
        let scope, a, b = withProperties ()

        // `Second`'s property, the later one, has its accessor first; `Second` is created.
        let before =
            EmitScopeDefinitions.defineMethodSemantics
                (HasSemantics.Property b)
                Reflection.MethodSemanticsAttributes.Getter
                (MethodDefRid 2)
                scope

        // `First`'s accessor sorts before it, so `Second`'s row moves from image RID 1 to 2.
        let after =
            EmitScopeDefinitions.defineMethodSemantics
                (HasSemantics.Property a)
                Reflection.MethodSemanticsAttributes.Getter
                (MethodDefRid 1)
                before

        let afterPe, afterReader = readImage (EmitScopeImage.write after)
        use _ = afterPe

        methodSemanticsRows afterPe afterReader
        |> shouldEqual [ 2, 1, (1 <<< 1) ||| 1 ; 2, 2, (2 <<< 1) ||| 1 ]

        EmitScopeExtension.violations (ImmutableHashSet.Create (TypeDefRid 3)) before after
        |> shouldEqual []

    [<Test>]
    let ``a changed property or accessor is reported at its position`` () : unit =
        let scope, a, _ = withProperties ()

        let before =
            EmitScopeDefinitions.defineMethodSemantics
                (HasSemantics.Property a)
                Reflection.MethodSemanticsAttributes.Getter
                (MethodDefRid 1)
                scope

        let rewritten =
            EmitScopeDefinitions.defineMethodSemantics
                (HasSemantics.Property a)
                Reflection.MethodSemanticsAttributes.Setter
                (MethodDefRid 1)
                scope

        EmitScopeExtension.violations ImmutableHashSet.Empty before rewritten
        |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (TableIndex.MethodSemantics, 1) ]

        let oneProperty =
            let define (name : string) (scope : EmitScope) : TypeDefRid * EmitScope =
                match
                    EmitScopeDefinitions.defineTopLevelTypeDef name Reflection.TypeAttributes.Public None [] scope
                with
                | TypeDefDefinition.Defined (rid, scope) -> rid, scope
                | TypeDefDefinition.Duplicate _ -> failwith $"%s{name} is defined twice"

            let s = EmitScope.create "Props" Guid.Empty
            let first, s = define "First" s
            let second, s = define "Second" s
            let signature = ImmutableArray.Create<byte> [| 0x20uy ; 0x00uy ; 0x08uy |]

            let _, s =
                EmitScopeDefinitions.defineMethod first "get_A" signature Reflection.MethodAttributes.Public s

            let _, s =
                EmitScopeDefinitions.defineMethod second "get_B" signature Reflection.MethodAttributes.Public s

            EmitScopeDefinitions.defineProperty
                second
                "A"
                (ImmutableArray.Create<byte> [| 0x08uy ; 0x00uy ; 0x08uy |])
                0
                s
            |> snd

        // The same name and signature, but another owner.
        EmitScopeExtension.violations ImmutableHashSet.Empty scope oneProperty
        |> List.contains (EmitScopeExtensionViolation.RowChanged (TableIndex.Property, 1))
        |> shouldEqual true

    /// `<Module>`, then `First` (TypeDef 2) and `Second` (TypeDef 3), each with one method (MethodDefs 1 and
    /// 2) and one event (Events 1 and 2), and `First` a property (Property 1).
    let private withEvents () : EmitScope * EventRid * EventRid =
        let define (name : string) (scope : EmitScope) : TypeDefRid * EmitScope =
            match EmitScopeDefinitions.defineTopLevelTypeDef name Reflection.TypeAttributes.Public None [] scope with
            | TypeDefDefinition.Defined (rid, scope) -> rid, scope
            | TypeDefDefinition.Duplicate _ -> failwith $"%s{name} is defined twice"

        let signature = ImmutableArray.Create<byte> [| 0x20uy ; 0x00uy ; 0x01uy |]
        let scope = EmitScope.create "Events" Guid.Empty
        let first, scope = define "First" scope
        let second, scope = define "Second" scope

        let _, scope =
            EmitScopeDefinitions.defineMethod first "add_A" signature Reflection.MethodAttributes.Public scope

        let _, scope =
            EmitScopeDefinitions.defineMethod second "add_B" signature Reflection.MethodAttributes.Public scope

        let _, scope =
            EmitScopeDefinitions.defineProperty
                first
                "P"
                (ImmutableArray.Create<byte> [| 0x08uy ; 0x00uy ; 0x08uy |])
                0
                scope

        let a, scope =
            EmitScopeDefinitions.defineEvent first "A" (TypeDefOrRef.TypeDef second) 0 scope

        let b, scope =
            EmitScopeDefinitions.defineEvent second "B" (TypeDefOrRef.TypeDef first) 0 scope

        scope, a, b

    [<Test>]
    let ``an event added to a created type is refused`` () : unit =
        let before, _, _ = withEvents ()

        let after =
            EmitScopeDefinitions.defineEvent (TypeDefRid 2) "Late" (TypeDefOrRef.TypeDef (TypeDefRid 3)) 0 before
            |> snd

        EmitScopeExtension.violations (ImmutableHashSet.Create (TypeDefRid 3)) before after
        |> shouldEqual []

        EmitScopeExtension.violations (ImmutableHashSet.Create (TypeDefRid 2)) before after
        |> shouldEqual
            [
                EmitScopeExtensionViolation.AddedToCreatedType (TableIndex.Event, 3, TypeDefRid 2)
            ]

    [<Test>]
    let ``an event's accessor is refused exactly when its event's type is created`` () : unit =
        let before, a, _ = withEvents ()

        // `Second`'s method as an accessor of `First`'s event: CoreCLR checks only the event's type.
        let after =
            EmitScopeDefinitions.defineMethodSemantics
                (HasSemantics.Event a)
                Reflection.MethodSemanticsAttributes.Adder
                (MethodDefRid 2)
                before

        EmitScopeExtension.violations (ImmutableHashSet.Create (TypeDefRid 3)) before after
        |> shouldEqual []

        EmitScopeExtension.violations (ImmutableHashSet.Create (TypeDefRid 2)) before after
        |> shouldEqual
            [
                EmitScopeExtensionViolation.AddedToCreatedType (TableIndex.MethodSemantics, 1, TypeDefRid 2)
            ]

    [<Test>]
    let ``a created type's event accessor rows may move`` () : unit =
        let scope, a, b = withEvents ()

        // `First`'s property and `Second`'s event have accessors; `Second` is created.
        let before =
            scope
            |> EmitScopeDefinitions.defineMethodSemantics
                (HasSemantics.Property (EmitScope.tryPropertyRid 1 scope).Value)
                Reflection.MethodSemanticsAttributes.Getter
                (MethodDefRid 1)
            |> EmitScopeDefinitions.defineMethodSemantics
                (HasSemantics.Event b)
                Reflection.MethodSemanticsAttributes.Adder
                (MethodDefRid 2)

        // `First`'s event (coded 2) sorts before both the property (coded 3) and `Second`'s event (coded
        // 4), so the property's row moves from image RID 1 to 2 and `Second`'s from 2 to 3.
        let after =
            EmitScopeDefinitions.defineMethodSemantics
                (HasSemantics.Event a)
                Reflection.MethodSemanticsAttributes.Adder
                (MethodDefRid 1)
                before

        let afterPe, afterReader = readImage (EmitScopeImage.write after)
        use _ = afterPe

        methodSemanticsRows afterPe afterReader
        |> shouldEqual [ 8, 1, 1 <<< 1 ; 2, 1, (1 <<< 1) ||| 1 ; 8, 2, 2 <<< 1 ]

        EmitScopeExtension.violations (ImmutableHashSet.Create (TypeDefRid 3)) before after
        |> shouldEqual []

    [<Test>]
    let ``a changed event is reported at its RID`` () : unit =
        let scope, _, _ = withEvents ()

        let changedWith (created : ImmutableHashSet<TypeDefRid>) (eventType : TypeDefOrRef) (flags : int) =
            let before =
                EmitScopeDefinitions.defineEvent (TypeDefRid 3) "C" (TypeDefOrRef.TypeDef (TypeDefRid 2)) 0 scope
                |> snd

            let rewritten =
                EmitScopeDefinitions.defineEvent (TypeDefRid 3) "C" eventType flags scope |> snd

            EmitScopeExtension.violations created before rewritten

        let changed = changedWith ImmutableHashSet.Empty

        changed (TypeDefOrRef.TypeDef (TypeDefRid 2)) 0 |> shouldEqual []

        changed (TypeDefOrRef.TypeDef (TypeDefRid 2)) 0x0001
        |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (TableIndex.Event, 3) ]

        // `evSpecialName`, which `SpecialNameAttribute` sets after the row is added, is filled in.
        changed (TypeDefOrRef.TypeDef (TypeDefRid 2)) 0x0200 |> shouldEqual []

        changedWith (ImmutableHashSet.Create (TypeDefRid 3)) (TypeDefOrRef.TypeDef (TypeDefRid 2)) 0x0200
        |> shouldEqual
            [
                EmitScopeExtensionViolation.FilledInCreatedType (TableIndex.Event, 3, TypeDefRid 3)
            ]

        changed (TypeDefOrRef.TypeDef (TypeDefRid 3)) 0
        |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (TableIndex.Event, 3) ]

    /// Types `A` (TypeDef 2) and `B` (TypeDef 3); `A` has a method `M` with a parameter and a generic parameter, a
    /// field, a property, an event and a generic parameter of its own. Returns the scope and an owner of each of the
    /// seven kinds that belong to `A`.
    let private withAttributeOwners () : EmitScope * HasCustomAttribute list =
        let scope = emptyScope Guid.Empty

        let a, scope =
            match
                EmitScopeDefinitions.defineTopLevelTypeDef "A" System.Reflection.TypeAttributes.Public None [] scope
            with
            | TypeDefDefinition.Defined (rid, scope) -> rid, scope
            | TypeDefDefinition.Duplicate _ -> failwith "A is not yet defined"

        let scope =
            match
                EmitScopeDefinitions.defineTopLevelTypeDef "B" System.Reflection.TypeAttributes.Public None [] scope
            with
            | TypeDefDefinition.Defined (_, scope) -> scope
            | TypeDefDefinition.Duplicate _ -> failwith "B is not yet defined"

        let method, scope =
            EmitScopeDefinitions.defineMethod
                a
                "M"
                (ImmutableArray.Create<byte> [| 0x10uy ; 0x01uy ; 0x01uy ; 0x01uy ; 0x08uy |])
                (System.Reflection.MethodAttributes.Public
                 ||| System.Reflection.MethodAttributes.Static)
                scope

        let param, scope =
            match EmitScopeDefinitions.defineParam method 1 "x" 0 scope with
            | ParamDefinition.Defined (rid, scope) -> rid, scope
            | ParamDefinition.StrandsLaterMethods _ -> failwith "one parameter strands nothing"

        let field, scope =
            EmitScopeDefinitions.defineField
                a
                "F"
                (ImmutableArray.Create<byte> [| 0x06uy ; 0x08uy |])
                System.Reflection.FieldAttributes.Public
                scope

        let property, scope =
            EmitScopeDefinitions.defineProperty
                a
                "P"
                (ImmutableArray.Create<byte> [| 0x08uy ; 0x00uy ; 0x08uy |])
                0
                scope

        let event, scope =
            EmitScopeDefinitions.defineEvent a "E" (TypeDefOrRef.TypeDef a) 0 scope

        let typeParameter, scope =
            EmitScopeDefinitions.defineGenericParam (TypeOrMethodDef.TypeDef a) 0us 0 "T" [] scope

        let methodParameter, scope =
            EmitScopeDefinitions.defineGenericParam (TypeOrMethodDef.MethodDef method) 0us 0 "U" [] scope

        scope,
        [
            HasCustomAttribute.TypeDef a
            HasCustomAttribute.MethodDef method
            HasCustomAttribute.Param param
            HasCustomAttribute.Field field
            HasCustomAttribute.Property property
            HasCustomAttribute.Event event
            HasCustomAttribute.GenericParam typeParameter
            HasCustomAttribute.GenericParam methodParameter
        ]

    let private withAttribute (owner : HasCustomAttribute) (scope : EmitScope) : EmitScope =
        EmitScope.addCustomAttribute
            {
                Parent = owner
                Constructor = MethodDefOrRef.MethodDef (EmitScope.tryMethodDefRid 1 scope).Value
                Value = BlobOffset 0
            }
            scope
        |> snd

    [<Test>]
    let ``a custom attribute of a created type or of a member of one is refused`` () : unit =
        let scope, owners = withAttributeOwners ()
        let a = ImmutableHashSet.Create (TypeDefRid 2)

        for owner in owners do
            EmitScopeExtension.violations a scope (withAttribute owner scope)
            |> shouldEqual
                [
                    EmitScopeExtensionViolation.AddedToCreatedType (TableIndex.CustomAttribute, 1, TypeDefRid 2)
                ]

    [<Test>]
    let ``a custom attribute of the assembly, the module, or a type not created is an extension`` () : unit =
        let scope, owners = withAttributeOwners ()
        let b = ImmutableHashSet.Create (TypeDefRid 3)
        let both = ImmutableHashSet.CreateRange [ TypeDefRid 2 ; TypeDefRid 3 ]

        for owner in owners do
            EmitScopeExtension.violations b scope (withAttribute owner scope)
            |> shouldEqual []

        for owner in [ HasCustomAttribute.Assembly ; HasCustomAttribute.Module ] do
            EmitScopeExtension.violations both scope (withAttribute owner scope)
            |> shouldEqual []

    [<Test>]
    let ``a changed or missing custom attribute is reported at its RID`` () : unit =
        let scope, owners = withAttributeOwners ()
        let onType = withAttribute owners.[0] scope
        let onModule = withAttribute HasCustomAttribute.Module scope

        EmitScopeExtension.violations ImmutableHashSet.Empty onType onModule
        |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (TableIndex.CustomAttribute, 1) ]

        EmitScopeExtension.violations ImmutableHashSet.Empty onType scope
        |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (TableIndex.CustomAttribute, 1) ]

    /// The six tables with a flags column that a pseudo-attribute can set, each with the bits the emitter sets in it
    /// (md/compiler/custattr_emit.cpp): `tdSerializable` and `tdSpecialName`; `mdSpecialName`; `fdNotSerialized` and
    /// `fdSpecialName`; `pdIn`, `pdOut` and `pdOptional`; `prSpecialName`; `evSpecialName`. Each with the width of its
    /// column, in bits.
    let private flagColumns : (TableIndex * int * int) list =
        [
            TableIndex.TypeDef, 0x2400, 32
            TableIndex.MethodDef, 0x0800, 16
            TableIndex.Field, 0x0280, 16
            TableIndex.Param, 0x0013, 16
            TableIndex.Property, 0x0200, 16
            TableIndex.Event, 0x0200, 16
        ]

    /// A type `A` (TypeDef 2) with a method `M` with a parameter, a field, a property and an event (each RID 1), whose
    /// rows of `table` have the flags `flags` and whose other rows have none: built row by row, so that a scope's rows
    /// may hold any flags, not only those a pseudo-attribute ORs in.
    let private withFlags (table : TableIndex) (flags : int) : EmitScope =
        let flagsOf (t : TableIndex) : int = if t = table then flags else 0
        let scope = emptyScope Guid.Empty
        let name, scope = EmitScope.internString "A" scope

        let signature, scope =
            EmitScope.internBlob (ImmutableArray.Create<byte> [| 0x00uy ; 0x01uy ; 0x01uy ; 0x08uy |]) scope

        let fieldSignature, scope =
            EmitScope.internBlob (ImmutableArray.Create<byte> [| 0x06uy ; 0x08uy |]) scope

        let a, scope =
            EmitScope.addTypeDef
                {
                    Flags = enum (flagsOf TableIndex.TypeDef)
                    Name = name
                    Namespace = StringOffset 0
                    Extends = None
                }
                scope

        let method, scope =
            EmitScope.addMethodDef
                {
                    Owner = a
                    Body = None
                    ImplFlags = Reflection.MethodImplAttributes.IL
                    Flags = enum (flagsOf TableIndex.MethodDef)
                    Name = name
                    Signature = signature
                }
                scope

        let scope =
            EmitScope.addParam
                {
                    Owner = method
                    Flags = enum (flagsOf TableIndex.Param)
                    Sequence = 1us
                    Name = name
                }
                scope
            |> snd

        let scope =
            EmitScope.addField
                {
                    Owner = a
                    Flags = enum (flagsOf TableIndex.Field)
                    Name = name
                    Signature = fieldSignature
                }
                scope
            |> snd

        let scope =
            EmitScope.addProperty
                {
                    Owner = a
                    Flags = enum (flagsOf TableIndex.Property)
                    Name = name
                    Signature = signature
                }
                scope
            |> snd

        EmitScope.addEvent
            {
                Owner = a
                Flags = enum (flagsOf TableIndex.Event)
                Name = name
                EventType = TypeDefOrRef.TypeDef a
            }
            scope
        |> snd

    [<Test>]
    let ``a flags column may gain the bits a pseudo-attribute sets, and only while its type is not created`` () : unit =
        let a = TypeDefRid 2
        let created = ImmutableHashSet.Create a

        for table, mask, width in flagColumns do
            let rid = if table = TableIndex.TypeDef then 2 else 1
            let none = withFlags table 0

            for bit in [ for i in 0 .. width - 1 -> 1 <<< i ] do
                let gained = withFlags table bit

                if bit &&& mask <> 0 then
                    EmitScopeExtension.violations ImmutableHashSet.Empty none gained
                    |> shouldEqual []

                    // Another type's being created does not fix this one's flags.
                    EmitScopeExtension.violations (ImmutableHashSet.Create (TypeDefRid 1)) none gained
                    |> shouldEqual []

                    EmitScopeExtension.violations created none gained
                    |> shouldEqual [ EmitScopeExtensionViolation.FilledInCreatedType (table, rid, a) ]
                else
                    for createdTypes in [ ImmutableHashSet.Empty ; created ] do
                        EmitScopeExtension.violations createdTypes none gained
                        |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (table, rid) ]

    [<Test>]
    let ``a flags column that loses a bit is changed, whichever bit it is`` () : unit =
        let a = TypeDefRid 2

        for table, mask, width in flagColumns do
            let rid = if table = TableIndex.TypeDef then 2 else 1
            let all = if width = 32 then -1 else 0xFFFF
            let before = withFlags table all

            for bit in [ for i in 0 .. width - 1 -> 1 <<< i ] do
                for createdTypes in [ ImmutableHashSet.Empty ; ImmutableHashSet.Create a ] do
                    EmitScopeExtension.violations createdTypes before (withFlags table (all &&& ~~~bit))
                    |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (table, rid) ]

                    // Losing a bit is no fill even beside gaining the mask's bits.
                    if bit &&& mask = 0 then
                        EmitScopeExtension.violations createdTypes (withFlags table bit) (withFlags table mask)
                        |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (table, rid) ]

    /// A scope with two types, `A` (TypeDef 2) and `B` (TypeDef 3), each with a field, a method with one parameter and a
    /// property, in that order: `A`'s are Field 1, Param 1 and Property 1, and `B`'s Field 2, Param 2 and Property 2;
    /// and the blobs of the `Int32`s 1 to 7.
    let private constantOwnersScope () : EmitScope =
        let mutable scope = apply Guid.Empty []

        for name in [ "A" ; "B" ] do
            let t, s =
                match
                    EmitScopeDefinitions.defineTopLevelTypeDef name Reflection.TypeAttributes.Public None [] scope
                with
                | TypeDefDefinition.Defined (rid, s) -> rid, s
                | TypeDefDefinition.Duplicate _ -> failwith $"%s{name} is defined once"

            let _, s =
                EmitScopeDefinitions.defineField
                    t
                    "F"
                    (ImmutableArray.Create<byte> [| 0x06uy ; 0x08uy |])
                    Reflection.FieldAttributes.Public
                    s

            let m, s =
                EmitScopeDefinitions.defineMethod
                    t
                    "M"
                    (ImmutableArray.Create<byte> [| 0x00uy ; 0x01uy ; 0x01uy ; 0x08uy |])
                    Reflection.MethodAttributes.Public
                    s

            let s =
                match EmitScopeDefinitions.defineParam m 1 "p" 0 s with
                | ParamDefinition.Defined (_, s) -> s
                | ParamDefinition.StrandsLaterMethods _ -> failwith "one parameter strands nothing"

            let _, s =
                EmitScopeDefinitions.defineProperty
                    t
                    "P"
                    (ImmutableArray.Create<byte> [| 0x08uy ; 0x00uy ; 0x08uy |])
                    0
                    s

            scope <- s

        // The blobs of the constants the tests set, so that setting one adds no heap entry.
        for value in 1..7 do
            scope <-
                EmitScope.internBlob (ImmutableArray.Create<byte> (LittleEndianBytes.GetBytes value)) scope
                |> snd

        scope

    /// The `HasDefault` bit of each owner's table, as corhdr.h states it.
    let private hasDefaultBit (owner : HasConstant) : int =
        match owner with
        | HasConstant.Field _ -> 0x8000
        | HasConstant.Param _
        | HasConstant.Property _ -> 0x1000

    let private ownerTable (owner : HasConstant) : TableIndex =
        match owner with
        | HasConstant.Field _ -> TableIndex.Field
        | HasConstant.Param _ -> TableIndex.Param
        | HasConstant.Property _ -> TableIndex.Property

    /// `scope` with `owner`'s `HasDefault` bit ORed in, through the raw row function.
    let private withHasDefault (owner : HasConstant) (scope : EmitScope) : EmitScope =
        match owner with
        | HasConstant.Field rid -> EmitScope.addFieldFlags rid Reflection.FieldAttributes.HasDefault scope
        | HasConstant.Param rid -> EmitScope.addParamFlags rid Reflection.ParameterAttributes.HasDefault scope
        | HasConstant.Property rid -> EmitScope.addPropertyFlags rid Reflection.PropertyAttributes.HasDefault scope

    /// `scope` with `owner`'s Constant row set to an `I4` whose blob is `value`'s four bytes, through the raw row
    /// function, and nothing else.
    let private withRawConstant (owner : HasConstant) (value : int) (scope : EmitScope) : EmitScope =
        let blob, scope =
            EmitScope.internBlob (ImmutableArray.Create<byte> (LittleEndianBytes.GetBytes value)) scope

        EmitScope.setConstant
            {
                Parent = owner
                Type = ConstantTypeCode.Int32
                Value = blob
            }
            scope

    let private ownersOfA : HasConstant list =
        [
            HasConstant.Field (FieldRid 1)
            HasConstant.Param (ParamRid 1)
            HasConstant.Property (PropertyRid 1)
        ]

    [<Test>]
    let ``a constant added to or changed for an owner is a fill, refused only for a created type`` () : unit =
        let a = TypeDefRid 2
        let b = TypeDefRid 3
        let scope = constantOwnersScope ()

        for owner in ownersOfA do
            let table = ownerTable owner
            let rid = 1
            let added = scope |> withRawConstant owner 5 |> withHasDefault owner
            let changed = added |> withRawConstant owner 7

            // Added: the Constant row and the flag the emitter sets with it.
            EmitScopeExtension.violations ImmutableHashSet.Empty scope added
            |> shouldEqual []

            EmitScopeExtension.violations (ImmutableHashSet.Create b) scope added
            |> shouldEqual []

            EmitScopeExtension.violations (ImmutableHashSet.Create a) scope added
            |> List.sort
            |> shouldEqual (
                List.sort
                    [
                        EmitScopeExtensionViolation.FilledInCreatedType (table, rid, a)
                        EmitScopeExtensionViolation.AddedToCreatedType (TableIndex.Constant, 1, a)
                    ]
            )

            // Changed: a second constant of the owner, whose flag is already set.
            EmitScopeExtension.violations ImmutableHashSet.Empty added changed
            |> shouldEqual []

            EmitScopeExtension.violations (ImmutableHashSet.Create b) added changed
            |> shouldEqual []

            EmitScopeExtension.violations (ImmutableHashSet.Create a) added changed
            |> shouldEqual [ EmitScopeExtensionViolation.FilledInCreatedType (TableIndex.Constant, 1, a) ]

    [<Test>]
    let ``a gained HasDefault is a fill only beside a Constant row for its owner`` () : unit =
        let a = TypeDefRid 2
        let scope = constantOwnersScope ()

        for owner in ownersOfA do
            let table = ownerTable owner

            // The flag alone, as no call of the emitter writes it.
            for createdTypes in [ ImmutableHashSet.Empty ; ImmutableHashSet.Create a ] do
                EmitScopeExtension.violations createdTypes scope (withHasDefault owner scope)
                |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (table, 1) ]

            // The flag beside a Constant row of another owner of the same table, `B`'s.
            let other =
                match owner with
                | HasConstant.Field _ -> HasConstant.Field (FieldRid 2)
                | HasConstant.Param _ -> HasConstant.Param (ParamRid 2)
                | HasConstant.Property _ -> HasConstant.Property (PropertyRid 2)

            let otherConstant = scope |> withRawConstant other 5 |> withHasDefault other

            EmitScopeExtension.violations ImmutableHashSet.Empty otherConstant (withHasDefault owner otherConstant)
            |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (table, 1) ]

            // A Constant row whose owner has no flag is no violation of the rule: it compares two scopes, and does not
            // validate one.
            EmitScopeExtension.violations ImmutableHashSet.Empty scope (withRawConstant owner 5 scope)
            |> shouldEqual []

    [<Test>]
    let ``a lost HasDefault is a changed row`` () : unit =
        let a = TypeDefRid 2
        let scope = constantOwnersScope ()

        for owner in ownersOfA do
            let table = ownerTable owner
            let withConstant = scope |> withRawConstant owner 5
            let before = withHasDefault owner withConstant

            for createdTypes in [ ImmutableHashSet.Empty ; ImmutableHashSet.Create a ] do
                EmitScopeExtension.violations createdTypes before withConstant
                |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (table, 1) ]

    [<Test>]
    let ``a Constant row whose owner changes at its position is a changed row`` () : unit =
        let scope = constantOwnersScope ()

        // The first constant set is the field's in one history and the parameter's in the other.
        let before = scope |> withRawConstant (HasConstant.Field (FieldRid 1)) 5
        let after = scope |> withRawConstant (HasConstant.Param (ParamRid 1)) 5

        EmitScopeExtension.violations ImmutableHashSet.Empty before after
        |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (TableIndex.Constant, 1) ]

        // A row the later scope does not have.
        EmitScopeExtension.violations ImmutableHashSet.Empty before scope
        |> shouldEqual [ EmitScopeExtensionViolation.RowChanged (TableIndex.Constant, 1) ]

        // Two owners' rows in the other order.
        let fieldThenParam = before |> withRawConstant (HasConstant.Param (ParamRid 1)) 6

        let paramThenField =
            after
            |> withRawConstant (HasConstant.Field (FieldRid 1)) 5
            |> withRawConstant (HasConstant.Param (ParamRid 1)) 6

        EmitScopeExtension.violations ImmutableHashSet.Empty fieldThenParam paramThenField
        |> shouldEqual
            [
                EmitScopeExtensionViolation.RowChanged (TableIndex.Constant, 1)
                EmitScopeExtensionViolation.RowChanged (TableIndex.Constant, 2)
            ]

    [<Test>]
    let ``a constant changed for an owner of a type not created is a fill while another type is created`` () : unit =
        let a = TypeDefRid 2
        let b = TypeDefRid 3
        let scope = constantOwnersScope ()

        // `A`'s constants first, so that `B`'s rows come after them; then `B`'s change.
        let before =
            (scope, ownersOfA)
            ||> List.fold (fun s owner -> s |> withRawConstant owner 1 |> withHasDefault owner)
            |> withRawConstant (HasConstant.Param (ParamRid 2)) 2
            |> withHasDefault (HasConstant.Param (ParamRid 2))

        let after = before |> withRawConstant (HasConstant.Param (ParamRid 2)) 3

        EmitScopeExtension.violations (ImmutableHashSet.Create a) before after
        |> shouldEqual []

        EmitScopeExtension.violations (ImmutableHashSet.Create b) before after
        |> shouldEqual [ EmitScopeExtensionViolation.FilledInCreatedType (TableIndex.Constant, 4, b) ]
