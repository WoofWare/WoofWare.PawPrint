namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Natives whose C passes an integer that a managed declaration may type as an enum. A guest may declare any type
/// there, and real .NET passes that type as what it is rather than as what it is called.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestNativeEnumDeclarations =

    /// Somewhere that a native's declaration names such an enum.
    type private Site =
        {
            /// The namespace and name of the enum that the BCL's own declaration uses.
            Namespace : string
            EnumName : string
            Declaration : string
            /// Calls the native with `default` for the enum, and is true if it answered as it should.
            Call : string
            /// The declarations that the native's handler says it implements.
            Implemented : string
        }

    let private sites : Site list =
        [
            {
                Namespace = ""
                EnumName = "Error"
                Declaration =
                    "[DllImport(Lib, EntryPoint = \"SystemNative_ConvertErrorPlatformToPal\")] static extern Error Native(int raw);"
                Call = "Native(0).Equals(default(Error))"
                Implemented = "int (int platformErrno), which may return an enum over int"
            }
            {
                Namespace = ""
                EnumName = "Error"
                Declaration =
                    "[DllImport(Lib, EntryPoint = \"SystemNative_ConvertErrorPalToPlatform\")] static extern int Native(Error pal);"
                Call = "Native(default) == 0"
                Implemented = "int (int error), where error may be an enum over int"
            }
            {
                Namespace = ""
                EnumName = "SysLogPriority"
                Declaration =
                    "[DllImport(Lib, EntryPoint = \"SystemNative_SysLog\")] static extern void Native(SysLogPriority priority, byte* message, byte* argument);"
                Call = "Log()"
                Implemented = "void (int priority, byte* message, byte* arg1), where priority may be an enum over int"
            }
            {
                Namespace = ""
                EnumName = "Signals"
                Declaration =
                    "[DllImport(Lib, EntryPoint = \"SystemNative_Kill\")] static extern int Native(int pid, Signals signal);"
                Call = "Native(Environment.ProcessId, default) == 0"
                Implemented = "int (int pid, int signal), where signal may be an enum over int"
            }
            {
                Namespace = ""
                EnumName = "SysConfName"
                Declaration =
                    "[DllImport(Lib, EntryPoint = \"SystemNative_SysConf\")] static extern long Native(SysConfName name);"
                Call = "Native(default) == -1"
                Implemented = "long (int name), where name may be an enum over int"
            }
            {
                Namespace = "System.Runtime.InteropServices"
                EnumName = "PosixSignal"
                Declaration =
                    "[DllImport(Lib, EntryPoint = \"SystemNative_GetPlatformSignalNumber\")] static extern int Native(PosixSignal signal);"
                Call = "Native(default) == 0"
                Implemented = "int (int signal), where signal may be an enum over int"
            }
            {
                Namespace = "System.Net.NetworkInformation"
                EnumName = "TcpState"
                Declaration =
                    "[DllImport(Lib, EntryPoint = \"SystemNative_MapTcpState\")] static extern TcpState Native(int tcpState);"
                Call = "Native(0).Equals(default(TcpState))"
                Implemented = "int (int tcpState), which may return an enum over int"
            }
        ]

    let private run (source : string) : RunEnd =
        let _messages, loggerFactory = LoggerFactory.makeTest ()
        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (Roslyn.compile [ source ])

        let host =
            HostConfig.Default (
                FrameworkUnderTest.assembliesFor
                    (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                    GuestApplication.InMemory
            )

        let name = "NativeEnumDeclaration.cs"
        BoundedRun.runWith loggerFactory BoundedRun.defaultMaxSteps name (Some name) peImage host

    let private shouldExitWithZero (runEnd : RunEnd) : unit =
        match runEnd |> ExpectRun.ended with
        | RunOutcome.NormalExit (state, _, _) -> state.LatchedExitCode |> shouldEqual 0
        | other -> failwith $"expected a normal exit, got %O{other}"

    /// A program that declares `site`'s native with `definition` for the enum, and calls it. It exits with 0 if the
    /// native answered as it should.
    let private source (site : Site) (definition : string) : string =
        let log =
            if site.EnumName = "SysLogPriority" then
                "static bool Log() { fixed (byte* format = \"%s\\0\"u8, argument = \"x\\0\"u8) { Native(default, format, argument); } return true; }"
            else
                ""

        $$"""
using System;
using System.Runtime.InteropServices;

{{definition}}

public static unsafe class Program
{
    private const string Lib = "libSystem.Native";

    {{site.Declaration}}

    {{log}}

    public static int Main(string[] args)
    {
        return {{site.Call}} ? 0 : 1;
    }
}
"""

    let private case (site : Site) (definition : string) : TestCaseData =
        TestCaseData(site.Implemented, definition).SetArgDisplayNames (site.Implemented, definition)

    let private siteOf (implemented : string) : Site =
        sites
        |> List.filter (fun site -> site.Implemented = implemented)
        |> List.exactlyOne

    /// A definition of the guest's own `kind`, with the name and namespace of the BCL's enum.
    let private sameName (site : Site) (kind : string) (rest : string) : string =
        let definition = $"public %s{kind} %s{site.EnumName} %s{rest}"

        if site.Namespace = "" then
            definition
        else
            $"using %s{site.EnumName} = %s{site.Namespace}.%s{site.EnumName}; namespace %s{site.Namespace} {{ %s{definition} }}"

    let otherTypes : TestCaseData list =
        [
            for site in sites do
                yield case site (sameName site "struct" "{ public object Field; }")
                // Shaped as an enum is, and not one.
                yield case site (sameName site "struct" "{ public int value__; }")

                for underlying in [ "long" ; "ulong" ; "uint" ; "short" ; "ushort" ; "sbyte" ; "byte" ] do
                    yield case site (sameName site "enum" $": %s{underlying} {{ }}")
        ]

    [<TestCaseSource(nameof otherTypes)>]
    let ``a type that only shares the enum's name is refused`` (implemented : string, definition : string) : unit =
        let exc =
            Assert.Throws<GuestFailureException> (fun () ->
                run (source (siteOf implemented) definition) |> ignore<RunEnd>
            )

        exc.Message
        |> shouldContainText $"has a keyed handler, which implements only %s{implemented};"

    let int32Types : TestCaseData list =
        [
            for site in sites do
                yield case site $"using %s{site.EnumName} = int;"
                yield case site (sameName site "enum" "{ }")
                yield case site $"using %s{site.EnumName} = Guest.Flags; namespace Guest {{ public enum Flags {{ }} }}"
        ]

    [<TestCaseSource(nameof int32Types)>]
    let ``an int is accepted, or an enum over it of any name`` (implemented : string, definition : string) : unit =
        source (siteOf implemented) definition |> run |> shouldExitWithZero

    /// What a native's C takes for a parameter.
    type private Integer =
        | Int16
        | Int32
        | UInt32
        /// `uintptr_t`.
        | PointerSized

    type private Parameter =
        {
            /// The C# type that is not under test.
            Type : string
            Name : string
            Argument : string
            /// `Some` if a declaration may type this parameter in more than one way.
            Varies : Integer option
        }

    /// A native, and a call of it whose answer depends on nothing but its arguments: one that names no open
    /// descriptor, or that the C answers before it looks at one.
    type private Native =
        {
            EntryPoint : string
            Returns : string
            Parameters : Parameter list
            /// What the C answers, as a condition on `answer`.
            Answers : string
        }

    let private fixedParameter (ty : string) (name : string) (argument : string) : Parameter =
        {
            Type = ty
            Name = name
            Argument = argument
            Varies = None
        }

    let private varying (integer : Integer) (name : string) : Parameter =
        {
            Type =
                match integer with
                | Integer.Int16 -> "short"
                | Integer.Int32 -> "int"
                | Integer.UInt32 -> "uint"
                | Integer.PointerSized -> "nint"
            Name = name
            Argument = "default"
            Varies = Some integer
        }

    let private natives : Native list =
        let native (entryPoint : string) (returns : string) (parameters : Parameter list) (answers : string) : Native =
            {
                EntryPoint = entryPoint
                Returns = returns
                Parameters = parameters
                Answers = answers
            }

        let descriptor (name : string) : Parameter = fixedParameter "nint" name "-1"
        let nullPointer (ty : string) (name : string) : Parameter = fixedParameter ty name "null"
        let zero (ty : string) (name : string) : Parameter = fixedParameter ty name "0"
        let root (name : string) : Parameter = fixedParameter "byte*" name "root"
        let int32 : string -> Parameter = varying Integer.Int32

        // `Interop.Error`'s values.
        let efault = "answer == 0x10015"
        let ebadf = "answer == 0x10008"

        [
            native "Open" "nint" [ root "path" ; int32 "flags" ; zero "int" "mode" ] "answer >= 0"
            native "MkDir" "int" [ root "path" ; int32 "mode" ] "answer == -1"
            native "MkFifo" "int" [ root "path" ; varying Integer.UInt32 "mode" ] "answer == -1"
            native
                "MkNod"
                "int"
                [
                    root "path"
                    varying Integer.UInt32 "mode"
                    zero "uint" "major"
                    zero "uint" "minor"
                ]
                "answer == -1"
            // The path is absolute, so the kernel ignores the descriptor.
            native
                "OpenAt"
                "nint"
                [ descriptor "dirfd" ; root "path" ; int32 "flags" ; zero "int" "mode" ]
                "answer >= 0"
            native "MkDirAt" "int" [ descriptor "dirfd" ; root "path" ; int32 "mode" ] "answer == -1"
            native "UnlinkAt" "int" [ descriptor "dirfd" ; root "path" ; int32 "flags" ] "answer == -1"
            native "Access" "int" [ root "path" ; int32 "mode" ] "answer == 0"
            native
                "FileSystemSupportsLocking"
                "uint"
                [ descriptor "fd" ; int32 "lockOperation" ; zero "int" "accessWrite" ]
                "answer == 1"
            // It returns the errno, here Linux's EBADF.
            native
                "PosixFAdvise"
                "int"
                [
                    descriptor "fd"
                    zero "long" "offset"
                    zero "long" "length"
                    int32 "advice"
                ]
                "answer == 9"
            native "FLock" "int" [ descriptor "fd" ; int32 "operation" ] "answer == -1"
            native
                "LockFileRegion"
                "int"
                [
                    descriptor "fd"
                    zero "long" "offset"
                    zero "long" "length"
                    varying Integer.Int16 "lockType"
                ]
                "answer == -1"
            native
                "INotifyAddWatch"
                "int"
                [ descriptor "fd" ; root "pathName" ; varying Integer.UInt32 "mask" ]
                "answer == -1"
            native "LSeek" "long" [ descriptor "fd" ; zero "long" "offset" ; int32 "whence" ] "answer == -1"
            native "Pipe" "int" [ fixedParameter "int*" "pipeFds" "pair" ; int32 "flags" ] "answer == 0"
            native "FcntlSetFD" "int" [ descriptor "fd" ; int32 "flags" ] "answer == -1"
            native "FcntlSetIsNonBlocking" "int" [ descriptor "fd" ; int32 "isNonBlocking" ] "answer == -1"
            native
                "Socket"
                "int"
                [
                    int32 "addressFamily"
                    int32 "socketType"
                    int32 "protocolType"
                    nullPointer "nint*" "createdSocket"
                ]
                efault
            native
                "Bind"
                "int"
                [
                    descriptor "socket"
                    int32 "protocolType"
                    nullPointer "byte*" "socketAddress"
                    zero "int" "socketAddressLen"
                ]
                efault
            native "Shutdown" "int" [ descriptor "socket" ; int32 "socketShutdown" ] ebadf
            for entryPoint, count in [ "Receive", "received" ; "Send", "sent" ] do
                native
                    entryPoint
                    "int"
                    [
                        descriptor "socket"
                        nullPointer "byte*" "buffer"
                        zero "int" "bufferLen"
                        int32 "flags"
                        nullPointer "int*" count
                    ]
                    efault
            for entryPoint, count in [ "ReceiveMessage", "received" ; "SendMessage", "sent" ] do
                native
                    entryPoint
                    "int"
                    [
                        descriptor "socket"
                        nullPointer "void*" "messageHeader"
                        int32 "flags"
                        nullPointer "long*" count
                    ]
                    efault
            native
                "SetSockOpt"
                "int"
                [
                    descriptor "socket"
                    int32 "socketOptionLevel"
                    int32 "socketOptionName"
                    nullPointer "byte*" "optionValue"
                    int32 "optionLen"
                ]
                efault
            native
                "GetSockOpt"
                "int"
                [
                    descriptor "socket"
                    int32 "socketOptionLevel"
                    int32 "socketOptionName"
                    nullPointer "byte*" "optionValue"
                    nullPointer "int*" "optionLen"
                ]
                efault
            native
                "TryChangeSocketEventRegistration"
                "int"
                [
                    descriptor "port"
                    descriptor "socket"
                    int32 "currentEvents"
                    int32 "newEvents"
                    varying Integer.PointerSized "data"
                ]
                "answer == 0"
        ]

    /// The program's own name for the type of the parameter under test.
    let private argumentType = "Argument"

    /// A program that calls a native, having declared the parameter called `parameter` as `Argument`, which
    /// `definition` defines. It exits with 0 if the native answered as it should.
    let private parameterSource (entryPoint : string) (parameter : string) (definition : string) : string =
        let native =
            natives
            |> List.filter (fun native -> native.EntryPoint = entryPoint)
            |> List.exactlyOne

        let parameters =
            native.Parameters
            |> List.map (fun p ->
                let ty = if p.Name = parameter then argumentType else p.Type
                $"%s{ty} %s{p.Name}"
            )
            |> String.concat ", "

        let arguments =
            native.Parameters |> List.map (fun p -> p.Argument) |> String.concat ", "

        $$"""
using System;
using System.Runtime.InteropServices;

{{definition}}

public static unsafe class Program
{
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_{{entryPoint}}")]
    static extern {{native.Returns}} Native({{parameters}});

    public static int Main(string[] args)
    {
        int* pair = stackalloc int[2];

        fixed (byte* root = "/\0"u8)
        {
            var answer = Native({{arguments}});
            return {{native.Answers}} ? 0 : 1;
        }
    }
}
"""

    let private parameterCases (definitions : Integer -> string list) : TestCaseData list =
        [
            for native in natives do
                for parameter in native.Parameters do
                    match parameter.Varies with
                    | None -> ()
                    | Some integer ->
                        for definition in definitions integer do
                            yield
                                TestCaseData(native.EntryPoint, parameter.Name, definition)
                                    .SetArgDisplayNames (native.EntryPoint, parameter.Name, definition)
        ]

    let private enumOver (underlying : string) : string =
        $"public enum %s{argumentType} : %s{underlying} {{ }}"

    let private alias (ty : string) : string =
        $"using unsafe %s{argumentType} = %s{ty};"

    // `otherTypes` tries every underlying type. These need only show that each parameter is checked: a type which is
    // no integer, and enums that differ from what the C takes in signedness alone and in width.
    let otherParameterTypes : TestCaseData list =
        parameterCases (fun integer ->
            [
                yield $"public struct %s{argumentType} {{ public int Field; }}"

                match integer with
                | Integer.Int16 ->
                    yield enumOver "ushort"
                    yield enumOver "int"
                | Integer.Int32 ->
                    yield enumOver "uint"
                    yield enumOver "long"
                | Integer.UInt32 ->
                    yield enumOver "int"
                    yield enumOver "ulong"
                | Integer.PointerSized ->
                    yield enumOver "int"
                    yield enumOver "ulong"
            ]
        )

    [<TestCaseSource(nameof otherParameterTypes)>]
    let ``a parameter of a type other than the C's is refused``
        (entryPoint : string, parameter : string, definition : string)
        : unit
        =
        let exc =
            Assert.Throws<GuestFailureException> (fun () ->
                parameterSource entryPoint parameter definition |> run |> ignore<RunEnd>
            )

        exc.Message |> shouldContainText "has a keyed handler, which implements only "

        let permitted =
            natives
            |> List.filter (fun native -> native.EntryPoint = entryPoint)
            |> List.exactlyOne
            |> fun native -> native.Parameters
            |> List.filter (fun p -> p.Name = parameter)
            |> List.exactlyOne
            |> fun p -> p.Varies

        let expected =
            match permitted with
            | None -> failwith $"%s{parameter} does not vary"
            | Some Integer.Int16 -> $@"\bshort %s{parameter}\b.*\b%s{parameter}\b.* may .*be an enum over short\b"
            | Some Integer.Int32 -> $@"\bint %s{parameter}\b.*\b%s{parameter}\b.* may .*be an enum over int\b"
            | Some Integer.UInt32 -> $@"\buint %s{parameter}\b.*\b%s{parameter}\b.* may .*be an enum over uint\b"
            | Some Integer.PointerSized -> $@"\bnint %s{parameter}\b.*\b%s{parameter}\b.* may be nuint or a pointer"

        Assert.That (exc.Message, Does.Match expected)

    let parameterTypes : TestCaseData list =
        parameterCases (fun integer ->
            match integer with
            | Integer.Int16 -> [ alias "short" ; enumOver "short" ]
            | Integer.Int32 -> [ alias "int" ; enumOver "int" ]
            | Integer.UInt32 -> [ alias "uint" ; enumOver "uint" ]
            | Integer.PointerSized -> [ alias "nint" ; alias "nuint" ; alias "void*" ]
        )

    [<TestCaseSource(nameof parameterTypes)>]
    let ``a parameter of the C's type is accepted, or of an enum over it``
        (entryPoint : string, parameter : string, definition : string)
        : unit
        =
        match entryPoint, FrameworkUnderTest.runtime () with
        | ("FileSystemSupportsLocking" | "OpenAt" | "MkDirAt" | "UnlinkAt"), EmulatedRuntime.Net10 ->
            // .NET 10 exports no such native, which the handler says once it has accepted the declaration.
            let exc =
                Assert.Throws<GuestFailureException> (fun () ->
                    parameterSource entryPoint parameter definition |> run |> ignore<RunEnd>
                )

            exc.Message |> shouldContainText "exports no such function"
        | _ -> parameterSource entryPoint parameter definition |> run |> shouldExitWithZero
