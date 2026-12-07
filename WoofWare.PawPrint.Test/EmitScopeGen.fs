namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open FsCheck
open FsCheck.FSharp
open WoofWare.PawPrint

/// Generated emit scopes, for property tests of `EmitScope`, its writer and what holds one: each a list
/// of definitions whose references are choices resolved against the rows the scope has so far, so that
/// every list makes a valid scope, and a prefix of the list makes a scope the whole list extends.
module EmitScopeGen =

    /// A body as ECMA-335 II.25.4 lays it out: `nop`s then `ret`.
    type BodyShape =
        | Tiny of nops : int
        /// `locals` picks a `StandAloneSig` to name as the local signature, if the scope has any.
        | Fat of nops : int * maxStack : uint16 * locals : int option
        /// No body at all, for a method that is not abstract: an IL method whose RVA is 0, as a
        /// dynamic module's method is until `SetMethodIL`.
        | NoBody

    /// One definition, its references given as choices that `apply` resolves against the rows the
    /// scope has so far, so that every generated list of operations makes a valid scope.
    type Op =
        | AssemblyRef of name : string * version : uint16 * withToken : bool
        | TypeRef of scope : int * name : string * ns : string
        | TypeDef of name : string * ns : string * flags : int * extends : int option
        | Field of owner : int * name : string * flags : int * fieldType : int
        | Method of
            owner : int *
            name : string *
            flags : int *
            parameters : int list *
            returnType : int *
            body : BodyShape
        | Param of method : int * sequence : int * name : string * flags : int
        | InterfaceImpl of cls : int * iface : int
        | MemberRef of parent : int * name : string * parameters : int list option
        /// A local signature; never empty.
        | StandAloneSig of locals : int list
        | MethodImpl of cls : int * body : int * declaration : int
        /// Overwrite the implementation flags of a method already in the scope, if it has any.
        | SetMethodImplFlags of method : int * flags : int
        /// Overwrite the parent of a type already in the scope other than `<Module>`, if it has any.
        | SetTypeDefExtends of typeDef : int * extends : int
        /// Give a method already in the scope its body, over any it has, if it is not abstract and `body`
        /// is one: `SetMethodIL` sets no body for an abstract method's empty code.
        | SetMethodBody of method : int * body : BodyShape
        /// A TypeSpec: a single-dimensional array of the element type this chooses.
        | TypeSpec of element : int
        /// An instantiation of a method or method reference already in the scope, if it has any; never
        /// of no type arguments.
        | MethodSpec of method : int * arguments : int list
        /// A generic parameter of a type or method already in the scope, if it has any, numbered after its
        /// owner's others, with a constraint for each of `constraints` naming a TypeDef, TypeRef or
        /// TypeSpec of the scope. The rows are in creation order, which need not be owner order.
        | GenericParam of owner : int * name : string * flags : int * constraints : int list
        /// A property of a type already in the scope, of the element type this chooses; its owner need not
        /// own the scope's last property, as CoreCLR's tokens are in definition order across the module.
        | Property of owner : int * name : string * flags : int * propertyType : int
        /// An event of a type already in the scope, its event type any TypeDef, TypeRef or TypeSpec of the
        /// scope; its owner need not own the scope's last event, as CoreCLR's tokens are in definition order
        /// across the module.
        | Event of owner : int * name : string * flags : int * eventType : int
        /// An accessor of a property or event already in the scope, which may be any method of the scope,
        /// if it has both; with any of the six semantics, whichever kind the association is, and in the
        /// order added, with no search, as `_DefineMethodSemantics` adds them.
        | MethodSemantics of association : int * semantics : int * method : int
        /// `count` accessors of one property or event, all of one semantics, the methods consecutive from
        /// the one `method` chooses: enough rows, sometimes, for a module to reach the 25 from which CoreCLR
        /// finds an association's rows in reverse.
        | MethodSemanticsRun of association : int * semantics : int * method : int * count : int
        /// `count` custom attributes of one owner of any of the nine kinds a builder hands out, each with a
        /// constructor among the scope's methods and member references and a blob among a few, some empty and
        /// some malformed; consecutive rows of a run share their constructor and blob two at a time, so that a
        /// run of two or more holds equal rows. A run is long enough, sometimes, for one owner to hold more than
        /// 16 rows, and for a module to hold 25 or more.
        | CustomAttributeRun of owner : int * constructor : int * blob : int * count : int
        /// The flag of one of the pseudo-attributes that set a flag, ORed into the row of an owner of any of the
        /// nine kinds a builder hands out, as `EmitScopeDefinitions.addPseudoAttributeFlag` sets it; nothing when the
        /// owner is not among the attribute's targets.
        | SetPseudoAttributeFlag of owner : int * attribute : int
        /// A constant of a field, parameter or property already in the scope, if it has any, set as
        /// `EmitScopeDefinitions.defineConstant` sets it: a value among `constantValues`, some empty strings and some
        /// one- and two-byte values, so that a second constant of an owner keeps an old blob; nothing for a property
        /// with an accessor.
        | SetConstant of owner : int * value : int

    /// What happened to one `Op.Param`, in the replay of CoreCLR's tables beside the scope.
    type ParamEvent =
        {
            Method : int
            Sequence : uint16
            /// The scope's MethodDef row count when the operation applied.
            MethodCount : int
            /// The sequences of the method's rows before the operation, in RID order.
            EarlierSequences : uint16 list
            /// Whether a `ParamPtr` existed before the operation.
            TableBefore : bool
            /// What the replay did. A `Stranded` operation added no row to the scope.
            Step : ParamTableReplay.Step
        }

    /// A generated scope, the replay of CoreCLR's Param table that its operations gave, in order, and what
    /// happened to each `Op.Param` that named a method.
    type Generated =
        {
            Scope : EmitScope
            Replay : ParamTableReplay.State
            ParamEvents : ParamEvent list
        }

    type private Applied =
        {
            Scope : EmitScope
            /// The parameter count of each method's signature, by RID - 1.
            ParamCounts : int list
            /// The `MemberRef`s with a method signature.
            MethodRefs : MemberRefRid list
            Replay : ParamTableReplay.State
            /// Newest first.
            ParamEvents : ParamEvent list
        }

    // Unpaired surrogates too, built at run time because the F# compiler replaces one in a literal.
    let genName : Gen<string> =
        Gen.elements
            [
                "a"
                "Z"
                "0"
                "_"
                " "
                "<"
                "é"
                "日"
                "\U0001F600"
                string (char 0xD800)
                string (char 0xDFFF)
            ]
        |> Gen.listOf
        |> Gen.map String.Concat

    let genNamespace : Gen<string> = Gen.elements [ "" ; "A" ; "A.B" ; "日本" ]

    /// The values a generated constant holds: one of each case, and among them an empty string and values whose blobs
    /// are one and two bytes long, which an empty string given later leaves in the row.
    let constantValues : ConstantValue list =
        [
            ConstantValue.Int32 5
            ConstantValue.String "abc"
            ConstantValue.String ""
            ConstantValue.Byte 2uy
            ConstantValue.Boolean 1uy
            ConstantValue.Int16 0x4142s
            ConstantValue.NullReference
            ConstantValue.Char 'x'
            ConstantValue.Int64 0x0044004300420041L
            ConstantValue.UInt64 UInt64.MaxValue
            ConstantValue.SByte -5y
            ConstantValue.UInt16 60000us
            ConstantValue.UInt32 0xFFFFFFFEu
            ConstantValue.Single 0x7fc00001
            ConstantValue.Double 0x7ff4000000000001L
            ConstantValue.String ("x" + string (char 0xD800))
        ]

    /// Every owner of `scope` a constant may have: each field, then each parameter, then each property.
    let constantOwners (scope : EmitScope) : HasConstant list =
        [
            for i in 1 .. (EmitScope.fields scope).Count do
                yield HasConstant.Field (FieldRid i)
            for i in 1 .. (EmitScope.parameters scope).Count do
                yield HasConstant.Param (ParamRid i)
            for i in 1 .. (EmitScope.properties scope).Count do
                yield HasConstant.Property (PropertyRid i)
        ]

    let typeFlagChoices : TypeAttributes list =
        [
            TypeAttributes.Public ||| TypeAttributes.Class
            TypeAttributes.NotPublic ||| TypeAttributes.Class
            TypeAttributes.Public ||| TypeAttributes.Interface ||| TypeAttributes.Abstract
            TypeAttributes.Public
            ||| TypeAttributes.Sealed
            ||| TypeAttributes.BeforeFieldInit
        ]

    let fieldFlagChoices : FieldAttributes list =
        [
            FieldAttributes.Public
            FieldAttributes.Private ||| FieldAttributes.Static
            FieldAttributes.Assembly ||| FieldAttributes.InitOnly
        ]

    let methodFlagChoices : MethodAttributes list =
        [
            MethodAttributes.Public ||| MethodAttributes.Static
            MethodAttributes.Public ||| MethodAttributes.HideBySig
            MethodAttributes.Public
            ||| MethodAttributes.Virtual
            ||| MethodAttributes.Final
            ||| MethodAttributes.HideBySig
            ||| MethodAttributes.NewSlot
            ||| MethodAttributes.SpecialName
            MethodAttributes.Public
            ||| MethodAttributes.Virtual
            ||| MethodAttributes.Abstract
            ||| MethodAttributes.NewSlot
        ]

    let methodImplFlagChoices : MethodImplAttributes list =
        [
            MethodImplAttributes.IL
            MethodImplAttributes.NoInlining
            MethodImplAttributes.AggressiveInlining ||| MethodImplAttributes.NoOptimization
            MethodImplAttributes.Synchronized
        ]

    let genericParamFlagChoices : GenericParameterAttributes list =
        [
            GenericParameterAttributes.None
            GenericParameterAttributes.Covariant
            GenericParameterAttributes.Contravariant
            GenericParameterAttributes.Covariant
            ||| GenericParameterAttributes.Contravariant
            GenericParameterAttributes.ReferenceTypeConstraint
            ||| GenericParameterAttributes.DefaultConstructorConstraint
            GenericParameterAttributes.NotNullableValueTypeConstraint
        ]

    let propertyFlagChoices : PropertyAttributes list =
        [
            PropertyAttributes.None
            PropertyAttributes.SpecialName
            // Every bit outside `prReservedMask`.
            enum<PropertyAttributes> 0x0BFF
        ]

    let eventFlagChoices : EventAttributes list =
        [
            EventAttributes.None
            EventAttributes.SpecialName
            // Every bit outside `evReservedMask`.
            enum<EventAttributes> 0xFBFF
        ]

    let semanticsChoices : MethodSemanticsAttributes list =
        [
            MethodSemanticsAttributes.Getter
            MethodSemanticsAttributes.Setter
            MethodSemanticsAttributes.Other
            MethodSemanticsAttributes.Adder
            MethodSemanticsAttributes.Remover
            MethodSemanticsAttributes.Raiser
        ]

    let genBody : Gen<BodyShape> =
        Gen.oneof
            [
                Gen.choose (0, 60) |> Gen.map BodyShape.Tiny
                Gen.constant BodyShape.NoBody
                gen {
                    let! nops = Gen.choose (0, 100)
                    let! maxStack = Gen.choose (0, 20) |> Gen.map uint16
                    let! locals = Gen.optionOf (Gen.choose (0, 1000))
                    return BodyShape.Fat (nops, maxStack, locals)
                }
            ]

    let choice : Gen<int> = Gen.choose (0, 1000)

    let genOp : Gen<Op> =
        Gen.frequency
            [
                1,
                gen {
                    let! name = genName
                    let! version = Gen.choose (0, 65535) |> Gen.map uint16
                    let! withToken = Gen.elements [ true ; false ]
                    return Op.AssemblyRef ($"Ref%s{name}", version, withToken)
                }
                3,
                gen {
                    let! scope = choice
                    let! name = genName
                    let! ns = genNamespace
                    return Op.TypeRef (scope, name, ns)
                }
                3,
                gen {
                    let! name = genName
                    let! ns = genNamespace
                    let! flags = choice
                    let! extends = Gen.optionOf choice
                    return Op.TypeDef (name, ns, flags, extends)
                }
                3,
                gen {
                    let! owner = choice
                    let! name = genName
                    let! flags = choice
                    let! fieldType = choice
                    return Op.Field (owner, name, flags, fieldType)
                }
                5,
                gen {
                    let! owner = choice
                    let! name = genName
                    let! flags = choice
                    let! parameters = Gen.listOfLength 3 choice |> Gen.bind Gen.subListOf
                    let! returnType = choice
                    let! body = genBody
                    return Op.Method (owner, name, flags, List.ofSeq parameters, returnType, body)
                }
                4,
                gen {
                    let! methodChoice = choice
                    let! sequence = Gen.choose (0, 3)
                    let! name = genName
                    // The whole two-byte column, with the named flags common.
                    let! flags =
                        Gen.oneof [ Gen.elements [ 0x0000 ; 0x0001 ; 0x0002 ; 0x0010 ] ; Gen.choose (0, 0xFFFF) ]

                    return Op.Param (methodChoice, sequence, name, flags)
                }
                2, Gen.map2 (fun c i -> Op.InterfaceImpl (c, i)) choice choice
                2,
                gen {
                    let! parent = choice
                    let! name = genName
                    let! parameters = Gen.optionOf (Gen.listOfLength 2 choice |> Gen.bind Gen.subListOf)
                    return Op.MemberRef (parent, $"M%s{name}", parameters |> Option.map List.ofSeq)
                }
                // A local signature holds at least one local (ECMA-335 II.23.2.6).
                1,
                Gen.listOfLength 3 choice
                |> Gen.bind Gen.subListOf
                |> Gen.map2 (fun first rest -> Op.StandAloneSig (first :: List.ofSeq rest)) choice
                2, Gen.map3 (fun c b d -> Op.MethodImpl (c, b, d)) choice choice choice
                2, Gen.map2 (fun m f -> Op.SetMethodImplFlags (m, f)) choice choice
                2, Gen.map2 (fun t e -> Op.SetTypeDefExtends (t, e)) choice choice
                2, Gen.map2 (fun m b -> Op.SetMethodBody (m, b)) choice genBody
                2, Gen.map Op.TypeSpec choice
                2,
                Gen.listOfLength 2 choice
                |> Gen.bind Gen.subListOf
                |> Gen.map3 (fun m first rest -> Op.MethodSpec (m, first :: List.ofSeq rest)) choice choice
                3,
                gen {
                    let! owner = choice
                    let! name = genName
                    let! flags = choice
                    let! constraints = Gen.listOfLength 4 choice |> Gen.bind Gen.subListOf
                    return Op.GenericParam (owner, name, flags, List.ofSeq constraints)
                }
                2,
                gen {
                    let! owner = choice
                    let! name = genName
                    let! flags = choice
                    let! propertyType = choice
                    return Op.Property (owner, name, flags, propertyType)
                }
                2,
                gen {
                    let! owner = choice
                    let! name = genName
                    let! flags = choice
                    let! eventType = choice
                    return Op.Event (owner, name, flags, eventType)
                }
                3, Gen.map3 (fun p s m -> Op.MethodSemantics (p, s, m)) choice choice choice
                1,
                gen {
                    let! association = choice
                    let! semantics = choice
                    let! method = choice
                    let! count = Gen.choose (2, 30)
                    return Op.MethodSemanticsRun (association, semantics, method, count)
                }
                3, Gen.map2 (fun o a -> Op.SetPseudoAttributeFlag (o, a)) choice choice
                2, Gen.map2 (fun o v -> Op.SetConstant (o, v)) choice choice
            ]

    /// Every owner of `scope` a custom attribute may have, as `HasCustomAttribute`: the assembly if the scope has
    /// its row, the module, and every row of the seven other tables, in that order.
    let customAttributeOwners (scope : EmitScope) : HasCustomAttribute list =
        [
            if (EmitScope.assembly scope).IsSome then
                yield HasCustomAttribute.Assembly
            yield HasCustomAttribute.Module
            for i in 1 .. (EmitScope.typeDefs scope).Count do
                yield HasCustomAttribute.TypeDef (TypeDefRid i)
            for i in 1 .. (EmitScope.methodDefs scope).Count do
                yield HasCustomAttribute.MethodDef (MethodDefRid i)
            for i in 1 .. (EmitScope.fields scope).Count do
                yield HasCustomAttribute.Field (FieldRid i)
            for i in 1 .. (EmitScope.parameters scope).Count do
                yield HasCustomAttribute.Param (ParamRid i)
            for i in 1 .. (EmitScope.properties scope).Count do
                yield HasCustomAttribute.Property (PropertyRid i)
            for i in 1 .. (EmitScope.events scope).Count do
                yield HasCustomAttribute.Event (EventRid i)
            for i in 1 .. (EmitScope.genericParams scope).Count do
                yield HasCustomAttribute.GenericParam (GenericParamRid i)
        ]

    /// Every constructor `scope` can name: each `MethodDef`, then each `MemberRef`.
    let customAttributeConstructors (scope : EmitScope) : MethodDefOrRef list =
        [
            for i in 1 .. (EmitScope.methodDefs scope).Count do
                yield MethodDefOrRef.MethodDef (MethodDefRid i)
            for i in 1 .. (EmitScope.memberRefs scope).Count do
                yield MethodDefOrRef.MemberRef (MemberRefRid i)
        ]

    /// The blobs a generated custom attribute holds: empty, no arguments, a string, and malformed ones.
    let customAttributeBlobs : ImmutableArray<byte> list =
        [
            ImmutableArray.Empty
            ImmutableArray.Create<byte> [| 1uy ; 0uy ; 0uy ; 0uy |]
            ImmutableArray.Create<byte> [| 1uy ; 0uy ; 1uy ; byte 'a' ; 0uy ; 0uy |]
            ImmutableArray.Create<byte> [| 2uy ; 0uy ; 0uy ; 0uy |]
            ImmutableArray.Create<byte> [| 1uy ; 0uy ; 9uy ; byte 'a' |]
        ]

    let pick (choice : int) (items : 'a list) : 'a option =
        match items with
        | [] -> None
        | _ -> Some (List.item (choice % List.length items) items)

    /// The types an `ELEMENT_TYPE_CLASS` can name: a TypeDef or a TypeRef, never a TypeSpec.
    let private classTargets (scope : EmitScope) : TypeDefOrRef list =
        [
            for i in 1 .. (EmitScope.typeDefs scope).Count do
                yield TypeDefOrRef.TypeDef (TypeDefRid i)
            for i in 1 .. (EmitScope.typeRefs scope).Count do
                yield TypeDefOrRef.TypeRef (TypeRefRid i)
        ]

    /// The targets a `TypeDefOrRef` column can name: a TypeDef, a TypeRef or a TypeSpec.
    let typeDefOrRefs (scope : EmitScope) : TypeDefOrRef list =
        [
            yield! classTargets scope
            for i in 1 .. (EmitScope.typeSpecs scope).Count do
                yield TypeDefOrRef.TypeSpec (EmitScope.tryTypeSpecRid i scope).Value
        ]

    let compressedUnsigned (value : int) : byte list =
        if value < 0x80 then
            [ byte value ]
        elif value < 0x4000 then
            [ byte (0x80 ||| (value >>> 8)) ; byte value ]
        else
            [
                byte (0xC0 ||| (value >>> 24))
                byte (value >>> 16)
                byte (value >>> 8)
                byte value
            ]

    /// The element type a choice names, as ECMA-335 II.23.2.12 encodes it: a primitive, or a class
    /// already in the scope.
    let elementType (scope : EmitScope) (choice : int) : byte list =
        match choice % 6 with
        | 0 -> [ 0x08uy ] // int32
        | 1 -> [ 0x0Euy ] // string
        | 2 -> [ 0x1Cuy ] // object
        | 3 -> [ 0x02uy ] // bool
        | _ ->
            match pick choice (classTargets scope) with
            | None -> [ 0x08uy ]
            | Some (TypeDefOrRef.TypeDef rid) -> 0x12uy :: compressedUnsigned ((rid.Rid <<< 2) ||| 0)
            | Some (TypeDefOrRef.TypeRef rid) -> 0x12uy :: compressedUnsigned ((rid.Rid <<< 2) ||| 1)
            | Some (TypeDefOrRef.TypeSpec _) -> failwith "unreachable: classTargets holds no TypeSpec"

    let methodSignature (scope : EmitScope) (hasThis : bool) (parameters : int list) (returnType : int) =
        [
            yield (if hasThis then 0x20uy else 0x00uy)
            yield! compressedUnsigned parameters.Length
            yield!
                if returnType % 7 = 6 then
                    [ 0x01uy ]
                else
                    elementType scope returnType
            for p in parameters do
                yield! elementType scope p
        ]
        |> ImmutableArray.CreateRange

    let body (scope : EmitScope) (shape : BodyShape) : ImmutableArray<byte> option =
        match shape with
        | BodyShape.NoBody -> None
        | BodyShape.Tiny nops ->
            [
                yield byte (((nops + 1) <<< 2) ||| 0x2)
                yield! List.replicate nops 0x00uy
                yield 0x2Auy
            ]
            |> ImmutableArray.CreateRange
            |> Some
        | BodyShape.Fat (nops, maxStack, locals) ->
            let localsToken =
                match locals with
                | Some c when (EmitScope.standAloneSigs scope).Count > 0 ->
                    0x11000000 ||| (c % (EmitScope.standAloneSigs scope).Count + 1)
                | _ -> 0

            let codeSize = nops + 1

            [
                // Fat format, three dwords of header; `CorILMethod_InitLocals` when there are locals.
                yield! LittleEndianBytes.GetBytes (uint16 (0x3003 ||| (if localsToken = 0 then 0 else 0x10)))
                yield! LittleEndianBytes.GetBytes maxStack
                yield! LittleEndianBytes.GetBytes codeSize
                yield! LittleEndianBytes.GetBytes localsToken
                yield! List.replicate nops 0x00uy
                yield 0x2Auy
            ]
            |> ImmutableArray.CreateRange
            |> Some

    /// The owners a new `GenericParam` row may have: every type and method of the scope, whatever owns
    /// the scope's earlier rows.
    let genericParamOwners (scope : EmitScope) : TypeOrMethodDef list =
        [
            for i in 1 .. (EmitScope.typeDefs scope).Count do
                yield TypeOrMethodDef.TypeDef (TypeDefRid i)
            for i in 1 .. (EmitScope.methodDefs scope).Count do
                yield TypeOrMethodDef.MethodDef (MethodDefRid i)
        ]

    /// How many `GenericParam` rows the scope gives this owner.
    let genericParamCount (owner : TypeOrMethodDef) (scope : EmitScope) : int =
        EmitScope.genericParams scope
        |> Seq.filter (fun row -> row.Owner = owner)
        |> Seq.length

    let private intern (value : string) (applied : Applied) : StringOffset * Applied =
        let offset, scope = EmitScope.internString value applied.Scope

        offset,
        { applied with
            Scope = scope
        }

    let private internBlob (value : ImmutableArray<byte>) (applied : Applied) : BlobOffset * Applied =
        let offset, scope = EmitScope.internBlob value applied.Scope

        offset,
        { applied with
            Scope = scope
        }

    let private withScope (scope : EmitScope) (applied : Applied) : Applied =
        { applied with
            Scope = scope
        }

    let rec private applyOp (applied : Applied) (op : Op) : Applied =
        let scope = applied.Scope
        let typeDefCount = (EmitScope.typeDefs scope).Count
        let methodCount = (EmitScope.methodDefs scope).Count

        match op with
        | Op.AssemblyRef (name, version, withToken) ->
            let name, applied = intern name applied

            let token, applied =
                internBlob
                    (if withToken then
                         ImmutableArray.Create<byte>
                             [| 0xb7uy ; 0x7auy ; 0x5cuy ; 0x56uy ; 0x19uy ; 0x34uy ; 0xe0uy ; 0x89uy |]
                     else
                         ImmutableArray.Empty)
                    applied

            let row : AssemblyRefRow =
                {
                    Version =
                        {
                            Major = version
                            Minor = 0us
                            Build = 1us
                            Revision = 2us
                        }
                    Flags = enum<AssemblyFlags> 0
                    PublicKeyOrToken = token
                    Name = name
                    Culture = StringOffset 0
                    HashValue = BlobOffset 0
                }

            withScope (EmitScope.addAssemblyRef row applied.Scope |> snd) applied
        | Op.TypeRef (scopeChoice, name, ns) ->
            let scopes =
                [
                    yield ResolutionScope.Module
                    for i in 1 .. (EmitScope.assemblyRefs scope).Count do
                        yield ResolutionScope.AssemblyRef (AssemblyRefRid i)
                    for i in 1 .. (EmitScope.typeRefs scope).Count do
                        yield ResolutionScope.TypeRef (TypeRefRid i)
                ]

            let name, applied = intern name applied
            let ns, applied = intern ns applied

            let row : TypeRefRow =
                {
                    ResolutionScope = (pick scopeChoice scopes).Value
                    Name = name
                    Namespace = ns
                }

            withScope (EmitScope.addTypeRef row applied.Scope |> snd) applied
        | Op.TypeDef (name, ns, flags, extends) ->
            // Unique, so that no two top-level types share a name, which an image may not have.
            let name, applied = intern $"%s{name}`T%d{typeDefCount + 1}" applied
            let ns, applied = intern ns applied

            let row : TypeDefRow =
                {
                    Flags = (pick flags typeFlagChoices).Value
                    Name = name
                    Namespace = ns
                    Extends = extends |> Option.bind (fun c -> pick c (typeDefOrRefs scope))
                }

            withScope (EmitScope.addTypeDef row applied.Scope |> snd) applied
        | Op.Field (owner, name, flags, fieldType) ->
            let name, applied = intern name applied

            let signature, applied =
                internBlob (ImmutableArray.CreateRange (0x06uy :: elementType scope fieldType)) applied

            let row : FieldRow =
                {
                    Owner = TypeDefRid (owner % typeDefCount + 1)
                    Flags = (pick flags fieldFlagChoices).Value
                    Name = name
                    Signature = signature
                }

            withScope (EmitScope.addField row applied.Scope |> snd) applied
        | Op.Method (owner, name, flags, parameters, returnType, shape) ->
            let flags = (pick flags methodFlagChoices).Value
            let name, applied = intern name applied

            let signature, applied =
                internBlob
                    (methodSignature scope (not (flags.HasFlag MethodAttributes.Static)) parameters returnType)
                    applied

            let row : MethodDefRow =
                {
                    Owner = TypeDefRid (owner % typeDefCount + 1)
                    Body =
                        if flags.HasFlag MethodAttributes.Abstract then
                            None
                        else
                            body scope shape
                    ImplFlags = MethodImplAttributes.IL
                    Flags = flags
                    Name = name
                    Signature = signature
                }

            { withScope (EmitScope.addMethodDef row applied.Scope |> snd) applied with
                ParamCounts = applied.ParamCounts @ [ parameters.Length ]
                Replay = ParamTableReplay.addMethod applied.Replay
            }
        | Op.Param (methodChoice, sequence, name, flags) ->
            if methodCount = 0 then
                applied
            else
                let methodIndex = methodChoice % methodCount
                let sequence = uint16 (sequence % (List.item methodIndex applied.ParamCounts + 1))
                let step = ParamTableReplay.addParam (methodIndex + 1) sequence applied.Replay

                let event : ParamEvent =
                    {
                        Method = methodIndex + 1
                        Sequence = sequence
                        MethodCount = methodCount
                        EarlierSequences =
                            ParamTableReplay.paramRows applied.Replay
                            |> List.filter (fun (owner, _) -> owner = methodIndex + 1)
                            |> List.map snd
                        TableBefore = (ParamTableReplay.pointers applied.Replay).IsSome
                        Step = step
                    }

                let applied =
                    { applied with
                        ParamEvents = event :: applied.ParamEvents
                    }

                match step with
                | ParamTableReplay.Step.Stranded _ -> applied
                | ParamTableReplay.Step.Added (_, replay, _, _) ->
                    let name, applied = intern name applied

                    let row : ParamRow =
                        {
                            Owner = MethodDefRid (methodIndex + 1)
                            Flags = enum<ParameterAttributes> flags
                            Sequence = sequence
                            Name = name
                        }

                    { withScope (EmitScope.addParam row applied.Scope |> snd) applied with
                        Replay = replay
                    }
        | Op.InterfaceImpl (cls, iface) ->
            let row : InterfaceImplRow =
                {
                    Class = TypeDefRid (cls % typeDefCount + 1)
                    Interface = (pick iface (typeDefOrRefs scope)).Value
                }

            withScope (EmitScope.addInterfaceImpl row applied.Scope) applied
        | Op.MemberRef (parentChoice, name, parameters) ->
            let parents =
                [
                    for p in typeDefOrRefs scope do
                        match p with
                        | TypeDefOrRef.TypeDef rid -> yield MemberRefParent.TypeDef rid
                        | TypeDefOrRef.TypeRef rid -> yield MemberRefParent.TypeRef rid
                        | TypeDefOrRef.TypeSpec rid -> yield MemberRefParent.TypeSpec rid
                ]

            let name, applied = intern name applied

            let signature, applied =
                match parameters with
                | Some parameters -> internBlob (methodSignature scope true parameters 6) applied
                | None -> internBlob (ImmutableArray.Create<byte> [| 0x06uy ; 0x08uy |]) applied

            let row : MemberRefRow =
                {
                    Parent = (pick parentChoice parents).Value
                    Name = name
                    Signature = signature
                }

            let rid, scope = EmitScope.addMemberRef row applied.Scope

            { withScope scope applied with
                MethodRefs =
                    if parameters.IsSome then
                        applied.MethodRefs @ [ rid ]
                    else
                        applied.MethodRefs
            }
        | Op.StandAloneSig locals ->
            let signature, applied =
                [
                    yield 0x07uy
                    yield! compressedUnsigned locals.Length
                    for l in locals do
                        yield! elementType scope l
                ]
                |> ImmutableArray.CreateRange
                |> fun blob -> internBlob blob applied

            let row : StandAloneSigRow =
                {
                    Signature = signature
                }

            withScope (EmitScope.addStandAloneSig row applied.Scope |> snd) applied
        | Op.TypeSpec element ->
            let signature, applied =
                0x1Duy :: elementType scope element
                |> ImmutableArray.CreateRange
                |> fun blob -> internBlob blob applied

            let row : TypeSpecRow =
                {
                    Signature = signature
                }

            withScope (EmitScope.addTypeSpec row applied.Scope |> snd) applied
        | Op.MethodSpec (methodChoice, arguments) ->
            let methods =
                [
                    for i in 1..methodCount do
                        yield MethodDefOrRef.MethodDef (MethodDefRid i)
                    for r in applied.MethodRefs do
                        yield MethodDefOrRef.MemberRef r
                ]

            match pick methodChoice methods with
            | None -> applied
            | Some method ->
                let instantiation, applied =
                    [
                        yield 0x0Auy
                        yield! compressedUnsigned arguments.Length
                        for a in arguments do
                            yield! elementType scope a
                    ]
                    |> ImmutableArray.CreateRange
                    |> fun blob -> internBlob blob applied

                let row : MethodSpecRow =
                    {
                        Method = method
                        Instantiation = instantiation
                    }

                withScope (EmitScope.addMethodSpec row applied.Scope |> snd) applied
        | Op.MethodImpl (cls, bodyChoice, declaration) ->
            let methods =
                [
                    for i in 1..methodCount do
                        yield MethodDefOrRef.MethodDef (MethodDefRid i)
                    for r in applied.MethodRefs do
                        yield MethodDefOrRef.MemberRef r
                ]

            match pick bodyChoice methods, pick declaration methods with
            | Some bodyTarget, Some declarationTarget ->
                let row : MethodImplRow =
                    {
                        Class = TypeDefRid (cls % typeDefCount + 1)
                        Body = bodyTarget
                        Declaration = declarationTarget
                    }

                withScope (EmitScope.addMethodImpl row applied.Scope) applied
            | _ -> applied
        | Op.SetMethodImplFlags (methodChoice, flags) ->
            if methodCount = 0 then
                applied
            else
                let method = MethodDefRid (methodChoice % methodCount + 1)
                let flags = (pick flags methodImplFlagChoices).Value
                withScope (EmitScope.setMethodImplFlags method flags applied.Scope) applied
        | Op.SetTypeDefExtends (typeChoice, extendsChoice) ->
            // `TypeBuilder_SetParentType` is never called for the global type.
            if typeDefCount < 2 then
                applied
            else
                let typeDef = TypeDefRid (typeChoice % (typeDefCount - 1) + 2)
                let extends = (pick extendsChoice (typeDefOrRefs scope)).Value
                withScope (EmitScope.setTypeDefExtends typeDef extends applied.Scope) applied
        | Op.SetMethodBody (methodChoice, shape) ->
            if methodCount = 0 then
                applied
            else
                let method = MethodDefRid (methodChoice % methodCount + 1)

                let row = (EmitScope.methodDefs scope).[method.Rid - 1]

                match body scope shape with
                | Some filled when not (row.Flags.HasFlag MethodAttributes.Abstract) ->
                    withScope (EmitScope.setMethodBody method filled applied.Scope) applied
                | Some _
                | None -> applied
        | Op.GenericParam (ownerChoice, name, flags, constraintChoices) ->
            match pick ownerChoice (genericParamOwners scope) with
            | None -> applied
            | Some owner ->
                let name, applied = intern name applied

                let row : GenericParamRow =
                    {
                        Number = uint16 (genericParamCount owner scope)
                        Flags = (pick flags genericParamFlagChoices).Value
                        Owner = owner
                        Name = name
                    }

                // Choices may repeat a target, as CoreCLR's emitter adds a row for each token given.
                let constraints =
                    constraintChoices |> List.choose (fun c -> pick c (typeDefOrRefs applied.Scope))

                withScope (EmitScope.addGenericParam row constraints applied.Scope |> snd) applied
        | Op.Property (owner, name, flags, propertyType) ->
            let name, applied = intern name applied

            // The header `GetPropertySigHelper` writes, with `HASTHIS` for some.
            let signature, applied =
                internBlob
                    (ImmutableArray.CreateRange (
                        (if flags % 2 = 0 then 0x08uy else 0x28uy)
                        :: 0x00uy
                        :: elementType scope propertyType
                    ))
                    applied

            let row : PropertyRow =
                {
                    Owner = TypeDefRid (owner % typeDefCount + 1)
                    Flags = (pick flags propertyFlagChoices).Value
                    Name = name
                    Signature = signature
                }

            withScope (EmitScope.addProperty row applied.Scope |> snd) applied
        | Op.Event (owner, name, flags, eventType) ->
            let name, applied = intern name applied

            let row : EventRow =
                {
                    Owner = TypeDefRid (owner % typeDefCount + 1)
                    Flags = (pick flags eventFlagChoices).Value
                    Name = name
                    EventType = (pick eventType (typeDefOrRefs scope)).Value
                }

            withScope (EmitScope.addEvent row applied.Scope |> snd) applied
        | Op.MethodSemantics (associationChoice, semantics, methodChoice) ->
            applyOp applied (Op.MethodSemanticsRun (associationChoice, semantics, methodChoice, 1))
        | Op.MethodSemanticsRun (associationChoice, semantics, methodChoice, count) ->
            let propertyCount = (EmitScope.properties scope).Count
            let eventCount = (EmitScope.events scope).Count

            if propertyCount + eventCount = 0 || methodCount = 0 then
                applied
            else
                let association =
                    match associationChoice % (propertyCount + eventCount) with
                    | i when i < propertyCount -> HasSemantics.Property (EmitScope.tryPropertyRid (i + 1) scope).Value
                    | i -> HasSemantics.Event (EmitScope.tryEventRid (i - propertyCount + 1) scope).Value

                let scope =
                    (applied.Scope, [ 0 .. count - 1 ])
                    ||> List.fold (fun scope i ->
                        EmitScope.addMethodSemantics
                            {
                                Semantics = (pick semantics semanticsChoices).Value
                                Method = MethodDefRid ((methodChoice + i) % methodCount + 1)
                                Association = association
                            }
                            scope
                    )

                withScope scope applied

        | Op.CustomAttributeRun (ownerChoice, constructorChoice, blobChoice, count) ->
            let owners = customAttributeOwners scope
            let constructors = customAttributeConstructors scope

            if constructors.IsEmpty then
                applied
            else
                let owner = (pick ownerChoice owners).Value

                (applied, [ 0 .. count - 1 ])
                ||> List.fold (fun applied i ->
                    let value, applied =
                        internBlob (pick (blobChoice + i / 2) customAttributeBlobs).Value applied

                    let row : CustomAttributeRow =
                        {
                            Parent = owner
                            Constructor = (pick (constructorChoice + i / 2) constructors).Value
                            Value = value
                        }

                    withScope (EmitScope.addCustomAttribute row applied.Scope |> snd) applied
                )
        | Op.SetPseudoAttributeFlag (ownerChoice, attributeChoice) ->
            let flags =
                KnownCustomAttribute.all
                |> List.choose (fun known ->
                    match KnownCustomAttribute.effect known with
                    | KnownCustomAttributeEffect.SetsFlag flags -> Some flags
                    | KnownCustomAttributeEffect.ValidatesAndKeeps _
                    | KnownCustomAttributeEffect.Unmodelled -> None
                )

            let owner = (pick ownerChoice (customAttributeOwners scope)).Value

            match pick attributeChoice flags with
            | None -> applied
            | Some flags ->
                match EmitScopeDefinitions.addPseudoAttributeFlag flags owner scope with
                | Some scope -> withScope scope applied
                | None -> applied
        | Op.SetConstant (ownerChoice, valueChoice) ->
            match pick ownerChoice (constantOwners scope) with
            | None -> applied
            | Some owner ->
                match EmitScopeDefinitions.defineConstant owner (pick valueChoice constantValues).Value scope with
                | ConstantDefinition.Defined scope -> withScope scope applied
                | ConstantDefinition.DetachesAccessors -> applied

    let emptyScope (mvid : Guid) : EmitScope =
        let scope = EmitScope.create "RefEmit_InMemoryManifestModule" mvid
        let name, scope = EmitScope.internString "Generated" scope

        EmitScope.defineAssembly
            {
                HashAlgorithm = AssemblyHashAlgorithm.Sha1
                Version =
                    {
                        Major = 1us
                        Minor = 2us
                        Build = 3us
                        Revision = 4us
                    }
                Flags = enum<AssemblyFlags> 0
                PublicKey = BlobOffset 0
                Name = name
                Culture = StringOffset 0
            }
            scope

    let private start (mvid : Guid) : Applied =
        {
            Scope = emptyScope mvid
            ParamCounts = []
            MethodRefs = []
            Replay = ParamTableReplay.empty
            ParamEvents = []
        }

    /// The scope the operations make, applied in order, with the replay of CoreCLR's Param table beside it.
    /// An `Op.Param` that the replay finds would strand MethodDef rows is skipped.
    let applyGenerated (mvid : Guid) (ops : Op list) : Generated =
        let applied = List.fold applyOp (start mvid) ops

        let generated : Generated =
            {
                Scope = applied.Scope
                Replay = applied.Replay
                ParamEvents = List.rev applied.ParamEvents
            }

        generated

    let apply (mvid : Guid) (ops : Op list) : EmitScope = (applyGenerated mvid ops).Scope

    /// The scope before any operation, then after each in turn: `apply` of each prefix of `ops`.
    let applySteps (mvid : Guid) (ops : Op list) : EmitScope list =
        List.scan applyOp (start mvid) ops |> List.map _.Scope

    let genGuid : Gen<Guid> =
        Gen.arrayOfLength 16 (Gen.choose (0, 255) |> Gen.map byte) |> Gen.map Guid

    /// Custom attribute operations adding `total` rows: mostly one at a time, sometimes a run.
    let rec private genCustomAttributeOps (total : int) : Gen<Op list> =
        if total <= 0 then
            Gen.constant []
        else
            gen {
                let! owner = choice
                let! constructor = choice
                let! blob = choice
                let! count = Gen.frequency [ 6, Gen.constant 1 ; 1, Gen.choose (2, 30) ]
                let count = min count total
                let! rest = genCustomAttributeOps (total - count)
                return Op.CustomAttributeRun (owner, constructor, blob, count) :: rest
            }

    // Custom attributes are drawn apart from the other operations and inserted among them, so that the other
    // operations are drawn as they would be with no attributes: no other table's row has an attribute as its owner.
    // The table's size is drawn first, so that sizes below 17, from 17 to 24 and from 25 are each common.
    let genOps : Gen<Op list> =
        gen {
            let! ops =
                Gen.sized (fun size -> Gen.choose (0, 4 * size) |> Gen.bind (fun n -> Gen.listOfLength n genOp))
                |> Gen.map List.ofSeq

            let! total =
                Gen.frequency
                    [
                        1, Gen.constant 0
                        2, Gen.choose (1, 16)
                        2, Gen.choose (17, 24)
                        2, Gen.choose (25, 60)
                    ]

            let! attributeOps = genCustomAttributeOps total
            let! positions = Gen.listOfLength attributeOps.Length (Gen.choose (0, List.length ops))
            let attributes = List.zip (List.ofSeq positions) attributeOps

            let attributes =
                attributes
                |> List.ofSeq
                |> List.indexed
                |> List.sortBy (fun (i, (position, _)) -> position, i)

            return
                [
                    for position in 0 .. List.length ops do
                        for _, (at, op) in attributes do
                            if at = position then
                                yield op

                        if position < List.length ops then
                            yield ops.[position]
                ]
        }

    let genGenerated : Gen<Generated> = Gen.map2 applyGenerated genGuid genOps

    let genScope : Gen<EmitScope> = genGenerated |> Gen.map _.Scope

    // `MetadataReader` over the image's metadata, kept alive by the `PEReader` that owns it.
    let readImage (image : byte[]) : PEReader * MetadataReader =
        let pe = new PEReader (ImmutableArray.Create<byte> image)
        pe, pe.GetMetadataReader ()

    let token (handle : EntityHandle) : int =
        if handle.IsNil then 0 else MetadataTokens.GetToken handle

    /// One row of a table that does not need sorting, as the image holds it: heap offsets and tokens,
    /// without the derived list columns.
    let describeRows (reader : MetadataReader) : Map<TableIndex * int, obj> =
        let heap (h : StringHandle) = MetadataTokens.GetHeapOffset h
        let blob (h : BlobHandle) = MetadataTokens.GetHeapOffset h

        [
            for i in 1 .. reader.GetTableRowCount TableIndex.AssemblyRef do
                let r = reader.GetAssemblyReference (MetadataTokens.AssemblyReferenceHandle i)

                yield
                    (TableIndex.AssemblyRef, i),
                    box (r.Version, r.Flags, blob r.PublicKeyOrToken, heap r.Name, heap r.Culture)
            for i in 1 .. reader.GetTableRowCount TableIndex.TypeRef do
                let r = reader.GetTypeReference (MetadataTokens.TypeReferenceHandle i)
                yield (TableIndex.TypeRef, i), box (token r.ResolutionScope, heap r.Name, heap r.Namespace)
            for i in 1 .. reader.GetTableRowCount TableIndex.TypeDef do
                let r = reader.GetTypeDefinition (MetadataTokens.TypeDefinitionHandle i)
                yield (TableIndex.TypeDef, i), box (r.Attributes, heap r.Name, heap r.Namespace, token r.BaseType)
            for i in 1 .. reader.GetTableRowCount TableIndex.Field do
                let r = reader.GetFieldDefinition (MetadataTokens.FieldDefinitionHandle i)

                yield
                    (TableIndex.Field, i),
                    box (
                        r.Attributes,
                        heap r.Name,
                        blob r.Signature,
                        token (TypeDefinitionHandle.op_Implicit (r.GetDeclaringType ()))
                    )
            for i in 1 .. reader.GetTableRowCount TableIndex.MethodDef do
                let r = reader.GetMethodDefinition (MetadataTokens.MethodDefinitionHandle i)

                yield
                    (TableIndex.MethodDef, i),
                    box (
                        r.Attributes,
                        r.ImplAttributes,
                        heap r.Name,
                        blob r.Signature,
                        token (TypeDefinitionHandle.op_Implicit (r.GetDeclaringType ()))
                    )
            for i in 1 .. reader.GetTableRowCount TableIndex.Param do
                let r = reader.GetParameter (MetadataTokens.ParameterHandle i)
                yield (TableIndex.Param, i), box (r.Attributes, r.SequenceNumber, heap r.Name)
            for i in 1 .. reader.GetTableRowCount TableIndex.MemberRef do
                let r = reader.GetMemberReference (MetadataTokens.MemberReferenceHandle i)
                yield (TableIndex.MemberRef, i), box (token r.Parent, heap r.Name, blob r.Signature)
            for i in 1 .. reader.GetTableRowCount TableIndex.Event do
                let r = reader.GetEventDefinition (MetadataTokens.EventDefinitionHandle i)
                yield (TableIndex.Event, i), box (r.Attributes, heap r.Name, token r.Type)
            for i in 1 .. reader.GetTableRowCount TableIndex.StandAloneSig do
                let r = reader.GetStandaloneSignature (MetadataTokens.StandaloneSignatureHandle i)
                yield (TableIndex.StandAloneSig, i), box (blob r.Signature)
            for i in 1 .. reader.GetTableRowCount TableIndex.TypeSpec do
                let r = reader.GetTypeSpecification (MetadataTokens.TypeSpecificationHandle i)
                yield (TableIndex.TypeSpec, i), box (blob r.Signature)
            for i in 1 .. reader.GetTableRowCount TableIndex.MethodSpec do
                let r = reader.GetMethodSpecification (MetadataTokens.MethodSpecificationHandle i)
                yield (TableIndex.MethodSpec, i), box (token r.Method, blob r.Signature)
            for i in 1 .. reader.GetTableRowCount TableIndex.GenericParam do
                let r = reader.GetGenericParameter (MetadataTokens.GenericParameterHandle i)
                yield (TableIndex.GenericParam, i), box (token r.Parent, r.Index, r.Attributes, heap r.Name)
            for i in 1 .. reader.GetTableRowCount TableIndex.CustomAttribute do
                let r = reader.GetCustomAttribute (MetadataTokens.CustomAttributeHandle i)
                yield (TableIndex.CustomAttribute, i), box (token r.Parent, token r.Constructor, blob r.Value)
            for i in 1 .. reader.GetTableRowCount TableIndex.GenericParamConstraint do
                let r =
                    reader.GetGenericParameterConstraint (MetadataTokens.GenericParameterConstraintHandle i)

                yield
                    (TableIndex.GenericParamConstraint, i),
                    box (
                        MetadataTokens.GetRowNumber (GenericParameterHandle.op_Implicit r.Parameter : EntityHandle),
                        token r.Type
                    )
        ]
        |> Map.ofList

    /// <summary>
    /// Whether <c>after</c>, a row of <c>describeRows</c>, differs from <c>before</c> at most in what the emitter fills
    /// in after adding a row, which an extension of a scope may change while the row's type is not created: a method's
    /// implementation flags, a type's parent, and bits that a pseudo-attribute or a constant sets gained by a flags
    /// column (a constant's <c>HasDefault</c> is admitted here whether or not the owner has a <c>Constant</c> row). The
    /// masks are spelled out here, not taken from <c>KnownCustomAttribute.flagMask</c>, so that a test reading back an
    /// image does not take the rule it checks from the code it checks.
    /// </summary>
    let filledIn (table : TableIndex) (before : obj) (after : obj) : bool =
        let gained (mask : int) (was : int) (now : int) : bool =
            was &&& ~~~now = 0 && (now &&& ~~~was) &&& ~~~mask = 0

        if table = TableIndex.MethodDef then
            let attributes, _, name, signature, owner =
                unbox<MethodAttributes * MethodImplAttributes * int * int * int> before

            let attributes', _, name', signature', owner' =
                unbox<MethodAttributes * MethodImplAttributes * int * int * int> after

            (name, signature, owner) = (name', signature', owner')
            && gained 0x0800 (int attributes) (int attributes')
        elif table = TableIndex.TypeDef then
            let attributes, name, ns, _ = unbox<TypeAttributes * int * int * int> before
            let attributes', name', ns', _ = unbox<TypeAttributes * int * int * int> after
            (name, ns) = (name', ns') && gained 0x2400 (int attributes) (int attributes')
        elif table = TableIndex.Field then
            let attributes, name, signature, owner =
                unbox<FieldAttributes * int * int * int> before

            let attributes', name', signature', owner' =
                unbox<FieldAttributes * int * int * int> after

            (name, signature, owner) = (name', signature', owner')
            && gained 0x8280 (int attributes) (int attributes')
        elif table = TableIndex.Param then
            let attributes, sequence, name = unbox<ParameterAttributes * int * int> before
            let attributes', sequence', name' = unbox<ParameterAttributes * int * int> after

            (sequence, name) = (sequence', name')
            && gained 0x1013 (int attributes) (int attributes')
        elif table = TableIndex.Event then
            let attributes, name, eventType = unbox<EventAttributes * int * int> before
            let attributes', name', eventType' = unbox<EventAttributes * int * int> after

            (name, eventType) = (name', eventType')
            && gained 0x0200 (int attributes) (int attributes')
        else
            before = after

    /// <summary>
    /// The map rows (each parent's TypeDef RID and its list's start) and the pointer table's contents that
    /// CoreCLR's read-write metadata holds after adding members of these owners (TypeDef RIDs, in definition
    /// order), replayed one member at a time as <c>RegMeta::DefineProperty</c> with
    /// <c>CMiniMdRW::AddPropertyToPropertyMap</c> adds a property, and <c>RegMeta::_DefineEvent</c> with
    /// <c>AddEventToEventMap</c> an event: a map row at an owner's first member; the member appended
    /// directly to its map's run while that map is the last and no pointer table has started
    /// (<c>AddChildRowDirectForParent</c>), and otherwise through the pointer table at the end of its map's
    /// run (<c>AddChildRowIndirectForParent</c>). <c>None</c> when no pointer table started.
    /// </summary>
    let ownerMapReplay (owners : int list) : (int * int) list * int list option =
        // Each map's parent and its run of member RIDs, in map order.
        let mutable maps : (int * int list) list = []
        let mutable indirect = false

        owners
        |> List.iteri (fun index owner ->
            let rid = index + 1

            match maps |> List.tryFindIndex (fun (parent, _) -> parent = owner) with
            | None -> maps <- maps @ [ owner, [ rid ] ]
            | Some position ->
                if position <> maps.Length - 1 then
                    indirect <- true

                maps <-
                    maps
                    |> List.mapi (fun i (parent, run) -> if i = position then parent, run @ [ rid ] else parent, run)
        )

        let starts =
            maps
            |> List.mapFold (fun next (parent, run) -> (parent, next), next + run.Length) 1
            |> fst

        starts, (if indirect then Some (maps |> List.collect snd) else None)

    /// The raw rows of one of the image's small tables, each as its columns' values: `widths` gives each
    /// column's size in bytes, which must add up to the table's row size.
    let rawRows (pe : PEReader) (reader : MetadataReader) (table : TableIndex) (widths : int list) : int list list =
        let count = reader.GetTableRowCount table
        let rowSize = reader.GetTableRowSize table

        if count > 0 && rowSize <> List.sum widths then
            failwith $"%O{table}'s rows are %d{rowSize} bytes, not the %d{List.sum widths} the columns %A{widths} make"

        let offset = reader.GetTableMetadataOffset table
        let block = pe.GetMetadata().GetContent (offset, count * rowSize)

        [
            for row in 0 .. count - 1 do
                let mutable at = row * rowSize

                yield
                    [
                        for width in widths do
                            let value =
                                if width = 2 then
                                    int block.[at] ||| (int block.[at + 1] <<< 8)
                                else
                                    LittleEndianBytes.ToInt32 (block.AsSpan (at, 4))

                            at <- at + width
                            yield value
                    ]
        ]

    /// The image's rows of a map table (`PropertyMap` or `EventMap`), each its parent's TypeDef RID and
    /// its list's start, for an image whose tables are small enough for two-byte columns.
    let mapRows (pe : PEReader) (reader : MetadataReader) (table : TableIndex) : (int * int) list =
        rawRows pe reader table [ 2 ; 2 ] |> List.map (fun row -> row.[0], row.[1])

    /// The image's contents of a pointer table (`PropertyPtr` or `EventPtr`), or `None` when it has none.
    let pointerRows (pe : PEReader) (reader : MetadataReader) (table : TableIndex) : int list option =
        match rawRows pe reader table [ 2 ] with
        | [] -> None
        | rows -> Some (rows |> List.map List.head)

    /// The image's `ParamPtr` contents, or `None` when it has none.
    let paramPtrRows (pe : PEReader) (reader : MetadataReader) : int list option =
        match rawRows pe reader TableIndex.ParamPtr [ reader.GetTableRowSize TableIndex.ParamPtr ] with
        | [] -> None
        | rows -> Some (rows |> List.map List.head)

    /// The image's `MethodSemantics` rows in image order: each its semantics, its method's RID and its
    /// association's HasSemantics coded value.
    let methodSemanticsRows (pe : PEReader) (reader : MetadataReader) : (int * int * int) list =
        rawRows pe reader TableIndex.MethodSemantics [ 2 ; 2 ; 2 ]
        |> List.map (fun row -> row.[0], row.[1], row.[2])

    /// The constant the image holds for a field, parameter or property, found as SRM finds it, by searching the
    /// `Constant` table for the owner: its element type and its blob's bytes, or `None`.
    let imageConstant (reader : MetadataReader) (owner : HasConstant) : (ConstantTypeCode * byte list) option =
        let handle =
            match owner with
            | HasConstant.Field rid ->
                (reader.GetFieldDefinition (MetadataTokens.FieldDefinitionHandle rid.Rid)).GetDefaultValue ()
            | HasConstant.Param rid -> (reader.GetParameter (MetadataTokens.ParameterHandle rid.Rid)).GetDefaultValue ()
            | HasConstant.Property rid ->
                (reader.GetPropertyDefinition (MetadataTokens.PropertyDefinitionHandle rid.Rid)).GetDefaultValue ()

        if handle.IsNil then
            None
        else
            let constant = reader.GetConstant handle
            Some (constant.TypeCode, List.ofArray (reader.GetBlobBytes constant.Value))
