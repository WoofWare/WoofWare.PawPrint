using System;

// The macOS release the machine runs, as the guest sees it through
// Environment.OSVersion. On a macOS CoreLib that property asks Foundation's
// -[NSProcessInfo operatingSystemVersion] through the Objective-C runtime
// (Interop.libobjc.GetOperatingSystemVersion: objc_getClass, sel_getUid and
// two objc_msgSend calls), and does not read the kernel's release.
//
// Impure rather than pure because the value is PawPrint's own: the real
// runtime reports the release of whatever Mac runs the test. Hardcodes no
// version: it prints the property to stdout, so the F# registration, which
// configured KernelConfig.MacOsProductVersion, asserts the exact bytes.
public class TestMacOsProductVersionConfigured
{
    public static int Main(string[] argv)
    {
        OperatingSystem os = Environment.OSVersion;
        if (os.Platform != PlatformID.Unix) return 1;

        Console.Out.Write(os.VersionString + "\n");
        return 0;
    }
}
