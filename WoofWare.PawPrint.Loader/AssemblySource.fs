namespace WoofWare.PawPrint

/// <summary>
/// What the binder binds an assembly reference from: the trusted platform assemblies, the map
/// from simple name to file which the host gives the runtime. A name in it binds to that file,
/// and to nothing else if the file is missing; a name outside it does not bind.
/// </summary>
/// <remarks>
/// This is a type abbreviation, so a signature that names it is the same signature as one that
/// names <c>TrustedPlatformAssemblies</c>.
/// </remarks>
type AssemblySource = TrustedPlatformAssemblies
