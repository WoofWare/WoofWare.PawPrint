# Name each native by what the runtime binds it to, and dispatch by that name

Status: done. Stage 3's survey is the `[<Explicit>]` test `survey of the natives PawPrint does not implement` in
`TestNativeDispatch`, whose docstring says how to run it.

Measured 2026-12-18 on `origin/main` at `4e2706051`, inside the Nix devshell, against the pinned linux-x64 packs of
.NET 10.0.15 and 11.0.0. Each claim is marked *read* (from the pinned source, `$DOTNET_RUNTIME_SRC_NET10`, or from
this repository) or *measured*.

## What this is for

We want a survey of every native method the framework declares that PawPrint does not implement. Two of the three
facts it needs are easy:

* **Which natives exist** is in the metadata. Every method flagged `InternalCall` or `PinvokeImpl` is one (*measured*:
  on .NET 10's linux-x64 framework, 204 InternalCalls, 357 QCalls and 826 other P/Invokes, the last naming 666
  distinct library and entry-point pairs).
* **Which native a method is** is how CoreCLR binds it, which is a fact about .NET (below).
* **Which natives PawPrint implements** cannot be read from PawPrint today. `NativeDispatch.tryExecute` tries a list
  of handler functions in turn, each of which pattern-matches assembly, type, method name and signature with guards
  of its own. The only way to ask whether a native has a handler is to run the handlers.

A text search over the interpreter's string literals finds the names of about half the natives. It is wrong in both
directions: a name can appear without a handler, and a native can be unreachable because PawPrint intercepts its
managed caller (`Intrinsics.fs` does so for `Interlocked.CompareExchangeObject`).

## Options for where "PawPrint implements X" lives

1. **In the interpreter, keyed by an identity from Semantics (chosen).** Semantics says which native a method is.
   The interpreter's dispatch becomes a map from that identity to a handler. The survey is a test, which sees both
   the map and the metadata. There is one source of truth, and Semantics keeps describing only .NET. Nothing below
   the interpreter can ask whether a native is implemented.
2. **In Semantics, as a closed union with one case per implemented native**, over which the interpreter's dispatch
   matches exhaustively. The compiler holds both directions. Analysis could read the set, which a static "which
   unimplemented natives can this guest reach" query needs. Semantics would then record PawPrint's coverage as well
   as .NET's rules.
3. **In Analysis, as a checked-in copy** held equal to the interpreter's keys by a test. Rejected: Analysis cannot
   see the interpreter, so this is a second copy of the truth.

Patrick chose 1 on 2026-12-18. Moving to 2 later, if the reachability query is wanted, is mechanical once every
handler is keyed by the identity. A third way to find which gaps matter, independent of all of these, is empirical:
run the guest corpus and collect each `NativeDispatch.failUnimplemented`.

## How CoreCLR binds a native (read)

* **An InternalCall (FCall)** is bound by `ECall::GetFCallImpl` (`vm/ecall.cpp`). It throws
  `SecurityException` (`BFA_ECALLS_MUST_BE_IN_SYS_MOD`) unless the method is in CoreLib. `FindImplsIndexForClass`
  finds the class's table in `vm/ecalllist.h` by the declaring type's name and namespace;
  `FindECIndexForMethod` then takes the first entry of that name, comparing signatures only for an entry that carries
  one. Only `System.String`'s constructors carry one (`FCDynamicSig(COR_CTOR_METHOD_NAME, ...)`), and each is bound to
  a slot that `PopulateManagedStringConstructors` fills with the static `String.Ctor` of the same parameters, which
  Semantics' `StringConstructor` already models.
* **A QCall** is a P/Invoke whose library is exactly `QCall`, declared in CoreLib
  (`vm/dllimport.cpp`, `kIsQCall` is set only when `GetLoaderModule()->IsSystem()`). It is bound by entry point through
  `vm/qcallentrypoints.cpp`, without loading a library. A P/Invoke of `QCall` outside CoreLib is an ordinary P/Invoke
  of a library named `QCall`.
* **Any other P/Invoke** is bound by loading the library its import names and looking up the entry point.
* **Which of these a method is** is decided by `MethodTableBuilder` (`vm/methodtablebuilder.cpp`): a method flagged
  `PinvokeImpl` (and not `UnmanagedExport`) with an import is a P/Invoke whatever its other flags, `InternalCall`
  included; otherwise one flagged that way or `InternalCall` is an FCall if it has no RVA. Domain's `MethodBody` makes
  the same decision (#2447), so the classifier reads it rather than re-derive it from the flags, and a P/Invoke always
  has an import.
* **`ECall::GetFCallImpl` binds some FCalls through no table.** Before it requires CoreLib, it binds an
  `InternalCall` of a delegate type to `Delegate`'s constructor helper, and on Unix throws
  `PlatformNotSupportedException` for one of a `ComImport` class. *Measured*: no supported CoreLib declares an
  `InternalCall` on either.

## The identity

```fsharp
type NativeIdentity =
    | CoreLib of TabulatedNative                  // an FCall, instance FCall or QCall, by name
    | StringConstructor                           // every InternalCall constructor of System.String
    | PInvoke of library : string * entryPoint : string
```

`TabulatedNative` already names FCalls and QCalls for the contract table (`NativeContract.fs`), so it is reused
rather than duplicated.

Choices within it:

* **The identity is not injective.** Several methods may share one, because they are bound to the same native code.
  *Measured* on .NET 10's linux-x64 framework: 20 entry points are declared twice in one assembly (for example
  `SystemNative_FLock` in CoreLib), and 59 are declared by more than one assembly, every time with the same number of
  parameters. They are one C function with different marshalling, which the handler deals with as it does today.
* **All of String's InternalCall constructors share one identity.** CoreCLR binds every one of them in the same way
  (to `String.Ctor` with its parameters), and PawPrint implements every one in the same way, in `newobj`
  (`UnaryMetadataObjectOps`). Naming each overload would add signature equality across runtimes, whose CoreLibs
  have different assembly identities, for no reader that needs it.
* **An FCall the identity cannot name is refused rather than approximated.** That covers an InternalCall outside
  CoreLib (CoreCLR binds none through a table), one declared on a delegate type or a `ComImport` type, one whose
  declaring type is nested or generic or which is itself generic (CoreCLR loads no generic FCall), and two
  InternalCalls of one name on one type other than String's constructors. *Measured*: no supported CoreLib has any of
  these but the first.
* **A generic P/Invoke is refused too.** CoreCLR loads no generic-method P/Invoke, and outside CoreLib no generic
  type that declares a P/Invoke; in CoreLib, whether one importing from `QCall` is a QCall depends on each
  instantiation. *Measured*: no supported framework declares one.

## Stages

1. **`NativeIdentity` and its classifier in Semantics.** `NativeMethod.recognise` names CoreLib natives through it.
   Tests: every native of every assembly of each runtime's linux-x64 and osx-arm64 packs has an identity; each
   FCall identity names a class and method that `vm/ecalllist.h` binds; each QCall's entry point is one that
   `vm/qcallentrypoints.cpp` lists, but for two that .NET 10's CoreLib declares and only NativeAOT implements;
   fabricated images check each refusal, that a P/Invoke flagged `InternalCall` too is named by its import, and
   (generated) that a P/Invoke is named by its import and is a QCall exactly when CoreLib imports from `QCall`.
2. **The interpreter dispatches by identity, one module at a time.** Other agents keep implementing natives
   throughout, so no stage may need them to stop. A single PR that rewrote every handler module would conflict with
   every native implemented while it was in review, so the move is a migration whose half-migrated state only
   shrinks:
   1. *Add the keyed path.* `NativeDispatch` looks the executing method's `NativeIdentity` up in a map, which starts
      empty, and falls back to today's `tryPick` list when the map has no entry. No handler moves, so nothing
      conflicts with this PR. A key bound twice in the map is refused when the map is built. A keyed handler runs
      every method of its identity, refusing one it cannot run rather than returning `None`: a handler that
      could decline would make which handler runs depend on the fallback list again. A method whose identity
      is refused (`UnnamedNative`) goes to the fallback list, which matches by name as it does today.
   2. *Move one `Native*` module per PR.* The module exposes its handlers keyed by `NativeIdentity`, its arms stop
      matching assembly, type and name, and its entry leaves the fallback list. Such a PR conflicts only with a native
      added to the same module meanwhile. A native added to a module that has not moved goes into that module as
      today, and moves with it; one added to a module that has moved follows the keyed pattern there.

      A keyed handler checks the declaration's signature as the arm it replaces did, and refuses one it does not
      implement (`NativeCall.refuseDeclaration`). A module's QCalls also leave `NativeQCall`'s entry-point table,
      which routes them by entry point today. An arm for a native that no supported framework declares is
      deleted rather than keyed: `NativeDebugger`, the first module moved, had one for an `InternalCall`
      `Debugger.get_IsAttached` that both supported CoreLibs replaced with a QCall. `TestNativeDispatch` holds
      every key to a native that some supported runtime's linux-x64 or osx-arm64 pack declares. The check is
      over every runtime at once, because a key only one runtime declares may sit in both runtimes' tables.
   3. *Leave the fallback only what no framework declares.* Once every module that implements a framework-declared
      native has moved, the fallback list holds `NativeLibc` and `NativeLibcSignalMask`, which implement `libc`
      functions (`kill`, `pthread_sigmask` and the like) that only guests import, through their own `DllImport`.
      They stay there, matched by name.

      An identity can name them: `NativeIdentity.PInvoke` names a guest's import by library and entry point as it
      names the framework's. What a key needs, and they lack, is a declaration to hold it to: `TestNativeDispatch`
      fails a key no supported framework declares, and the survey compares the keys with the framework's
      declarations. The native libraries a guest may import are an open domain, with no finite set of
      declarations to compare against, so the survey is of the natives the framework declares. Three options were
      weighed:
      - a second keyed table for guest-facing natives, held disjoint from every framework declaration;
      - keys held to a guest in the test corpus that declares each one, which needs the test to compile or scan
        the guest sources;
      - leaving them in the fallback.

      The third was chosen: neither of the others makes anything listable that the survey is for, and each adds a
      mechanism of its own.

   Framework-declared natives only ever leave the fallback list, and none goes into it, so the half-migrated state
   lasts a bounded time; after it, the two mechanisms are divided by whether a supported framework declares the
   native. Until step 3 lands, which framework-declared natives PawPrint implements is still not fully listable.
3. **The survey**, once stage 2's fallback holds no framework-declared native: a way to print the natives the
   framework declares that the map lacks. It is an `[<Explicit>]` test, which sees the map and the test suite's
   pinned packs; an IlDump command was the alternative, which would have made IlDump, which sees only Domain,
   depend on the interpreter. It is not a checked-in file: every native implemented would change it, and
   concurrent branches would conflict on it.

   First, one more place a native was implemented outside the map. An `[Intrinsic]` method reached
   `Intrinsics.call` before its body, and `Intrinsics.call` implemented 46 InternalCalls of `System.Math` and
   `System.MathF` (`Cos`, `Pow`, `FusedMultiplyAdd`, ...): of the roughly 8,300 `[Intrinsic]` methods in a pack,
   these and the two x86 `CpuId` QCalls are the only ones with no IL, and `Intrinsics.call` is a match that nothing
   can list. Three options were considered:

   * Move the 46 into `NativeMath`'s keyed handlers, and have the call path skip `Intrinsics.call` for an
     InternalCall or P/Invoke, so that the map is the one place a native is implemented.
   * Have the survey report an `[Intrinsic]` native without a key separately, as one `Intrinsics.call` may
     implement. No refactor, but those natives stay undecided, and a new one could hide among them.
   * Make `Intrinsics.call` a table the survey can read too: a large refactor of a module that mostly implements
     methods with IL, which the survey is not about.

   The first was chosen.

Not planned: a handler that implements a native for some inputs and refuses others (`failwith "TODO..."`, 20 of
them in `Native/` today) still counts as implemented. Recording which inputs a handler refuses is a later change.
