namespace WoofWare.PawPrint

/// <summary>
/// What the binder binds an assembly reference from. Today it is a list of directories, searched in
/// order: a reference binds to the first <c>&lt;simple name&gt;.dll</c> found along it, matching the
/// file name ignoring case.
/// </summary>
/// <remarks>
/// This is a type abbreviation, so a signature that names it is the same signature as one that names
/// <c>string seq</c>. It will become the trusted platform assemblies: the map from simple name to file
/// which the host gives the runtime, and from which the binder will then bind.
/// </remarks>
type AssemblySource = string seq
