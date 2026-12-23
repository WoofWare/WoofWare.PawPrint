namespace WoofWare.PawPrint.Test

open System
open System.Text
open FsUnitTyped
open Microsoft.CodeAnalysis
open NUnit.Framework

/// An `[UnsafeAccessor]` whose target type declares two members which a lookup cannot tell apart, in the
/// shapes C# does not spell: two fields of one name, and two methods of one name and one signature.
///
/// A field lookup ignores the calling conventions of function pointers, as a method lookup does, but it
/// takes the first match and never compares exactly (`TrySetTargetField`, `vm/unsafeaccessors.cpp`). A
/// method lookup that finds two compares exactly, and is ambiguous if that finds two as well.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFabricatedUnsafeAccessorDuplicateMembers =

    /// The `_B` members are renamed to their `_A` counterparts once this is compiled. Nothing else in
    /// the image spells a `_B` name, and the uses of those members are by token, so they still reach the
    /// member they were written against.
    let private source : string =
        """
using System.Runtime.CompilerServices;

public unsafe class Target
{
    private static delegate* unmanaged[Cdecl]<void> Field_A;
    private static delegate* unmanaged[Stdcall]<void> Field_B;

    private static int Method_A(int x) => 1;
    private static int Method_B(int x) => 2;

    public static void Fill()
    {
        Field_A = (delegate* unmanaged[Cdecl]<void>)(void*)16;
        Field_B = (delegate* unmanaged[Stdcall]<void>)(void*)32;
    }

    public static int UseMethods() => Method_A(0) + Method_B(0);
}

public static unsafe class Calls
{
    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "Field_A")]
    private static extern ref delegate* unmanaged[Cdecl]<void> FieldCdecl(Target t);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "Field_A")]
    private static extern ref delegate* unmanaged[Stdcall]<void> FieldStdcall(Target t);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Method_A")]
    private static extern int Method(Target t, int x);

    public static bool CdeclIsFirst() => FieldCdecl(null) == (void*)16;

    public static bool StdcallIsFirst() => FieldStdcall(null) == (void*)16;

    public static int CallMethod() => Method(null, 0);
}
"""

    /// Overwrite the one occurrence of `name` in the image with `replacement`, which is as long.
    let private rename (name : string) (replacement : string) (image : byte[]) : byte[] =
        let name = Encoding.UTF8.GetBytes name
        let replacement = Encoding.UTF8.GetBytes replacement
        replacement.Length |> shouldEqual name.Length

        let first = image.AsSpan().IndexOf (ReadOnlySpan name)
        first |> shouldBeGreaterThan -1
        image.AsSpan(first + 1).IndexOf (ReadOnlySpan name) |> shouldEqual -1

        let renamed = Array.copy image
        Array.blit replacement 0 renamed first replacement.Length
        renamed

    let private driverSource : string =
        """
using System;
using System.Reflection;

public static class Driver
{
    public static int Main(string[] args)
    {
        Target.Fill();

        if (Target.UseMethods() != 3) return 1;
        if (!Calls.CdeclIsFirst()) return 2;
        if (!Calls.StdcallIsFirst()) return 3;

        try
        {
            Calls.CallMethod();
            return 4;
        }
        catch (AmbiguousMatchException)
        {
        }

        return 0;
    }
}
"""

    [<Test>]
    let ``the first of two fields is bound, and two identical methods are ambiguous`` () : unit =
        let image =
            Roslyn.compileAssembly "AccessorDuplicates" OutputKind.DynamicallyLinkedLibrary [] [ source ]
            |> rename "Field_B" "Field_A"
            |> rename "Method_B" "Method_A"

        FabricatedGuest.run "AccessorDuplicates" image "AccessorDuplicatesDriver" driverSource 0
