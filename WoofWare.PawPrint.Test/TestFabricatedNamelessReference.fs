namespace WoofWare.PawPrint.Test

open System
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open NUnit.Framework

/// What `Assembly.GetType` throws when it meets an `AssemblyRef` whose simple name is empty, which no
/// compiler emits: CoreCLR has no display name for the assembly, and calls it `<Unknown>`.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFabricatedNamelessReference =

    /// An assembly which references one with no name: `Derived` has a base class there, and
    /// `Forwarded` is forwarded to it.
    let private fabricate () : byte[] =
        let metadata = MetadataBuilder ()
        let noString = Unchecked.defaultof<StringHandle>
        let noBlob = Unchecked.defaultof<BlobHandle>

        metadata.AddModule (
            0,
            metadata.GetOrAddString "Nameless.dll",
            metadata.GetOrAddGuid (Guid "0b1c5b1e-6b0f-4f39-8a51-9b7c1f0d2e63"),
            Unchecked.defaultof<GuidHandle>,
            Unchecked.defaultof<GuidHandle>
        )
        |> ignore<ModuleDefinitionHandle>

        metadata.AddAssembly (
            metadata.GetOrAddString "Nameless",
            Version (1, 0, 0, 0),
            noString,
            noBlob,
            Unchecked.defaultof<AssemblyFlags>,
            AssemblyHashAlgorithm.None
        )
        |> ignore<AssemblyDefinitionHandle>

        let nameless =
            metadata.AddAssemblyReference (
                noString,
                Version (1, 2, 3, 4),
                noString,
                noBlob,
                Unchecked.defaultof<AssemblyFlags>,
                noBlob
            )

        let baseClass =
            metadata.AddTypeReference (
                (AssemblyReferenceHandle.op_Implicit nameless : EntityHandle),
                noString,
                metadata.GetOrAddString "Base"
            )

        let addType (attributes : TypeAttributes) (name : string) (baseType : EntityHandle) : unit =
            metadata.AddTypeDefinition (
                attributes,
                noString,
                metadata.GetOrAddString name,
                baseType,
                MetadataTokens.FieldDefinitionHandle 1,
                MetadataTokens.MethodDefinitionHandle 1
            )
            |> ignore<TypeDefinitionHandle>

        addType Unchecked.defaultof<TypeAttributes> "<Module>" Unchecked.defaultof<EntityHandle>
        addType TypeAttributes.Public "Derived" (TypeReferenceHandle.op_Implicit baseClass : EntityHandle)

        // `tdForwarder`, which `TypeAttributes` has no name for.
        metadata.AddExportedType (
            enum<TypeAttributes> 0x00200000,
            noString,
            metadata.GetOrAddString "Forwarded",
            (AssemblyReferenceHandle.op_Implicit nameless : EntityHandle),
            0
        )
        |> ignore<ExportedTypeHandle>

        let image = BlobBuilder ()

        ManagedPEBuilder(
            PEHeaderBuilder (imageCharacteristics = Characteristics.Dll),
            MetadataRootBuilder metadata,
            BlobBuilder ()
        )
            .Serialize
            image
        |> ignore<BlobContentId>

        image.ToArray ()

    [<TestCase "Derived">]
    [<TestCase "Forwarded">]
    let ``a reference with no name is reported as unknown`` (typeName : string) : unit =
        FabricatedGuest.runLoadedByName
            "Nameless"
            (fabricate ())
            "NamelessDriver"
            $$"""
using System.IO;
using System.Reflection;

public static class Driver
{
    public static int Main ()
    {
        try
        {
            Assembly.Load ("Nameless").GetType ("{{typeName}}", true);
            return 1;
        }
        catch (FileNotFoundException e)
        {
            if (e.FileName != "<Unknown>") return 2;
            if (e.Message != "Could not load file or assembly '<Unknown>'. The system cannot find the file specified.\n") return 3;
            if (e.HResult != unchecked((int)0x80070002)) return 4;
            return 7;
        }
    }
}
"""
            7
