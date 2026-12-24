namespace WoofWare.PawPrint.Test

open System
open System.Collections.Generic
open System.IO
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open System.Text.RegularExpressions
open NUnit.Framework

/// The library must never read the machine it runs on: a replay would then depend on the machine
/// that produced it. This holds the library assemblies (`WoofWare.PawPrint` and every
/// `WoofWare.PawPrint.*` assembly it or `WoofWare.PawPrint.Analysis` references, so a new library
/// project is covered without being listed) to calling none of the BCL members below, except where
/// an allowance names the calling method and says why.
///
/// The scan reads each assembly's IL, so it sees what the compiler emitted however the source
/// spelled it. It sees only direct references: a host read inside a BCL or FSharp.Core method the
/// library calls (`printfn` writes to the console) is invisible to it, as is a member reached
/// through reflection by a string. The denied list is not exhaustive; extend it when a new way to
/// read the host turns up.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestNoHostReads =

    /// A BCL member, or every member of a type, whose answer depends on the machine running PawPrint.
    type private Denied =
        {
            /// The type's full name, as metadata spells it.
            Type : string
            /// `None` denies every member of `Type`.
            Member : string option
            /// `Some n` denies only the overloads taking `n` parameters.
            Parameters : int option
        }

    let private denied : Denied list =
        let wholeType (name : string) : Denied =
            {
                Type = name
                Member = None
                Parameters = None
            }

        let members (name : string) (ms : string list) : Denied list =
            ms
            |> List.map (fun m ->
                {
                    Type = name
                    Member = Some m
                    Parameters = None
                }
            )

        [
            // The process's environment, command line, current directory, OS and processor count,
            // newline convention, and the host's own AppContext switches.
            yield wholeType "System.Environment"
            yield wholeType "System.AppContext"
            yield wholeType "System.OperatingSystem"
            yield wholeType "System.Runtime.InteropServices.RuntimeInformation"
            yield wholeType "System.Diagnostics.Process"
            yield wholeType "System.Console"
            // Clocks.
            yield! members "System.DateTime" [ "get_Now" ; "get_UtcNow" ; "get_Today" ]
            yield! members "System.DateTimeOffset" [ "get_Now" ; "get_UtcNow" ]
            yield! members "System.TimeProvider" [ "get_System" ]
            yield wholeType "System.Diagnostics.Stopwatch"
            // Randomness.
            yield! members "System.Guid" [ "NewGuid" ; "CreateVersion7" ]
            yield wholeType "System.Random"
            yield wholeType "System.Security.Cryptography.RandomNumberGenerator"
            // The host's filesystem, and paths resolved against its current directory.
            yield wholeType "System.IO.File"
            yield wholeType "System.IO.Directory"
            yield wholeType "System.IO.FileSystemInfo"
            yield wholeType "System.IO.FileInfo"
            yield wholeType "System.IO.DirectoryInfo"
            yield wholeType "System.IO.FileStream"
            yield wholeType "System.IO.RandomAccess"
            yield wholeType "System.IO.DriveInfo"
            yield! members "System.IO.Path" [ "GetFullPath" ; "GetTempPath" ; "GetTempFileName" ]
            // The host's byte order, and conversions between values and bytes in it.
            yield!
                members
                    "System.BitConverter"
                    [
                        "IsLittleEndian"
                        "GetBytes"
                        "TryWriteBytes"
                        "ToChar"
                        "ToInt16"
                        "ToUInt16"
                        "ToInt32"
                        "ToUInt32"
                        "ToInt64"
                        "ToUInt64"
                        "ToInt128"
                        "ToUInt128"
                        "ToHalf"
                        "ToSingle"
                        "ToDouble"
                    ]
            // The parts of WoofWare.DotnetRuntimeLocator which look at the machine: all but
            // `ConfigProperties.Parse`, whose overload without a platform asks which this is.
            yield wholeType "WoofWare.DotnetRuntimeLocator.DotnetRuntime"
            yield wholeType "WoofWare.DotnetRuntimeLocator.DotnetEnvironmentInfo"
            yield
                {
                    Type = "WoofWare.DotnetRuntimeLocator.ConfigProperties"
                    Member = Some "Parse"
                    Parameters = Some 3
                }
        ]

    let private isDenied (typeName : string) (memberName : string) (parameters : int option) : bool =
        denied
        |> List.exists (fun d ->
            d.Type = typeName
            && (
                match d.Member with
                | None -> true
                | Some m -> m = memberName
            )
            && (d.Parameters.IsNone || d.Parameters = parameters)
        )

    /// A host read the rule allows, and why it is not one the rule is about.
    type private Allowance =
        {
            /// The library assembly's simple name.
            Assembly : string
            /// The outermost type whose code makes the call: an F# module, or a class. The optimiser
            /// moves calls between a function and the closures it builds, and copies a call into
            /// every site it inlines a function at, so a Debug and a Release build agree on which
            /// types make a call, not on which methods or how often.
            Module : string
            /// The denied member, as `Type::Member`.
            Callee : string
            Reason : string
        }

    let private allowances : Allowance list =
        let assemblyFile =
            "reads an assembly the host named, from a guest's or a framework's directory in HostConfig, and keys the parse cache by that file's identity so a changed file is parsed again: explicit filesystem operations, on whose bytes alone the run depends"

        let pdbFile =
            "reads the portable PDB beside an assembly the host named, for sequence points in diagnostics"

        let directoryListing =
            "lists a directory the host named in HostConfig, to find the assemblies in it"

        let allow (assembly : string) (moduleName : string) (reason : string) (callees : string list) : Allowance list =
            callees
            |> List.map (fun callee ->
                {
                    Assembly = assembly
                    Module = moduleName
                    Callee = callee
                    Reason = reason
                }
            )

        [
            yield!
                allow
                    "WoofWare.PawPrint.Domain"
                    "WoofWare.PawPrint.Assembly"
                    assemblyFile
                    [
                        "System.IO.File::ReadAllBytes"
                        "System.IO.FileInfo::.ctor"
                        "System.IO.FileInfo::get_Length"
                        "System.IO.FileSystemInfo::get_FullName"
                        "System.IO.FileSystemInfo::get_LastWriteTimeUtc"
                        "System.IO.FileSystemInfo::get_Exists"
                    ]
            yield!
                allow
                    "WoofWare.PawPrint.Domain"
                    "WoofWare.PawPrint.PortablePdb"
                    pdbFile
                    [
                        "System.IO.Path::GetFullPath"
                        "System.IO.FileInfo::.ctor"
                        "System.IO.FileInfo::get_Length"
                        "System.IO.FileSystemInfo::get_Exists"
                        "System.IO.FileSystemInfo::ResolveLinkTarget"
                        "System.IO.File::OpenRead"
                    ]
            yield!
                allow
                    "WoofWare.PawPrint.Loader"
                    "WoofWare.PawPrint.AssemblyBinding"
                    directoryListing
                    [ "System.IO.Directory::EnumerateFiles" ]
            yield!
                allow
                    "WoofWare.PawPrint.Loader"
                    "WoofWare.PawPrint.AssemblyProbe"
                    directoryListing
                    [ "System.IO.Directory::EnumerateFiles" ]
        ]

    /// Each IL opcode's operand type, keyed by its encoding (a two-byte opcode as `0xFE00 ||| b`),
    /// from the BCL's own table of opcodes.
    let private operandTypes : IReadOnlyDictionary<int, System.Reflection.Emit.OperandType> =
        typeof<System.Reflection.Emit.OpCodes>.GetFields (BindingFlags.Public ||| BindingFlags.Static)
        |> Array.choose (fun (field : FieldInfo) ->
            match field.GetValue (null : obj) with
            | :? System.Reflection.Emit.OpCode as op -> Some (int (uint16 op.Value), op.OperandType)
            | _ -> None
        )
        |> readOnlyDict

    /// The metadata tokens of every method and field operand in `body`, `ldtoken`'s included.
    let private memberOperands (body : MethodBodyBlock) : int list =
        let mutable reader = body.GetILReader ()
        let tokens = ResizeArray<int> ()

        while reader.RemainingBytes > 0 do
            let first = int (reader.ReadByte ())

            let code =
                if first = 0xFE then
                    0xFE00 ||| int (reader.ReadByte ())
                else
                    first

            match operandTypes.TryGetValue code with
            | false, _ -> failwith $"IL opcode 0x%X{code} is not in System.Reflection.Emit.OpCodes"
            | true, operand ->
                match operand with
                | System.Reflection.Emit.OperandType.InlineMethod
                | System.Reflection.Emit.OperandType.InlineField
                // `ldtoken`, which an expression tree uses to name the member it will call.
                | System.Reflection.Emit.OperandType.InlineTok -> tokens.Add (reader.ReadInt32 ())
                | System.Reflection.Emit.OperandType.InlineSwitch ->
                    let count = reader.ReadInt32 ()
                    reader.Offset <- reader.Offset + 4 * count
                | System.Reflection.Emit.OperandType.InlineNone -> ()
                | System.Reflection.Emit.OperandType.ShortInlineBrTarget
                | System.Reflection.Emit.OperandType.ShortInlineI
                | System.Reflection.Emit.OperandType.ShortInlineVar -> reader.Offset <- reader.Offset + 1
                | System.Reflection.Emit.OperandType.InlineVar -> reader.Offset <- reader.Offset + 2
                | System.Reflection.Emit.OperandType.InlineI8
                | System.Reflection.Emit.OperandType.InlineR -> reader.Offset <- reader.Offset + 8
                | _ -> reader.Offset <- reader.Offset + 4

        List.ofSeq tokens

    let private typeReferenceName (metadata : MetadataReader) (handle : TypeReferenceHandle) : string =
        let rec go (handle : TypeReferenceHandle) : string =
            let t = metadata.GetTypeReference handle
            let name = metadata.GetString t.Name

            match t.ResolutionScope.Kind with
            | HandleKind.TypeReference -> go (TypeReferenceHandle.op_Explicit t.ResolutionScope) + "+" + name
            | _ ->
                match metadata.GetString t.Namespace with
                | "" -> name
                | ns -> ns + "." + name

        go handle

    /// The full name of the type a member reference's parent names, when that is a type defined
    /// in another assembly, possibly instantiated.
    let private parentTypeName (metadata : MetadataReader) (parent : EntityHandle) : string option =
        match parent.Kind with
        | HandleKind.TypeReference -> Some (typeReferenceName metadata (TypeReferenceHandle.op_Explicit parent))
        | HandleKind.TypeSpecification ->
            let spec =
                metadata.GetTypeSpecification (TypeSpecificationHandle.op_Explicit parent)

            let mutable blob = metadata.GetBlobReader spec.Signature

            match blob.ReadSignatureTypeCode () with
            | SignatureTypeCode.GenericTypeInstance ->
                blob.ReadSignatureTypeCode () |> ignore<SignatureTypeCode>
                let generic = blob.ReadTypeHandle ()

                match generic.Kind with
                | HandleKind.TypeReference ->
                    Some (typeReferenceName metadata (TypeReferenceHandle.op_Explicit generic))
                | _ -> None
            | _ -> None
        | _ -> None

    /// How many parameters the method `reference` names takes, or `None` if it names a field.
    let private parameterCount (metadata : MetadataReader) (reference : MemberReference) : int option =
        match reference.GetKind () with
        | MemberReferenceKind.Method ->
            let mutable signature = metadata.GetBlobReader reference.Signature
            let header = signature.ReadSignatureHeader ()

            if header.IsGeneric then
                signature.ReadCompressedInteger () |> ignore<int>

            Some (signature.ReadCompressedInteger ())
        | _ -> None

    /// The type, name and number of parameters (`None` for a field) of the member of another
    /// assembly's type which a token names.
    let rec private externalMember (metadata : MetadataReader) (token : int) : (string * string * int option) option =
        let handle = MetadataTokens.EntityHandle token

        match handle.Kind with
        | HandleKind.MemberReference ->
            let reference =
                metadata.GetMemberReference (MemberReferenceHandle.op_Explicit handle)

            parentTypeName metadata reference.Parent
            |> Option.map (fun t -> t, metadata.GetString reference.Name, parameterCount metadata reference)
        | HandleKind.MethodSpecification ->
            let spec =
                metadata.GetMethodSpecification (MethodSpecificationHandle.op_Explicit handle)

            externalMember metadata (MetadataTokens.GetToken spec.Method)
        | _ -> None

    /// F# names a closure or a generated helper after its source line (`readFile@1488`); dropping
    /// the line keeps an allowance from going stale on an edit above it.
    let private withoutLineNumbers (name : string) : string =
        Regex.Replace (name, @"@\d+(-\d+)*", "@")

    let private typeDefinitionName (metadata : MetadataReader) (handle : TypeDefinitionHandle) : string =
        let rec go (handle : TypeDefinitionHandle) : string =
            let t = metadata.GetTypeDefinition handle
            let name = metadata.GetString t.Name
            let declaring = t.GetDeclaringType ()

            if declaring.IsNil then
                match metadata.GetString t.Namespace with
                | "" -> name
                | ns -> ns + "." + name
            else
                go declaring + "/" + name

        withoutLineNumbers (go handle)

    /// The library assemblies: `WoofWare.PawPrint`, `WoofWare.PawPrint.Analysis`, and every
    /// `WoofWare.PawPrint.*` assembly either references, transitively.
    let private libraryAssemblies : Assembly list =
        let isLibrary (name : AssemblyName) : bool =
            match name.Name with
            | null -> false
            | n ->
                n = "WoofWare.PawPrint"
                || n.StartsWith ("WoofWare.PawPrint.", StringComparison.Ordinal)

        let rec close (seen : Map<string, Assembly>) (todo : Assembly list) : Map<string, Assembly> =
            match todo with
            | [] -> seen
            | a :: rest ->
                let name = a.GetName().Name |> Option.ofObj |> Option.defaultValue ""

                if seen.ContainsKey name then
                    close seen rest
                else
                    let references =
                        a.GetReferencedAssemblies ()
                        |> Array.filter isLibrary
                        |> Array.map Assembly.Load
                        |> List.ofArray

                    close (seen.Add (name, a)) (references @ rest)

        close
            Map.empty
            [
                typeof<WoofWare.PawPrint.IlMachineState>.Assembly
                typeof<WoofWare.PawPrint.Analysis.Escapes>.Assembly
            ]
        |> Map.toList
        |> List.map snd

    /// For one assembly image, how many times each outermost type's code refers to each denied
    /// member (keyed by that type and `Type::Member`), and how many references to other assemblies'
    /// members the scan decoded at all.
    let private scanImage (image : byte[]) : Map<string * string, int> * int =
        use pe = new PEReader (new MemoryStream (image, false))
        let metadata = pe.GetMetadataReader ()
        let mutable found = Map.empty
        let mutable decoded = 0

        // F# puts a module's top-level values' initialisation in a startup class `$M` in a namespace
        // of its own (`<StartupCode$...>`, `<TopLevelFunctions$...>`); its code is module M's.
        let topLevelByName =
            metadata.TypeDefinitions
            |> Seq.map (fun h -> typeDefinitionName metadata h)
            |> Seq.filter (fun name -> not (name.Contains '/'))
            |> Seq.groupBy (fun name -> name.Substring (name.LastIndexOf '.' + 1))
            |> Seq.choose (fun (simple, fullNames) ->
                match List.ofSeq fullNames with
                | [ fullName ] -> Some (simple, fullName)
                | _ -> None
            )
            |> Map.ofSeq

        let moduleOf (outermost : string) : string =
            let simple = outermost.Substring (outermost.LastIndexOf '.' + 1)

            if outermost.StartsWith '<' && simple.StartsWith '$' then
                topLevelByName.TryFind (simple.Substring 1) |> Option.defaultValue outermost
            else
                outermost

        for typeHandle in metadata.TypeDefinitions do
            let typeName = typeDefinitionName metadata typeHandle

            for methodHandle in (metadata.GetTypeDefinition typeHandle).GetMethods () do
                let methodDef = metadata.GetMethodDefinition methodHandle

                if methodDef.RelativeVirtualAddress <> 0 then
                    let outermost = moduleOf (typeName.Split('/').[0])

                    for token in memberOperands (pe.GetMethodBody methodDef.RelativeVirtualAddress) do
                        match externalMember metadata token with
                        | None -> ()
                        | Some (t, m, parameters) ->
                            decoded <- decoded + 1

                            if isDenied t m parameters then
                                let key = outermost, t + "::" + m
                                found <- found.Change (key, fun n -> Some (1 + Option.defaultValue 0 n))

        found, decoded

    /// `scanImage` over every library assembly, keyed by the assembly's simple name too.
    let private scan () : Map<string * string * string, int> * Map<string, int> =
        let results =
            libraryAssemblies
            |> List.map (fun assembly ->
                let name = assembly.GetName().Name |> Option.ofObj |> Option.defaultValue ""

                let path =
                    match assembly.Location with
                    | null
                    | "" -> failwith $"%s{name} was loaded without a file, so there is no IL of it to read"
                    | path -> path

                name, scanImage (File.ReadAllBytes path)
            )

        let found =
            results
            |> List.collect (fun (name, (found, _)) ->
                found
                |> Map.toList
                |> List.map (fun ((moduleName, callee), n) -> (name, moduleName, callee), n)
            )
            |> Map.ofList

        let decoded =
            results |> List.map (fun (name, (_, decoded)) -> name, decoded) |> Map.ofList

        found, decoded

    /// `scan ()`, once, for the two tests over it.
    let private libraryScan : Lazy<Map<string * string * string, int> * Map<string, int>> =
        lazy (scan ())

    /// A fixture whose every host read is known, in each shape the compiler emits one: a direct call,
    /// a generic method's instantiation, a call inside a lambda's closure, a call after a `switch`
    /// (whose variable-length operand the walk must step over), an expression tree's `ldtoken`, and a
    /// static field's `ldsfld`.
    let private fixture : string =
        """
using System;
using System.Linq.Expressions;
using WoofWare.DotnetRuntimeLocator;

public static class Probe
{
    public static string Plain() => Environment.GetEnvironmentVariable("X");

    public static int[] Generic() => Random.Shared.GetItems<int>(new[] { 1, 2 }, 3);

    public static Func<long> InLambda() => () => DateTime.UtcNow.Ticks;

    public static Expression<Func<Guid>> InExpressionTree() => () => Guid.NewGuid();

    public static object ThisPlatform() => ConfigProperties.Parse(null, DevRuntimeConfig.Absent, null);

    public static object NamedPlatform() =>
        ConfigProperties.Parse(null, DevRuntimeConfig.Absent, null, HostPlatform.Unix);

    public static bool AField() => BitConverter.IsLittleEndian;

    public static bool SpanWriter(Span<byte> destination) => BitConverter.TryWriteBytes(destination, 1);

    public static Guid AfterSwitch(int k)
    {
        switch (k)
        {
            case 0: return Guid.Empty;
            case 1: return Guid.Empty;
            case 2: return Guid.Empty;
            default: return Guid.NewGuid();
        }
    }
}
"""

    [<Test>]
    let ``the scan finds host reads in every shape the compiler emits`` () : unit =
        let image =
            Roslyn.compileAssembly
                "NoHostReadsFixture"
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
                [
                    Microsoft.CodeAnalysis.MetadataReference.CreateFromFile
                        typeof<WoofWare.DotnetRuntimeLocator.ConfigProperties>.Assembly.Location
                ]
                [ fixture ]

        let found, _ = scanImage image

        let byCallee =
            found
            |> Map.toList
            |> List.groupBy (fun ((_, callee), _) -> callee)
            |> List.map (fun (callee, uses) -> callee, uses |> List.sumBy snd)
            |> Map.ofList

        let expected =
            Map.ofList
                [
                    "System.Environment::GetEnvironmentVariable", 1
                    "System.Random::get_Shared", 1
                    "System.Random::GetItems", 1
                    "System.DateTime::get_UtcNow", 1
                    "System.Guid::NewGuid", 2
                    "System.BitConverter::IsLittleEndian", 1
                    "System.BitConverter::TryWriteBytes", 1
                    "WoofWare.DotnetRuntimeLocator.ConfigProperties::Parse", 1
                ]

        if byCallee <> expected then
            failwith $"The scan found %A{byCallee} in the fixture, where it holds exactly %A{expected}"

    /// Every reference `found` that no allowance covers, and every allowance its module no longer
    /// uses; each is (assembly, module, callee).
    let private problems
        (found : Set<string * string * string>)
        (allowed : Set<string * string * string>)
        : string list
        =
        let unallowed =
            Set.difference found allowed
            |> Seq.map (fun (assembly, moduleName, callee) ->
                $"%s{assembly}: %s{moduleName}'s code refers to %s{callee}, which no allowance covers"
            )

        let unused =
            Set.difference allowed found
            |> Seq.map (fun (assembly, moduleName, callee) ->
                $"%s{assembly}: an allowance lets %s{moduleName} refer to %s{callee}, which its code no longer does; delete the allowance"
            )

        Seq.append unallowed unused |> List.ofSeq

    [<Test>]
    let ``a read no allowance covers, and an allowance nothing uses, are both problems`` () : unit =
        let found = Set.ofList [ "A", "M", "X::read" ; "A", "M", "X::allowed" ]
        let allowed = Set.ofList [ "A", "M", "X::allowed" ; "A", "N", "X::stale" ]
        let reported = problems found allowed

        if
            reported.Length <> 2
            || not (
                reported
                |> List.exists (fun p -> p.Contains "X::read" && p.Contains "no allowance")
            )
            || not (
                reported
                |> List.exists (fun p -> p.Contains "X::stale" && p.Contains "no longer")
            )
        then
            failwith $"Expected exactly the uncovered X::read and the stale X::stale, but got %A{reported}"

    [<Test>]
    let ``the library assemblies read nothing from the host`` () : unit =
        let found, _ = libraryScan.Force ()

        let allowed =
            allowances |> List.map (fun a -> a.Assembly, a.Module, a.Callee) |> Set.ofList

        match problems (found.Keys |> Set.ofSeq) allowed with
        | [] -> ()
        | reported ->
            failwith (
                "The library must not read the host (see the root AGENTS.md, \"Determinism and the emulated kernel\"). Take the value from the emulated kernel or HostConfig instead, or give a deliberate use an allowance in TestNoHostReads saying why:\n"
                + String.concat "\n" reported
            )

    [<Test>]
    let ``the scan decodes references in every library assembly`` () : unit =
        let _, decoded = libraryScan.Force ()

        let expected =
            [
                "WoofWare.PawPrint"
                "WoofWare.PawPrint.Analysis"
                "WoofWare.PawPrint.Domain"
                "WoofWare.PawPrint.Loader"
                "WoofWare.PawPrint.Semantics"
                "WoofWare.PawPrint.TypeSystem"
            ]

        let missing =
            expected
            |> List.filter (fun name -> (decoded.TryFind name |> Option.defaultValue 0) = 0)

        if not missing.IsEmpty then
            let names = String.concat ", " missing
            failwith $"The scan decoded no reference to another assembly's member in: %s{names}"
