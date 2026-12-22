namespace WoofWare.PawPrint.Test

open System.IO
open System.Reflection
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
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

    /// `Program.Locals`, whose body has a fat header and a local signature of nothing but `int32`s, as an image
    /// of its own, with the file offsets of that header and of the signature's first byte.
    let private imageWithLocal : byte[] * int * int =
        let bytes =
            Roslyn.compile
                [
                    """
public static class Program
{
    static void Set (out int x) => x = 1;
    static int Locals () { int x; int y; Set (out x); Set (out y); return x + y; }
    public static int Main (string[] args) => Locals ();
}
"""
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

        // The blob is shorter than 128 bytes, so its length prefix is one byte.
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
