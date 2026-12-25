namespace WoofWare.PawPrint

open System
open System.Reflection
open System.Reflection.Metadata

type AssemblyReference =
    {
        /// A handle relative to the specified assembly.
        Handle : AssemblyReferenceHandle * AssemblyName
        /// <summary>
        /// The definition identity of the assembly whose row this is: <c>Handle</c>'s assembly name,
        /// serialised as <c>AssemblyDefinition.FullName</c> is, and stored for the same reason.
        /// </summary>
        ReferencingAssemblyFullName : string
        /// <summary>
        /// The row's <c>Culture</c> column verbatim, empty for a neutral one. <c>Name</c> has the
        /// culture normalised by the host, which can turn one that names a culture into the neutral one.
        /// </summary>
        CultureName : string
        Flags : AssemblyFlags
        Name : AssemblyName
        /// <summary>
        /// <c>Name</c> serialised to a display name: this reference's <em>reference identity</em>, which
        /// <c>LoadedAssemblies</c> binds to a definition identity.
        /// </summary>
        /// <remarks>
        /// Stored rather than recomputed from <c>Name</c>, for the reason <c>AssemblyDefinition.FullName</c>
        /// is: a metadata-derived <c>AssemblyName</c> carries the public key rather than its token, and
        /// <c>AssemblyName.FullName</c> hashes the key to derive the token on every call.
        /// </remarks>
        FullName : string
        Version : Version
    }

[<RequireQualifiedAccess>]
module AssemblyReference =
    /// The reference at <paramref name="handle"/> in the assembly <paramref name="referencing"/> defines,
    /// whose metadata <paramref name="reader"/> reads.
    let make
        (reader : MetadataReader)
        (handle : AssemblyReferenceHandle)
        (referencing : WoofWare.PawPrint.AssemblyDefinition)
        : AssemblyReference
        =
        let ref = reader.GetAssemblyReference handle
        let name = ref.GetAssemblyName ()

        {
            Handle = handle, referencing.Name
            ReferencingAssemblyFullName = referencing.FullName
            CultureName = reader.GetString ref.Culture
            Flags = ref.Flags
            Name = name
            FullName = name.FullName
            Version = ref.Version
        }
