namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.IO
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open System.Text.RegularExpressions
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Which kind of method Domain makes of a method row with no ordinary IL-method flags, checked
/// against what real .NET does when it calls that same row.
///
/// The rows are every combination of the flags CoreCLR's `MethodTableBuilder` reads to decide
/// between an FCall, a P/Invoke and an IL method: `PinvokeImpl`, `UnmanagedExport`,
/// `InternalCall`, an `ImplMap` row, an IL body, and generic arity. No compiler emits most of
/// them, so each is hand-built. The method lives outside CoreLib, where each kind fails on real
/// .NET in its own way when called, and that failure is the oracle: a P/Invoke cannot find its
/// library, an FCall is refused because it is outside CoreLib, a method with no IL is a bad
/// image, and one with IL returns.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFabricatedNativeKind =

    /// The flags of the method row under test.
    type Shape =
        {
            PinvokeImpl : bool
            UnmanagedExport : bool
            InternalCall : bool
            ImplMap : bool
            IlBody : bool
            Generic : bool
        }

        override this.ToString () : string =
            [
                if this.PinvokeImpl then
                    "PinvokeImpl"
                if this.UnmanagedExport then
                    "UnmanagedExport"
                if this.InternalCall then
                    "InternalCall"
                if this.ImplMap then
                    "ImplMap"
                if this.IlBody then
                    "IlBody"
                if this.Generic then
                    "Generic"
            ]
            |> function
                | [] -> "none"
                | flags -> String.Join ("+", flags)

    let shapes : Shape list =
        [
            for bits in 0..63 do
                {
                    PinvokeImpl = bits &&& 1 <> 0
                    UnmanagedExport = bits &&& 2 <> 0
                    InternalCall = bits &&& 4 <> 0
                    ImplMap = bits &&& 8 <> 0
                    IlBody = bits &&& 16 <> 0
                    Generic = bits &&& 32 <> 0
                }
        ]

    let private missingLibrary : string = "pawprint-no-such-library"

    /// An executable whose `Main` calls `Natives.M`, a static `void M()` (instantiated at `int`
    /// if generic) whose row has `shape`'s flags.
    let private fabricate (shape : Shape) : byte[] =
        let name = "NativeKind"
        let metadata = MetadataBuilder ()
        let ilStream = BlobBuilder ()
        let bodies = MethodBodyStreamEncoder ilStream

        metadata.AddModule (
            0,
            metadata.GetOrAddString $"%s{name}.dll",
            metadata.GetOrAddGuid (Guid "3b0e1c52-6d2e-4f63-9d6a-6a4f3f0f6b11"),
            GuidHandle (),
            GuidHandle ()
        )
        |> ignore<ModuleDefinitionHandle>

        metadata.AddAssembly (
            metadata.GetOrAddString name,
            Version (1, 0, 0, 0),
            StringHandle (),
            BlobHandle (),
            enum<AssemblyFlags> 0,
            AssemblyHashAlgorithm.None
        )
        |> ignore<AssemblyDefinitionHandle>

        let systemRuntime =
            metadata.AddAssemblyReference (
                metadata.GetOrAddString "System.Runtime",
                Version (8, 0, 0, 0),
                StringHandle (),
                metadata.GetOrAddBlob (
                    ImmutableArray.Create<byte> (0xb0uy, 0x3fuy, 0x5fuy, 0x7fuy, 0x11uy, 0xd5uy, 0x0auy, 0x3auy)
                ),
                enum<AssemblyFlags> 0,
                BlobHandle ()
            )

        let object =
            metadata.AddTypeReference (
                AssemblyReferenceHandle.op_Implicit systemRuntime,
                metadata.GetOrAddString "System",
                metadata.GetOrAddString "Object"
            )

        let library = metadata.AddModuleReference (metadata.GetOrAddString missingLibrary)

        let voidSignature (genericArity : int) : BlobHandle =
            let blob = BlobBuilder ()

            BlobEncoder(blob)
                .MethodSignature(genericParameterCount = genericArity)
                .Parameters (0, (fun returnType -> returnType.Void ()), (fun _ -> ()))

            metadata.GetOrAddBlob blob

        let ret () : int =
            let code = InstructionEncoder (BlobBuilder ())
            code.OpCode ILOpCode.Ret
            bodies.AddMethodBody code

        // Rows are numbered in the order they are added: `Main` is MethodDef 1, and `M` is 2.
        let m = MetadataTokens.MethodDefinitionHandle 2

        let callee : EntityHandle =
            if shape.Generic then
                let instantiation = BlobBuilder ()
                BlobEncoder(instantiation).MethodSpecificationSignature(1).AddArgument().Int32 ()

                MethodSpecificationHandle.op_Implicit (
                    metadata.AddMethodSpecification (
                        MethodDefinitionHandle.op_Implicit m,
                        metadata.GetOrAddBlob instantiation
                    )
                )
            else
                MethodDefinitionHandle.op_Implicit m

        let mainBody =
            let code = InstructionEncoder (BlobBuilder ())
            code.Call callee
            code.OpCode ILOpCode.Ret
            bodies.AddMethodBody code

        let main =
            metadata.AddMethodDefinition (
                MethodAttributes.Public
                ||| MethodAttributes.Static
                ||| MethodAttributes.HideBySig,
                MethodImplAttributes.IL,
                metadata.GetOrAddString "Main",
                voidSignature 0,
                mainBody,
                ParameterHandle ()
            )

        let attributes =
            MethodAttributes.Public
            ||| MethodAttributes.Static
            ||| MethodAttributes.HideBySig
            ||| (if shape.PinvokeImpl then
                     MethodAttributes.PinvokeImpl
                 else
                     enum 0)
            ||| (if shape.UnmanagedExport then
                     MethodAttributes.UnmanagedExport
                 else
                     enum 0)

        let implAttributes =
            if shape.InternalCall then
                MethodImplAttributes.InternalCall
            else
                MethodImplAttributes.IL

        let added =
            metadata.AddMethodDefinition (
                attributes,
                implAttributes,
                metadata.GetOrAddString "M",
                voidSignature (if shape.Generic then 1 else 0),
                (if shape.IlBody then ret () else -1),
                ParameterHandle ()
            )

        if added <> m then
            failwith $"fabricated M is %A{added}, not the MethodDef 2 that Main calls"

        if shape.Generic then
            metadata.AddGenericParameter (
                MethodDefinitionHandle.op_Implicit m,
                GenericParameterAttributes.None,
                metadata.GetOrAddString "T",
                0
            )
            |> ignore<GenericParameterHandle>

        if shape.ImplMap then
            metadata.AddMethodImport (
                m,
                MethodImportAttributes.CallingConventionCDecl,
                metadata.GetOrAddString "m",
                library
            )

        metadata.AddTypeDefinition (
            TypeAttributes.Class,
            StringHandle (),
            metadata.GetOrAddString "<Module>",
            EntityHandle (),
            MetadataTokens.FieldDefinitionHandle 1,
            main
        )
        |> ignore<TypeDefinitionHandle>

        metadata.AddTypeDefinition (
            TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed,
            StringHandle (),
            metadata.GetOrAddString "Program",
            TypeReferenceHandle.op_Implicit object,
            MetadataTokens.FieldDefinitionHandle 1,
            main
        )
        |> ignore<TypeDefinitionHandle>

        metadata.AddTypeDefinition (
            TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed,
            StringHandle (),
            metadata.GetOrAddString "Natives",
            TypeReferenceHandle.op_Implicit object,
            MetadataTokens.FieldDefinitionHandle 1,
            m
        )
        |> ignore<TypeDefinitionHandle>

        let pe =
            ManagedPEBuilder (
                PEHeaderBuilder.CreateExecutableHeader (),
                MetadataRootBuilder metadata,
                ilStream,
                entryPoint = main
            )

        let blob = BlobBuilder ()
        pe.Serialize blob |> ignore<BlobContentId>
        blob.ToArray ()

    /// What Domain makes of `M`, or the message with which it refuses the image.
    let private domainKind (image : byte[]) : Result<string, string> =
        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        use stream = new MemoryStream (image)

        let read =
            try
                Ok (Assembly.read loggerFactory (Some "NativeKind.dll") stream)
            with e ->
                Error e.Message

        match read with
        | Error refusal -> Error refusal
        | Ok assembly ->
            use assembly = assembly

            let m =
                assembly.Methods.Values
                |> Seq.filter (fun method -> method.Name = "M")
                |> Seq.exactlyOne

            match m.Body with
            | MethodBody.PInvoke ->
                match m.TryNativeImport with
                | Some import -> Ok $"PInvoke %s{import.ModuleName}!%s{import.EntryPointName}"
                | None -> Ok "PInvoke with no import"
            | MethodBody.InternalCall ->
                match m.TryNativeImport with
                | None -> Ok "InternalCall"
                | Some _ -> Ok "InternalCall with an import"
            | MethodBody.Il _ -> Ok "Il"
            | MethodBody.MissingIl -> Ok "MissingIl"
            | MethodBody.AsyncIl _
            | MethodBody.RuntimeProvided _
            | MethodBody.Abstract as body -> Ok $"%A{body}"

    /// How real .NET ends when `Main` calls `M`: a normal exit, or the type of the exception that
    /// escapes.
    let private realOutcome (image : byte[]) : string =
        match RealRuntime.executeWithRealRuntime [||] image with
        | RealRuntimeResult.NormalExit code -> $"exit %i{code}"
        | RealRuntimeResult.UnhandledException report ->
            let exceptionType = Regex.Match (report, @"System\.[A-Za-z.]*Exception")

            if exceptionType.Success then
                exceptionType.Value
            else
                failwith $"real .NET's report names no exception type: %s{report}"
        | RealRuntimeResult.Aborted (observed, _) -> $"aborted: %O{observed}"
        | RealRuntimeResult.SignalTerminated signal -> $"killed by %O{signal}"

    /// The real outcome each Domain kind predicts for a method outside CoreLib.
    let private predicted (kind : string) : string =
        match kind with
        | "InternalCall" -> "System.Security.SecurityException"
        | "Il" -> "exit 0"
        | "MissingIl" -> "System.BadImageFormatException"
        | kind when kind = $"PInvoke %s{missingLibrary}!m" -> "System.DllNotFoundException"
        | kind -> failwith $"Domain's kind %s{kind} predicts nothing about real .NET"

    let shapeCases : TestCaseData seq =
        shapes
        |> Seq.map (fun shape -> TestCaseData(shape).SetName $"native kind of {shape}")

    /// Domain refuses every row flagged `PinvokeImpl` that is not a P/Invoke with an import, even
    /// where CoreCLR makes an FCall or an IL method of it, because some of CoreCLR's checks on
    /// whether to load the type read that flag alone.
    let private refusedConservatively (shape : Shape) : bool =
        shape.PinvokeImpl && (shape.UnmanagedExport || not shape.ImplMap)

    /// Rows whose kind Domain cannot represent: CoreCLR makes a P/Invoke with no library of an
    /// `InternalCall` with an IL body and no `PinvokeImpl` flag. Real .NET refuses to load each of
    /// these outside CoreLib, so the comparison with it cannot see whether Domain refuses them.
    let private unrepresentable (shape : Shape) : bool =
        shape.InternalCall && shape.IlBody && not shape.PinvokeImpl

    [<TestCaseSource(nameof shapeCases)>]
    let ``Domain makes of a method row the kind of method CoreCLR makes of it`` (shape : Shape) : unit =
        let image = fabricate shape
        let real = realOutcome image
        let domain = domainKind image

        if refusedConservatively shape || unrepresentable shape then
            match domain with
            | Error _ -> ()
            | Ok kind -> failwith $"Domain made %s{kind} of %O{shape}, which it must refuse"

        match domain with
        | Ok kind ->
            // A kind is what CoreCLR makes of a row in a type it loads; a type it refuses to load
            // has none to compare.
            if real <> "System.TypeLoadException" then
                real |> shouldEqual (predicted kind)
        | Error refusal ->
            // Domain may refuse a row for which no kind it could have answered predicts what real
            // .NET does, such as one that crashes the process.
            let predictable =
                [ "InternalCall" ; "Il" ; "MissingIl" ; $"PInvoke %s{missingLibrary}!m" ]
                |> List.map predicted

            if List.contains real predictable && not (refusedConservatively shape) then
                failwith $"Domain refused %O{shape} (%s{refusal}), but real .NET ended with %s{real}"

            refusal |> shouldContainText "CoreCLR"
