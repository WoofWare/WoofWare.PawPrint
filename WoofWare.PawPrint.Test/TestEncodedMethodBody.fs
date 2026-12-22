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
