namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Three runtime calls whose answer names a method on its declaring type's canonical form, which
/// PawPrint does not model, so it answers only the CoreLib callers that cannot tell the difference.
/// Here a guest calls each through the invoke stub CoreLib emits from a method's second reflective
/// invocation, a caller which hands the answer straight back, so each must be refused.
///
/// `TestPureCases.fs` has the same refusals reached through the runtime's own invoker, and
/// `sourcesImpure/StackFrameHelperThroughEmittedStub.cs` has frames the capture does report
/// through the stub.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestCanonicalRefusalThroughEmittedStub =

    /// A guest that takes the declaring type of a `Holder<>` method from the call under test twice:
    /// over `int`, which is its own canonical form, and then over `string`, through the emitted
    /// stub. It returns 0 if they are `Holder<int>` and `Holder<System.__Canon>`.
    ///
    /// `members` declares `static Type DeclaringTypeOver<T>()`.
    let private source (members : string) : string =
        $$"""
using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;

public class Program
{
    const BindingFlags NonPublicStatic = BindingFlags.NonPublic | BindingFlags.Static;
    const BindingFlags NonPublicInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    static readonly Assembly CoreLib = typeof(object).Assembly;
    static readonly Type InternalHandle = CoreLib.GetType("System.RuntimeMethodHandleInternal", true);
    static readonly Type IRuntimeMethodInfo = CoreLib.GetType("System.IRuntimeMethodInfo", true);

    class Holder<T>
    {
        internal static int Plain(T t) => 0;
        internal static U Pair<U>(T t, U u) => u;

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static IntPtr[] Capture() => CaptureHandles();
    }

    static object Wrap(IntPtr handle) =>
        Activator.CreateInstance(InternalHandle, NonPublicInstance, null, new object[] { handle }, null);

    static Type DeclaringTypeOf(Type parameterType, object method) =>
        (Type) typeof(RuntimeMethodHandle)
            .GetMethod("GetDeclaringType", NonPublicStatic, null, new[] { parameterType }, null)
            .Invoke(null, new object[] { method });

    static readonly Type HelperType = CoreLib.GetType("System.Diagnostics.StackFrameHelper", true);

    static readonly MethodInfo GetStackFrames = typeof(StackTrace).GetMethod(
        "GetStackFramesInternal", NonPublicStatic, null, new[] { HelperType, typeof(bool), typeof(Exception) }, null);

    static IntPtr[] CaptureHandles()
    {
        object helper = Activator.CreateInstance(HelperType, nonPublic: true);
        GetStackFrames.Invoke(null, new object[] { helper, false, null });
        return (IntPtr[]) HelperType.GetField("rgMethodHandle", NonPublicInstance).GetValue(helper);
    }

    {{members}}

    public static int Main(string[] args)
    {
        if (DeclaringTypeOver<int>() != typeof(Holder<int>))
        {
            return 1;
        }

        Type declaring = DeclaringTypeOver<string>();

        if (declaring == null || declaring.GetGenericTypeDefinition() != typeof(Holder<>))
        {
            return 2;
        }

        return declaring.GetGenericArguments()[0].FullName == "System.__Canon" ? 0 : 3;
    }
}
"""

    let private getStackFramesInternal : string =
        """
    static Type DeclaringTypeOver<T>()
    {
        foreach (IntPtr handle in Holder<T>.Capture())
        {
            Type declaring = DeclaringTypeOf(InternalHandle, Wrap(handle));

            if (declaring.IsGenericType && declaring.GetGenericTypeDefinition() == typeof(Holder<>))
            {
                return declaring;
            }
        }

        return null;
    }"""

    let private stripMethodInstantiation : string =
        """
    static readonly MethodInfo Strip = typeof(RuntimeMethodHandle).GetMethod(
        "StripMethodInstantiation", NonPublicStatic, null, new[] { IRuntimeMethodInfo }, null);

    static Type DeclaringTypeOver<T>()
    {
        MethodInfo bound = typeof(Holder<T>).GetMethod("Pair", NonPublicStatic).MakeGenericMethod(typeof(int));
        return DeclaringTypeOf(IRuntimeMethodInfo, Strip.Invoke(null, new object[] { bound }));
    }"""

    let private getMethodFromCanonical : string =
        """
    static readonly MethodInfo FromCanonical = typeof(RuntimeMethodHandle).GetMethod(
        "GetMethodFromCanonical", NonPublicStatic, null, new[] { InternalHandle, typeof(Type).GetType() }, null);

    static Type DeclaringTypeOver<T>()
    {
        object handle = Wrap(typeof(Holder<int>).GetMethod("Plain", NonPublicStatic).MethodHandle.Value);
        return DeclaringTypeOf(InternalHandle, FromCanonical.Invoke(null, new object[] { handle, typeof(Holder<T>) }));
    }"""

    let cases : TestCaseData list =
        [
            "StackTrace_GetStackFramesInternal", getStackFramesInternal
            "StripMethodInstantiation", stripMethodInstantiation
            "GetMethodFromCanonical", getMethodFromCanonical
        ]
        |> List.map (fun (operation, members) -> TestCaseData(operation, members).SetArgDisplayNames operation)

    [<TestCaseSource(nameof cases)>]
    let ``an emitted stub that could see a canonical declaring type is refused``
        (operation : string)
        (members : string)
        : unit
        =
        let image = Roslyn.compile [ source members ]

        match RealRuntime.executeWithRealRuntime [||] image with
        | RealRuntimeResult.NormalExit 0 -> ()
        | other -> failwith $"expected the real runtime to report Holder<System.__Canon>, got %O{other}"

        let name = $"%s{operation}ThroughEmittedStub.cs"

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (image)

        let host =
            HostConfig.Default (
                FrameworkUnderTest.assembliesFor
                    (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                    GuestApplication.InMemory
            )

        let host =
            { host with
                Guest =
                    { host.Guest with
                        AppContext =
                            AppContextProperties.ofMap (
                                Map.ofList
                                    [
                                        "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                                    ]
                            )
                    }
            }

        let exc =
            Assert.Throws<GuestFailureException> (fun () ->
                BoundedRun.runWith loggerFactory BoundedRun.defaultMaxSteps name (Some name) peImage host
                |> ExpectRun.ended
                |> ignore<RunOutcome>
            )

        exc.Message |> shouldContainText operation
        exc.Message |> shouldContainText "System.__Canon"
