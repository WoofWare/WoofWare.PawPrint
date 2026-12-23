namespace WoofWare.PawPrint

open System.Collections.Immutable
open WoofWare.PosixKernel

/// How a call of `mkdtemp(3)` or `mkstemps(3)` ended. `'made` is what the call returns on success:
/// a descriptor, or nothing beside the template.
[<RequireQualifiedAccess>]
type TempNameEnding<'made> =
    /// The call made its file or directory. `errno` is what it leaves there, or `None` where it
    /// leaves errno as it was.
    | Made of made : 'made * errno : UnixError option
    /// The call failed with `error`, which it leaves in errno.
    | Failed of error : UnixError

/// What a call of `mkdtemp(3)` or `mkstemps(3)` did.
type TempNameAnswer<'made> =
    {
        /// Where in the caller's template `Written` goes.
        WrittenAt : int
        /// The characters the call left in place of the template's `X`s. Empty if it failed before
        /// replacing any; a call that fails later leaves the last name it tried.
        Written : ImmutableArray<byte>
        Ending : TempNameEnding<'made>
    }

/// `mkdtemp(3)` and `mkstemps(3)`, which are the C library's: they invent a name and make system
/// calls with it until one succeeds.
///
/// The two libraries differ in which templates they accept. glibc replaces exactly the six `X`s
/// before the suffix, and refuses a template with fewer. Darwin's replaces every `X` before the
/// suffix, however many there are, so a template with none names one path. They also differ in the
/// name they try after one that is taken: glibc's is new, and Darwin's is the next in order.
///
/// Read from glibc 2.41's `sysdeps/posix/tempname.c` and Apple's `Libc/stdio/FreeBSD/mktemp.c`,
/// and held to both by `TempNamesRaw.cs`.
[<RequireQualifiedAccess>]
module TempName =

    /// glibc's `letters`.
    let private glibcLetters : byte[] =
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"B

    /// Darwin's `padchar`.
    let private darwinLetters : byte[] =
        "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"B

    /// The number of names glibc tries before it answers EEXIST: 62 cubed.
    let private glibcAttempts : int = 238328

    /// What one try of a name came to.
    [<RequireQualifiedAccess>]
    type private Attempt<'made> =
        | Made of 'made
        | Failed of UnixError

    /// `path` as a system call's argument. The kernel reads no more than `PATH_MAX` bytes of one.
    let private pathArgument (operation : string) (path : byte[]) (kernel : EmulatedKernel) : PathArgumentBytes =
        let limit =
            PathLimits.pathMaxBytes (SimulatedUnixPlatform.pathLimits kernel.UnixPlatform)

        let read = Array.truncate limit path

        match UnixByteString.ofBytes (ImmutableArray.CreateRange read) with
        | Ok bytes -> PathArgumentBytes.Bytes bytes
        | Error defect ->
            failwith $"%s{operation}: the template's bytes are not a C string: %A{defect} (this is a bug in PawPrint)."

    let private answer
        (first : int)
        (written : byte[])
        (ending : TempNameEnding<'made>)
        (kernel : EmulatedKernel)
        : TempNameAnswer<'made> * EmulatedKernel
        =
        {
            WrittenAt = first
            Written = ImmutableArray.CreateRange written
            Ending = ending
        },
        kernel

    /// glibc's `try_tempname_len`.
    let private glibc
        (operation : string)
        (thread : ThreadId)
        (attempt : byte[] -> EmulatedKernel -> Attempt<'made> * EmulatedKernel)
        (template : byte[])
        (suffixLength : int)
        (kernel : EmulatedKernel)
        : TempNameAnswer<'made> * EmulatedKernel
        =
        let first = int64 template.Length - 6L - int64 suffixLength

        if
            suffixLength < 0
            || first < 0L
            || Array.exists (fun b -> b <> 'X'B) template.[int first .. int first + 5]
        then
            answer 0 [||] (TempNameEnding.Failed UnixError.EINVAL) kernel
        else

        let first = int first

        // Ten base-62 digits come from each 64-bit draw, and one from the range left over at the
        // top, which would bias them, is thrown away.
        let tenDigits = pown 62UL 10
        let biasedMin = System.UInt64.MaxValue - System.UInt64.MaxValue % tenDigits

        let rec draw (kernel : EmulatedKernel) : uint64 * EmulatedKernel =
            let bytes, kernel =
                LinuxGetRandom.fill operation thread 8 GetRandomFlags.NonBlock kernel

            let value =
                System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian (bytes.AsSpan ())

            if value >= biasedMin then draw kernel else value, kernel

        // `digits` of them are left in `value`: a name takes six, so a second name uses what the
        // first left.
        let rec tryNames
            (tried : int)
            (value : uint64)
            (digits : int)
            (kernel : EmulatedKernel)
            : TempNameAnswer<'made> * EmulatedKernel
            =
            let path = Array.copy template
            let mutable value = value
            let mutable digits = digits
            let mutable drawnFrom = kernel

            for i = first to first + 5 do
                if digits = 0 then
                    let drawn, kernel = draw drawnFrom
                    value <- drawn
                    digits <- 10
                    drawnFrom <- kernel

                path.[i] <- glibcLetters.[int (value % 62UL)]
                value <- value / 62UL
                digits <- digits - 1

            let written = path.[first .. first + 5]

            match attempt path drawnFrom with
            | Attempt.Made made, kernel -> answer first written (TempNameEnding.Made (made, None)) kernel
            | Attempt.Failed UnixError.EEXIST, kernel when tried + 1 < glibcAttempts ->
                tryNames (tried + 1) value digits kernel
            | Attempt.Failed error, kernel -> answer first written (TempNameEnding.Failed error) kernel

        tryNames 0 0UL 0 kernel

    /// `arc4random_uniform(62)`: a 32-bit draw, thrown away if it lies in the range left over at the
    /// bottom, which would bias the remainder.
    let rec private darwinLetter (operation : string) (kernel : EmulatedKernel) : byte * EmulatedKernel =
        match kernel.ProcessRandom with
        | ProcessRandom.Minipal _ ->
            failwith $"%s{operation}: a Darwin process holds Linux's random state (this is a bug in PawPrint)."
        | ProcessRandom.LibSystem generator ->

        let bytes, generator = LibSystemRandom.draw 4 generator

        let kernel =
            { kernel with
                ProcessRandom = ProcessRandom.LibSystem generator
            }

        let value =
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian (bytes.AsSpan ())

        if value < (0u - 62u) % 62u then
            darwinLetter operation kernel
        else
            darwinLetters.[int (value % 62u)], kernel

    /// Darwin's `find_temp_path`.
    let private darwin
        (operation : string)
        (advice : string)
        (thread : ThreadId)
        (attempt : byte[] -> EmulatedKernel -> Attempt<'made> * EmulatedKernel)
        (template : byte[])
        (suffixLength : int)
        (kernel : EmulatedKernel)
        : TempNameAnswer<'made> * EmulatedKernel
        =
        let refuse (error : UnixError) =
            answer 0 [||] (TempNameEnding.Failed error) kernel

        // `MAXPATHLEN`, which counts the terminator.
        let limit =
            PathLimits.pathMaxBytes (SimulatedUnixPlatform.pathLimits kernel.UnixPlatform)

        if suffixLength < 0 then
            refuse UnixError.EINVAL
        elif template.Length >= limit then
            refuse UnixError.ENAMETOOLONG
        elif suffixLength >= template.Length then
            refuse UnixError.EINVAL
        else

        let past = template.Length - suffixLength

        if Array.contains '/'B template.[past..] then
            refuse UnixError.EINVAL
        else

        let path = Array.copy template
        let mutable first = past
        let mutable kernel = kernel

        while first > 0 && template.[first - 1] = 'X'B do
            first <- first - 1
            let letter, drawnFrom = darwinLetter operation kernel
            path.[first] <- letter
            kernel <- drawnFrom

        let first = first

        // The directory is asked about before any name is tried. A template that holds no slash, or
        // only a leading one, has none to ask about.
        let missingDirectory =
            match System.Array.LastIndexOf (template, '/'B, max 0 (first - 1)) with
            | slash when slash <= 0 -> None
            | slash ->

            let status =
                try
                    UnixPathResolution.stat
                        (kernel.Caller thread)
                        SymlinkPolicy.Follow
                        (pathArgument operation path.[.. slash - 1] kernel)
                        (UserBuffer.Mapped KernelAddress.ByValue)
                        kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising $"%s{operation}: stat of the template's directory" advice e

            match status with
            | FileStatusAnswer.Failed error -> Some error
            | FileStatusAnswer.Reported status when status.Mode &&& 0o170000 <> 0o040000 -> Some UnixError.ENOTDIR
            | FileStatusAnswer.Reported _ -> None

        match missingDirectory with
        | Some error -> answer first path.[first .. past - 1] (TempNameEnding.Failed error) kernel
        | None ->

        let start = path.[first .. past - 1]

        /// The name after `name` in the order Darwin tries them: the first letter goes up by one, and
        /// a letter that has come back round to where it started carries into the next. `None` once
        /// every letter has come round.
        let next (name : byte[]) : byte[] option =
            let name = Array.copy name

            let rec advance (i : int) : byte[] option =
                if i = name.Length then
                    None
                else

                let place = System.Array.IndexOf (darwinLetters, name.[i])
                name.[i] <- darwinLetters.[(place + 1) % darwinLetters.Length]

                if name.[i] = start.[i] then advance (i + 1) else Some name

            advance 0

        // A name that is taken leaves its EEXIST in errno, which a later success does not clear.
        let rec tryNames
            (name : byte[])
            (errno : UnixError option)
            (kernel : EmulatedKernel)
            : TempNameAnswer<'made> * EmulatedKernel
            =
            System.Array.Copy (name, 0, path, first, name.Length)

            match attempt path kernel with
            | Attempt.Made made, kernel -> answer first name (TempNameEnding.Made (made, errno)) kernel
            | Attempt.Failed UnixError.EEXIST, kernel ->
                match next name with
                | Some name -> tryNames name (Some UnixError.EEXIST) kernel
                // Every letter has come round, so the template is left holding the first name.
                | None -> answer first start (TempNameEnding.Failed UnixError.EEXIST) kernel
            | Attempt.Failed error, kernel -> answer first name (TempNameEnding.Failed error) kernel

        tryNames start None kernel

    let private make
        (operation : string)
        (advice : string)
        (thread : ThreadId)
        (attempt : byte[] -> EmulatedKernel -> Attempt<'made> * EmulatedKernel)
        (template : ImmutableArray<byte>)
        (suffixLength : int)
        (kernel : EmulatedKernel)
        : TempNameAnswer<'made> * EmulatedKernel
        =
        let template = Seq.toArray template

        match SimulatedUnixPlatform.flavour kernel.UnixPlatform with
        | SimulatedUnixFlavour.Linux -> glibc operation thread attempt template suffixLength kernel
        | SimulatedUnixFlavour.Darwin -> darwin operation advice thread attempt template suffixLength kernel

    /// `mkdtemp(template)` on `thread`: a new directory with mode 0700, less the umask. `template`
    /// is the C string's bytes without its terminator.
    ///
    /// `operation` names the entry point that asked, for diagnostics, and `advice` says what would
    /// lift a refusal of a system call it makes, or is empty.
    let mkdtemp
        (operation : string)
        (advice : string)
        (thread : ThreadId)
        (template : ImmutableArray<byte>)
        (kernel : EmulatedKernel)
        : TempNameAnswer<unit> * EmulatedKernel
        =
        let attempt (path : byte[]) (kernel : EmulatedKernel) : Attempt<unit> * EmulatedKernel =
            let atFdCwd =
                AtDirectory.atFdCwd (SimulatedUnixPlatform.flavour kernel.UnixPlatform)

            let answer, system =
                try
                    UnixNamespace.mkdirat
                        (kernel.Caller thread)
                        atFdCwd
                        (pathArgument operation path kernel)
                        0o700
                        kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising $"%s{operation}: mkdir" advice e

            let kernel = EmulatedKernel.withUnix system kernel

            match answer with
            | SyscallAnswer.Completed _ -> Attempt.Made (), kernel
            | SyscallAnswer.Failed error -> Attempt.Failed error, kernel

        make operation advice thread attempt template 0 kernel

    /// `mkstemps(template, suffixLength)` on `thread`: the descriptor of a new file, open for
    /// reading and writing, with mode 0600 less the umask. The other arguments are `mkdtemp`'s.
    let mkstemps
        (operation : string)
        (advice : string)
        (thread : ThreadId)
        (template : ImmutableArray<byte>)
        (suffixLength : int)
        (kernel : EmulatedKernel)
        : TempNameAnswer<int> * EmulatedKernel
        =
        let attempt (path : byte[]) (kernel : EmulatedKernel) : Attempt<int> * EmulatedKernel =
            let opened, system =
                try
                    UnixNamespace.openPath
                        (kernel.Caller thread)
                        (pathArgument operation path kernel)
                        (OpenFlagsPal.temporaryFile kernel.UnixPlatform)
                        0o600
                        kernel.System
                with :? UnmodelledException as e ->
                    KernelRefusal.failAdvising $"%s{operation}: open" advice e

            let kernel = EmulatedKernel.withUnix system kernel

            match opened with
            | OpenOutcome.Answered (DescriptorAnswer.Returned fd) -> Attempt.Made fd, kernel
            | OpenOutcome.Answered (DescriptorAnswer.Failed error) -> Attempt.Failed error, kernel
            | OpenOutcome.WouldBlock condition ->
                failwith
                    $"%s{operation}: an exclusive create on thread %O{thread} would sleep until %A{condition}, but only an open of a FIFO that exists sleeps (this is a bug in the kernel library)."

        make operation advice thread attempt template suffixLength kernel
