namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable

/// Images which carry CoreLib's name, state a chosen `AssemblyVersion` major and hold nothing else,
/// for tests of what refuses a CoreLib by its major.
[<RequireQualifiedAccess>]
module StubCoreLib =

    /// An image named `System.Private.CoreLib` whose AssemblyDef row states `major`, written into
    /// `dir`.
    ///
    /// It declares no type of CoreLib's, and its machine is an AnyCPU image's, which names no native
    /// runtime. So whatever refuses it for its major asked for the major before anything else.
    ///
    /// Assembly binding is by simple name and ignores the referenced version, so a directory
    /// holding this at the head of `DotnetRuntimeDirs` is where the guest's CoreLib comes from.
    let write (major : uint16) (dir : string) : string =
        let fileName = "System.Private.CoreLib.dll"
        let metadata = MetadataBuilder ()

        metadata.AddModule (
            0,
            metadata.GetOrAddString fileName,
            metadata.GetOrAddGuid (Guid.NewGuid ()),
            GuidHandle (),
            GuidHandle ()
        )
        |> ignore<ModuleDefinitionHandle>

        metadata.AddAssembly (
            metadata.GetOrAddString "System.Private.CoreLib",
            Version (int major, 0, 0, 0),
            StringHandle (),
            BlobHandle (),
            enum<AssemblyFlags> 0,
            AssemblyHashAlgorithm.Sha1
        )
        |> ignore<AssemblyDefinitionHandle>

        // ECMA-335 II.22.37: the first TypeDef row is the pseudo-class holding global members.
        metadata.AddTypeDefinition (
            TypeAttributes.NotPublic,
            StringHandle (),
            metadata.GetOrAddString "<Module>",
            EntityHandle (),
            MetadataTokens.FieldDefinitionHandle 1,
            MetadataTokens.MethodDefinitionHandle 1
        )
        |> ignore<TypeDefinitionHandle>

        let image = BlobBuilder ()

        ManagedPEBuilder(
            PEHeaderBuilder (machine = Machine.I386, imageCharacteristics = Characteristics.Dll),
            MetadataRootBuilder metadata,
            BlobBuilder ()
        )
            .Serialize
            image
        |> ignore<BlobContentId>

        let path = Path.Combine (dir, fileName)
        File.WriteAllBytes (path, image.ToArray ())
        path
