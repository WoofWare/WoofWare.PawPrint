namespace WoofWare.PawPrint.Test

open System
open System.Collections.Generic
open System.IO
open System.Runtime.CompilerServices
open Microsoft.CodeAnalysis
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// A parse is kept for as long as anything uses its assembly, and `Assembly.readFile` keeps one until
/// the process ends. So what an image says once, and what a reader would otherwise make again for
/// every row or instruction that mentions it, a parse holds once.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestParseSharing =

    let private corelib () : DumpedAssembly =
        let _, loggerFactory = LoggerFactory.makeTest ()
        Assembly.readFile loggerFactory HostImage.coreLibPath

    /// The bodies of `assembly`'s methods.
    let private bodies (assembly : DumpedAssembly) : MethodInstructions seq =
        assembly.Methods.Values
        |> Seq.choose (fun method ->
            match method.Body with
            | MethodBody.Il body
            | MethodBody.AsyncIl body -> Some body
            | MethodBody.InternalCall
            | MethodBody.PInvoke
            | MethodBody.RuntimeProvided _
            | MethodBody.Abstract
            | MethodBody.MissingIl -> None
        )

    /// Fails unless every value under one key is one object, and there are far more values than keys, so
    /// that not sharing them would show.
    let private shouldBeShared<'key, 'a when 'key : equality and 'key : not null and 'a : not struct>
        (values : ('key * 'a) seq)
        : unit
        =
        let first = Dictionary<'key, 'a> ()
        let mutable count = 0

        for key, value in values do
            count <- count + 1

            match first.TryGetValue key with
            | true, held ->
                if not (Object.ReferenceEquals (held, value)) then
                    failwith $"%O{key} is held more than once"
            | false, _ -> first.Add (key, value)

        count |> shouldBeGreaterThan (5 * first.Count)

    [<Test>]
    let ``every type identity of an image spells its assembly with one string`` () : unit =
        let corelib = corelib ()

        let rec identities (ty : TypeDefn) : ResolvedTypeIdentity list =
            match ty with
            | TypeDefn.FromDefinition (identity, _) -> [ identity ]
            | TypeDefn.GenericInstantiation (generic, arguments) ->
                identities generic @ (arguments |> Seq.collect identities |> List.ofSeq)
            | TypeDefn.OneDimensionalArrayLowerBoundZero element
            | TypeDefn.Array (element, _)
            | TypeDefn.Byref element
            | TypeDefn.Pointer element -> identities element
            | _ -> []

        let names =
            seq {
                for method in corelib.Methods.Values do
                    yield method.RequiredDeclaringType.AssemblyFullName

                    for parameter in method.Signature.ParameterTypes do
                        for identity in identities parameter do
                            yield identity.AssemblyFullName

                for field in corelib.Fields.Values do
                    yield field.DeclaringType.AssemblyFullName

                    for identity in identities field.Signature do
                        yield identity.AssemblyFullName

                for spec in corelib.TypeSpecs.Values do
                    for identity in identities spec.Signature do
                        yield identity.AssemblyFullName
            }

        names |> Seq.map (fun name -> name, name) |> shouldBeShared

        for name in names do
            Object.ReferenceEquals (name, corelib.DefinitionFullName) |> shouldEqual true

    [<Test>]
    let ``rows that name one entry of the strings heap share its string`` () : unit =
        let corelib = corelib ()

        seq {
            for ty in corelib.TypeDefs.Values do
                yield ty.Namespace
                yield ty.Name

            for method in corelib.Methods.Values do
                yield method.Name
                yield method.RequiredDeclaringType.Namespace
                yield method.RequiredDeclaringType.Name

                match method.TryMetadata with
                | None -> ()
                | Some facts ->
                    for parameter in facts.Parameters do
                        yield parameter.Name

            for field in corelib.Fields.Values do
                yield field.Name
        }
        |> Seq.map (fun name -> name, name)
        |> shouldBeShared

    [<Test>]
    let ``every occurrence of an instruction with no operand is one object`` () : unit =
        seq {
            for body in bodies (corelib ()) do
                for struct (op, _) in body.Instructions do
                    match op with
                    | IlOp.Nullary opcode -> yield opcode, op
                    | _ -> ()
        }
        |> shouldBeShared

    [<Test>]
    let ``every token of an image's instructions names its assembly with one AssemblyName`` () : unit =
        let corelib = corelib ()
        let mutable tokens = 0

        for body in bodies corelib do
            for struct (op, _) in body.Instructions do
                match op with
                | IlOp.UnaryMetadataToken (_, MetadataOperand.FromMetadata sourced) ->
                    tokens <- tokens + 1

                    Object.ReferenceEquals (sourced.SourceAssembly, corelib.Name)
                    |> shouldEqual true
                | _ -> ()

        tokens |> shouldBeGreaterThan 100000

    /// An assembly, and the array it was read from, which nothing refers to once this returns unless
    /// the assembly does.
    [<MethodImpl(MethodImplOptions.NoInlining)>]
    let private readFromArray () : WeakReference * DumpedAssembly =
        let image =
            Roslyn.compileAssembly
                "ReadFromArray"
                OutputKind.DynamicallyLinkedLibrary
                []
                [ "public static class C { public static int One () { return 1; } }" ]

        let _, loggerFactory = LoggerFactory.makeTest ()
        use stream = new MemoryStream (image, false)
        WeakReference image, AssemblyApi.read loggerFactory None stream

    /// The reader has the image in memory of its own, which the GC does not manage. A parse that kept
    /// the stream as well would hold the image twice.
    [<Test>]
    let ``a parse does not keep the bytes it was read from`` () : unit =
        let bytes, assembly = readFromArray ()

        // The youngest generation first, because collecting the whole of the test host's heap is slow.
        for generation in 0 .. GC.MaxGeneration do
            if bytes.IsAlive then
                GC.Collect (generation, GCCollectionMode.Forced, true)

        bytes.IsAlive |> shouldEqual false
        GC.KeepAlive assembly
