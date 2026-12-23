namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `StrErrorDarwin.cs` and `StrErrorLinux.cs`.
[<ImpureGuests>]
module StrError =

    let registrations () : ImpureRegistration list =
        [
            // `SystemNative_StrErrorR` under glibc: the C library's text,
            // which the flavours do not share, and GNU `strerror_r`'s
            // returned pointers. Once per glibc build, which differ in
            // errno 134 alone; the guest reads that row's text from its
            // environment. This is the mainstream build, as Microsoft's
            // .NET images run it.
            //
            // Compared only on a host whose shim runs this build.
            ImpureRegistration.runs
                { ImpureCase.make
                      "StrErrorLinux.cs"
                      (if HostCLibrary.runs (CLibrary.Glibc GlibcErrnoSet.ThroughEHWPOISON) then
                           OraclePolicy.WhenHostMatchesEmulatedFlavour
                       else
                           OraclePolicy.Never) with
                    KernelConfig =
                        { KernelConfig.Default with
                            CLibrary = Some (CLibrary.Glibc GlibcErrnoSet.ThroughEHWPOISON)
                            Environment = [ "STRERROR_134=Unknown error 134" ]
                        }
                }
            // The same, under the glibc built against Linux 7.2's headers,
            // which names errno 134.
            //
            // Compared only on a host whose shim runs this build.
            ImpureRegistration.runs
                { ImpureCase.make
                      "StrErrorLinux.cs"
                      (if HostCLibrary.runs (CLibrary.Glibc GlibcErrnoSet.ThroughEFTYPE) then
                           OraclePolicy.WhenHostMatchesEmulatedFlavour
                       else
                           OraclePolicy.Never) with
                    KernelConfig =
                        { KernelConfig.Default with
                            CLibrary = Some (CLibrary.Glibc GlibcErrnoSet.ThroughEFTYPE)
                            Environment = [ "STRERROR_134=Inappropriate file type or format" ]
                        }
                }
            // The same under Darwin's libc and XSI `strerror_r`.
            //
            // Compared, as its Linux sibling is.
            ImpureRegistration.runs
                { ImpureCase.make "StrErrorDarwin.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                }
        ]
