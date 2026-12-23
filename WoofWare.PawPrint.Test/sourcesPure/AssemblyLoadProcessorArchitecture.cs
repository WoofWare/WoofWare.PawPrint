using System;
using System.IO;
using System.Reflection;

// Load requests that name a processor architecture and end as the same request without one would:
// a name nothing answers to is not found whatever architecture it names, and a platform-neutral
// framework assembly answers to MSIL. The report spells the architecture as the binder reads it
// (IA64 and ARM come out as MSIL). `AssemblyLoadFailureCache.cs` has the requests whose
// architecture makes the difference.
public class Program
{
    static int Expect (int code, Func<object> load, string expectedFileName)
    {
        try
        {
            load ();
            return code;
        }
        catch (FileNotFoundException e)
        {
            if (e.FileName != expectedFileName)
                return code + 1;
            if (e.Message != "Could not load file or assembly '" + expectedFileName + "'. The system cannot find the file specified.\n")
                return code + 2;
            if (e.HResult != unchecked ((int) 0x80070002))
                return code + 3;
            return 0;
        }
    }

    public static int Main (string[] args)
    {
        int r;

        string[] requested = { "MSIL", "x86", "AMD64", "IA64", "ARM" };
        string[] reported = { "MSIL", "x86", "AMD64", "MSIL", "MSIL" };

        for (int i = 0; i < requested.Length; i++)
        {
            string name = "No.Such." + requested[i];
            r = Expect (10 + 20 * i,
                () => Assembly.Load (name + ", processorArchitecture=" + requested[i]),
                name + ", Culture=neutral, PublicKeyToken=null, processorArchitecture=" + reported[i]);
            if (r != 0) return r;

            // The plain request misses too, and is reported under its own name.
            r = Expect (14 + 20 * i, () => Assembly.Load (name), name + ", Culture=neutral, PublicKeyToken=null");
            if (r != 0) return r;

            // A known assembly at too high a version misses with or without the architecture, and
            // leaves the request for a version it satisfies alone.
            r = Expect (18 + 20 * i,
                () => Assembly.Load ("System.Security.Claims, Version=99.0.0.0, processorArchitecture=" + requested[i]),
                "System.Security.Claims, Version=99.0.0.0, Culture=neutral, PublicKeyToken=null, processorArchitecture=" + reported[i]);
            if (r != 0) return r;

            if (Type.GetType ("Foo, No.Such.Type, processorArchitecture=" + requested[i]) != null)
                return 22 + 20 * i;
        }

        // MSIL binds a platform-neutral assembly, whether this is the first request for it or not.
        Assembly claims = Assembly.Load ("System.Security.Claims, processorArchitecture=MSIL");
        if (!ReferenceEquals (claims, Assembly.Load ("System.Security.Claims"))) return 120;
        if (!ReferenceEquals (claims, Assembly.Load ("System.Security.Claims, processorArchitecture=MSIL"))) return 121;
        if (!ReferenceEquals (claims, Assembly.Load ("System.Security.Claims, processorArchitecture=IA64"))) return 122;

        // An assembly's own `GetName` carries MSIL and its full key, so renaming one and loading it,
        // which is how XmlSerializer looks for a pregenerated serializer, asks for both.
        AssemblyName renamed = claims.GetName ();
        renamed.Name = "Renamed.XmlSerializers";
        r = Expect (130,
            () => Assembly.Load (renamed),
            "Renamed.XmlSerializers, Version=" + claims.GetName ().Version
                + ", Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a, processorArchitecture=MSIL");
        if (r != 0) return r;

        return 0;
    }
}
