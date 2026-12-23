namespace WoofWare.PawPrint.Test

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO

/// A guest project of this repository, published framework-dependent for a `Guest` fixture to run
/// under PawPrint and under the real-runtime oracle.
type PublishedGuest =
    {
        /// The publish directory: the guest, its `deps.json` and `runtimeconfig.json`, and the
        /// assemblies it depends on beyond the shared framework.
        Directory : string
        /// The guest's own assembly, in `Directory`.
        Dll : string
    }

/// Publishing a guest project that sits at the repository's root (`WoofWare.PawPrint.Test.FSharpPureCases`,
/// say) for a fixture to run.
[<RequireQualifiedAccess>]
module GuestPublish =

    /// The repository's root: the nearest directory above the test assembly's that holds
    /// `WoofWare.PawPrint.slnx`.
    ///
    /// Not `__SOURCE_DIRECTORY__`: when `ContinuousIntegrationBuild` is set (`Directory.Build.props`
    /// turns it on whenever `GITHUB_ACTION` is non-empty), the F# compiler remaps source paths to a
    /// deterministic `/_/` prefix that has no relationship to the runtime filesystem.
    let repoRoot : Lazy<string> =
        lazy
            let rec walk (dir : string) : string =
                if String.IsNullOrEmpty dir then
                    failwith $"Could not locate WoofWare.PawPrint.slnx by walking up from %s{AppContext.BaseDirectory}"
                elif File.Exists (Path.Combine (dir, "WoofWare.PawPrint.slnx")) then
                    dir
                else
                    walk (Path.GetDirectoryName dir)

            walk AppContext.BaseDirectory

    /// The files in `publishDir` whose names are also those of files in `frameworkDir`, compared
    /// ignoring case as `AssemblyProbe` binds. PawPrint searches `publishDir` ahead of the
    /// framework, so each such file is one it would bind in place of the framework's own.
    let frameworkFilesIn (publishDir : string) (frameworkDir : string) : string list =
        let frameworkFiles =
            HashSet<string> (
                Directory.EnumerateFiles frameworkDir |> Seq.map Path.GetFileName,
                StringComparer.OrdinalIgnoreCase
            )

        // Guards against the comparison passing vacuously on a listing that found nothing.
        if not (frameworkFiles.Contains "System.Private.CoreLib.dll") then
            failwith $"logic error: the framework directory %s{frameworkDir} holds no System.Private.CoreLib.dll"

        Directory.EnumerateFiles publishDir
        |> Seq.map Path.GetFileName
        |> Seq.filter frameworkFiles.Contains
        |> Seq.sort
        |> List.ofSeq

    /// Identifies this test host among those running from one checkout: a fixture publishes and
    /// removes its guest under this.
    let thisHost : Guid = Guid.NewGuid ()

    /// The directory below which everything `publish` writes for `host` and `projectName` lies.
    let hostDirectory (host : Guid) (projectName : string) : string =
        Path.Combine (repoRoot.Force (), projectName, "bin", "pawprint-guest-publish", host.ToString "N")

    /// Removes everything `publish` wrote for `host` and `projectName`, if it wrote anything. A
    /// fixture calls this once its tests have finished. A test host which is killed first leaves
    /// its directory behind, where nothing reads it again.
    let remove (host : Guid) (projectName : string) : unit =
        let directory = hostDirectory host projectName

        if Directory.Exists directory then
            Directory.Delete (directory, true)

    /// Publishes the project `<projectName>/<projectFileName>` below the repository's root for
    /// `host`, and fails unless the publish holds `<assemblyName>.dll` and no file named as one in
    /// any of `frameworkDirs`.
    ///
    /// Everything the build writes, its intermediate files included, goes below
    /// `hostDirectory host projectName`, so any number of hosts may publish one project from one
    /// checkout at the same time, and run what they published. `host` may publish a project once:
    /// this fails if that directory exists. The caller removes it with `remove`, whether or not
    /// this succeeds.
    ///
    /// Framework-dependent, so that both PawPrint and the real-runtime oracle run the guest on the
    /// framework under test: a self-contained publish would carry a framework of its own, which is
    /// the host SDK's runtime pack whatever framework is under test, and PawPrint would bind it
    /// ahead of the framework's own. No apphost, since the oracle runs the DLL through the muxer of
    /// the framework under test, and an apphost would find a framework by its own lookup. The
    /// publish restores the project, and so fetches whatever packages are not in NuGet's global
    /// packages folder; if all are there, it needs no network.
    ///
    /// The paths are names joined below the repository's root, which is what
    /// `RealRuntime.captureAssemblyInPlace` asks of an assembly path: no `..`, and not in or above
    /// the temp directory.
    let publish
        (host : Guid)
        (projectName : string)
        (projectFileName : string)
        (assemblyName : string)
        (frameworkDirs : string list)
        : PublishedGuest
        =
        let projectDir = Path.Combine (repoRoot.Force (), projectName)
        let projectFile = Path.Combine (projectDir, projectFileName)
        let artifactsDir = hostDirectory host projectName
        // A path we control, so that the fixture is not coupled to the project's TargetFramework.
        let publishDir = Path.Combine (artifactsDir, "publish")
        let dllPath = Path.Combine (publishDir, assemblyName + ".dll")

        if not (File.Exists projectFile) then
            failwith $"Cannot publish %s{projectName}: project file %s{projectFile} does not exist."

        if Directory.Exists artifactsDir then
            failwith
                $"Cannot publish %s{projectName}: this test host has already published it to %s{artifactsDir}, which its tests may be reading. Share one publish between them."

        let psi = ProcessStartInfo "dotnet"
        psi.ArgumentList.Add "publish"
        psi.ArgumentList.Add "--configuration"
        psi.ArgumentList.Add "Release"
        psi.ArgumentList.Add "--no-self-contained"
        psi.ArgumentList.Add "-p:UseAppHost=false"
        // The restore starts from nothing on every run, so an audit would read nuget.org's advisory
        // feed on every run, and with TreatWarningsAsErrors fail whenever that is unreachable.
        psi.ArgumentList.Add "-p:NuGetAudit=false"
        // Moves the build's own `bin` and `obj`, which would otherwise be the project's.
        psi.ArgumentList.Add "--artifacts-path"
        psi.ArgumentList.Add artifactsDir
        psi.ArgumentList.Add "--output"
        psi.ArgumentList.Add publishDir
        psi.ArgumentList.Add projectFile
        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.UseShellExecute <- false

        use proc =
            Process.Start psi
            |> Option.ofObj
            |> Option.defaultWith (fun () -> failwith "Process.Start returned null for dotnet publish")

        // Read both pipes concurrently so a chatty child can't deadlock by filling
        // the stderr buffer while we're blocked draining stdout (or vice versa).
        let stdoutTask = proc.StandardOutput.ReadToEndAsync ()
        let stderrTask = proc.StandardError.ReadToEndAsync ()
        proc.WaitForExit ()
        let stdout = stdoutTask.GetAwaiter().GetResult ()
        let stderr = stderrTask.GetAwaiter().GetResult ()

        if proc.ExitCode <> 0 then
            failwith
                $"dotnet publish failed with exit code %d{proc.ExitCode} for %s{projectFile}.\nSTDOUT:\n%s{stdout}\nSTDERR:\n%s{stderr}"

        if not (File.Exists dllPath) then
            failwith
                $"dotnet publish completed but %s{dllPath} does not exist.\nSTDOUT:\n%s{stdout}\nSTDERR:\n%s{stderr}"

        for frameworkDir in frameworkDirs do
            match frameworkFilesIn publishDir frameworkDir with
            | [] -> ()
            | files ->
                let files = String.concat ", " files

                failwith
                    $"The publish of %s{projectName} in %s{publishDir} holds files named as in the framework directory %s{frameworkDir}, which PawPrint would bind ahead of that framework's own: %s{files}. Publish framework-dependent."

        {
            Directory = publishDir
            Dll = dllPath
        }
