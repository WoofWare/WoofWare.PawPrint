namespace WoofWare.PawPrint.Test

open System.IO
open System.Reflection
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open System.Runtime.Loader
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `EncodedMethodBody.read` against real .NET's `MethodBase.GetMethodBody`, over every method of images
/// the test host has loaded. Reflection reports every column `read` does, a finally's and a fault's
/// class token included, though the last only in a private field.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestEncodedMethodBody =

    let private clauseField : string -> ExceptionHandlingClause -> int =
        let clauseType =
            typeof<obj>.Assembly.GetType ("System.Reflection.RuntimeExceptionHandlingClause", true)

        fun name ->
            let field =
                clauseType.GetField (name, BindingFlags.Instance ||| BindingFlags.NonPublic)

            if isNull field then
                failwith $"%O{clauseType} has no field %s{name}"

            fun clause -> field.GetValue clause :?> int

    let private catchToken : ExceptionHandlingClause -> int =
        clauseField "_catchMetadataToken"

    let private ofReflection (body : System.Reflection.MethodBody) : EncodedMethodBody =
        {
            MaxStack = body.MaxStackSize
            LocalsInit = body.InitLocals
            LocalSignatureToken = body.LocalSignatureMetadataToken
            Code =
                body.GetILAsByteArray ()
                |> System.Collections.Immutable.ImmutableArray.CreateRange
            Clauses =
                body.ExceptionHandlingClauses
                |> Seq.map (fun clause ->
                    {
                        Kind = LanguagePrimitives.EnumOfValue (uint16 clause.Flags)
                        TryOffset = clause.TryOffset
                        TryLength = clause.TryLength
                        HandlerOffset = clause.HandlerOffset
                        HandlerLength = clause.HandlerLength
                        ClassTokenOrFilterOffset =
                            if clause.Flags = ExceptionHandlingClauseOptions.Filter then
                                clause.FilterOffset
                            else
                                catchToken clause
                    }
                )
                |> System.Collections.Immutable.ImmutableArray.CreateRange
        }

    /// Structural equality over the arrays' elements, which `ImmutableArray`'s own does not give.
    let private comparable (body : EncodedMethodBody) =
        body.MaxStack, body.LocalsInit, body.LocalSignatureToken, Seq.toList body.Code, Seq.toList body.Clauses

    [<Test>]
    let ``every body of CoreLib reads as real .NET's reflection reports it`` () : unit =
        use stream = File.OpenRead HostImage.coreLibPath
        use pe = new PEReader (stream)
        let modul = typeof<obj>.Module
        let reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader pe

        let mutable absent = 0
        let kinds = System.Collections.Generic.HashSet<ExceptionHandlingClauseOptions> ()

        for handle in reader.MethodDefinitions do
            let token =
                MetadataTokens.GetToken (
                    System.Reflection.Metadata.MethodDefinitionHandle.op_Implicit handle
                    : System.Reflection.Metadata.EntityHandle
                )

            let expected = (modul.ResolveMethod token).GetMethodBody () |> Option.ofObj
            let actual = EncodedMethodBody.read pe handle

            match expected, actual with
            | None, None -> absent <- absent + 1
            | Some expected, Some actual ->
                for clause in expected.ExceptionHandlingClauses do
                    kinds.Add clause.Flags |> ignore<bool>

                if comparable actual <> comparable (ofReflection expected) then
                    failwith $"method 0x%08x{token}: reflection reports %O{ofReflection expected}, but read %O{actual}"
            | expected, actual ->
                failwith
                    $"method 0x%08x{token}: reflection reports a body: %b{expected.IsSome}; read found one: %b{actual.IsSome}"

        absent |> shouldBeGreaterThan 0

        kinds
        |> Seq.sort
        |> Seq.toList
        |> shouldEqual
            [
                ExceptionHandlingClauseOptions.Clause
                ExceptionHandlingClauseOptions.Filter
                ExceptionHandlingClauseOptions.Finally
                ExceptionHandlingClauseOptions.Fault
            ]

    /// Enough locals that a test can write a signature of its own over `Program.Locals`'s, and few enough
    /// that the blob's length prefix is one byte.
    let private localCount : int = 110

    /// `Program.Locals`, whose body has a fat header and a local signature of `localCount` or more
    /// `int32`s, as an image of its own, with the file offsets of that header and of the signature's
    /// first byte.
    let private imageWithLocal : byte[] * int * int =
        let bytes =
            let indices = [ 0 .. localCount - 1 ]
            let declared = indices |> List.map (fun i -> $"int x%d{i};") |> String.concat " "
            let set = indices |> List.map (fun i -> $"Set (out x%d{i});") |> String.concat " "

            Roslyn.compile
                [
                    "public static class Program { static void Set (out int x) => x = 1; "
                    + $"static int Locals () {{ %s{declared} %s{set} return x0; }} "
                    + "public static int Main (string[] args) => Locals (); }"
                ]

        use pe =
            new PEReader (System.Collections.Immutable.ImmutableArray.CreateRange bytes)

        let reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader pe

        let fileOffsetOfRva (rva : int) : int =
            let section =
                pe.PEHeaders.SectionHeaders.[pe.PEHeaders.GetContainingSectionIndex rva]

            rva - section.VirtualAddress + section.PointerToRawData

        let row =
            reader.MethodDefinitions
            |> Seq.map reader.GetMethodDefinition
            |> Seq.find (fun row -> reader.GetString row.Name = "Locals")

        let body =
            System.Reflection.Metadata.PEReaderExtensions.GetMethodBody (pe, row.RelativeVirtualAddress)

        let blob = (reader.GetStandaloneSignature body.LocalSignature).Signature
        (reader.GetBlobBytes blob).[0] |> shouldEqual 0x07uy

        (reader.GetBlobBytes blob).Length |> shouldBeSmallerThan 128

        // The length prefix is one byte.
        let signature =
            pe.PEHeaders.MetadataStartOffset
            + reader.GetHeapMetadataOffset HeapIndex.Blob
            + MetadataTokens.GetHeapOffset blob
            + 1

        bytes, fileOffsetOfRva row.RelativeVirtualAddress, signature

    /// What `read` makes of `Locals` once `patch` has edited the image, given the two offsets.
    let private readPatched (patch : byte[] -> int -> int -> unit) : EncodedMethodBody option =
        let original, header, signature = imageWithLocal
        let bytes = Array.copy original
        patch bytes header signature

        use pe =
            new PEReader (System.Collections.Immutable.ImmutableArray.CreateRange bytes)

        let reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader pe

        reader.MethodDefinitions
        |> Seq.find (fun handle -> reader.GetString (reader.GetMethodDefinition handle).Name = "Locals")
        |> EncodedMethodBody.read pe

    let private refusal (patch : byte[] -> int -> int -> unit) : string =
        let exc =
            Assert.Throws<System.Exception> (fun () -> readPatched patch |> ignore<EncodedMethodBody option>)

        exc.Message

    [<Test>]
    let ``an unpatched body with a local is read`` () : unit =
        (readPatched (fun _ _ _ -> ())).Value.LocalSignatureToken
        |> shouldEqual 0x11000001

    /// .NET 10's `GetMethodBody` throws `BadImageFormatException` for it (measured).
    [<Test>]
    let ``a local signature token of row 0 is refused`` () : unit =
        // The token is the header's last column, little-endian.
        refusal (fun bytes header _ -> bytes.[header + 8] <- 0uy)
        |> shouldContainText "0x11000000"

    /// .NET 10's `GetMethodBody` throws `VerificationException` for it (measured).
    [<Test>]
    let ``a local signature with a flag in its first byte is refused`` () : unit =
        refusal (fun bytes _ signature -> bytes.[signature] <- 0x27uy)
        |> shouldContainText "0x27"

    /// Makes local `index` of `Locals`, an `int32`, a `void`.
    let private makeLocalVoid (index : int) (bytes : byte[]) (signature : int) : unit =
        let at = signature + 2 + index
        bytes.[at] |> shouldEqual 0x08uy
        bytes.[at] <- 0x01uy

    /// .NET 10's `GetMethodBody` throws `VerificationException` for it (measured).
    [<Test>]
    let ``a void local before the last is refused`` () : unit =
        refusal (fun bytes _ signature -> makeLocalVoid 0 bytes signature)
        |> shouldContainText "void"

    /// .NET 10's `GetMethodBody` reports a last local of type `System.Void` (measured).
    [<Test>]
    let ``a void last local is read`` () : unit =
        let patched =
            readPatched (fun bytes _ signature ->
                let count = int bytes.[signature + 1]
                count |> shouldBeGreaterThan 1
                makeLocalVoid (count - 1) bytes signature
            )

        patched.Value.LocalSignatureToken |> shouldEqual 0x11000001

    /// The bytes of one type of a local signature, mostly well formed. The oracle loads the types of a
    /// signature CoreCLR accepts, so no byte here is 0x21 or 0x22 (`ELEMENT_TYPE_INTERNAL` and
    /// `ELEMENT_TYPE_CMOD_INTERNAL`), whose operand it would follow as a pointer.
    let rec private genType (depth : int) : Gen<byte list> =
        // Coded tokens: rows that exist, row 0, a row far out of range, and the tag that names no table.
        let token =
            Gen.elements
                [
                    0x04uy
                    0x05uy
                    0x08uy
                    0x09uy
                    0x00uy
                    0x01uy
                    0x7Cuy
                    0x7Duy
                    0x06uy
                    0x07uy
                ]

        let small = Gen.elements [ 0uy .. 2uy ]

        let primitive =
            Gen.elements [ 0x02uy ; 0x08uy ; 0x0Euy ; 0x16uy ; 0x18uy ; 0x19uy ; 0x1Cuy ]
            |> Gen.map List.singleton

        let anyByte =
            Gen.elements [ 0uy .. 255uy ]
            |> Gen.filter (fun b -> b <> 0x21uy && b <> 0x22uy)
            |> Gen.map List.singleton

        let leaf =
            Gen.frequency
                [
                    8, primitive
                    1, Gen.constant [ 0x01uy ]
                    1, anyByte
                    2, Gen.map2 (fun kind t -> [ kind ; t ]) (Gen.elements [ 0x11uy ; 0x12uy ]) token
                    1, Gen.map2 (fun kind i -> [ kind ; i ]) (Gen.elements [ 0x13uy ; 0x1Euy ]) small
                ]

        if depth = 0 then
            leaf
        else

        let inner = genType (depth - 1)

        // A count, and that many of what `item` generates.
        let counted (item : Gen<byte list>) : Gen<byte list> =
            gen {
                let! count = small
                let! items = Gen.listOfLength (int count) item
                return count :: List.concat items
            }

        Gen.frequency
            [
                4, leaf
                2, Gen.map2 (fun kind t -> kind :: t) (Gen.elements [ 0x0Fuy ; 0x10uy ; 0x1Duy ]) inner
                // Modifiers: `pinned`, a sentinel, and one that means nothing.
                1, Gen.map2 (fun kind t -> kind :: t) (Gen.elements [ 0x45uy ; 0x45uy ; 0x41uy ; 0x50uy ]) inner
                1, Gen.map3 (fun kind token t -> kind :: token :: t) (Gen.elements [ 0x1Fuy ; 0x20uy ]) token inner
                1,
                gen {
                    let! element = inner
                    let! rank = small
                    let! sizes = counted (Gen.map List.singleton small)
                    let! lowerBounds = counted (Gen.map List.singleton small)

                    return
                        0x14uy :: element
                        @ (if rank = 0uy then [ 0uy ] else rank :: sizes @ lowerBounds)
                }
                1, Gen.map2 (fun generic args -> 0x15uy :: generic @ args) inner (counted inner)
                2,
                gen {
                    let! convention = Gen.elements [ 0x0Buy ; 0x0Cuy ; 0x0Duy ; 0x0Fuy ; 0x00uy ; 0x09uy ]
                    let! flags = Gen.elements [ 0x00uy ; 0x00uy ; 0x20uy ; 0x40uy ; 0x60uy ; 0x10uy ]
                    let! count = small
                    let! returned = inner
                    let! arguments = Gen.listOfLength (int count) inner
                    return 0x1Buy :: (convention ||| flags) :: count :: returned @ List.concat arguments
                }
            ]

    /// Whether `read` refuses exactly the local signatures for which real .NET's `GetMethodBody` throws
    /// `VerificationException`. (It may throw something else for one it accepts, when it goes on to load
    /// a local's type.)
    [<Test>]
    let ``a local signature is refused exactly when real .NET rejects it`` () : unit =
        let mutable accepted = 0
        let mutable rejected = 0

        let realRejects (bytes : byte[]) : bool =
            let context = AssemblyLoadContext ("signature", isCollectible = true)

            try
                use stream = new MemoryStream (bytes)

                let locals =
                    context
                        .LoadFromStream(stream)
                        .GetType("Program", true)
                        .GetMethod ("Locals", BindingFlags.Static ||| BindingFlags.NonPublic)

                try
                    locals.GetMethodBody () |> ignore<System.Reflection.MethodBody>
                    false
                with
                | :? System.Security.VerificationException -> true
                | _ -> false
            finally
                context.Unload ()

        let property (types : byte list list) : bool =
            let original, _, signature = imageWithLocal
            let bytes = Array.copy original
            let available = int bytes.[signature - 1]

            // One more local, the `int32`s of the original signature, because CoreCLR does not check the
            // last.
            0x07uy :: byte (types.Length + 1) :: List.concat types
            |> List.truncate available
            |> List.iteri (fun i b -> bytes.[signature + i] <- b)

            use pe =
                new PEReader (System.Collections.Immutable.ImmutableArray.CreateRange bytes)

            let reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader pe

            let locals =
                reader.MethodDefinitions
                |> Seq.find (fun handle -> reader.GetString (reader.GetMethodDefinition handle).Name = "Locals")

            let refused =
                try
                    EncodedMethodBody.read pe locals |> ignore<EncodedMethodBody option>
                    false
                with _ ->
                    true

            if realRejects bytes then
                rejected <- rejected + 1
                refused
            else
                accepted <- accepted + 1
                not refused

        let types =
            Gen.choose (1, 4)
            |> Gen.bind (fun count -> Gen.listOfLength count (genType 2))
            |> Arb.fromGen

        Check.One (Config.QuickThrowOnFailure.WithMaxTest 2000, Prop.forAll types property)

        accepted |> shouldBeGreaterThan 200
        rejected |> shouldBeGreaterThan 200
