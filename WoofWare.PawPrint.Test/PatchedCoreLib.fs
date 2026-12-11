namespace WoofWare.PawPrint.Test

open System
open System.Buffers.Binary
open System.Collections.Immutable
open System.IO
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open FsUnitTyped

/// CoreLib images that state a different `AssemblyVersion` major from the host's, for tests of
/// what refuses a CoreLib by its major.
[<RequireQualifiedAccess>]
module PatchedCoreLib =

    /// A copy of the host's CoreLib whose AssemblyDef row states `major` and whose COFF header
    /// carries `machine` (the host CoreLib's own if `None`), written into `dir`.
    ///
    /// Assembly binding is by simple name and ignores the referenced version, so a directory
    /// holding this at the head of `DotnetRuntimeDirs` is where the guest's CoreLib comes from.
    let writeWithMachine (major : uint16) (machine : Machine option) (dir : string) : string =
        let bytes = File.ReadAllBytes HostImage.coreLibPath

        match machine with
        | None -> ()
        | Some machine ->
            // PE/COFF: the file offset of the PE signature is at 0x3C, and the COFF header's
            // Machine follows the four-byte signature.
            let coff =
                BinaryPrimitives.ReadInt32LittleEndian (ReadOnlySpan (bytes, 0x3C, 4)) + 4

            BinaryPrimitives.WriteUInt16LittleEndian (Span (bytes, coff, 2), uint16 machine)

            use peReader = new PEReader (ImmutableArray.Create<byte> bytes)
            peReader.PEHeaders.CoffHeader.Machine |> shouldEqual machine

        let offset =
            use peReader = new PEReader (ImmutableArray.Create<byte> bytes)
            let metadata = peReader.GetMetadataReader ()
            // ECMA-335 II.22.2: an Assembly row is HashAlgId (4 bytes), then MajorVersion (2 bytes).
            peReader.PEHeaders.MetadataStartOffset
            + metadata.GetTableMetadataOffset TableIndex.Assembly
            + 4

        // The offset is right if it finds the major the unpatched image states.
        BinaryPrimitives.ReadUInt16LittleEndian (ReadOnlySpan (bytes, offset, 2))
        |> int
        |> shouldEqual (typeof<obj>.Assembly.GetName().Version.Major)

        BinaryPrimitives.WriteUInt16LittleEndian (Span (bytes, offset, 2), major)

        let path = Path.Combine (dir, "System.Private.CoreLib.dll")
        File.WriteAllBytes (path, bytes)

        use peReader = new PEReader (ImmutableArray.Create<byte> bytes)

        let patchedDefinition = peReader.GetMetadataReader().GetAssemblyDefinition ()

        patchedDefinition.Version.Major |> shouldEqual (int major)

        path

    /// A copy of the host's CoreLib whose AssemblyDef row states `major`, written into `dir`
    /// (`writeWithMachine`).
    let write (major : uint16) (dir : string) : string = writeWithMachine major None dir
