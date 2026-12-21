# Type the evaluation stack as CoreCLR's JIT does, and refuse the calls its importer rejects

Status: stages A and B under review; C not started.

Read 2026-12-21 from the pinned .NET 10 runtime source (`$DOTNET_RUNTIME_SRC_NET10`). Each claim is marked *read* or
*measured*.

## What this is for

CoreCLR's importer checks every argument of a call against the callee's signature
(`Compiler::impCheckImplicitArgumentCoercion`, `jit/importer.cpp`, called from `impImportCall`'s argument loop in
`jit/importercalls.cpp`), and an argument that fails makes the JIT reject the *calling* method: `BADCODE`, which the
VM raises as `InvalidProgramException` from the call to that method, before any of its body runs (*read*). PawPrint
does not model the check. It coerces whatever value is on its evaluation stack to the parameter's type, so IL that real
.NET rejects runs, and returns whatever the coercion made of it.

The check is over the *static* type the importer gives each stack slot, not over the value. PawPrint's evaluation
stack holds a value's current storage, which is not the same thing: valid unsafe C# that stores a struct through an
`int*` to an `int` local leaves a struct in the local, which `ldloc` then pushes (*measured*: on .NET 10, and on PawPrint
at `8cec66c8f`, `int x = 0; *(S*)&x = new S { Value = 42 }; return Identity(x);` returns 42). So a refusal decided
from the evaluation stack refuses valid programs. Deciding it needs the importer's static types.

Patrick decided on 2026-12-21:

* **Static types, then refuse**, over refusing from the runtime representation, which is unsound as above.
* **Full JIT types and the whole check**, over a two-point lattice (struct or not) that would catch only a struct
  passed to a primitive parameter. The whole check also catches IL PawPrint runs today, such as `ldnull` passed to an
  `int` parameter.
* **Then, after Codex's first review of stage B: the full JIT types, but enforce only struct against non-struct.**
  That review found five places, each measured on .NET 10 and 11, where the lattice gave a type the importer does not
  (an unbound generic parameter of the callee bound by the caller's instantiation; `ldflda`, `ldsflda` and `unbox`
  giving a native int; `and`, `or` and `xor` with a managed pointer; `neg` of a local's address; and an intrinsic
  expansion's result). The last has no bound: what an `[Intrinsic]` callee's expansion leaves on the stack is not
  what its signature declares (`Unsafe.AsRef<T>(void*)` leaves its operand, a native int). Stage B fixes the first
  four, and stage C refuses only an argument that may be a struct for a parameter that is not one, or the reverse.
  Every finding is among the non-struct types. Other mismatches, such as `ldnull` passed to an `int` parameter, keep
  today's coercion.

## The importer's types (read)

On a 64-bit target, the stack types the check distinguishes are `TYP_INT` (every integer of 32 bits or fewer, `bool`
and `char` included), `TYP_LONG` (which is also `TYP_I_IMPL`: `#define TYP_I_IMPL TYP_LONG` in `jit/vartype.h`, so
`long`, native int and unmanaged pointers are one type), `TYP_FLOAT`, `TYP_DOUBLE`, `TYP_REF`, `TYP_BYREF` and the
struct types. An enum is its underlying type (`getArgType` normalises it).

The check, with `I_IMPL = LONG` substituted:

| Parameter | Accepts |
|---|---|
| `int` and smaller | `INT`, `LONG` |
| `long`, native int, pointer | `LONG`, `INT`, `BYREF` |
| `float`, `double` | `FLOAT`, `DOUBLE` |
| byref | `BYREF`, `LONG`, `REF` |
| object reference | `REF` |
| struct | any struct |

`this` is not checked: the loop runs over the signature's parameters.

The check runs only for a call the importer imports as a call. A call to an `[Intrinsic]` method that the importer
expands (`impIntrinsic`) skips the argument loop, and whether it expands one depends on how it compiles the body
(*measured*, on .NET 10.0.15: `ldc.i4.0; call void GC::KeepAlive(object)` runs under FullOpts and throws
`InvalidProgramException` under MinOpts, and `Math.Cos` passed a struct returns without `NoOptimization` and throws
with it). So a failing argument to an `[Intrinsic]` callee is undecidable, and a failing argument to any other
callee is a rejection.

### Joins

Where two paths reach a block with values on the stack, the importer spills each slot to a temp shared by the
blocks of a spill clique (`impSpillStackEnsure`'s loop in `jit/importer.cpp`). The temp takes the type of the first
predecessor imported. A later predecessor is reconciled for only three pairs: `INT` with `LONG`, `INT` or `LONG` with
`BYREF`, and `FLOAT` with `DOUBLE`, where the temp is retyped to the wider and the clique reimported, or the narrower
value is cast. Any other mismatch, such as `INT` with `REF` or a struct with `INT`, is not rejected: the temp keeps the
first-imported type, and the type check of the store into it (`gtNewTempStore`, `jit/gentree.cpp`) is compiled only
into a Debug JIT. A depth mismatch is rejected (`impImportBlockPending`).

So the type of a joined slot is always the type one of its incoming paths gave it. For the three reconciled pairs it is
the wider, whatever the import order; for any other pair it is the first imported, which depends on import order and on
which branches the JIT folded. That makes a slot's set of possible types sound: an argument passes the check whatever
the import order and folding if every type in its set passes, and fails whatever they are if none does. A set with
both is inconclusive, not necessarily compilation-dependent: an `{INT, BYREF}` slot is always reconciled to `BYREF`
(*measured* by Codex on .NET 10.0.15: a join of `ldarg.1` and `ldarga.s 1` passed to an `int` parameter throws
`InvalidProgramException` under both full and minimal optimisation, in either branch layout). The set does not record
which of its types came from which path, because one path may itself give a slot either of two types (a local's
address, which some operations retype as a native int).

## Options

### Where the JIT types come from

1. **A second lattice beside the float-width one, from types the token reader returns as data (chosen).** Both
   lattices run on `StackFlow`. Semantics' token reader returns the types each token names, in their context, and each
   lattice projects them into its own slot. Semantics lists the value types whose class it needs (enum or struct, and
   an enum's underlying type), and the interpreter answers each from `TypeSystemState`.
2. **One lattice replacing `SlotShape`**, float promotion becoming its `FLOAT`-meets-`DOUBLE` join. One analysis, but if
   it is wrong, the float promotions of every body change silently, where option 1's failure is a refusal that fires
   wrongly. Moving from 1 to 2 later is mechanical, with an oracle ready: the float projection of the one analysis
   must equal today's `StackShape`. Escape analysis also runs the float analysis with no type resolution at all, so the
   float path must stay free of resolution.
3. **The interpreter builds the inputs from concretised types.** A second reader of metadata tokens, which must agree
   with the first on reachability, generic substitution and `calli`. Two versions of one truth.

Fable reviewed these and recommended 1, with the classification passed as data rather than as a function:
`TypeSystemState.isEnumValueType` threads state and can fail, which a `TypeDefn -> slot` function handed to Semantics
cannot honestly do.

### What a slot holds where paths meet

1. **The set of the types the incoming paths give it (chosen).** The join is set union, the lattice is finite, and
   the check is sound, by the argument above. A struct is never reconciled with anything, so a slot whose set holds a
   struct and another type is whichever the importer reaches first: stage C cannot say which, and refuses it as
   undecided.
2. **CoreCLR's reconciled type, or an `Undecided` value for the pairs it does not reconcile.** This needs a rule for
   whether a widening join under a foldable branch is decided, and it loses which types an undecided slot could
   have.

## When a type is classified

Classifying a value type can need an assembly loaded, and a load raises `AppDomain.AssemblyLoad` in the guest.
The analysis must not load anything: a body is analysed on its first execution, over every path the importer could
reach, including arms the JIT folds away, where real .NET loads nothing. So the interpreter answers each question
only from what is already loaded. A question it cannot answer marks the slot as unanswered.

## Stages

* **A. The token reader returns types as data** (no change in behaviour). `StackShapeTokens` reads each token into the
  types it names, with the generic arguments the token supplies, and `TokenShape` is the float projection of that.
  The existing `TestStackShape` cases hold the projection to what it was.
* **B. The JIT-type lattice**, in Semantics, with its tests. Its float projection must agree with `StackShape` over
  every reachable body in each supported runtime's framework, whatever the answers to its questions. A `calli`'s
  return type is read only as far as its leading code: a type token is judged as a float or not by name, as the float
  analysis judges it, and is otherwise unknown. Codex's third to sixth rounds on stage A each found another way a fuller
  reading of the return type went wrong on a malformed blob, and Patrick chose to read less.
* **C. The check**, in the interpreter, of struct against non-struct only. It answers the questions, analyses a body on
  its first execution, checks every reachable call, and refuses a call with an argument that may be a struct for a
  parameter that is not one, or that may be other than a struct for a struct parameter. It names whether real .NET
  rejects the call whatever it compiled, or the answer is undecided (an `[Intrinsic]` callee, which may be expanded
  without the check, or an argument whose set holds both). A call's result is taken to be what its signature
  declares; an `[Intrinsic]` callee's expansion may leave another type, and stage C must measure, over the guest
  corpus, whether one changes whether a value is a struct. A call whose check needs an unanswered question
  is checked again when it executes, with the questions answered again, and refused then if one is still
  unanswered. A deferred call that never executes is never checked, though real .NET may reject the body for it:
  stage C must either close that gap (for instance by refusing a body whose deferred check could fail under some
  answer) or measure that it does not arise, before it merges. This replaces the refusal from the evaluation stack on branch `refuse-struct-primitive-argument`, whose
  fixture against real .NET the stage reuses. It closes #2512.

After C, the move of `Math`'s and `MathF`'s intrinsics to keyed handlers (branch `native-math-keyed`) is rebased onto
it, and stage 3 of `docs/plans/2026-12-18-native-identity-dispatch.md` continues.
