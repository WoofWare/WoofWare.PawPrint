# Known Divergences from CoreCLR

*Authorship: LLM*

PawPrint aims to be behaviourally equivalent to CoreCLR for managed programs. This document catalogues the cases where it is *deliberately* not, and explains why. Each item here is something that:

* a managed program can observe at runtime,
* is not simply unimplemented (those are parked in [`WoofWare.PawPrint.Test/TestPureCases.fs`](../WoofWare.PawPrint.Test/TestPureCases.fs)'s `parkedEverywhere` and `onRuntime`, and crash with a TODO `failwith`),
* and is either spec-compliant or marked here as deferred work with a tracking note.

If a program of yours hits one of these, the workaround is usually to rewrite the affected code to not depend on the timing or exception type that CoreCLR's specific implementation chose. If you can't, file an issue.

## Type-initialiser (`.cctor`) timing for `BeforeFieldInit` types

**CoreCLR**: For a type whose `TypeAttributes` includes the `BeforeFieldInit` flag (Roslyn applies this to every type without an explicit `static T()`), the runtime may defer the `.cctor` past instance creation, instance method calls, and static method calls, and only commits to running it before the first *static-field access* on the type. In practice CoreCLR's JIT does defer.

**PawPrint**: Runs `.cctor` eagerly on `newobj`, `Activator.CreateInstance<T>()`, and the other instance-creation paths, regardless of `BeforeFieldInit`. A user program may therefore observe `.cctor` side effects (logging, `Tracker.Flag = true`, an exception thrown out of a field initialiser) one event earlier than CoreCLR would emit them.

**Spec status**: Compliant. ECMA-335 II.10.5.3.2 explicitly allows the runtime to run a `BeforeFieldInit` `.cctor` earlier than the latest legal moment; "eager always" is one of the legal schedules.

**Why we chose this**: PawPrint's headline goal is deterministic simulation. CoreCLR's `BeforeFieldInit` schedule depends on JIT inlining decisions, tier-up timing, and other runtime state that is hard to reproduce. A schedule of the form "always at the first use" is simpler to reason about and trivially reproducible across runs. We also already need a consistent rule because the static-access opcodes do not yet trigger `.cctor` themselves — closing both gaps coherently is a larger refactor than has been done so far.

**Observable example**:

```csharp
static class Tracker { public static bool CctorRan; }

class C {
    public static int N = SetFlag();
    static int SetFlag() { Tracker.CctorRan = true; return 0; }
    // No explicit static C() — Roslyn marks C as BeforeFieldInit.
}

var c = new C();
// CoreCLR:  Tracker.CctorRan is false here — .cctor hasn't fired yet.
// PawPrint: Tracker.CctorRan is true.
```

**Where this lives in code**: The eager triggers are `UnaryMetadataObjectOps.fs` (`newobj`) and the `Activator.CreateInstance<T>()` intrinsic in `IlMachineStateExecution.fs`. A trigger-aware central policy is sketched in the PR conversation that introduced the Activator intrinsic; nobody has implemented it yet.

## Last-bit results of the transcendental `Math` functions

**CoreCLR**: `Math.Pow`, `Math.Sin`, `Math.Cos` and their relatives are `[Intrinsic]` + `MethodImplOptions.InternalCall`, with no IL body; the JIT lowers each to a call into the host platform's C library. The answer is therefore whatever the machine's libm returns.

**PawPrint**: Computes them in-tree, from integer arithmetic only, in `DeterministicMath.fs`. The result depends on nothing but the arguments.

**Spec status**: Compliant, and strictly closer to the ideal than CoreCLR.

IEEE 754-2019 *requires* correct rounding only for `+ - * /`, `sqrt` and `fma`. `pow`, `sin` and `cos` sit together in clause 9.2's Table 9.1 of *additional* mathematical operations, which language standards "should define, to be implemented according to this subclause" — an opt-in. The accuracy rule is conditional on taking that option: "A conforming operation shall return results correctly rounded for the applicable rounding direction for all operands in its domain." So the standard's latitude is not "correct rounding is optional" but "providing a clause-9.2 operation at all is optional"; an implementation that does not opt in is simply outside the clause.

Neither C nor CoreCLR opts in. C leaves the accuracy of every `<math.h>` function implementation-defined (C17 §5.2.4.2.2), and explicitly permits an implementation to state that the accuracy is unknown — which is what GCC's documentation does. Annex F pins only special values: F.10.1.5 gives `cos(±0) = 1` and `cos(±∞) = NaN` with the invalid exception, and says nothing about any other argument. CoreCLR's `Math.Cos` is an `InternalCall` straight to that libm; .NET Core 3.0's IEEE-compliance work covered the *required* operations (`nextUp`/`nextDown`, `logB`, `fma`, parsing and formatting), not correct rounding of the transcendentals. Both implementations are therefore free to differ from each other in the last bit, and both do.

What clause 9.2 *does* bind, and PawPrint honours:

* `cos(±0)` is exactly +1 with no exception, and `sin(+0)` and `tan(+0)` are `+0` while `sin(−0)` and `tan(−0)` are `−0` (§9.2.1). The sign of a zero is specified here; the sign of a NaN, below, is not. C17 F.10.1.3 likewise gives `atan(±0)` as `±0`, and `atan(±∞)` as `±π/2`, which PawPrint rounds correctly; F.10.1.2 gives `asin(±0)` as `±0`, and `asin(±1)` is `±π/2`, which PawPrint rounds correctly too; F.10.1.1 gives `acos(1)` as `+0`, and `acos(−1)` and `acos(±0)` are `π` and `π/2`, which PawPrint rounds correctly at both widths; F.10.2.1 gives `acosh(1)` as `+0`; F.10.2.3 gives `atanh(±0)` as `±0` and `atanh(±1)` as `±∞`, a pole; and F.10.4.1 gives `cbrt(±0)` as `±0` and `cbrt(±∞)` as `±∞`. macOS/Arm's `acosf` does not round `acos(−1)` correctly: it returns the float32 next below `π`. F.10.1.4 gives `atan2`'s: `atan2(±0, x)` is `±0` for `x` positive or `+0` and `±π` for `x` negative or `−0`, `atan2(y, ±0)` is `±π/2` for non-zero `y`, and an infinite argument gives `±0`, `±π/4`, `±π/2`, `±3π/4` or `±π`, each of which PawPrint rounds correctly at both widths. macOS/Arm's `atan2f` does not: wherever F.10.1.4 gives `±π`, it returns the float32 next below `π` in magnitude rather than the nearest one.
* `cos(±∞)`, `sin(±∞)` and `tan(±∞)` are quiet NaNs and signal invalid operation (Table 9.1), as are `asin(x)` and `acos(x)` for `|x| > 1`, infinities included, `acosh(x)` for `x < 1`, −∞ and both zeros included, and `atanh(x)` for `|x| > 1`, infinities included.
* `cos(−x)` is `cos(x)` for every argument and every rounding attribute, because §9.2 requires an operation defined by an even mathematical function to be even. `sin(−x)` is `−sin(x)`, and `tan(−x)`, `atan(−x)`, `asin(−x)`, `asinh(−x)`, `atanh(−x)` and `cbrt(−x)` are `−tan(x)`, `−atan(x)`, `−asin(x)`, `−asinh(x)`, `−atanh(x)` and `−cbrt(x)`, under the same clause, but only "for roundTiesToEven, roundTiesToAway, and roundTowardZero" — the narrower scope is deliberate in the standard, since under a directed rounding an odd function need not be exactly odd. We round ties to even throughout, so all eight bind. `atan2` is not a function of one argument, so §9.2's clause does not reach it, but every entry of F.10.1.4 comes in a pair with opposite signs of `y`, and PawPrint's `atan2` is exactly odd in `y` at both widths; no libm measured was ever otherwise. These are real constraints rather than courtesies, and each is asserted both as a property in `TestDeterministicMath.fs` and in the end-to-end differential case.

**Why we chose this**: Forwarding to the host would make a recorded run replay differently on a machine with a different libm — silently, rarely, and only in the last bit, which is the worst failure mode this project has. It is not a theoretical concern: measured against macOS/Arm's libm over 200 000 random `(base, exponent)` pairs, 25 `pow` results disagreed. In every one of those 25 PawPrint returned the correctly rounded value and the host did not (independently confirmed with an 80-digit `decimal` computation; the host's error ranged from 0.500004 to 0.5102 ulp). `pow` breaks exact ties arbitrarily too: `Math.Pow(43316015625.0, 1.5)` is exactly `208125^3`, an odd 54-bit integer, the midpoint between `9015145751953124` and `9015145751953126`, and ties to even gives the former, where glibc and macOS/Arm's libm both return the latter. Of the 18 546 637 pairs with a non-integer exponent whose exact power is a binary64 midpoint (`x = r^(2^k) 2^(2^k e)` with `r` odd and at least 3, and `y = p / 2^k` with `p` odd and at most 33), glibc's `pow` on x86-64, 2.40 and 2.44 alike, rounds 8 565 573 away from even, and macOS/Arm's 9 160 399; every libm measured returns such a power exactly where it is a double. PawPrint computes these powers exactly before rounding, so every tie goes to even. `powf` likewise, on every libm measured: against MPFR, glibc's `powf` on x86-64, 2.40 and 2.44 alike, was one ulp from the correctly rounded value on 8 120 016 of the 85.6 billion pairs of a positive finite float32 with one of forty integer exponents, never by more, and on 24 661 458 of 40 billion random positive float32s each with an exponent putting the result in range, against macOS/Arm's 282 989 of 50 million; and of the 229 826 pairs of float32s whose exact power is a binary32 midpoint, glibc's `powf`, 2.40 and 2.44 alike, rounds 196 267 away from even and macOS/Arm's 115 085 (`MathF.Pow(4097f, 2f)` is exactly 16 785 409, midway between 16 785 408 and 16 785 410, and both return the latter). Rounding `pow`'s correctly rounded double to float32 instead would round twice, and is wrong where that double is exactly a binary32 midpoint, which narrowing rounds to its even neighbour, while the power, not on it, is on the side of the odd one: at 92 of the pairs searched (at `(0x1.d15b48p+90, -0x1.18c932p+0)`, for instance). `cos` behaves the same way: over 1 500 random doubles spanning the whole exponent range, 29 disagreed, always by exactly one ulp, and on every one of them PawPrint was the nearer to the exact value — 0.4996 ulp at worst against the host's 0.5004 to 0.6206, measured against a 1400-bit reference. `sin` likewise: 25 of another 1 500 disagreed, again all by one ulp, again with PawPrint nearer on every one — 0.4996 ulp at worst against 0.5004 to 0.6554. `sinf` is no better: against MPFR, glibc's `sinf` on x86-64, 2.40 and 2.44 alike, was one ulp from the correctly rounded value on 14 681 406 of the 2.14 billion positive finite float32s, and macOS/Arm's on 173 258 207, never by more (at `0x1.d12ed2p-12`, for instance, both return the argument where the correctly rounded value is `0x1.d12edp-12`). `cosf` likewise: against MPFR, glibc's `cosf` on x86-64, 2.40 and 2.44 alike, was one ulp from the correctly rounded value on 14 104 821 of the 2.14 billion non-negative finite float32s, and macOS/Arm's on 147 570 937, never more (at `0x1.5a80cp-8`, for instance, both return `0x1.fffe2cp-1` where the correctly rounded value is `0x1.fffe2ap-1`). `log10` too: over 100 000 doubles uniform over the bit patterns and 100 000 within 2^40 ulps of 1, four disagreed, by one ulp, and on each PawPrint was the nearer — 0.49999 ulp at worst against the host's 0.500005 to 0.500045, by an 80-digit `decimal` computation. `log10f` likewise, though not on the newest glibc: against MPFR, glibc 2.44's `log10f` on x86-64 was correctly rounded on every positive finite float32, but glibc 2.40's was one ulp out on 29 724 835 of them and two on 62 225, and macOS/Arm's one ulp out on 511 (at `0x1.1e5df8p-123`, for instance, macOS/Arm's returns `-0x1.27d2f6p+5` where the correctly rounded value is `-0x1.27d2f4p+5`). `logf` too: against MPFR, glibc's `logf` on x86-64, 2.40 and 2.44 alike, was one ulp from the correctly rounded value on 416 908 of the 2.14 billion positive finite float32s, and macOS/Arm's on 13 540, never by more (at `0x1.c2eebp-126`, for instance, macOS/Arm's returns `-0x1.5b14e6p+6` where the correctly rounded value is `-0x1.5b14e4p+6`). `tanh` too: against glibc on linux-x64, disagreements reach two ulps (for instance at `-0.35833368870572518`, where PawPrint and macOS/Arm's libm both return the correctly rounded `0xBFD5FFECF360693F` while glibc returns `0xBFD5FFECF360693D`, 1.75 ulp from exact; at `0.22101029353869975`, glibc is 2.02 ulp from exact). `tanhf` likewise, though not on the newest glibc: against MPFR, glibc 2.44's `tanhf` on x86-64 was correctly rounded on every non-negative finite float32, but glibc 2.40's was one ulp out on 58 972 266 of them and two on 364 891, and macOS/Arm's one ulp out on 2 210 673 (at `0x1.713746p-12`, for instance, macOS/Arm's returns the argument where the correctly rounded value is `0x1.713744p-12`). `exp` and `expf` too: measured against MPFR, glibc 2.44's `exp` was one ulp from the correctly rounded value on 3 052 of six million doubles, and its `expf` on 170 648 of the 4.28 billion finite float32s, on x86-64 and arm64 alike (at `0x1.fefe02p-16`, for instance, it returns `0x1.0002p+0`, 0.50000006 ulp from exact, where the correctly rounded value is `0x1.0001fep+0`). `log2` and `log2f` too: against MPFR, glibc 2.44's `log2` on x86-64 was one ulp from the correctly rounded value on 4 492 of six million doubles (at `0x1.484614ac82e6cp+0`, for instance, it returns `0x1.6f5da05dd62dp-2` where the correctly rounded value is `0x1.6f5da05dd62cfp-2`), and its `log2f`, on x86-64 and arm64 alike, on 313 550 of the 2.14 billion positive finite float32s, never by more. `sinh` too, though not everywhere: against MPFR, macOS/Arm's `sinh` was one ulp from the correctly rounded value on 7 408 of six million doubles (at `0x1.013d4ac9a3134p-3`, for instance, it returns `0x1.01ea9618bfc91p-3` where the correctly rounded value is `0x1.01ea9618bfc92p-3`), and its `sinhf` on 390 187 of the 2.14 billion positive finite float32s, while glibc 2.44's `sinh` on x86-64 agreed on every one of them, and its `sinhf` on every positive finite float32. `cosh` likewise: against MPFR, macOS/Arm's `cosh` was one ulp from the correctly rounded value on 6 467 of six million doubles (at `0x1.62847da48546ep+9`, for instance, it returns `0x1.e4da0dce381c4p+1021` where the correctly rounded value is `0x1.e4da0dce381c5p+1021`), and its `coshf` on 371 100 of the positive finite float32s, while glibc 2.44's `cosh` and `coshf` on x86-64 agreed on all of them; glibc 2.40's, which an older host may still have, were two ulps out on 4 245 of the doubles and on 1 779 of the float32s. `tan` too, on every libm measured, and `tanf` on some: against MPFR, glibc 2.44's `tan` on x86-64 was one ulp from the correctly rounded value on 8 083 of six million doubles (at `-0x1.6ed73e7f6e9cap+0`, for instance, it returns `-0x1.cd6a307198d58p+2` where the correctly rounded value is `-0x1.cd6a307198d57p+2`), and macOS/Arm's on 1 578 547 of them, by up to three ulps; macOS/Arm's `tanf` was one ulp out on 82 117 233 of the 2.14 billion positive finite float32s, and glibc 2.40's on 41 705 625, while glibc 2.44's agreed on every one. `atan` and `atanf` likewise: against MPFR, glibc's `atan` on x86-64, 2.40 and 2.44 alike, was one ulp from the correctly rounded value on 552 of six million doubles (at `-0x1.6078bc0d07157p-3`, for instance, it returns `-0x1.5d0d55ee175e3p-3` where the correctly rounded value is `-0x1.5d0d55ee175e4p-3`), and macOS/Arm's on 17 648 of them; glibc 2.40's `atanf` was one ulp out on 10 544 732 of the 2.14 billion positive finite float32s, and macOS/Arm's on 863 002 519, including `atanf(±∞)`, which it rounds a ulp below `±π/2`, while glibc 2.44's agreed on every one. `atan2` and `atan2f` too: against MPFR, glibc's `atan2` on x86-64, 2.40 and 2.44 alike, was one ulp from the correctly rounded value on 482 of six million pairs of doubles (at `(0x1.4e28266a3a80cp-13, 0x1.f3f8376a7797ep-12)`, for instance, it returns `0x1.4a40028981c54p-2` where the correctly rounded value is `0x1.4a40028981c55p-2`), and macOS/Arm's on 16 102 of them; glibc 2.40's `atan2f` was one ulp out on 518 357 016 of four billion uniformly random pairs of float32 bit patterns, and macOS/Arm's on 33 078 884 of 200 million such pairs, never by more, while glibc 2.44's agreed on every one. `asin` and `asinf` likewise: against MPFR, glibc's `asin` on x86-64, 2.40 and 2.44 alike, was one ulp from the correctly rounded value on 1 533 of six million doubles in `[−1, 1]` (at `-0x1.0ed63ec0fd869p-6`, for instance, it returns `-0x1.0ed9673a28ae6p-6` where the correctly rounded value is `-0x1.0ed9673a28ae7p-6`), and macOS/Arm's on 56 053 of them, including `asin(0.5)`; glibc 2.40's `asinf` was one ulp out on 2 290 850 of the 1.07 billion float32s in `(0, 1]`, and macOS/Arm's on 290 624, including `asinf(±1)`, which it rounds a ulp below `±π/2`, while glibc 2.44's agreed on every one. `asinh` and `asinhf` too, though not on the newest glibc: against MPFR, glibc 2.44's `asinh` and `asinhf` on x86-64 were correctly rounded on all of six million doubles and on every finite float32, but glibc 2.40's `asinh` was one ulp out on 747 395 of the doubles and two on 20, and its `asinhf` one ulp out on 619 605 428 of the 4.28 billion finite float32s and two on 2 748; macOS/Arm's `asinh` was one ulp out on 745 633 of the doubles (at `0x1.95f62c82f14d9p+61`, for instance, both it and glibc 2.40's return `0x1.5b7d59c346c22p+5` where the correctly rounded value is `0x1.5b7d59c346c21p+5`), including `asinh` of the largest double, and its `asinhf` on 374 056 of the float32s. `acosh` and `acoshf` likewise: against MPFR, glibc 2.44's `acosh` and `acoshf` on x86-64 were correctly rounded on all of six million doubles from 1 up and on every float32 from 1 up, but glibc 2.40's `acosh` was one ulp out on 1 431 692 of the doubles and two on 585, and its `acoshf` one ulp out on 243 410 757 of the 1.07 billion float32s and two on 2 698; macOS/Arm's `acosh` was one ulp out on 1 456 791 of the doubles and two on 928 (at `0x1.00172cd3c20a4p+0`, for instance, both it and glibc 2.40's return `0x1.b3b49b8e910a1p-6` where the correctly rounded value is `0x1.b3b49b8e910a2p-6`), including `acosh` of the largest double, and its `acoshf` on 8 257 of the float32s, never by more. `atanh` and `atanhf` too, though again not on the newest glibc: against MPFR, glibc 2.44's `atanh` and `atanhf` on x86-64 were correctly rounded on all of six million doubles in `(−1, 1)` and on every float32 in `(−1, 1)`, but glibc 2.40's `atanh` was one ulp out on 481 145 of the doubles and two on 12, including `atanh(0.5)`, and its `atanhf` one ulp out on 52 056 558 of the 2.13 billion float32s and two on 5 790, including `atanhf(2^-12)`; macOS/Arm's `atanh` was one ulp out on 505 375 of the doubles and two on 114 (at `0x1.1049c2741a58p-8`, for instance, both it and glibc 2.40's return `0x1.104a292265d0ep-8` where the correctly rounded value is `0x1.104a292265d0fp-8`), and its `atanhf` one ulp out on 92 678 of the float32s, never more. `cbrt` is algebraic rather than transcendental, and its result can be exact, but glibc does not always find it: against MPFR, glibc's `cbrt` on x86-64, 2.40 and 2.44 alike, was one ulp from the correctly rounded value on 2 899 366 of six million doubles, two on 365 910 and three on 4 664, and returned 455 984 of a million exact cubes inexactly (`Math.Cbrt(27.0)` is `3.0000000000000004` there; at `-0x1.5be76fa620001p-637`, whose cube root is exactly `-0x1.c22p-213`, it is three ulps out). macOS/Arm's `cbrt` was one ulp out on 387 237 of the six million and exact on every cube. glibc 2.44's and macOS/Arm's `cbrtf` were correctly rounded on every finite float32, and glibc 2.40's one ulp out on 453 492 162 of the 4.28 billion. PawPrint takes an exact integer cube root, so every exact cube root comes out exact at both widths. Mainstream libms deliberately budget about 0.5 + ε ulp rather than pay the cost of resolving the table maker's dilemma near midpoints, so this is expected behaviour on their part — but it is not behaviour a deterministic runtime can inherit.

**Observable example**:

```csharp
// PawPrint returns the correctly rounded result; macOS/Arm's libm returns its neighbour.
double d = Math.Pow(667.32139499267623, 24.249516112846091);
```

**A second, coarser divergence, in the same place**: hosts also disagree about NaN operands, where IEEE 754 leaves both the payload and, in places, the choice of answer open.

* `pow` given a *signalling* NaN operand in one of the two cases that override a NaN. Clause 9.2.1 words those two rules so as to exclude it: "pow(x, ±0) is 1 **if x is not a signaling NaN**" and "pow(+1, y) is 1 for any y (**even a quiet NaN**)". A signalling NaN therefore falls back to the general rule and comes back quietened; glibc implements exactly that, in its `powf`, 2.40 and 2.44 alike, as in its `pow`, and Apple's libm returns 1 regardless, at both widths. PawPrint specifies glibc's answer at both widths, since it is both the standard reading and the behaviour of the linux-x64 host CI differentially tests against.
* `pow` at either width given a *signalling* NaN `x` and `y = 1`, on .NET 11 on Arm. `pow(x, 1)` is no override in clause 9.2.1, so the general rule applies and the NaN comes back quietened, as glibc's `powf`, 2.40 and 2.44 alike, and macOS/Arm's return it. But .NET 11's `COMDouble::Pow` and `COMSingle::Pow` on Arm and Arm64 return `x` itself whenever `y` is 1, without calling the C library (a workaround for an Arm CRT that flushed a subnormal `x` to zero there), and its JIT folds a constant call the same way, so there the signalling NaN comes back unquietened; .NET 10 calls the C library at every `y`. PawPrint quietens it, as §7.2 asks.
* `powf` given two NaNs, a negative NaN and an odd integer exponent, or a negative base and a finite non-integer exponent. Which of two NaNs comes back, §6.2.3 leaves open: glibc's `powf`, 2.40 and 2.44 alike, returns `x`, quietened, and macOS/Arm's `y`, quietened, whichever is signalling. PawPrint returns `x` quietened, as glibc does, except where `y` alone is signalling: the rule above takes a signalling `x` and then a signalling `y` before anything else, so there it returns `y`, as macOS/Arm's libm does. Given one NaN, a negative `x` with an odd integer `y`, glibc's `powf`, 2.40 and 2.44 alike, returns it with its sign cleared, as the positive quiet NaN with its payload, where macOS/Arm's and PawPrint keep the sign. The domain error is the generated-NaN case again: glibc's `powf` returns the negative quiet NaN, and macOS/Arm's the positive one, which PawPrint returns.
* `sin` at binary64, or `cos` or `cosh` at either width, given any NaN: PawPrint returns the input NaN quieted, payload and sign intact, while macOS/Arm's libm clears the sign. Here the standard declines to choose. §6.2.3 makes propagating the *payload* a recommendation, which both satisfy; the sign it does not specify at all — §6.3 says the standard "does not specify the sign bit of a NaN result, even when there is only one input NaN, or when the NaN is produced from an invalid operation". So both answers conform and PawPrint is picking one, for consistency with its own `pow` rather than because the standard prefers it. The same clause covers the NaN *generated* for `cos(±∞)`, `sin(±∞)` and `tan(±∞)` at either width, on which x86 and Arm hardware differ.
* `atan2` at either width given two NaNs. One NaN comes back quietened, sign and payload intact, on every libm measured and in PawPrint; but which of two comes back, §6.2.3 leaves open, and libms disagree. glibc's `atan2`, 2.40 and 2.44 alike, returns `x`, the second; glibc 2.44's `atan2f` returns `y`, the first, and glibc 2.40's `x`; macOS/Arm's returns whichever is signalling, and `y` if both or neither are. PawPrint returns the first signalling NaN, quietened, and if neither is signalling the first, `y`, at both widths, as macOS/Arm does and as PawPrint's `pow` and `fusedMultiplyAdd` choose between their NaN operands.
* `asin` at either width given an argument beyond 1 in magnitude: the generated-NaN case once more, but not one that follows the hardware. glibc's `asin`, 2.40 and 2.44 alike, returns the positive quiet NaN at either sign, as do glibc 2.40's and macOS/Arm's `asinf`; glibc 2.44's `asinf` returns the negative one, and macOS/Arm's `asin` gives the quiet NaN the sign of the argument. PawPrint returns the positive one, at both widths, as it does for `log` and `sqrt`.
* `acos` at either width given an argument beyond 1 in magnitude, or a NaN. The domain error's NaN is `asin`'s case again, but with the libms lined up differently: glibc's `acos`, 2.40 and 2.44 alike, and macOS/Arm's `acos` return the positive quiet NaN at either sign, as do glibc 2.40's and macOS/Arm's `acosf`, while glibc 2.44's `acosf` returns the negative one. PawPrint returns the positive one at both widths. Given a NaN, macOS/Arm's `acos` returns it with its payload but its sign flipped, which §6.3 permits; glibc, macOS/Arm's `acosf` and PawPrint keep both.
* `acosh` at either width given an argument below 1. The generated-NaN case again, and this time glibc does follow x86: its `acosh` and `acoshf`, 2.40 and 2.44 alike, return the negative quiet NaN at every such argument, and macOS/Arm's the positive one. PawPrint returns the positive one at both widths, as it does for `asin`, `acos`, `log` and `sqrt`. Every libm measured, and PawPrint, returns a NaN argument quietened with its sign and payload.
* `atanh` at either width given an argument beyond 1 in magnitude: `acosh`'s case again, with the libms lined up the same way. glibc's `atanh` and `atanhf`, 2.40 and 2.44 alike, return the negative quiet NaN at every such argument, infinities included, and macOS/Arm's the positive one, which PawPrint returns at both widths. Every libm measured, and PawPrint, returns a NaN argument quietened with its sign and payload.
* `log`, `log10` and `log2` (at both widths), and `cbrt` at binary64, given a *signalling* NaN: PawPrint returns it quietened, sign and payload intact, as IEEE 754 §7.2 asks and as glibc does; macOS/Arm's libm hands it back unquietened. Its quiet NaNs it propagates unchanged, as PawPrint does. The NaN `log`, `log10` and `log2` *generate* for a negative argument is the generated-NaN case once more: glibc computes it as `(x - x) / (x - x)` or `(x - x) / 0`, which x86 makes the negative quiet NaN, and PawPrint returns the positive one. On finite positive arguments no divergence has been observed: over 20 000 draws, half uniform over the bit patterns and half within 2^40 ulps of 1, macOS/Arm's `log` agreed with PawPrint's correctly rounded answer on every one.
* `sqrt` at either width given a negative argument. This is the *only* way `Math.Sqrt` or `MathF.Sqrt` can diverge — see below — and it is the generated-NaN case again, straight from the hardware: x86's `sqrtsd` and `sqrtss` deliver the negative quiet NaN (the "indefinite" value, which is what `Double.NaN` is) and Arm's `fsqrt` the positive one. The C library's `sqrtf` follows its hardware: over every negative float32, glibc 2.41's on x86-64 gave the negative quiet NaN, and glibc 2.41's on aarch64 and macOS/Arm's the positive one. PawPrint returns the positive one at both widths, as it does everywhere else. A NaN *argument* to `sqrt` is not divergent at all: both architectures propagate it with sign and payload intact, quietening it if it was signalling, which is exactly what PawPrint does.
* `truncate` given a *signalling* NaN. This one is not a disagreement between platforms but a disagreement within a single CoreCLR: `Math.Truncate` has two implementations and they differ. The JIT expands the call to `frintz` (or `roundsd` with an immediate of 11), which quietens a signalling NaN as IEEE 754 §7.2 requires; but the expansion is conditional — on x64 it needs SSE4.2, and under MinOpts or at tier 0 it does not happen at all — and the managed body that runs instead is `ModF(d, &d); return d;`, reaching the platform C library's `modf`. Apple's `modf` hands a signalling NaN straight back unquietened. So real .NET's answer for that argument depends on how the *call site* was compiled rather than on the argument. Measured on osx-arm64 over the twelve NaN shapes, twenty-eight named special values, 28 007 quarter-integers and two million pseudorandom bit patterns, the two routes differ on the six signalling NaNs and on nothing else. PawPrint follows the instruction, which is also what `ceiling` and `round` do on every route. `MathF.Truncate` is the same case at binary32, with the same two routes, its body being `ModF(x, &x); return x;` over the C library's `modff`: over every float32, macOS/Arm's `modff` returned each of the 8 388 606 signalling NaNs unquietened and agreed with `truncf` on everything else, while glibc 2.41's, on x86-64 and on aarch64, quietened them too. There PawPrint does not pick a route: `MathF.Truncate` refuses a signalling NaN, naming its bits, as the rule for answers that depend on how the JIT compiled a call asks. `Math.Truncate` still follows the instruction there; issue #2462 is to make it refuse too.
* `FusedMultiplyAdd` at either width given an invalid product with no NaN operand: an infinite times a zero, or an exact infinity plus the opposite one. The generated-NaN case again: x86-64 gives the negative quiet NaN, from `vfmadd` and from glibc's `fma` and `fmaf` (2.40 and 2.44, with the FMA instruction and without), and Arm the positive one, from `fmadd` and from the C library's `fma` and `fmaf` alike. On each, every route agrees, negations of the operands that the JIT folds into the call included. PawPrint returns the positive one at both widths.

A guest can see any of these only through `BitConverter`, since C# has no way to write a signalling NaN literal or to compare NaN payloads directly.

**Where this lives in code**: `WoofWare.PawPrint/DeterministicMath.fs`, dispatched from the `Math.Pow`, `MathF.Pow`, `Math.Cos`, `MathF.Cos`, `Math.Sin`, `MathF.Sin`, `Math.Log`, `MathF.Log`, `Math.Log10`, `MathF.Log10`, `Math.Tanh`, `MathF.Tanh`, `Math.Exp`, `MathF.Exp`, `Math.Log2`, `MathF.Log2`, `Math.Sinh`, `MathF.Sinh`, `Math.Cosh`, `MathF.Cosh`, `Math.Tan`, `MathF.Tan`, `Math.Atan`, `MathF.Atan`, `Math.Atan2`, `MathF.Atan2`, `Math.Asin`, `MathF.Asin`, `Math.Acos`, `MathF.Acos`, `Math.Asinh`, `MathF.Asinh`, `Math.Acosh`, `MathF.Acosh`, `Math.Atanh`, `MathF.Atanh`, `Math.Cbrt`, `MathF.Cbrt`, `Math.FusedMultiplyAdd`, `MathF.FusedMultiplyAdd`, `Math.Sqrt`, `MathF.Sqrt`, `Math.Ceiling`, `MathF.Ceiling`, `Math.Floor`, `MathF.Floor`, `Math.Truncate`, `MathF.Truncate` and `Math.Round` arms of `Intrinsics.fs`. Only those forty-nine are implemented so far; the rest of `Math.CoreCLR.cs` and `MathF.CoreCLR.cs` remain unimplemented and fail loudly, and should join this module rather than being forwarded to the host. A `MathF` function is the same function as its `Math` counterpart, rounded once, straight to binary32, rather than by narrowing the double result, which would round twice. `MathF.Round(float)` has no arm: unlike `Math.Round` it is left to its IL body, a managed emulation of the `roundss`/`frintn` the JIT emits that computes `(x + t) - t` in binary32 arithmetic, with `t` the power of two 2^23 given the sign of `x`, so that `x + t` lands where the ulp is 1 and its rounding to nearest, ties to even, is the rounding wanted: the body is exact. `Math.SinCos` and `MathF.SinCos` are a different kind of thing: each has an IL body of its own, and bottoms out in a private `SinCos(x, sin*, cos*)` InternalCall, which is no JIT intrinsic and so reaches `NativeDispatch`; `Native/NativeMath.fs` implements it from `DeterministicMath.sinCos` and `sinCosSingle`, storing exactly the sine and cosine the `Sin` and `Cos` arms give.

`SinCos` diverges in a way of its own, within a single host. Real .NET's `Math.SinCos` asks the JIT whether its argument is a constant (`RuntimeHelpers.IsKnownConstant`), and calls `Math.Sin` and `Math.Cos` if it is and the C library's `sincos` if not; and a C library's `sincos` need not be its `sin` and `cos`. glibc's `sincos` and `sincosf` on x86-64, 2.40 and 2.44 alike, gave bit for bit what its separate functions gave, over 20 million doubles and every float32. macOS/Arm's did not: its `__sincos` gave a sine one ulp from its `sin`'s on 555 of 20 million doubles, its `__sincosf` a different sine from `sinf` on 346 334 914 finite float32s and a different cosine from `cosf` on 295 004 952, and both keep a NaN argument's sign in the cosine, which its `cos` and `cosf` clear. Every one of those answers is within one ulp of MPFR's, so on macOS the last bit of `Math.SinCos(x)` depends on how the call site was compiled. PawPrint answers the correctly rounded sine and cosine on every route.

`Math.Sqrt`, `Math.Ceiling`, `Math.Floor`, `Math.Truncate` and `Math.Round`, and their `MathF` counterparts at binary32, are the exceptions to everything above, and `Math.Sqrt` and `Math.Truncate` appear in this section only for their NaN bullets. `squareRoot` is one of the operations IEEE 754 *requires* to be correctly rounded (§5.4.1, not the recommendation of §9.2), the JIT lowers it to a hardware instruction rather than to a libm call, and every platform's instruction obeys — so there is exactly one right answer for every argument and PawPrint returns it. `TestDeterministicMath.fs` asserts bit-for-bit agreement with the host as a property, which is an assertion the transcendental functions cannot make; `sourcesPure/MathSqrt.cs` correspondingly pins irrational roots exactly, where its `Pow`/`Cos`/`Sin` siblings can only assert identities and slack bounds.

`Math.FusedMultiplyAdd` and `MathF.FusedMultiplyAdd` stand with `Math.Sqrt`. `fusedMultiplyAdd` is another operation IEEE 754 requires to be correctly rounded (§5.4.1), and every route real .NET takes honours that: the JIT expands the call to Arm's `fmadd`, or with AVX2 to x86's `vfmadd`, and otherwise calls the C library's `fma` or `fmaf`. Measured against MPFR over four million double triples and twenty million float32 triples drawn from deep cancellation, subnormal and underflowing results, the overflow edge, exact ties and sticky bits, macOS/Arm's `fma` and `fmaf`, and glibc 2.40's and 2.44's on x86-64 with FMA hardware and with their software fallback forced, agreed on every one, zeros' signs included. PawPrint forms `x * y + z` exactly and rounds it once, straight to the width asked for: rounding the double result to float32 instead would round twice, and of fifty million float32 triples drawn the same way, 451 801 came out a ulp wrong that way. So for numbers it agrees with every host bit for bit, which `TestDeterministicMath.fs` asserts as a property, and `sourcesPure/MathFusedMultiplyAdd.cs` and `sourcesPure/MathFFusedMultiplyAdd.cs` pin results exactly; its NaN bullet above is where it can diverge.

`Math.Ceiling`, `Math.Floor` and `Math.Round` are further out still: `roundToIntegralTowardPositive`, `roundToIntegralTowardNegative` and `roundToIntegralTiesToEven` (all §5.9) are not merely correctly rounded but *exact*, and none generates a NaN of its own, so they cannot diverge in any way at all — not even in the one NaN bullet that `Math.Sqrt` appears here for. Their host-agreement tests in `TestDeterministicMath.fs` therefore carry no table of permitted alternatives, unlike their `pow`, `sin` and `sqrt` counterparts, and `sourcesPure/MathCeiling.cs`, `sourcesPure/MathFloor.cs` and `sourcesPure/MathRound.cs` pin every result exactly — including the negative zero that IEEE 754 requires from `ceiling` for an argument strictly between -1 and 0 and from `round` for an argument in [-1/2, 0), and the positive zero it requires from `floor` for an argument strictly between 0 and 1.

`Math.Truncate` is `roundToIntegralTowardZero` (§5.9), so it is exact in the same way and generates no NaN of its own either — and yet it *is* divergent, for a reason that has nothing to do with the operation. Real .NET implements it twice, and the two implementations disagree about a signalling NaN; the bullet above gives the measurement. So its host-agreement test does carry an exemption, though a much narrower one than `pow`'s or `sin`'s: it admits the un-quietened answer for a signalling NaN and nothing else, which is exactly the set the measurement found. Every finite argument is pinned exactly, and `sourcesPure/MathTruncate.cs` pins the whole of what a guest can reach — including the negative zero IEEE 754 requires for an argument strictly between -1 and 0, and the positive zero it requires between 0 and 1, which is the one sign rule that distinguishes this operation from `ceiling`.

`Math.Round` and `Math.Truncate` differ from the other functions here in one further respect, which is why they are worth naming here rather than left to run as IL: CoreCLR gives both an IL body, which PawPrint would otherwise run as it runs any intrinsic's IL that is not a placeholder (`IntrinsicBody`). Neither body is a definition. `Round`'s is a managed emulation of the instruction the JIT actually emits (`roundsd` with mode 0, or `frintn`), obtaining ties-to-even from the ambient rounding mode by computing `(a + 2^52) - 2^52`; executing it would make the answer a property of whatever performed that addition rather than of this runtime. `Truncate`'s cannot be executed at all: it is `ModF(d, &d); return d;`, and `ModF` is itself `InternalCall` with no IL, so running `Truncate`'s IL would only move the failure one frame down.

Computing these five in-tree anyway is not mainly about changing the answer, then, but about where the guarantee comes from: the interpreter promises the specified result on its own account rather than inheriting it from whatever machine — or whatever optimisation tier — the recording happened on, and the tests get an exact oracle out of it.

## `calli` through a null function pointer

**CoreCLR**: Faults. On osx-arm64 the process dies with SIGSEGV (exit 139); the null address is called directly, and nothing converts that into a managed exception the guest could catch. Because the fault is a hardware trap rather than a runtime check, exactly what a program observes depends on the platform's signal handling rather than on any CLI rule.

**PawPrint**: Raises a catchable `NullReferenceException` at the `calli` site, before consuming the function pointer or any arguments from the evaluation stack. A guest `try`/`catch (NullReferenceException)` around the call therefore runs.

**Spec status**: Unspecified, so both behaviours are permitted and neither is closer to the specification than the other. ECMA-335 III.3.20's "Exceptions" clause lists `System.SecurityException` and nothing else — contrast III.4.2 for `callvirt`, which says in as many words that "System.NullReferenceException is thrown if obj is null". What III.3.20 does say is in its "Correctness" clause: `ftn` must be "a method pointer to a method that can be legitimately called with the arguments described by callsitedescr". A null pointer is therefore not correct CIL, and the CLI does not say what an implementation does when handed incorrect CIL. The choice here is ours to make on other grounds, and the grounds are below.

**Why we chose this**: PawPrint has no host address space to fault in — a null function pointer is just a value we can recognise, so we are free to choose a deterministic and catchable answer rather than emulate a segfault. Reproducing the fault would mean tearing down the simulated process in a way that carries no information, and would make the interpreter's behaviour depend on the host platform's signal handling, which is precisely the kind of nondeterminism PawPrint exists to eliminate. `NullReferenceException` is the exception the CLI gives to the analogous case it *does* specify — `callvirt` on a null receiver — so it is the answer a guest author is least surprised by.

**Observable example**:

```csharp
delegate*<int, int> nil = null;
try { nil(1); }
catch (NullReferenceException) { /* PawPrint: reached. CoreCLR: process is already dead. */ }
```

**Testing note**: This cannot be a `sourcesPure` comparison test, because the two runtimes genuinely disagree about the outcome: the oracle reports the real process's death by SIGSEGV, where PawPrint's guest catches the exception. It is covered by a PawPrint-only test, `calli through a null function pointer throws NullReferenceException` in `TestPureCases.fs`.

**Where this lives in code**: `UnaryMetadataCallOps.executeCalli`.

## `calli` through a punned function-pointer signature

**CoreCLR**: Runs the call. ECMA-335 III.3.20 defines `calli`'s marshalling by the call-site StandaloneSignature, and C# lets a guest cast a function pointer to a different signature of the same arity, so `((delegate*<int, long>)p)(3)` — where `p` is a `delegate*<int, int>` — is accepted and returns `3`. The argument direction behaves likewise: calling a `long`-taking target through an `int`-declaring call site returns `7` for input `7`. (Both verified standalone on osx-arm64.) Note that CoreCLR is relying on the platform ABI here: whether a narrower return value arrives with its upper bits in a usable state is an ABI property, not something the CLI specifies.

**PawPrint**: Refuses the call at the `calli` instruction, with an error naming the instruction, both types, and the fact that call-site marshalling is unimplemented.

**Spec status**: Non-compliant, deliberately and detectably. The specified behaviour is to marshal arguments and the result through the call-site signature; PawPrint drives invocation from the target's own `MethodInfo` instead, so it has no way to produce the widened result.

**Why we chose this**: Doing it properly means coercing arguments to the call-site parameter types on the way in and the result to the call-site return type on the way out, which requires carrying the call-site signature onto the frame and applying it in `returnStackFrame` — the return path shared by every call in the interpreter. That was out of scope for the change that introduced `calli`. The alternative to refusing was to let the call proceed, which is what the first implementation did: it died afterwards in `toCliTypeCoerced` with `TODO: Int32(3)`, at the `stloc` rather than at the `calli`, with nothing in the message connecting it to a function pointer. Failing at the faulting instruction with a message that says what is unimplemented is strictly more useful, and keeps the limitation visible rather than latent.

**Scope of the check**: The comparison starts from evaluation-stack representation (ECMA-335 III.1.1) rather than exact type, so signedness and sub-`int32` width may legitimately differ between the two signatures without being rejected — but it is not purely that model, because a `calli` also crosses a method boundary where the ABI footprint matters. `float32` and `float64` are therefore treated as conflicting even though both are `F` on the stack: reading a `float32` return slot as `float64` gives garbage on CoreCLR rather than the target's value, so permitting that pun would make PawPrint silently return the plausible answer where the real runtime returns nonsense.

Which conflations are safe was measured, not assumed. A bitmask probe over five puns (`short`, `byte`, `uint` and `float` returns, plus a signedness-punned parameter) on osx-arm64 gave CoreCLR 23 and PawPrint 31 — identical except for the float bit. That is why the integer widths and signedness are deliberately *not* split: there the two runtimes agree, and splitting them would reject calls that work today.

The check is a source of refusals only: non-primitive types and unsubstituted generic parameters are not classified and so are not compared, and the parameter lists are only compared element-wise when both signatures agree on which of them supplies `this`. Agreement therefore does not assert the call is well-typed — only that it is not one of the mismatches that can be detected cheaply.

**Observable example**:

```csharp
static int Id(int x) => x;
delegate*<int, int> p = &Id;
long r = ((delegate*<int, long>)p)(3);  // CoreCLR: r == 3. PawPrint: refused at the calli.
```

**Testing note**: Cannot be a `sourcesPure` comparison test, since CoreCLR succeeds and PawPrint deliberately does not. Covered by the PawPrint-only tests `calli refuses a punned return type at the faulting instruction` and `calli refuses a punned parameter type at the faulting instruction` in `TestPureCases.fs`.

**Where this lives in code**: `UnaryMetadataCallOps.executeCalli`, and the `CalliStackKind` classifier above it.

## `Assembly.Location` is empty for every assembly

**CoreCLR**: Returns `pAssembly->GetPEAssembly()->GetPath()` (`assemblynative.cpp`, `AssemblyNative_GetLocation`) — the path the assembly was loaded from. For an app launched as `dotnet app.dll`, both the app's own assembly and every framework assembly report a real absolute path. The empty string is reserved for assemblies with no file backing: byte-array loads (`Assembly.Load(byte[])`), dynamic assemblies, and single-file-published apps.

**PawPrint**: Returns the empty string for *every* assembly, which is that no-file-backing state.

**Spec status**: Compliant. `Location` returning an empty string is a documented, first-class CoreCLR state that the BCL itself handles — see the suppression justification above `AppContext.GetBaseDirectoryCore`, "Single File apps should always set APP_CONTEXT_BASE_DIRECTORY therefore code handles Assembly.Location equals null". PawPrint is structurally exactly that shape of app.

**Why we chose this**: A guest under PawPrint has no filesystem, so there is no path it could open. The two alternatives are both worse:

* *Report the host's real path.* The framework assemblies resolve from `HostConfig.DotnetRuntimeDirs`, so a guest would observe the developer's `/nix/store/...` layout, and a recorded trace would depend on the machine that produced it. That is the determinism leak the whole `EmulatedKernel` design exists to prevent.
* *Synthesise a plausible path.* Deterministic, but a fiction: nothing is there, the guest cannot act on it, and it would become actively wrong once an emulated filesystem exists and does not contain that file.

The empty string is simply true, and it is what the runtime already reports for an app with no assembly files to point at.

**Module names follow**: `Module.FullyQualifiedName` and `Module.Name` come from `RuntimeModule_GetFullyQualifiedName`, which reads the same `PEAssembly::GetPath` and answers `<Unknown>` when it is empty (`commodule.cpp`). So under PawPrint every module that is not Reflection.Emit's reports `<Unknown>` for both, as an `Assembly.Load(byte[])` image does on CoreCLR (measured on .NET 10). A Reflection.Emit module reports `<In Memory Module>` on both runtimes.

**Knock-on effect**: `AppContext.BaseDirectory` is likewise empty. Its fallback `GetBaseDirectoryCore()` computes `Path.GetDirectoryName(Assembly.GetEntryAssembly()?.Location)`, and `GetDirectoryName("")` returns `null`, so the fallback returns `string.Empty`. Note this is only the *fallback*: on a real host `BaseDirectory` never reaches it, because `hostpolicy` always supplies the `APP_CONTEXT_BASE_DIRECTORY` property (see CoreCLR's own comment in `gcheaputilities.cpp`, "The APP_CONTEXT_BASE_DIRECTORY is always set by the host"). PawPrint populates that property too, from `GuestConfig.AssemblyPath`, whenever the host names a path (see "The host-populated `AppContext` properties are absent, except the base directory" below); the fallback, and so the empty `BaseDirectory`, is what a guest sees only when the host names none, as the test harness does.

With a path named, a PawPrint guest is in the state of a single-file app on CoreCLR: a real base directory beside an empty `Location` and a `<Unknown>` module name. Code that builds a file name from the module name sees the difference. `System.Configuration.ConfigurationManager`'s `ClientConfigPaths` looks for the app's configuration file at `BaseDirectory + ManifestModule.Name + ".config"`, so under PawPrint it looks for `<Unknown>.config` where `dotnet app.dll` looks for `app.dll.config`, and an app configuration file seeded into the emulated filesystem is not found.

**Observable example**:

```csharp
// dotnet app.dll:                     "/path/to/app.dll", then "/path/to/", then "app.dll"
// PawPrint, AssemblyPath "/path/to/app.dll": "",          then "/path/to/", then "<Unknown>"
// PawPrint, no AssemblyPath:                 "",          then "",          then "<Unknown>"
Console.WriteLine(typeof(Program).Assembly.Location);
Console.WriteLine(AppContext.BaseDirectory);
Console.WriteLine(typeof(Program).Module.Name);
```

**Testing note**: Cannot be a `sourcesPure` comparison test, since the real runtime is launched from a real `.dll` and reports its path — there is no cross-runtime fact to assert. Covered by the PawPrint-only `sourcesImpure/AssemblyLocationEmpty.cs`, which asserts the empty `Location` for both the guest's own assembly and a framework assembly, the resulting empty `AppContext.BaseDirectory`, and `ReferenceEquals(asm.Location, string.Empty)` — CoreCLR's `StringObject::NewString` hands back the shared empty-string instance for a zero-length string, so allocating a fresh empty string here would be observably wrong.

The module names are covered by the PawPrint-only `sourcesImpure/ModuleFullyQualifiedNameUnknown.cs`, and the Reflection.Emit answer by `sourcesImpure/ModuleBuilderNameInMemory.cs`.

**Where this lives in code**: `NativeRuntimeAssembly.tryExecuteQCall`, the `AssemblyNative_GetLocation` case, and `NativeRuntimeModule.tryExecuteQCall`, the `RuntimeModule_GetFullyQualifiedName` case.

## `Assembly.CodeBase` throws, and `AssemblyName.CodeBase` is null

**CoreCLR**: `AssemblyNative_GetCodeBase` returns the assembly's path as a `file://` URL, and returns `TRUE`. It takes its other branch — set the empty string, return `FALSE` — only for an image that `IsInBundle` or `IsExternalData` (`PEAssembly::GetCodeBase`, `peassembly.cpp`). The managed wrapper turns a `FALSE` return into `null`, which makes `AssemblyName.CodeBase` null and the public `Assembly.CodeBase` throw `NotSupportedException` (`SR.NotSupported_CodeBase`).

**PawPrint**: reports every assembly the bundle/external way — empty string, `FALSE`.

**This is a narrower claim than the empty `Location` above, not the same one restated.** CoreCLR's pathless images do not all behave alike here, so `Location == ""` does not determine what `CodeBase` does:

| shape | `Location` | `GetCodeBase` | `AssemblyName.CodeBase` | `Assembly.CodeBase` |
| --- | --- | --- | --- | --- |
| loaded from a file | the path | `TRUE`, a `file://` URL | that URL | that URL |
| `Assembly.Load(byte[])` | `""` | `TRUE`, `""` | `""` | CoreLib's code base¹ |
| single-file / bundled | `""` | `FALSE` | `null` | throws `NotSupportedException` |

¹ `Assembly.CodeBase` substitutes `typeof(object).Assembly.CodeBase` when the answer is empty — "for backward compatibility, return CoreLib codebase for assemblies loaded from memory".

A byte-array image is built by `PEImage::CreateFromByteArray` with a null path but no probe extension, so it is neither bundled nor external and takes the *first* branch. PawPrint therefore had to pick between the last two rows, and picks the single-file one.

**Spec status**: Compliant. This is the state a single-file-published app is in, which the BCL handles as a first-class case — `Assembly.CodeBase` is `[Obsolete]` precisely because it cannot be answered for such apps.

**Why we chose this**: the guest has no filesystem at all, so "there is no code base, and asking for one is not supported" is the truthful answer; `NotSupportedException` says exactly that. The byte-array row would instead answer "the code base is the empty string", and then route callers through the CoreLib-substituting back-compat branch — which under PawPrint yields the empty string anyway, so the guest learns nothing truer and the fiction is longer. It also keeps `Location` and `CodeBase` telling one consistent story about what kind of app this is.

**Note the empty string is still written.** CoreCLR's `retString.Set(codebase)` sits *outside* the `if`, so both branches write; only the returned `BOOL` distinguishes them. PawPrint writes it too. Skipping the write happens to reach the same managed answer — the wrapper discards the string when the bool is false — but it is not what the primitive does, and would be wrong the moment a caller reads the string on a true return.

**Observable example**:

```csharp
// dotnet app.dll:  "file:///path/to/app.dll", then "file:///path/to/app.dll"
// PawPrint:        null,                      then a NotSupportedException
// (GetName() first: reading Assembly.CodeBase throws, so it has to come last.)
Console.WriteLine(typeof(Program).Assembly.GetName().CodeBase ?? "<null>");
Console.WriteLine(typeof(Program).Assembly.CodeBase);
```

**Testing note**: Cannot be a `sourcesPure` comparison test, for the same reason as the entry above. Covered by the PawPrint-only tests `GetCodeBase reports no code base, and still writes the string` and `GetCodeBase reports no code base for a framework assembly too` in `TestAssemblyNativeQCalls.fs`, which pin the `FALSE` return, the written canonical empty string, and both an ordinary and a framework assembly.

**Where this lives in code**: `NativeRuntimeAssembly.tryExecuteQCall`, the `AssemblyNative_GetCodeBase` case.

## `AppDomain.GetAssemblies()` reports a different set, in a different order

**CoreCLR**: `AssemblyNative_GetLoadedAssemblies` (`appdomainnative.cpp`) walks the AppDomain's
assembly iterator and returns each assembly's cached `GetExposedObject()`, in the order the
assemblies were loaded — corelib first, then the entry assembly, then dependencies as the JIT
resolves them. The array's element type is `CLASS__ASSEMBLY`, which is
`System.Reflection.RuntimeAssembly` (`vm/corelib.h:133`) rather than the `Assembly` the managed
wrapper's local is typed as.

**Neither the set nor the order is a property of the program, on CoreCLR either.** The function's
own comments say so — the count "will usually be correct, but there may be assemblies that are
still loading", and it stops filling early "in case assemblies have been loaded into this
appdomain, on another thread". Measured, 60 runs of one unchanged binary on one machine, whose
background thread touched `Regex`, `Linq` and `IPAddress` while the main thread took its snapshot:

| answer | runs |
| --- | --- |
| 8 assemblies (…, System.Text.RegularExpressions, System.Linq, System.Net.Primitives) | 57 |
| 9 (also System.Collections.Concurrent) | 2 |
| 7 (no System.Net.Primitives) | 1 |

**PawPrint**: every assembly its load context holds, in the order each definition identity was
first registered, as a `RuntimeAssembly[]`. Reproducible under a fixed scheduler seed, and — like
the real runtime's — varying with the interleaving under a different one.

The set differs because PawPrint interprets rather than jitting, so it loads an assembly at the
moment a type in it is first resolved rather than when a method referencing it is compiled. The
same single-file guest measured above reports four assemblies on real .NET
(`System.Private.CoreLib`, the guest, `System.Runtime`, `System.Console`) and three under PawPrint,
which has not yet reached the `Console` call. The order differs for the same reason, and because
PawPrint registers the entry assembly before corelib.

**Spec status**: unspecified. Neither the documentation nor CoreCLR fixes an order or a membership
rule, and the table above shows CoreCLR does not deliver a stable one; no portable program may
depend on either.

**Why we chose this**: load order was chosen over sorting by definition display name, which is the
other way to get a deterministic answer out of the load context. The load context's own index is an
`ImmutableDictionary<string, DumpedAssembly>`, and *its* enumeration order may not be shown to a
guest at all: it is a hash order over string hash codes, which .NET randomises per process.
Measured — the same five assembly display names, inserted in the same order, enumerated in three
different orders across three processes. A replay would then depend on the process that produced
it, which is the determinism leak the interpreter exists to prevent.

Between the two lawful candidates, sorting was rejected because the stability it appears to buy is
not real: under PawPrint the *set* is already a function of the run, so sorting only makes the
order a function of the set, and the guest's answer still changes with the seed. Load order costs
the same, has the same shape as the real runtime's answer, and preserves strictly more information
— the load context now records the order, which `AppDomain.AssemblyLoad` reads to tell what each
step loaded (see below), as can a load-order diagnostic.

**Observable example**:

```csharp
// dotnet app.dll:  4, then System.Private.CoreLib
// PawPrint:        3, then the guest's own assembly
Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
Console.WriteLine(loaded.Length);
Console.WriteLine(loaded[0].GetName().Name);
```

**Testing note**: `sourcesPure/AppDomainGetAssemblies.cs` is a comparison test, but it asserts
neither the length nor the order — there is no cross-runtime fact there. What it does assert holds
on both: the `RuntimeAssembly[]` element type, that corelib and the executing assembly are members
*by reference* (the elements are cached exposed objects, not copies), that no element is null or
repeated, and that a second call yields a different array whose contents are a superset. The order
itself is pinned PawPrint-only, by `GetLoadedAssemblies reports the load context in load order` in
`TestAssemblyNativeQCalls.fs`, which registers two libraries in reverse alphabetical order so that
a sorted implementation cannot pass, and by the load-order arm of `LoadedAssemblies agrees with a
naive reference implementation` in `TestLoadedAssemblies.fs`.

**Where this lives in code**: `NativeRuntimeAssembly.tryExecuteQCall`, the
`AssemblyNative_GetLoadedAssemblies` case, over `LoadedAssemblies.DefinitionNamesInLoadOrder`.

## `AppDomain.AssemblyLoad` is raised later for an image than on CoreCLR, and not for a dynamic assembly

**CoreCLR**: every assembly added to the AppDomain except corelib raises `AppDomain.AssemblyLoad`.
`Assembly::DeliverAsyncEvents` calls `AppDomain::RaiseLoadingAssemblyEvent` on the loading thread
once the load completes and the load lock is released; that returns early for corelib, calls
CoreLib's `AssemblyLoadContext.OnAssemblyLoad` only if the event's static field holds a delegate,
and wraps the call in `EX_TRY ... EX_CATCH {}`, so an exception the handler throws is discarded. An
image is usually loaded while the JIT compiles the first method that names it, so its handler has
run before that method's first instruction. A dynamic assembly is announced inside
`DefineDynamicAssembly`.

**PawPrint**: an image is announced on the thread that loaded it, before the instruction that first
needed it runs, and so before anything in the assembly runs, its type initialisers included. The
interpreter loads an assembly partway through a step, so a step that loads one while something is
subscribed is discarded, keeping only the first assembly it loaded; that assembly is announced; and
then the step runs again from where it began, finding it already loaded. If the step needs another
assembly too, it loads that one afresh and is discarded again to announce it, unless a handler
needed it first, in which case it was announced inside that handler, as on CoreCLR. Corelib is never
announced, and with nothing subscribed no managed code runs and no step is spent or repeated.

Two things are not modelled, and each ends the run rather than diverge silently:

- an exception escaping the handler. The announcing frame is marked
  `ExceptionEscape.SwallowedByRuntime`, and exception dispatch refuses on reaching it rather than
  unwind the exception into the guest frame beneath, whose `catch` CoreCLR never offers it to;
- a dynamic assembly. CoreCLR announces it from inside `AppDomain_CreateDynamicAssembly`
  (`Assembly::CreateDynamic`), so the handler has run once by the time `DefineDynamicAssembly`
  returns. Discarding and re-running the step is sound only because loading an image is idempotent
  and writes nothing but the load context; creating a dynamic assembly is neither, so that step is
  never discarded, and with something subscribed it is refused until the QCall announces what it
  creates itself.

**Spec status**: the event is documented to fire on every load, with no promise about when. For an
image the moment follows the loader, so it is no more a property of the program than
`AppDomain.GetAssemblies()`'s membership (see above). What does hold on both runtimes is that each
load is announced exactly once, on the thread that made it, before code after the assembly's first
use runs.

**Why we chose this**: modelling the JIT, by loading and announcing every assembly a method body
references on its first entry, would bring the timing closer, but it depends on what the JIT inlines
and at which tier, which PawPrint refuses to model (see #1445), and loads assemblies a run would
never need. So an assembly is announced where the interpreter first needs it.

Announcing at that point means interrupting the instruction that needs it, and few of the places
that load an assembly could be resumed afterwards: by the time type resolution loads anything, an
instruction has typically consumed operands or changed other state. Discarding the whole step
needs none of them to be resumable, because the interpreter's state is immutable and a step is a
function of the state it began in; loading is idempotent and writes nothing but the load context,
so that is all that is carried over. Each discard leaves one more assembly loaded for good, so a
step is repeated at most once per assembly it loads.

Only one assembly is carried over at a time. If every assembly the step loaded were kept, a handler
for the first could run code in a later one, which then needs no loading, so would run before it
was announced. One `newobj` of a class whose base class is in another assembly loads both.

Announcing *after* the loading step instead, at the start of the thread's next one, is not enough.
The step that needs an assembly can already have started a type initialiser in it: an
`ldsfld` of a type with an explicit static constructor claims the type's initialisation and pushes
the constructor in that step, and a handler running over it then reads the type's statics as a
recursive access by the initialising thread, before the constructor has run. No CoreCLR schedule
allows that, because an assembly is announced before anything in it runs.

The announcement is pushed only at the start of a step, never over a step that has run: the
scheduler writes a return value onto the active frame's evaluation stack when a thread yields or a
timed wait ends (`Scheduler.onStepOutcome`, `fireJoinTimeout`), and a frame pushed over a thread
that had just parked would receive it.

**Observable example** (measured on .NET 10, with tiered compilation on, off, and without quick JIT):

```csharp
// dotnet app.dll:  11 (announced while the JIT compiled Touch)
// PawPrint:        1  (announced just before the `newobj` that first needs System.Collections)
static int seen;

[MethodImpl(MethodImplOptions.NoInlining)]
static int Touch()
{
    int before = seen;
    new Stack<int>().Push(1);
    return before * 10 + seen;
}

AppDomain.CurrentDomain.AssemblyLoad += (_, a) =>
{
    if (a.LoadedAssembly.GetName().Name == "System.Collections") seen++;
};
Console.WriteLine(Touch());
```

**Testing note**: `sourcesPure/AssemblyLoadEventImage.cs` compares against real .NET only what holds
on both: that an assembly first used after subscribing has been announced exactly once by the line
after its first use, on the thread that used it, with `AppDomain.CurrentDomain` as sender and the
assembly's cached `RuntimeAssembly`; that corelib is never announced; and that nothing is announced
once the only handler is removed. `TestCrossAssemblyAssemblyLoadEvent` does the same for an assembly
whose first use starts a type initialiser in it: the handler runs before that initialiser, and a
handler reading the type's statics sees them initialised.
It also has a handler for one assembly call into another that the same `newobj` loaded, which must
by then have been announced. `sourcesPure/AssemblyLoadHandlerThrowIsSwallowed.cs` is parked on the
swallowed exception, and `TestAssemblyLoadEvent` pins the refusal in its place; it likewise runs
`sourcesImpure/AssemblyLoadEventDynamic.cs`, asserting that real .NET announces a dynamic assembly
once before `DefineDynamicAssembly` returns and that PawPrint refuses it.

**Where this lives in code**: `AssemblyLoadEvent.announceBeforeStep`, called from
`AbstractMachine.executeOneStep`; the refusal is in `ExceptionDispatching.firstPass`.

## `Environment.ProcessPath` reports no executable, and is never resolved against the filesystem

**CoreCLR**: `SystemNative_GetProcessPath` (`pal_process.c:898-901`) is `return minipal_getexepath();`, and both of the arms PawPrint models in `minipal_getexepath` (`src/native/minipal/getexepath.h`) end in `realpath(..., NULL)` — macOS on the buffer `_NSGetExecutablePath` filled, Linux on `/proc/self/exe` and then on `AT_EXECFN`. So the answer is a `malloc`'d canonical path, and it exists only if every component resolved. Measured on .NET 10.0.7: `dotnet app.dll` reports the *muxer* (`/usr/share/dotnet/dotnet`), an apphost-launched app reports the apphost. The app's own `.dll` is never the answer — that is `GetCommandLineArgs()[0]`.

**PawPrint**: reports whatever `KernelConfig.ProcessPath` says. That defaults to `None`, which the handler answers as the C does for a process whose executable no longer resolves: a NULL return with errno `ENOENT`, which CoreLib turns into a null `Environment.ProcessPath`. A host that names a path gets that path back verbatim — **it is not resolved against the emulated filesystem**, so `File.Exists(Environment.ProcessPath)` can be false where every real Unix makes it true.

**Spec status**: Outside ECMA-335, which says nothing about how a process learns its own image path — this is the PAL rather than the CLI. Compliant with the *API* contract in both halves: `Environment.ProcessPath` is documented to "return null when the path is not available", `Interop.Sys.GetProcessPath()` is declared `string?` precisely to carry that, and `Environment.ProcessPath` caches `GetProcessPath() ?? ""` to handle it. The API also documents that if the executable "is renamed or deleted before this property is first accessed, the return value is undefined", which is the licence the non-resolution half sits under.

**Why we chose this**: two separate decisions.

*The default is `None` because it is true.* PawPrint models no `exec(2)`: no file started this process, and the emulated filesystem holds no image of one. The alternatives are both worse:

* *Synthesise a plausible path* (say `/pawprint`). This is the same fiction rejected under "`Assembly.Location` is empty for every assembly" above, for the same reason — nothing would be there, so the guest could not act on it — and it would leave `File.Exists(Environment.ProcessPath)` false, which is the one thing `realpath` guarantees on a real Unix. Upstream does have a fixed-path arm (`TARGET_WASM` returns `"/managed"`), but only because wasm's packaging convention guarantees a file is there; that is this option *plus* seeding, not this option.
* *Refuse — `failwith` naming the unset knob.* The house move when PawPrint would otherwise invent something, but its precondition does not hold here: the flavours agree on an answer, and the distinguishing state is modelled (it is the config field). Refusing would trade a first-class BCL state for a host crash.

Answering NULL is not an invention: it is the state both flavours report for a live process whose executable has been unlinked. Measured, by having a guest delete its own executable before its first read — macOS arm64 and Linux arm64 both give NULL, errno 2, and a null `Environment.ProcessPath`.

*The configured path is answered verbatim* because resolving it would buy a whole errno surface (`ENAMETOOLONG`, `ELOOP`, `EACCES`, plus a symlink-resolving walk) for a knob nothing yet exercises, and because `SystemNative_GetCwd` already answers `KernelConfig.CurrentDirectory` the same way — that field's configured directory need not exist in the seeded filesystem either, and `getcwd(2)` fails `ENOENT` on an unlinked cwd on both flavours just as `realpath` does. This entry is therefore the record for both syscalls' non-resolution. A host that wants the file to be there seeds it.

**Knock-on effect**: guests that assume a non-null `Environment.ProcessPath` fault under the default. Microsoft.Testing.Platform is one: it throws `ArgumentNullException`. The fix is one line of host configuration, not a code change.

**Observable example**:

```csharp
// dotnet app.dll:  "/usr/share/dotnet/dotnet"
// PawPrint:        null   (KernelConfig.ProcessPath = None, the default)
Console.WriteLine(Environment.ProcessPath ?? "<null>");

// With KernelConfig.ProcessPath = Some "/opt/app/Guest", and nothing seeded there:
// dotnet app.dll:  True   (realpath only succeeds if the path resolves)
// PawPrint:        False
Console.WriteLine(File.Exists(Environment.ProcessPath));
```

**Testing note**: Cannot be a `sourcesPure` comparison test. The real runtime reports whatever launched the test host, so there is no cross-runtime value to assert, and under the `None` default the PawPrint side would skip the whole non-null spine — leaving a differential that was green without checking anything. Covered instead by the PawPrint-only `sourcesImpure/ProcessPathConfigured.cs` (the exact configured bytes, plus the entry point's allocation contract: two live pointers distinct, equal bytes, both freeable through `NativeMemory.Free`, and a further call after the frees) and `sourcesImpure/ProcessPathAbsent.cs` (NULL, errno 2, and a null `Environment.ProcessPath`). Both were run on real .NET on both flavours — the latter with a self-delete preamble, to put a real runtime in the state it describes — so their expected exit codes are measured rather than assumed. `TestProcessPath.fs` pins the config-to-kernel wiring, which no guest can distinguish from a write that `applyTo` discards. Note that no test may assert errno on a *successful* call: measured, macOS leaves a pre-set errno alone while Linux clobbers it with `EINVAL`, and CoreLib cannot see either, because its `SetLastError = true` stub zeroes the slot before the call and rewrites it after.

**Where this lives in code**: the `SystemNative_GetProcessPath` case in `NativeSystemNative.fs`; `EmulatedKernel.ProcessPath` and `defaultProcessPath` for the state and the default; `KernelConfig.ProcessPath` is where a host names one.

## `GetCommandLineArgs()[0]` is a bare file name unless the host names a path

**CoreCLR**: `CorHost2::ExecuteAssembly` calls `SetCommandLineArgs(pwzAssemblyPath, argc, argv)`, which forwards to the managed `Environment.InitializeCommandLineArgs(char* exePath, int argc, char** argv)` (`Environment.CoreCLR.cs`). `exePath` is `pwzAssemblyPath` verbatim — only a single-file bundle substitutes `Bundle::AppBundle->Path()` — and the managed body builds `commandLineArgs` (the program name followed by every argument) and `mainMethodArgs` (the arguments alone) in one pass, assigns the former to `s_commandLineArgs`, and returns the latter. So the two arrays cannot disagree, and element 0 is whatever path the host passed. Under `dotnet app.dll` that is the app's own `.dll`, which is *not* `Environment.ProcessPath` — see the entry above.

**PawPrint**: runs that same CoreLib method during startup, so the relationship between the two arrays holds by construction. What differs is only element 0's value: it is `GuestConfig.AssemblyPath`, and when the host names none it falls back to the file name the compiler stamped into the image (`DumpedAssembly.ScopeName`, from the `Module` row — ECMA-335 II.22.30). That is a bare name such as `"Guest.dll"`, where a real launch reports an absolute path.

**Spec status**: Outside ECMA-335, which says nothing about how a process learns its command line. Compliant with what the runtime's own source says the slot holds. CoreCLR's comment on `SetCommandLineArgs` (`corhost.cpp`) records that the answer "might not always return the exact same identity as the cmdLine used to invoke the method", with the worked example of `Foo arg1 arg2` reported as `Full_path_to_Foo arg1 arg2` — so the identity in element 0 is explicitly not pinned to any one rendering. NativeAOT's startup path describes the slot only as "the executable name" (`StartupCodeHelpers.Extensions.cs`, on why `Main`'s arguments are the tail rather than the whole). A non-path element 0 is therefore a shape upstream contemplates rather than one PawPrint invented.

**Why we chose this**: the alternatives are worse in the two ways this project already rejects.

* *Read the host's path.* `Program.prepare`'s `originalPath` is where the host read the image from, used to find a sidecar PDB; it is not part of `GuestConfig` and so not part of the replay contract, and the test harness passes a `.cs` source name there. Letting it reach the guest would make guest control flow depend on the machine that produced the run.
* *Synthesise a path* (say `/app/Guest.dll`). The fiction rejected under `Environment.ProcessPath` above. `ScopeName` is not that: it is a fact recorded in the image, so it is the same on every machine, and it is not claimed to be a path at all.
* *Decline to install a command line when the host names nothing.* This is the one that looks most principled and is in fact unreachable upstream: `ExecuteAssembly` refuses a null assembly path with `E_POINTER`, and it is the only route to `Main`. A guest running `Main` while `GetCommandLineArgs()` reports nothing is a state no real runtime is ever in — and it is worse than a wrong string, because `Main` would receive arguments that `GetCommandLineArgs()` then denied. CoreLib's empty-array fallback (`GetCommandLineArgsNative`, which on Unix is `return Array.Empty<string>()`) serves a *library* hosted from native code, not an executed assembly.

**Observable example**:

```csharp
// dotnet app.dll:  "/path/to/app.dll"
// PawPrint:        "app.dll"   (GuestConfig.AssemblyPath = None)
Console.WriteLine(Environment.GetCommandLineArgs()[0]);

// Unaffected, and true on both: element 0 then Main's arguments, from one shared pass.
static int Main(string[] args) =>
    Environment.GetCommandLineArgs().Length == args.Length + 1 ? 0 : 1;
```

**Testing note**: the *relationship* between the two arrays is a cross-runtime fact and is a `sourcesPure` comparison, `CommandLineArgs.cs`; because the pure harness launches every guest with no arguments, its tail comparison is vacuous there, so `TestCommandLineArgs.fs` runs the same shape under both runtimes with three arguments — and asserts the tail elements are the *same string objects* as `Main`'s, which only one shared pass produces. Element 0's *value* has no cross-runtime oracle (the real runtime reports whatever launched the test host), so it is pinned PawPrint-only: the exact bytes a configured `AssemblyPath` produces, and the exact bytes its absence falls back to.

**Where this lives in code**: `CommandLineArgsInit.fs` builds the call and `Program.beginStartup` pumps it as its own startup phase; `GuestConfig.AssemblyPath` is where a host names one.

**A NUL in either string is refused rather than modelled.** This is a refusal of *host configuration*, not a guest-visible divergence: no `execve` can produce an argument containing a NUL, because argv arrives as NUL-terminated C strings, so a host asking for one is describing a process the kernel could not have created. PawPrint fails at startup naming the knob and the index. The two alternatives are both worse than crashing: passing it through — which is what PawPrint's own managed-string allocation used to do — hands the guest a value no real `Main` can hold; and letting the marshalling truncate it, which is what happens by default (the buffer is NUL-terminated and CoreLib rebuilds each element with `new string(char*)`, so `"a\0b"` arrives as `"a"`), silently substitutes a value the host never asked for.

Note this is deliberately *unlike* the same character in `AppContextProperties`, which truncates. The difference is not a preference: a real `hostpolicy` genuinely truncates a config property when it assigns a `char_t*` into a `pal::string_t`, so truncation there is what faithfulness means, whereas nothing truncates argv because the value never comes into existence to be truncated.


## A `runtimeconfig.json` is validated only where PawPrint reads it

**CoreCLR**: `hostpolicy` parses the whole file with rapidjson, which rejects the *entire document* for faults anywhere in it — a numeric token too large to store in a double (`kParseErrorNumberTooBig`, so `1e400`), an unpaired `\uD800` surrogate escape (`kParseErrorStringUnicodeSurrogateInvalid`), and the rest of its error surface. A fault in a section nobody reads is still fatal: for the main config the app does not launch, and for `runtimeconfig.dev.json` the whole sidecar is ignored.

**PawPrint**: parses with `System.Text.Json`, whose accepted grammar is not rapidjson's. It takes `1e400` (yielding an infinity) and an unpaired surrogate escape (throwing only if you ask for the text), so a document faulty *only* in a part PawPrint never inspects is accepted here and refused there. Where the fault is in a `configProperties` value, it is caught: an overflowing number is classified `HostWouldReject`, so it behaves as a real host's rejection does. That check asks every *occurrence* of a property, including one a later duplicate shadows, because this fault stops rapidjson before it reaches the question of which duplicate wins — `{ "P": 1e400, "P": "final" }` does not launch on CoreCLR, where `{ "P": 1.5, "P": "final" }`, whose shadowed occurrence is merely unrenderable, launches with `P="final"`.

**Spec status**: Both parsers implement RFC 8259, which constrains neither the range an implementation must accept for a number nor what it does with a lone surrogate escape. Two conforming parsers may differ here, and these two do.

**Why we chose this**: closing it means validating rapidjson's exact accept/reject surface across every token in the document, including the ones we have no other reason to look at — reimplementing another parser's error behaviour, and taking on the job of tracking it. The configurations involved are ones no build tool emits, and the failure is confined to accepting a file a real host would refuse. The narrower version, where the fault is in a property we actually read, is implemented, because that one feeds the `HostWouldReject`/`NotReproducible` classification that decides whether a dev sidecar may be ignored.

One consequence is visible in that classification. An unpaired surrogate escape in a value reaches us as the same `InvalidOperationException` that invalid UTF-8 *bytes* do, and we report both as `NotReproducible`. For the bytes that is right — a real host reads them and substitutes U+FFFD. For the escape it is too strict: a real host rejects the document, so a dev sidecar containing one would be ignored and the app would launch, where PawPrint fails. Telling them apart means inspecting the raw token, and cannot be done at all for a property *name*, where materialising the text is the operation that failed.

**Observable example**:

```jsonc
// App.runtimeconfig.json
{
  "unread": 1e400,
  "runtimeOptions": { "configProperties": { "Switch": "on" } }
}
// CoreCLR:  the app does not launch (the document fails to parse).
// PawPrint: launches, with Switch seeded to "on".
```

**Where this lives in code**: `parseRootValue` and `renderValue` in `RuntimeConfig.fs`; the overflow check is `rejectUnparseableNumbers`, run over every occurrence before duplicate resolution, and `classificationCases` in `TestRuntimeConfig.fs` pins which faults land in which case.

## The host-populated `AppContext` properties are absent, except the base directory

**CoreCLR**: Before `hostpolicy` looks at `runtimeOptions.configProperties` at all, it populates eight properties of its own and passes them to `AppContext.Setup` in the same arrays: `TRUSTED_PLATFORM_ASSEMBLIES`, `NATIVE_DLL_SEARCH_DIRECTORIES`, `PLATFORM_RESOURCE_ROOTS`, `APP_CONTEXT_BASE_DIRECTORY`, `APP_CONTEXT_DEPS_FILES`, `FX_DEPS_FILE`, `PROBING_DIRECTORIES` and `RUNTIME_IDENTIFIER` (`hostpolicy_context.cpp`), plus `HOST_RUNTIME_CONTRACT`, and conditionally `APP_PATHS` and `STARTUP_HOOKS`. They come from deps resolution and the host's filesystem layout, never from the config file — a `configProperties` entry that reuses one of those names is a fatal `LibHostDuplicateProperty` rather than an override, so the two sets are disjoint by construction. Every .NET process therefore starts with them, whatever its `runtimeconfig.json` says, and a config with no `configProperties` section still yields nine.

**PawPrint**: Populates one of them, `APP_CONTEXT_BASE_DIRECTORY`, and only when the host names the assembly's path in `GuestConfig.AssemblyPath`. Its value is that path's directory, ending in `/`, which is what hostpolicy computes from the path it launches (`get_directory`, then `get_app_dir`). Otherwise `AppContext` contains exactly the `configProperties` the host passed in `HostConfig.AppContext`, plus `AppContextProperties.runtimeBaseline` beneath them — which today is the single dynamic-code switch described under "Dynamic code is declared unsupported" below, and is a claim about the runtime rather than one of the host-populated properties this entry is about. No other of the eleven names above is ever among them.

That baseline is why `AppContext.Setup` now runs on every guest and `s_dataStore` is always non-null. Before it existed, a host supplying no properties meant `Setup` was never called and `s_dataStore` stayed null — indistinguishable from an empty store through the public API, since `GetData` returns null for a null store and `SetData` lazily installs one, so nothing observable turned on it.

**Spec status**: Outside ECMA-335, which says nothing about host properties — this is the hosting contract rather than the CLI. Non-compliant with that contract, deliberately.

**Why we chose this**: The base directory is derived from a fact PawPrint has, the path the host names. hostpolicy takes it from the same path that becomes `GetCommandLineArgs()[0]`, so deriving it here keeps the two in step as a real launch does, where a separate setting could make them disagree. It is not resolved against the emulated filesystem, as `Environment.ProcessPath` and the current directory are not. hostfxr passes every app path through `realpath(3)` first, so PawPrint refuses a path that `realpath` could not have returned (one that is relative, or has a `.` or `..` segment, a repeated separator or a trailing separator): the directory a real host reports for it would depend on a filesystem walk PawPrint does not make. It also refuses a path containing a colon, from which no real host launches an app: CoreCLR reads a colon as a separator in the trusted platform assemblies list, which names the app, and refuses to start. A host that sets the property itself as well is refused, as hostpolicy refuses the same collision (`LibHostDuplicateProperty`). The property matters in practice: `System.Configuration.ConfigurationManager` builds a `Uri` from it, which throws for an empty base directory, and log4net's first `LogManager.GetLogger` goes through that path.

The rest describe a host PawPrint does not have. There is no deps resolution, no probing, no runtime identifier and no assembly directory layout to derive them from: the interpreter is handed a list of framework directories directly, and binds by simple name against the first hit. Synthesising plausible-looking values would be worse than omitting them, because a guest that branches on a TPA entry would then take a path justified by a path list that describes nothing real. Omission at least fails in the direction the guest can detect.

The same gap covers framework-supplied properties. `hostfxr` builds its property bag by walking every resolved framework's own `runtimeconfig.json` and merging each one's `configProperties` (`runtime_config_t::combine_properties`, first writer wins, and the app is walked first so the app's value survives). PawPrint reads only the app's `runtimeconfig.json` and its `.dev.json` sidecar, because it has no framework-resolution chain to walk — it is handed runtime directories, not a framework graph. In practice this merges nothing today: the shipped `Microsoft.NETCore.App.runtimeconfig.json` for 10.0.7 declares only `tfm` and no `configProperties` at all, so the set being dropped is currently empty. It is recorded here because that is a fact about today's framework, not a guarantee.

Note that this is *not* the same as "what a guest sees when there is no `runtimeconfig.json`". A real host treats a missing config as a self-contained app, fails to find `hostpolicy` beside the assembly, and exits before any managed code runs (verified: exit 131 on osx-arm64). "No config file, so no *host* properties" exists only in PawPrint, and is likewise deliberate — the test harness compiles guests to a `MemoryStream` where no sidecar file can exist. Such a guest still receives the runtime baseline, which does not come from a config file at all.

**Observable example**:

```csharp
var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
// CoreCLR:  a ';'-separated list of every framework and app assembly path.
// PawPrint: null.

Console.WriteLine(AppContext.BaseDirectory);
// CoreCLR:  the APP_CONTEXT_BASE_DIRECTORY property, i.e. the app's directory.
// PawPrint: the same, if GuestConfig.AssemblyPath names a path; otherwise
//           AppContext's GetBaseDirectoryCore() fallback, which is "".
```

What PawPrint does *not* do is let a config file fill the hole itself: `RuntimeConfig.parse` refuses a `configProperties` entry that claims one of these names, exactly as a real host refuses to launch such a file. The absence above is a gap in what PawPrint can tell a guest; a forged `TRUSTED_PLATFORM_ASSEMBLIES` that the guest could not tell from the real thing would be worse than the gap.

**Where this lives in code**: `AppContextProperties.empty` in `RuntimeConfig.fs` documents the gap; `hostOwnedNames` in the same file is the refusal; `AppContextProperties.baseDirectoryOf` derives the base directory, and `ProgramStartup.start` populates it. Closing the rest would mean deciding what a simulated app's filesystem layout *is*, which is a larger question than the seeding change that surfaced it.

**Testing note**: `TestAppContextBaseDirectory.fs` holds the derivation to a transcription of hostpolicy's `get_directory` and `get_app_dir` over generated strings, and runs a guest under both runtimes that checks the property is the directory of `GetCommandLineArgs()[0]`, the one relationship a real launch fixes whatever directory it runs from.

## Dynamic code is declared unsupported

**CoreCLR**: `RuntimeFeature.IsDynamicCodeSupported` reads the AppContext switch `System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported` and **defaults to true** when no such switch is present (`RuntimeFeature.NonNativeAot.cs:17`). A stock `dotnet` launch of an app whose `runtimeconfig.json` says nothing about it therefore reports dynamic code as supported, and the BCL reaches for `System.Reflection.Emit` accordingly: `Expression.Compile()` emits a `DynamicMethod` rather than interpreting, and `MethodInvokerCommon.DetermineStrategy_*` abandons the interpreted `RuntimeMethodHandle.InvokeMethod` path after a `MethodBase`'s first invocation in favour of an emitted invoke stub (`MethodInvokerCommon.cs:124,153`).

**PawPrint**: Seeds that switch to `false` on every run, beneath whatever the host supplies, so a guest that says nothing about it reports dynamic code as **unsupported**. NativeAOT reports the same profile, so the BCL fallbacks this selects are well travelled rather than exotic.

**Spec status**: Outside ECMA-335 — a hosting/feature-switch contract rather than the CLI. Divergent from a *stock host's default*, deliberately. Not divergent from the real runtime *in the same configuration*.

That last sentence is measured, not inferred. The same program built three ways and run on net10.0/osx-arm64:

| `runtimeconfig.json` | `IsDynamicCodeSupported` | `IsDynamicCodeCompiled` | `IsSupported("IsDynamicCodeSupported")` | `new DynamicMethod(...)` |
| --- | --- | --- | --- | --- |
| absent | True | True | True | succeeds |
| `"...IsDynamicCodeSupported": false` | False | False | False | `PlatformNotSupportedException: Dynamic code generation is not supported on this platform.` |
| `"...IsDynamicCodeSupported": true` | True | True | True | succeeds |

So setting the switch is a supported configuration that CoreCLR honours from the app's own config, and `false` yields exactly the semantics PawPrint adopts — down to the exception type and message that `sourcesImpure/DynamicCodeUnsupportedByDefault.cs` asserts. The name is not one of the eleven the hosting layer populates for itself, so a guest's `runtimeconfig.json` may legally carry it (`hostOwnedNames` in `RuntimeConfig.fs` does not list it), and the shipped `Microsoft.NETCore.App.runtimeconfig.json` declares no `configProperties` at all, so no framework config competes for it.

**Why we chose this**: it is the truthful claim. PawPrint has no JIT, and its `System.Reflection.Emit` support is partial. It mints and runs a `DynamicMethod` a guest builds itself. It runs some of the invoke stubs CoreLib emits on its own behalf: from a method's second `MethodInfo.Invoke` onwards, the stub for a static or instance method whose parameters are all passed by value, and the stub behind `PropertyInfo.GetValue`. It does not yet run the stub for a constructor, nor the by-ref stub, which CoreLib uses for a method with a by-ref parameter and for a property setter's second call. `AssemblyBuilder`/`TypeBuilder` can define and create a type with fields, methods with IL bodies, interface implementations and method overrides, which is well short of everything a dynamic assembly can hold. `Expression.Compile()` emits and runs the small lambdas the suite's guests compile. That switch is exactly the question "can this runtime produce code at runtime?", and the honest answer to it is still no. Leaving it at the stock default means the BCL confidently taking Emit paths that PawPrint cannot finish. A guest that constructs an object twice through the same `ConstructorInfo`, or sets the same property twice by reflection, stops inside the emit machinery on a refusal naming an IL operand or a QCall, rather than on anything a guest author could act on. So does a guest that creates two `EventSource`s, as the managed socket, DNS and HTTP code does: CoreLib's custom-attribute reader sets `[EventSource(Name = ...)]` through the same property setter for each. With the switch off, those paths are simply not taken, and the ones that have no fallback raise the `PlatformNotSupportedException` a real host raises in the same configuration. Correctness over availability: PawPrint answering "no" is a guarantee it can meet, and answering "yes" was one it could not.

The direction of precedence is part of the choice. The baseline sits *beneath* the host's properties, so a guest whose `runtimeconfig.json` declares the switch true observes true. Forcing the value would make `AppContextSeed` stop being a faithful reproduction of what `hostpolicy` installs — the guest would read back something its own configuration did not say — and would not even buy immutability, since `AppContext.SetSwitch` remains available to the guest at any moment. What it *would* cost is the only way to ask PawPrint to exercise the dynamic-code paths it does implement, which is how the `DynamicMethod` cases in `sourcesImpure` are registered.

The wart in that choice, stated plainly: a guest that explicitly declares the switch **true** is believed, and PawPrint then asserts a capability it has only in part. This is deliberate rather than overlooked, and it is tolerable for a narrow reason — it cannot produce a *wrong answer*, only a crash. A guest told "yes" runs the Emit paths PawPrint implements, and stops on a refusal naming what is missing on the ones it does not. "Correctness over availability" is a rule about not returning wrong results, and it is not engaged when the alternative to crashing is crashing. The two other policies are worse: forcing the value breaks the seeding mechanism's faithfulness for every property, not just this one, and refusing to launch punishes a guest that declares the switch and never exercises it.

Only the *silent* case therefore diverges from CoreCLR. A guest that sets the switch either way is reproduced exactly.

One consequence worth stating: this is the first property PawPrint seeds unconditionally, so `AppContext.Setup` now runs on every guest, where previously an empty property set skipped it entirely. That is a behaviour change in its own right — `s_dataStore` is now always non-null — and it interacts with the entry in this document about the host-populated properties.

What the seed is worth is measured rather than asserted. On `96f548f9` (2026-11-08), emptying `runtimeBaseline` and running the default suite and the four guest categories fails the five tests that pin the policy itself (the four in `TestDynamicCodeSupport.fs` and `DynamicCodeUnsupportedByDefault.cs`), and regresses 35 guests (49 test cases) on five blockers, each of which is the first refusal the guest reaches:

| first refusal | guests |
| --- | --- |
| `ldfld ByReference.Value` in the by-ref invoke stub (`InvokerEmitUtil.CreateInvokeDelegate_RefArgs`): its argument points into CoreLib's `StackAllocatedByRefs`, an inline array of `ref byte`, and PawPrint finds no `Value` field there | 30. 28 reach it through `EventSourceAttribute.set_Name`: the guests that use managed sockets, DNS or `HttpContent`, both two-process fixtures and both Kestrel fixtures. The other two are `CustomAttributeNamedArgs` (an attribute's named property) and `ExpressionInterpreterByRefCall` (`int.TryParse`'s `out` parameter). |
| `ReflectionInvocation_CompileMethod`, the QCall behind `RuntimeHelpers.CompileMethod`, which `Expression.Compile()` reaches | 2: `ExpressionLambdaCompile`, `ExpressionLambdaCompileWide`. Both pass with the switch on now that the QCall is implemented (measured 2026-11-15 on .NET 10 and 11). |
| `newobj` naming a reflected constructor in a dynamic method, as a constructor's invoke stub does | 1: `ReflectionGetMethodFromCanonicalUnshared` |
| `ldobj` of a reference-typed argument in the by-ref stub for a six-parameter method, refused as a byte view over an object reference | 1: `ReflectionFieldNullableDeclaringType` |
| a stack walk that needs a declaring type for a frame of a CoreLib invoke stub, which has none | 1: `StackFrameHelperUnsharedFrames` |

Most of the 35 are not reflection tests at all: they reach an emitted invoke stub because something in their BCL path invokes the same `MethodBase` twice. The same measurement on `69e9fc29` regressed ten guests. Two of those (`UnionReflection` and `DelegateMethodInfo`) now pass with the switch on, and a third (`UnmanagedCallersOnlyForceEmitInvoke`) is no longer run as a plain guest case. The other seven still regress, on the first two rows above. The remaining 28 are guests and fixtures added since, so the count grew with the suite rather than because PawPrint lost ground. The blockers have moved deeper into the emitted code, but they still stop ordinary programs. Issue #849 carries the full measurement and the staging that would let this entry be deleted.

**Observable example**:

```csharp
Console.WriteLine(RuntimeFeature.IsDynamicCodeSupported);
// CoreCLR (stock launch): True
// PawPrint:               False

var m = typeof(C).GetMethod("M");
m.Invoke(null, args);   // both: interpreted invoke path
m.Invoke(null, args);   // CoreCLR: emitted invoke stub. PawPrint: interpreted again.
// A guest that declares the switch true gets the emitted stub under PawPrint too: it runs
// when M takes its parameters by value, and is refused for a by-ref parameter or a constructor.

new DynamicMethod("f", typeof(int), Type.EmptyTypes, typeof(C));
// CoreCLR:  succeeds.
// PawPrint: PlatformNotSupportedException, from AssemblyBuilder.EnsureDynamicCodeSupported.
```

**Where this lives in code**: `AppContextProperties.runtimeBaseline` and `withRuntimeBaseline` in `RuntimeConfig.fs`; applied in `Program.prepare` immediately before `AppContextSeed.prepareCall`. Pinned by `TestDynamicCodeSupport.fs` and by `sourcesImpure/DynamicCodeUnsupportedByDefault.cs` (the default) and `sourcesImpure/DynamicCodeSupportedOverride.cs` (the precedence).

Reflection.Emit support has since begun, which sharpens rather than changes the entry above. `ModuleHandle_GetDynamicMethod` — the QCall behind `DynamicMethod.GetMethodDescriptor()` — is implemented (`NativeModuleHandle.fs`, pinned by `TestNativeGetDynamicMethod.fs` and `sourcesImpure/DynamicMethodStubFromModule.cs`), so a guest that overrides the switch to true can mint a dynamic method, and that QCall reads the method's IL back out of its `DynamicResolver` (`DynamicMethodBody.fs`) so the minted method carries a decoded body. Such a method now also *runs*: bound to a delegate or called from another dynamic method, with string, type, field and dynamic-method scope operands, with `ldtoken` naming a type, and with `try`/`catch`/`filter`/`finally`/`fault` regions. `ldtoken` is the one type-shaped opcode that does *not* narrow its operand to a closed type — measured on real .NET, `ldtoken` of an open generic definition, of a bare generic parameter, of `System.Void`, of a byref and of a pointer all run and all round-trip through `Type.GetTypeFromHandle`, where `newarr`/`sizeof`/`box` and the rest refuse the first three — so it reads the scope entry through `DynamicScopeOperand.typeHandleTarget` rather than `closedType`. Reflected methods named by `call`, `callvirt` and `newobj` resolve, which is what lets CoreLib's invoke stubs run, a constructor's included. What is still refused by name: a resolver built through `DynamicILInfo` (whose exception clauses arrive as a raw EH blob, not as `__ExceptionInfo` records), and a body naming a scope entry PawPrint cannot resolve — a method named by any other opcode (`ldftn`, `ldvirtftn`, `jmp`), `ldtoken` naming a field or a method, and `calli` signature blobs, each refused with its own measured reason in `IlDecoding.scopeOperandKind`. `ldtoken` of a field is a gap rather than an error: real .NET resolves it, including for a field of an *open* generic definition where `ldfld` of the same field is an `InvalidProgramException`, so it needs a field walk that does not narrow the declaring type the way `DynamicScopeOperand.field` does.

The baseline nonetheless stays `false`, and stays truthful: "can this runtime produce code at runtime?" is answered for the whole of Reflection.Emit and for every use the BCL makes of it, and the measurement above shows PawPrint still unable to finish the uses ordinary programs reach. Revisit this entry and the baseline together when emptying `runtimeBaseline` fails only the five tests that pin the policy.

Four divergences within `DynamicMethod` support are worth recording, all narrow.

**When a scope entry is read.** CoreCLR resolves each token in a body exactly once, when it first JITs the method, and a guest that rewrites `m_scope.m_tokens` between two invocations is not heard (measured: 4 then 4). For a restricted-skip-visibility method that first JIT is its `CreateDelegate` (next paragraph but one), so real .NET stops hearing rewrites there, before any invocation. PawPrint reads an *instruction operand* out of the live scope each time the instruction executes, so it answers 4 then 8. `catch` clause types are not affected — those are resolved and latched when the method is first prepared (`DynamicMethodExecution.prepare`), matching CoreCLR exactly, because a clause is not attached to an instruction and real .NET refuses an unresolvable one whether or not anything ever throws. Closing the operand case means latching the whole scope at first preparation, in the same place. Reachable from a guest: the route is reading `m_scope` and `m_tokens` through `FieldInfo.GetValue` (the `RuntimeFieldHandle_GetValue` QCall, implemented in `NativeRuntimeFieldHandle.fs`), then replacing a slot through `IList`'s public indexer, all of which is interpreted managed code; it was measured running end to end on real .NET. The parked `sourcesImpure/DynamicMethodCompileFailureTiming.cs` pins it for a restricted method's string literal (6 on real .NET, 8 under PawPrint).

**The stack trace of a method that cannot be compiled.** A `catch` clause naming something that cannot be a clause type — `typeof(List<>)`, say, which `BeginCatchBlock` accepts because it is a perfectly good `RuntimeType` — is an `InvalidProgramException` raised by the method's first invocation. PawPrint raises the same exception at the same moment, and the caller's own handlers see it; but real .NET's trace carries a frame for the dynamic method itself above the caller's, because the failure happens as the JIT compiles that method, and PawPrint has no frame to name, having refused to build one. Closing that means pushing the frame anyway and failing in its prologue, as a failed `.cctor` does — `MethodState.PendingTypeInit` and `hasNotStarted` are the existing machinery for a frame that is on the stack, has executed nothing, and whose own clauses are therefore out of scope. `sourcesImpure/DynamicMethodInvalidCatchClause.cs` pins the exception and its timing; nothing pins the trace. A restricted-skip-visibility method is the exception: it is compiled by its `CreateDelegate` (next paragraph), and real .NET's trace has no frame of the dynamic method then, nor does PawPrint's. `sourcesImpure/DynamicMethodCompiledAtCreateDelegate.cs` pins that.

**What a restricted-skip-visibility method's `CreateDelegate` compiles.** An ownerless `DynamicMethod` built with `restrictedSkipVisibility: true`, which is what `Expression.Compile()` builds, is compiled by `CreateDelegate`: it calls `RuntimeHelpers.CompileMethod`, the QCall `ReflectionInvocation_CompileMethod`, which JIT-compiles the method unless it is already compiled, and every failure of that compilation comes out of `CreateDelegate`. Without the flag, or with an owner, the method is compiled at its first invocation. PawPrint's QCall prepares the method (`DynamicMethodExecution.prepare`): it latches `InitLocals` and the `catch` clause types there, and raises a clause type the JIT refuses from `CreateDelegate`, again from a second `CreateDelegate`, and not after the guest repairs the slot, all as real .NET does (measured on .NET 10 and 11; `sourcesImpure/DynamicMethodCompiledAtCreateDelegate.cs` pins it). Everything else the JIT would refuse is still raised when its instruction executes, at the first invocation, or stops the run there: a refused instruction operand is the timing of the "fails when it is reached" entries below ("A `call` or `ldftn` naming an abstract method", "A `newobj` that the JIT refuses", "A `box` or `newarr` of a byref-like type", "A generic instantiation whose constraints reject it", "A byref or `System.Void` type operand", "A field reference that binds nothing"), applied to a dynamic body, and an instruction's scope operand rewritten after `CreateDelegate` is still heard (measured: a literal rewritten from "before" to "after!!!" gives a length of 8 under PawPrint, 6 on real .NET). The token failures move to `CreateDelegate` as the stages of `docs/plans/2026-10-24-jit-import-at-method-entry.md` land; the parked `sourcesImpure/DynamicMethodCompileFailureTiming.cs` holds them, in the order of those stages. Invalid IL (the JIT's `BADCODE`: a `pop` of an empty stack, a branch outside the body or into an instruction) is not retired by any stage of that plan, whose "Not in scope" excludes it: PawPrint stops the run when the offset executes, where real .NET raises `InvalidProgramException` from `CreateDelegate` (#2278; the parked `sourcesImpure/DynamicMethodInvalidIlAtCreateDelegate.cs`).

**An op whose staticness disagrees with its field's.** `ldsfld`/`ldsflda`/`stsfld` name a static
field and `ldfld`/`ldflda`/`stfld` an instance one, and no compiler emits the mismatch — but
`ILGenerator.Emit` takes whatever `FieldInfo` it is handed without checking it against the opcode,
so a *scope* operand makes both mismatches reachable in three lines of guest code. Measured on real
.NET, against controls that run: a static op on an instance field is a catchable
`InvalidProgramException`; an instance op on a static field *runs*, with the receiver evaluated for
its side effects and discarded (CoreCLR's importer says so in as many words). PawPrint refuses both,
loudly, in `UnaryMetadataFieldOps.checkFieldStaticness` — which is shared with the metadata
universe, where neither is reachable at all.

Neither refusal is wrong in the "produces a wrong answer" sense; both stop the run. The second is
the honest answer to legal IL PawPrint has never implemented — no field op has a path from an
instance receiver to static storage — and raising `InvalidProgramException` there would be a wrong
answer rather than a missing one. Closing the first means threading a raise out of
`resolveFieldToken` and through all six of its callers, which is a change to the field ops rather
than to operand resolution.

## `Activator.CreateInstance` rejection messages

**CoreCLR**: When `Activator.CreateInstance(Type)` refuses a type, the exception the guest catches carries a two-part message: `RuntimeType.ActivatorCache` catches whatever `RuntimeTypeHandle_GetActivationInfo` threw and rethrows the same exception *type* with `SR.Activator_CannotCreateInstance` formatted around the original message — so `Activator.CreateInstance(typeof(SomeAbstract))` reads "Cannot dynamically create an instance of type 'SomeAbstract'. Reason: Cannot create an abstract class.", the tail coming from the unmanaged layer's `Acc_CreateAbst`.

**PawPrint**: The exception *type* is identical, and so is the outer sentence — that half is produced by ordinary managed code PawPrint interprets. The inner reason is not: PawPrint raises runtime-synthesised exceptions by allocating the type and calling its *parameterless* constructor (`IlMachineStateExecution.raiseRuntimeException`), so the inner message is the framework's default for that exception type rather than the specific reason. The guest sees "Reason: " followed by the wrong sentence.

**Spec status**: Outside ECMA-335, which does not specify exception message text.

**Why we chose this**: The exception type is what a `catch` clause selects on, and it is what a program can act on; the message is diagnostic prose. Carrying the reason across would mean teaching the native-handler boundary to construct exceptions through a message-taking constructor, and then reproducing CoreCLR's resource strings — a general change to the raise path plus a corpus of English text to keep in sync with a runtime we pin but do not build. This is a general property of every PawPrint-synthesised exception; it is recorded here rather than under `raiseRuntimeException` because `ActivatorCache`'s rewrap makes it unusually visible: the wrong sentence is embedded in a message the guest is likely to print, instead of merely being the message of an exception it caught.

**Observable example**:

```csharp
try { Activator.CreateInstance(typeof(System.IDisposable)); }
catch (MissingMethodException e) { Console.WriteLine(e.Message); }
// CoreCLR:  "Cannot dynamically create an instance of type 'System.IDisposable'.
//            Reason: Cannot create an instance of an interface."
// PawPrint: same sentence, same exception type, different text after "Reason: ".
```

**Where this lives in code**: `ActivationInfo.classify` in `Native/NativeRuntimeTypeHelpers.fs` picks the exception type per CoreCLR's `ValidateTypeAbleToBeInstantiated`; `NativeHandlerResult.raiseException` is the boundary that cannot carry a message. `WoofWare.PawPrint.Test/sourcesPure/ActivatorCreateInstanceNonGeneric.cs` deliberately compares exception *types* only, for this reason.

## The `newobj` allocation helper has one address for every type

**CoreCLR**: `RuntimeTypeHandle_GetActivationInfo` hands `RuntimeType.ActivatorCache` the address of a JIT allocation helper, chosen by `CEEInfo::getNewHelperStatic` (`jitinterface.cpp`). That choice is not constant: `NEWFAST` is used for a type with a finalizer, for one whose base size reaches `LARGE_OBJECT_SIZE`, and for a COM object type, while ordinary small types get the `NEWSFAST` family (with `ALIGN8` variants where 64-bit alignment is required). So two activation caches can legitimately hold different `_pfnAllocator` values.

**PawPrint**: One address for every type. `FunctionPointerTarget.RuntimeAllocator` is nullary, so any two allocator pointers compare equal and hash identically.

**Spec status**: Outside ECMA-335 entirely — the identity of a JIT helper is an implementation detail of the CoreCLR/JIT pairing, not part of the CLI.

**Why we chose this**: Primarily because PawPrint cannot compute CoreCLR's partition honestly. The default-configuration split depends on three things PawPrint does not model: whether the type has a finalizer (there is no finalization machinery anywhere in the interpreter), its base size measured against `LARGE_OBJECT_SIZE` (PawPrint models a heap object as named field cells, not a byte block of a definite size), and whether it requires 8-byte alignment. A partition emitted from guesses at those would be wrong under *every* real configuration.

Collapsing them is at least right under some. The same `getNewHelperStatic` also consults `GCStress<cfg_alloc>::IsEnabled()` and `TrackAllocationsEnabled()`, and under either of those every type — finalizable or not, large or small — takes the slow helper and they all share one address. That is a diagnostics-on configuration rather than the default, so this is a real divergence and not a free lunch; but it is a divergence towards an answer some real runtime gives, rather than towards one none does. The observable is also close to nil: reaching `_pfnAllocator` at all requires reflecting into `RuntimeType`'s private activation caches and comparing the results as `IntPtr`s.

The same reasoning is why the case carries no `MethodTable` payload. That would make every type's allocator distinct, which inverts the common CoreCLR answer rather than approximating it.

**Observable example**:

```csharp
// Reachable only by reflecting into RuntimeType's private activation caches and reading
// ActivatorCache._pfnAllocator as an IntPtr for two types.
// CoreCLR:  a finalizable class and a small ordinary class can report different addresses.
// PawPrint: always equal.
```

**Where this lives in code**: `FunctionPointerTarget.RuntimeAllocator` in `NativeIntSource.fs` carries the reasoning; `NativeRuntimeTypeQCall.fs` is the only producer, and `UnaryMetadataCallOps.executeAllocatorCalli` the only consumer. `CanonicalPointerKey.RuntimeAllocatorFunctionPointer` gives it a single synthesised hash-bit identity to match.

## Every open delegate shares one shuffle thunk, and neither delegate stub can be called directly

**CoreCLR**: a delegate's fields follow the kinds table in `COMDelegate::GetDelegateCtor` (`comdelegate.cpp:2857-2867`). A *closed* delegate — one whose `Invoke` supplies one argument fewer than its target takes — holds the bound first argument in `_target` and the target's code in `_methodPtr`. An *open* one holds the delegate **itself** in `_target`, a generated *shuffle thunk* in `_methodPtr`, and the target's code in `_methodPtrAux`; when the target is virtual and declared on a reference type, `_methodPtrAux` holds a virtual call stub instead and `_invocationCount` holds the target's `MethodDesc*`, so the receiver is resolved at each invocation. The thunk exists because the calling convention puts `this` in the first argument register and an open delegate's first `Invoke` argument is not a receiver. Thunks are cached per delegate class and then canonicalised by the shuffle they perform, so delegate types of the same shape share one: measured on arm64, an open `Func<int, int>` and an open `Func<Base, string>` hold the same `_methodPtr`.

**PawPrint**: every field holds what the kinds table says, with two stubs represented as data — `FunctionPointerTarget.OpenDelegateShuffleThunk` and `FunctionPointerTarget.VirtualCallStub` — and `_invocationCount` holding the target's method-registry id. Two things differ:

1. The shuffle thunk is a single address shared by *every* open delegate, whatever its shape.
2. Neither stub can be called on its own. `AbstractMachine.dispatchDelegateInvoke` performs both as part of `Invoke`, pushing no frame for either (CoreCLR's stack walk shows neither), so `calli` through one refuses by name.

**Spec status**: Outside ECMA-335. II.14.6 describes delegates by their observable behaviour and says nothing about the layout of `System.Delegate`'s private fields.

**Why we chose this**: CoreCLR's thunk partition is by the register shuffle each shape needs, which depends on a calling convention PawPrint does not have, so no partition it could compute would be right. Sharing one is right for delegates of the same shape, which is the common comparison. Neither difference reaches any public accessor: `Target`, `Method`, `Equals`, `GetHashCode` and `MulticastDelegate.TrySetSlot` read `_methodPtr` only alongside `_target`, which is the delegate itself for an open delegate, so two distinct open delegates never agree there under either runtime. The difference is visible only through reflection on the private fields, or by calling through a pointer read that way.

**A related trace difference**: CoreCLR refuses a delegate closed over a null receiver of an instance method with `ArgumentException(Arg_DlgtNullInst)`, which PawPrint reproduces with the same message and HResult. The JIT reaches that refusal through `MulticastDelegate.CtorClosed`, so the real trace begins `at System.MulticastDelegate.ThrowNullThisInDelegateToInstance()` and `at System.MulticastDelegate.CtorClosed(Object target, IntPtr methodPtr)`. PawPrint runs the delegate constructor as a runtime-provided frame and raises from it, so its trace begins `at System.Func`1..ctor(Object object, IntPtr method)`. `sourcesPure/DelegateOverNullInstanceReceiver.cs` pins the exception, not the trace.

**Observable example**:

```csharp
// Reachable only by reflecting on System.Delegate's private fields.
Func<int, int> a = Twice;                  // open over a static method
Func<int, int, int> b = Add;               // open, but a different shuffle
var methodPtr = typeof(Delegate).GetField("_methodPtr", BindingFlags.NonPublic | BindingFlags.Instance);
Console.WriteLine(methodPtr.GetValue(a).Equals(methodPtr.GetValue(b)));
// CoreCLR:  False (measured on arm64), since the two shapes shuffle differently.
// PawPrint: True.
```

**Where this lives in code**: `DelegateRepresentation` writes and reads the fields, and is used by the `newobj` path (`DelegateRepresentation.construct`), by `Delegate_BindToMethodInfo`, by `Delegate_FindMethodHandle` and `Delegate_InternalEqualMethodHandles` (`DelegateRepresentation.methodDescOf`), and by `AbstractMachine.dispatchDelegateInvoke` (`DelegateRepresentation.invocationOf`). `sourcesPure/DelegateOpenInstanceRepresentation.cs` covers the public accessors over open delegates.

## A method handle is per-instantiation, where CoreCLR shares one per canonical form

This predates any one change and is not specific to delegates: it is what PawPrint modelling no `__Canon` sharing amounts to, wherever a method handle is asked about. `Delegate::GetInvokeMethod` is the worked example below because that is where it was measured, but `MethodInfo.MethodHandle` on any generic type shows the same thing.

**CoreCLR**: a `MethodDesc` belongs to an `EEClass`, and an `EEClass` is shared between instantiations that canonicalise alike. Canonicalisation is per *position*: each reference-type argument is replaced by `__Canon` and each value-type argument is kept exact, and two instantiations share exactly when their canonical forms are equal. Measured on .NET 10 by comparing handles for `Func<_, _>.Invoke` — through `Delegate.GetInvokeMethod`, which reads `((DelegateEEClass*)pDelegateMT->GetClass())->GetInvokeMethod()` (`comdelegate.cpp:2156`), and through the public `MethodInfo.MethodHandle`, which agrees:

| pair | canonical forms | shares |
| --- | --- | --- |
| `Func<string, int>`, `Func<object, int>` | `Func<__Canon, int>` both | yes |
| `Func<string, string>`, `Func<object, object>` | `Func<__Canon, __Canon>` both | yes |
| `Func<string, int>`, `Func<string, string>` | `Func<__Canon, int>`, `Func<__Canon, __Canon>` | no |
| `Func<string, int>`, `Func<string, long>` | differ in the value position | no |
| `Func<int, int>`, `Func<int, string>` | `Func<int, int>`, `Func<int, __Canon>` | no |

So a wholly value-type instantiation such as `Func<int, int>` is its own canonical form and shares with nothing.

**PawPrint**: models no canonical sharing anywhere. `MethodHandleRegistry` keys a handle on a fully closed `ConcreteTypeHandle` declaring type, so each instantiation is minted its own registry id. PawPrint therefore answers "no" to every row of the table above — agreeing on the three that CoreCLR does not share, and disagreeing on the two it does.

An array type's synthesised methods (`Get`, `Set`, `Address` and the constructors) are the same story. Measured on .NET 10 through `MethodInfo.MethodHandle`: `string[].Get` shares its handle with `object[].Get` and with `Uri[].Get`, and `string[]`'s constructor with `object[]`'s; `int[].Get` does not share with `uint[].Get`, nor `string[][].Get` with `object[][].Get`. On CoreCLR, `MethodBase.GetMethodFromHandle` of `string[].Get`'s handle answers `object[].Get`, returning `Object`, where looking `Get` up on `string[]` answers a method returning `String`. PawPrint keys an array method on its exact array type (`MethodHandle.FromArray`), so it shares none of these.

**Spec status**: legal, checked against ECMA-335 6th edition (June 2012). `System.RuntimeMethodHandle` appears in the standard's five partitions exactly once: III.4.17 `ldtoken`, which says the instruction "pushes a `RuntimeMethodHandle`" for a `methoddef`, `methodref` or `methodspec`, and that "the value pushed on the stack can be used in calls to reflection methods in the system class library". That is the whole of it — no identity semantics, no equality contract, nothing relating two handles to the methods they denote. `GetMethodFromHandle` does not appear at all, and neither does any notion of canonical sharing; `__Canon` is a CoreCLR code-sharing strategy, not a standard one.

Two further reasons the standard does not decide this. Reflection is an *optional* Library — part of the Compact Profile, not of the minimal Kernel Profile (IV.5.5) — so a conforming implementation need not answer the question at all. And per-member semantics live in the companion `CLILibrary.xml`, "considered to be part of this Partition, but distributed in XML format" (Partition IV), which is not part of the PDF; the claim above is therefore about the five partitions, and does not rule out that the XML constrains `RuntimeMethodHandle` further.

`ldtoken`'s "runtime representation of a metadata token" does not favour CoreCLR's answer either, though it reads that way at first: a method on a generic instantiation is named by a `MemberRef` whose parent is a `TypeSpec` (II.24.2.6; II.22.25's rule 11 requires exactly that), so `List<string>::Add` and `List<object>::Add` are *different* tokens, and distinct runtime representations of them are as consistent with III.4.17 as a shared one.

Measured rather than derived, and where the two runtimes stand: `MethodInfo.Equals` is false on both, `DeclaringType` differs on both, `MetadataToken` is equal on both — only the handle disagrees. The platform's own API says a bare handle is not a method identity: `MethodBase.GetMethodFromHandle(RuntimeMethodHandle)` throws `ArgumentException` for a method whose declaring type is generic, on both runtimes. On CoreCLR the cost of sharing is visible directly — two `MethodInfo`s that are `.Equals`-unequal, with different `DeclaringType`s, nonetheless report equal `MethodHandle`s — whereas PawPrint's finer handle keeps handle equality tracking method equality.

**Why we chose this**: exact instantiations are the interpreter's only currency, and answering exactly is what makes the *consumer* right rather than merely convenient. `Delegate.DynamicInvokeImpl` hands the handle to `RuntimeType.GetMethodBase` together with the delegate's exact `RuntimeType` (`Delegate.CoreCLR.cs:82`), and CoreCLR's `GetMethodBase` walks that reflected type's base chain for a type sharing the declaring type's generic definition and then rebinds the handle onto it, via `RuntimeMethodHandle.GetMethodFromCanonical` (`RuntimeType.CoreCLR.cs:1871-1911`). PawPrint hands over the answer that rebind would arrive at, and skips a step it has no shared form to perform. Answering the *open definition* instead would not merely be less exact: it would not run at all. `GetMethodBase` consumes the handle before any invocation, and an open declaring type sends it down the remap branch above, where it reaches `RuntimeMethodHandle.GetMethodFromCanonical` — an InternalCall PawPrint does not implement. So the guest would die there, loudly, and never reach the invoke path.

Reproducing the sharing would mean giving PawPrint a canonical method identity and a remap on every consumer of a method handle — a change to the whole type system in order to make one private field of one InternalCall agree, and one whose only visible effect would be to make two distinct methods answer as one.

**Observable example**: public, and with no delegate in sight.

```csharp
// CoreCLR:  True  — one MethodDesc, List<__Canon>.Add's.
// PawPrint: False — two registry ids, one per exact instantiation.
Console.WriteLine (typeof (List<string>).GetMethod ("Add").MethodHandle
    .Equals (typeof (List<object>).GetMethod ("Add").MethodHandle));

// Both runtimes: False, False, True respectively. Only the handle disagrees.
Console.WriteLine (typeof (List<string>).GetMethod ("Add")
    .Equals (typeof (List<object>).GetMethod ("Add")));
```

**What this costs**: one reachable consequence beyond the comparison itself. The two-argument `MethodBase.GetMethodFromHandle(handle, declaringTypeHandle)` exists to re-attach a canonical handle to an instantiation, and on CoreCLR it accepts `List<string>.Add`'s handle together with `typeof(List<object>).TypeHandle` and answers `List<object>.Add`. That presupposes the sharing. Under PawPrint the handle is already exact, and the call reaches the unimplemented `RuntimeMethodHandle::GetMethodFromCanonical` and fails loudly rather than answering — measured, and the same InternalCall named above. Whoever wants that overload has to decide what rebinding an exact handle onto a different instantiation should mean.

`sourcesPure/DelegateDynamicInvoke.cs` asserts handle distinctness only for pairs CoreCLR shares nothing between — a value-type instantiation against a reference-type one, and two unrelated delegate definitions — and says at the assertion why the reference/reference pair cannot join it. `sourcesImpure/DelegateInvokeHandlePerInstantiation.cs` pins PawPrint's own answer for that pair, which is what keeps this entry from being a claim nothing checks.

**Where this lives in code**: `MethodHandleRegistry`, whose `MethodHandle` keys on a closed `ConcreteTypeHandle` declaring type — every minting path inherits the choice. `NativeDelegate.tryExecute`'s `Delegate.GetInvokeMethod` arm is one such path. The `RuntimeTypeHandle_GetInterfaceMethodImplementation` QCall, behind `Type.GetInterfaceMap`, is another: where CoreCLR answers `CGBase<__Canon>.M` for a class inheriting from `CGBase<string>`, or a value type's unboxing stub, PawPrint answers `CGBase<string>.M` or the value type's own method, and `GetMethodBase` turns either into the same `MethodInfo`.

## A field handle is per-instantiation, so `RuntimeFieldHandle.AcquiresContextFromThis` is always false

The field-handle counterpart of the entry above, and the same absence: PawPrint models no `__Canon` sharing, so a `FieldHandle` names its exact declaring type and nothing about it is approximate.

**CoreCLR**: a `FieldDesc` belongs to an `EEClass`, which is shared between instantiations that canonicalise alike (see the table above), so `List<string>._items` and `List<object>._items` are one `FieldDesc` whose enclosing `MethodTable` is `List<__Canon>` — the *approximate* declaring type, in the runtime's own vocabulary (`FieldDesc::GetApproxEnclosingMethodTable`, field.h:392). `RuntimeFieldHandle::AcquiresContextFromThis` (runtimehandles.cpp:250) reports `pField->IsSharedByGenericInstantiations()`: true for an instance field of such a shared `MethodTable`, meaning the exact declaring type must be recovered from the `this` object. Its two managed callers exist to compensate. `MemberInfoCache.AddField` (RuntimeType.CoreCLR.cs:311) computes `isInherited` by canonical rather than exact comparison when it is true, and `RuntimeType.GetFieldInfo` (RuntimeType.CoreCLR.cs:1988) accepts a caller-supplied declaring type that differs from the handle's own provided the two canonicalise alike.

**PawPrint**: `FieldHandleRegistry` keys a handle on the exact `RuntimeTypeHandleTarget` the guest asked about — a closed instantiation gets `Closed`, the open definition gets `OpenGenericTypeDefinition`, and the two mint distinct ids. `GetApproxDeclaringMethodTable` hands that exact type back, so there is no context to acquire and the FCall answers `false` for every handle. Both callers then take their exact-comparison arm, which is the correct arm for an exact type: `isInherited` agrees with CoreCLR on every field a guest can name, because canonical and exact comparison coincide whenever the declaring type is exact.

**Spec status**: as for method handles above — ECMA-335 gives `RuntimeFieldHandle` no identity semantics beyond III.4.17 `ldtoken`, and `__Canon` is a CoreCLR code-sharing strategy rather than a standard one. The platform documentation for the two-argument `FieldInfo.GetFieldFromHandle` says only that it throws `ArgumentException` when the declaring type "is not compatible with" the handle, and gives the open-definition-for-a-constructed-type case as its example; it does not promise that a *different* constructed type is compatible.

**Why we chose this**: the alternative is to answer the adjacent question "would CoreCLR share this field's description?" — true for an instance field whose declaring instantiation has a reference-type argument — and then also implement `RuntimeTypeHandle::CompareCanonicalHandles`, the FCall both callers reach when the answer is true, so that the two callers can undo the sharing PawPrint never did. That reproduces a code-sharing artefact as if it were a fact about fields, with a canonicalisation rule that has to match the type loader's exactly, in order to make one lenient acceptance agree. Answering about PawPrint's own handle keeps the FCall's contract truthful for its callers, which is what they need to be right.

**Observable example**: the two-argument overload with a *different* reference-type instantiation of the same definition.

```csharp
RuntimeFieldHandle handle = typeof (List<string>).GetField ("_items", BindingFlags.NonPublic | BindingFlags.Instance).FieldHandle;

// CoreCLR:  returns List<object>'s _items — the handle is List<__Canon>'s, which canonicalises like List<object>.
// PawPrint: throws ArgumentException — the handle is List<string>'s, and List<object> is not that type.
FieldInfo.GetFieldFromHandle (handle, typeof (List<object>).TypeHandle);
```

The shapes CoreCLR does not share agree between the runtimes: a value-type instantiation's handle offered a different value-type instantiation (`List<int>`'s for `List<long>`) or the open definition, and a base type's field offered the derived type, all throw `ArgumentException` on both. `sourcesPure/FieldHandleAcquiresContextFromThis.cs` pins those, together with the `isInherited` computation for instance, static, closed-generic and inherited fields reached through their handles.

**Where this lives in code**: `NativeRuntimeFieldHandle.tryExecute`'s `AcquiresContextFromThis` arm; the identity it reports on is `FieldHandle.DeclaringType`.

## A delegate invocation or `calli` that fails before entering its target names no frame for it

**CoreCLR**: when invoking a delegate fails *because of the target itself*, the failure happens
inside the machinery that is preparing to enter that target, so the target is on the stack when the
exception is raised and appears as the top frame of its `StackTrace` and as its `TargetSite`.
Measured on .NET 10 for an abstract target closed over a null receiver: `StackTrace` begins
`at Ab4.M()` and `TargetSite` is `System.String M()`.

The same holds for a `calli` through the entry point `RuntimeMethodHandle.GetFunctionPointer` hands
out for an abstract method: measured on .NET 10, the `BadImageFormatException` trace begins
`at Abs.A()`, above the frame that made the call.

**PawPrint**: the delegate's synthetic `Invoke` frame is popped first and the exception is then
raised into the *caller*, so the trace begins at whatever called `Invoke` and the target is named
nowhere. A `calli` has no synthetic frame to pop, and raises from the `calli` instruction itself,
with the same result. `TargetSite` does not answer wrongly for a different reason: the runtime
raised each of these exceptions, so `ExceptionNative_GetMethodFromStackTrace` refuses to name the
first frame of their traces (`TraceHeadOrigin.RuntimeRaise`), and reading it stops the guest.

**Spec status**: outside ECMA-335, which does not specify stack-trace contents.

**Why we chose this**: the frame ordering is deliberate and is the *other* half of a fidelity
trade. A stub frame still on the stack when the exception is raised lands in the guest's trace as a
`System.Action.Invoke` frame that real .NET never shows, which
`sourcesPure/DelegateCctorFailureTraceHasNoStubFrame.cs` pins the absence of. So the choice is
between one frame too many (the stub) and one too few (the target); popping first picks the latter,
which is the smaller lie because the missing frame is a method that genuinely never ran.

Four failures have this shape: three delegate invocations — a `Reflection.Emit` target that could
not be compiled, an abstract target, and an open delegate over a static abstract interface method,
whose virtual call stub raises `EntryPointNotFoundException` (measured: real .NET's trace begins
`at IStaticAbstract.Describe()`) — and a `calli` through an abstract method's entry point. None has
a frame available to name — the first because PawPrint refused to build the method, the others
because an abstract method has no body to enter. A fourth
failure raised the same way is *not* a divergence: an open virtual delegate invoked with a null
receiver faults in its virtual call stub, and real .NET's `NullReferenceException` trace begins at
the caller too.

**What it would take to close**: push the target's frame anyway and fail in its prologue, which is
what a failed `.cctor` already does. The machinery is `MethodState.PendingTypeInit` and
`ExceptionDispatching.hasNotStarted`: a frame that is on the stack, has executed nothing, and whose
own clauses are therefore out of scope. It cannot be reused as it stands, because `PendingTypeInit`
carries the handle of a type to initialise and `AbstractMachine`'s driver runs that initialiser on
the next step — so a frame parked there for another reason would run a `.cctor` that nothing asked
for. Closing this means generalising that field into a reason DU, which is a change to
`MethodState` and to exception dispatch and so is its own slice; it would fix all four failures at once.

**Observable example**:

```csharp
abstract class A { public abstract string M(); }
var f = (Func<string>)typeof(A).GetMethod("M").CreateDelegate(typeof(Func<string>), null);
try { f(); }
catch (BadImageFormatException e) { Console.WriteLine(e.StackTrace); }
// CoreCLR:  first line is "   at A.M()"
// PawPrint: first line is the caller of Invoke; A.M() appears nowhere.
```

**Where this lives in code**: `AbstractMachine.dispatchDelegateInvoke`, whose `raiseFromPoppedStub`
is the ordering every delegate failure uses, and `UnaryMetadataCallOps.executeCalli`.
`sourcesPure/DelegateToAbstractMethodOverNull.cs`,
`sourcesPure/DelegateBindStaticAbstractInterfaceMethod.cs` and
`sourcesPure/CallThroughAbstractMethodPointer.cs` pin the exceptions themselves, which are faithful;
only the traces are not.

## A `call` or `ldftn` naming an abstract method fails when it is reached

**CoreCLR**: a `call` or `ldftn` whose operand names an abstract method directly is invalid IL, and
the JIT refuses the method holding it: a `BadImageFormatException` with the message
"Bad IL format." (`BFA_BAD_IL`), raised when that method is first compiled. Measured on .NET 10 over
an abstract class's method, an interface's instance method and a static abstract interface method,
for both instructions. Because it happens at compilation, the method runs nothing at all, the
exception arrives even when the instruction is on a path that would never execute, and no handler
inside that method can catch it — the caller's can. The trace's top frame is the method that could
not be compiled. A `constrained.` prefix that resolves a static abstract member to its implementation
is legal and unaffected.

**PawPrint**: raises the same exception, with the same message and HResult, when the instruction
*executes*. So everything the method did before reaching it has happened, a path that never reaches
it runs normally, and a `try` in that method which covers the instruction catches it. The trace's
top frame is the same method, as in CoreCLR.

**Spec status**: ECMA-335 II.15.2 forbids the IL outright: abstract virtual methods "shall be called
only with a callvirt instruction", and "the ldftn instruction shall not be used" to take the address
of one. It does not say what an implementation does with IL that breaks the rule, or when. No
compiler emits it: C# uses `callvirt` for an abstract method and cannot take the address of one
without a `constrained.` receiver.

**Why we chose this**: PawPrint has no compilation step at which to fail, and validating every
`call`'s and `ldftn`'s target when a method is first entered would resolve all of that method's
tokens eagerly, which loads assemblies and types in a different order from the program's own
execution. The exception a well-formed caller observes is the right one either way; only IL that is
already invalid and that also hides the instruction behind control flow, or wraps it in its own
handler, can tell the difference. This is the same timing trade PawPrint makes for a
`DynamicScope` operand the JIT would have rejected.

**Where this lives in code**: `UnaryMetadataCallOps.raiseNamedAbstractMethod`, called from
`executeCall` and `UnaryMetadataTokenOps.executeLdftn`. `TestFabricatedAbstractMethodCall` pins the
exception for each shape, with the instruction first in its method and no handler of its own, where
the two runtimes agree.

## A `newobj` that the JIT refuses fails when it is reached, and one of a non-constructor stops

**CoreCLR**: the JIT refuses a method holding a `newobj` whose token names an abstract method
(`BadImageFormatException`, "Bad IL format.", from `getCallInfo`, as for a `call`), a static method
that is not abstract (`InvalidProgramException`, `BADCODE("newobj on static or abstract method")`),
or an instance constructor of an abstract class (`InvalidOperationException`, "Instances of abstract
classes cannot be created.", from `getNewHelper`), in that order. A value type is allocated without
`getNewHelper`, so a value type flagged abstract constructs. Measured on .NET 10 and 11 over every
method of CoreLib and over an image's own types, from metadata, from a `TypeBuilder`'s emit scope
and from a `DynamicMethod`'s scope. As for an abstract method's `call`, the refusal happens when the
method is compiled, so it runs nothing, the exception arrives even when the instruction is on a path
that would never execute, and no handler inside that method can catch it.

A `newobj` naming an instance method that is not a constructor has no single answer: the JIT
compiles one of a `void` method of a class, which allocates the class and calls the method (measured
on .NET 10 and 11), and crashes the process (SIGSEGV) compiling one of a delegate's `Invoke`, of a
struct's method returning a `ReadOnlySpan<char>`, or of a class's returning a `ValueTask<int>`. A
`void` instance method named `.ctor` without `RTSpecialName` is treated as a constructor: measured on
.NET 10 and 11, a `newobj` of one allocates a class, a struct or a struct flagged abstract and calls
the method, and raises the abstract-class `InvalidOperationException` for an abstract class.

An `[UnsafeAccessor(UnsafeAccessorKind.Constructor)]`'s stub is a `newobj` of the constructor it
binds, and its lookup asks only for a method named `.ctor` that is not static, so it binds such a
method too. Measured on .NET 10 and 11, it then behaves exactly as the `newobj` of it does.

**PawPrint**: raises each of the three exceptions, with the same message, when the instruction
*executes*. It stops the run, naming the method, at a `newobj` of any instance method that is not an
instance constructor (`RTSpecialName` and the name `.ctor`), including one real .NET runs. An
`[UnsafeAccessor(Constructor)]` does not stop at a `.ctor` without `RTSpecialName`: it refuses an
abstract class and constructs anything else, as real .NET does.

**Spec status**: ECMA-335 III.4.21 requires `newobj`'s token to be "a methodref or methoddef that
shall be marked as a constructor", without saying what an implementation does with one that is not,
or when. It lists `System.InvalidOperationException` "if ctor's class is abstract", and does not
except a value type. No compiler emits any of these.

**Why we chose this**: the timing is as for an abstract method's `call`. A non-constructor target is
stopped rather than run because there is no one behaviour of real .NET to copy, and to run it as
CoreCLR does would need the class the token names to be kept apart from the method's declaring
class, which PawPrint does not do.

**Where this lives in code**: `NewobjTarget.classify` in Semantics states the rule;
`UnaryMetadataObjectOps.executeNewobj` asks it once the token or scope entry is bound and raises
through `UnaryMetadataCallOps.raiseCompilationFailure`, and `StackShapeOfMethod` asks it to give a
refused scope entry no stack shape. `TestNewobjTarget` checks the rule over every
combination of its inputs, `TestNewobjTargetOnHost` against the host's JIT over every method of
CoreLib, `TestFabricatedNewobjRefusals` each refusal from metadata with the instruction first in its
method and no handler of its own, where the two runtimes agree, and the stop,
`TypeBuilderNewobjRefusals.cs` the refusals from a `TypeBuilder`'s emit scope, and
`DynamicMethodNewobj.cs` those from a `DynamicMethod`'s scope.
`UnsafeAccessorDispatch` asks `NewobjTarget.refusesAsAbstractClass`, the part of the rule that reads
the declaring type, and `TestFabricatedUnsafeAccessorAbstractConstructor` checks it against the real
runtime over each type's shape, with and without `RTSpecialName`.

## A `box` or `newarr` of a byref-like type fails when it is reached

**CoreCLR**: a byref-like type (a `ref struct`, such as `Span<T>`) cannot live on the heap. The JIT
refuses a method holding a `newarr` of one, raising `TypeLoadException` for the array type, and a
method holding a `box` of one, raising `InvalidProgramException`, unless the instructions after the
box in its basic block test or unbox it at once, in which case it folds the box away
(`impBoxPatternMatch`, importer.cpp): a `brtrue` or `brfalse`; `isinst` and then one of those,
where it decides the cast; `unbox.any` of the boxed type; or `isinst` and `unbox.any`, both of the
boxed type. Roslyn emits the first for a null test of a value whose type parameter
`allows ref struct`. As for an abstract method's `call`, the refusal happens when the method is
compiled, so it runs nothing, the exception arrives even where the instruction is on a path that
would not execute, and no handler inside the method catches it.

Shared generic code sees a type that a type argument names in its canonical form, which the JIT's
comparisons of types decide less often: a box of `Holder<string>` in shared code followed by
`unbox.any` of the same type, or by `isinst object` and a branch, is refused there, but folded where
the JIT inlines the method into a caller that names the type exactly. Whether it inlines is its own
choice, and may change as the method tiers up.

**PawPrint**: raises each exception when the instruction *executes*, as for an abstract method's
`call`, and runs a box it folds as an ordinary box, whose object nothing can reach once the
instructions after it have consumed it. Where the fold turns on whether the JIT inlines the method,
PawPrint stops with an error that says so rather than pick one, unless the JIT may not inline the
method, which leaves only shared code's answer: it is marked `NoInlining` or `NoOptimization`, or its
assembly's `DebuggableAttribute` disables optimisation, as a C# Debug build's does. It stops likewise where the fold turns on what
`compareTypesForCast` answers for the canonical form of a type cast to a generic interface, which
PawPrint does not build. Where an instruction after the box names a byref or `System.Void`, which the
JIT refuses as it resolves that instruction's operand, PawPrint refuses the box with the same
exception.

**Spec status**: ECMA-335 does not mention byref-like types; their rules are CoreCLR's.

**Why we chose this**: as for an abstract method's `call`. Raising at method entry needs a
compilation step that decides which code the JIT compiles, folding the branches on capability
queries, and resolves those instructions' tokens before the method runs, which loads types in a
different order from the program's own execution. The exception a caller observes is the right one
except where the IL hides the instruction behind control flow, or wraps it in a handler of its own
method.

**Where this lives in code**: `UnaryMetadataObjectOps.executeBox`, which asks `BoxPattern` what
follows the box and `JitTypeComparison` what the JIT decides about it, and
`UnaryMetadataArrayOps.executeNewarr`. `TestFabricatedByRefLikeBox` pins each pattern, folded and
refused, with the box reached on every run and no handler of its own, where the two runtimes agree,
and `RefStructNullTest.cs` the null tests Roslyn emits.

## A generic instantiation whose constraints reject it fails when it is reached, and only partly

**CoreCLR**: a method instantiation whose arguments its type parameters' constraints reject raises
`VerificationException` as `InstantiatedMethodDesc::NewInstantiatedMethodDesc` creates it
(genmeth.cpp), and a type instantiation raises `TypeLoadException` as `MethodTable::DoFullyLoad`
completes its load (`SatisfiesClassConstraints`), with messages naming the instantiation in the
runtime's own type-name format. For an instruction's token both happen as the JIT compiles the
method holding it, so, as for an abstract method's `call`, the method runs nothing and no handler
inside it catches the exception. A full load checks every type it brings along too: the type's
parent, its interfaces, its arguments and its value-type fields. The JIT also checks each
instantiation a generic method's instructions spell over its own type variables, with the variables
standing as arguments (`CEEInfo::GetMethodForSecurity`): `M<U>()` in a method whose `U` lacks `M`'s
constraint is refused whatever `U` is instantiated at. Measured on .NET 10 and 11 for `struct`,
`class`, `new()`, an interface constraint and a byref-like argument without `allows ref struct`.

**PawPrint**: checks a method instantiation's constraints wherever it instantiates a method, and an
instruction's declaring type's own constraints at each instruction that names a method (`call`,
`callvirt`, `newobj`, `ldftn`, `ldvirtftn`, `ldtoken`), raising each exception when the instruction
*executes*, with its default message. It does not check what the declaring type's full load brings
along, nor the instantiations of any other instruction's type operand, nor an instantiation spelled
over a type variable against that variable's constraints, so those run where CoreCLR refuses them.
An argument that `ConstraintSatisfaction` cannot decide (an abstract one, for an interface constraint
that declares static abstract methods) stops the run.

**Spec status**: ECMA-335 II.9.11: "Generic parameters can be instantiated only with generic
arguments that are assignable-to (§I.8.7.3) (when boxed) each of the declared constraints and that
satisfy all specified special constraints." It does not say what an implementation does with an
instantiation that breaks the rule, or when; byref-like types and `allows ref struct` are CoreCLR's.

**Why we chose this**: the timing is as for an abstract method's `call`. PawPrint formats no type
name as CoreCLR does, and a synthesised `TypeLoadException` cannot carry its type name, so it raises
each with its default message, as for a byref-like `newarr`. The checks it leaves out need what a
full load brings, and the rule for a type variable, which TypeSystem does not yet decide.

**Where this lives in code**: `MethodConcretisation.concretizeMethodWithAllGenerics` checks a method
instantiation (`TypeLoadRefusal.MethodConstraintsViolated`); `ExecutionConcretization.bindMethodForInstruction`
checks the declaring type (`ConstraintSatisfaction.classConstraints`) before reporting the method's;
`UnaryMetadataIlOpContext.raiseConstraintRefusal` raises either. `TestFabricatedInstantiationConstraints`
pins each rule at each instruction, and parks the instantiations spelled over a type variable.

## A byref or `System.Void` type operand fails when it is reached

**CoreCLR**: every instruction that consumes a type refuses a byref or `System.Void` as its operand,
and so does a `catch` clause: `CEEInfo::resolveToken` raises `InvalidProgramException`, with that
type's default message, for every kind of token but `ldtoken`'s, which accepts both. A pointer is
accepted. Measured on .NET 10 for `isinst`, `castclass`, `box`, `unbox`, `unbox.any`, `newarr`,
`sizeof`, `initobj`, `ldobj`, `stobj`, `cpobj`, `ldelema` with and without `readonly.`, `ldelem`,
`stelem`, `mkrefany`, `refanyval` and `constrained.`, from metadata, and from a `DynamicMethod`'s
scope where a guest can build the operand. As for an abstract method's `call`, the refusal happens
when the method is compiled, even where the instruction is on a path that would not execute.

A member's token is refused for its reference's parent in the same way, once the member is found.
Looking a method up through a value type finds the virtual methods it inherits, so a reference to
`ToString`, `GetHashCode`, `Equals` or `Finalize` through `System.Void` (a TypeRef, or a TypeSpec
spelling `ELEMENT_TYPE_VOID` or `valuetype System.Void`) is refused under `call`, `callvirt`, `ldftn`
and `ldvirtftn`, and accepted by `ldtoken`. Measured on .NET 10, against the same references through
`System.Int32`, which run. A non-virtual inherited method and a constructor are not found through
`System.Void` at all, and raise `MissingMethodException` instead (measured), and neither it nor
anything it inherits declares a field.

**PawPrint**: raises the same exception, with the same message, when the instruction *executes*, or
for a `DynamicMethod`'s `catch` clause when the method is first invoked, as CoreCLR does. A `catch`
clause in metadata naming either is another matter. CoreCLR resolves its type when it compiles the
clause's handler, which it does once it compiles a block of the protected region: refused where that
block is reachable, even behind a branch on a local, and compiled where nothing reaches it or a
folded branch on a literal skips it (measured). PawPrint resolves the type only during exception
dispatch, and has no compile step to raise the refusal from, so it stops the run when it enters such
a method instead, where CoreCLR surely compiles the protected block and, not modelling the JIT's
folding, also where it only may. A clause naming `System.Void` through an assembly not yet loaded is
not noticed, since telling would mean loading it. `cpobj`, `mkrefany` and `refanyval` are not implemented
at all.

**Spec status**: ECMA-335 forbids some of these uses outright: a managed pointer as an array's
element type or boxed (§I.8.2.1.1), a box of `System.Void` (§I.8.2.4), and any location or value of
type `System.Void` (§I.8.7). It does not say what an implementation does with IL that breaks those
rules, or when, and says nothing of `isinst` or `sizeof` of either. No compiler emits either.

**Why we chose this**: as for an abstract method's `call`.

**Where this lives in code**: `TypeOperand.refusal`, asked by each type-consuming op through
`UnaryMetadataIlOpContext.refuseTypeOperand`, by `DynamicMethodExecution.prepare` for a `catch`
clause, and by `UnaryMetadataObjectOps.executeBox` of an instruction after a byref-like box; and
`TypeOperand.ofTypeToken`, asked of a MemberRef's parent by `IlMachineMemberResolution.resolveMember`,
which answers `MemberReferenceResolution.RefusedParent` for each instruction to raise; and
`CatchClauseRefusal.check`, which `MethodState.Empty` asks of each frame it makes, for a metadata
`catch` clause. The escape analysis asks `TypeOperand.ofTypeToken` of each token that binds
(`EscapeAnalysis.resolutionRefusal`), `catch` clauses' included, whether or not the JIT compiles the
clause's protected block, and reports the refusal where the method is called.
`TestFabricatedTypeOperandRefusal` pins each instruction over metadata,
`DynamicMethodTypeToken.cs` over a `DynamicScope` (and `DynamicMethodArrayElementToken.cs` `ldelem`
and `stelem` there), and `TestFabricatedVoidParentMemberReference`
each method instruction over a parent of `System.Void`, each with the instruction reached on every
run and no handler of its own, where the two runtimes agree. `TestFabricatedCatchClauseRefusal`
pins where PawPrint stops over a metadata `catch` clause against where the real runtime refuses.
`TestEscapeAnalysis` holds the analysis to the real runtime over each of those, and over `catch`
clauses.

## A field reference that binds nothing throws when it is reached

**CoreCLR**: a field instruction (`ldfld`, `ldflda`, `stfld`, `ldsfld`, `ldsflda`, `stsfld`) or an
`ldtoken` whose operand is a field MemberRef binds it with `MemberLoader::GetDescFromMemberRef` when
the JIT compiles the method holding it. A reference that names no field throws
`MissingFieldException`, and one whose parent cannot be loaded throws `TypeLoadException`. So, as for
an abstract `call`, the method runs nothing, the exception arrives even when the instruction is on a
path that would never execute, and only the caller's handlers can catch it.

**PawPrint**: binds the reference, and throws the same exception with the same message (and, for
`TypeLoadException`, the same `TypeName`, assembly name and resource id), when the instruction
*executes*. Everything the method did before reaching it has happened, a path that never reaches it
runs normally, and a `try` in that method which covers the instruction catches it.

It answers only where it can vouch for every type the parent's load reaches: CoreLib's own types,
combined so that no load failure but a missing type can arise (`ParentLoadVouching`). CoreCLR's loader
fails for many other reasons, and binding throws whichever comes first, so for any other parent
PawPrint refuses to run on rather than guess the exception.

**Spec status**: ECMA-335 II.22.25 requires a MemberRef to name a member of its parent, but a
reference that was valid when its assembly was compiled stops being valid when the assembly
declaring the field is replaced by a version without it. This is not invalid IL, so unlike the
abstract `call` case a well-formed program run against a mismatched dependency can tell the
difference. The spec says nothing about when the failure surfaces.

**Why we chose this**: the same trade as for an abstract `call`: PawPrint has no compilation step, and
binding every field reference of a method when it is first entered would load assemblies and types
in a different order from the program's own execution. Closing it means binding them at method
entry anyway, and accepting that order.

**Where this lives in code**: `MemberReferenceInstantiation.resolveMemberWithGenerics` decides the
binding (`FieldReferenceBinding`), and `UnaryMetadataFieldOps.throwBindingFailure` raises it, from
each field op and from `UnaryMetadataTokenOps.executeLdtoken`. `TestFabricatedFieldReference` pins
each shape with the instruction first in its method and no handler of its own, where the two
runtimes agree.

## Simulated time advances per retired instruction

**CoreCLR**: time is what the OS says it is. `Environment.TickCount64`, `Stopwatch` and
`DateTime.UtcNow` read the kernel's clocks, which advance with the wall regardless of how much
code the process runs. `Thread.Sleep(n)` blocks against an absolute deadline computed from
`CLOCK_MONOTONIC` (`GetAbsoluteTimeout(..., fPreferMonotonicClock: TRUE)` in
`pal/src/synchmgr/synchmanager.cpp`), and the OS wakes the thread some time at or after it —
in practice noticeably after, since the sleep is quantised to the platform's timer granularity.

**PawPrint**: the virtual clock advances `KernelConfig.InstructionCostTicks` — one 100 ns tick
by default — for each IL instruction any thread retires, and by nothing else. A thread that is
blocked, and a process in which nothing is runnable, experience no time at all except via the
driver's jump to the next outstanding deadline. A `Thread.Sleep` wakes at *exactly* its
deadline, never later.

**Spec status**: outside ECMA-335, which says nothing about clocks. The .NET contract for
`Thread.Sleep` is one-sided — "at least this long" — so waking exactly at the deadline is
conformant. It is simply the most optimistic instant the contract permits, where a real
scheduler is routinely far from it.

**Why we chose this**: determinism is the whole point, and a clock that a replay can reproduce
cannot be read from the host. Deriving time from retired instructions makes it a pure function
of the execution, which is what lets a recorded trace replay bit-for-bit.

The *rate* is a calibration, and the quantity it calibrates is the ratio between the shortest
sleep a guest can express (1 ms) and the cost of one instruction — because that ratio decides
whether the BCL's spin-then-sleep backoff does anything. Until #844 the ratio was 1:1, and
`Thread.Sleep(1)` parked its caller for *zero* scheduling decisions: measured on that issue's
repro, 81,886 parks and not one tick out of 800,000 at which any thread was observably
asleep. One tick per instruction — a self-consistent 10 MIPS machine — puts the ratio at
10,000:1, at which sleeping costs the sleeper a realistic share of the machine.

Two consequences worth knowing. A guest that busy-polls a clock while another thread is
runnable pays 10,000 interpreted instructions per simulated millisecond, and the driver's
jump-to-deadline shortcut cannot help, because the poller is runnable. And relative timings
between code paths are not modelled at all: every instruction costs the same, so a `call` and
a `nop` take equally long.

**Observable example**:

```csharp
// CoreCLR:  prints a number that is large and varies between runs; on Windows, a Sleep(1)
//           typically takes ~15ms, so this is nowhere near 1.
// PawPrint: prints exactly 1, every run, on every machine.
long before = Environment.TickCount64;
Thread.Sleep(1);
Console.WriteLine(Environment.TickCount64 - before);
```

**Where this lives in code**: `EmulatedKernel.VirtualClockTicks` is the clock, a view in
100 ns ticks of the kernel's `UnixMachineState.NanosecondsSinceBoot`, and
`EmulatedKernel.InstructionCostTicks` the rate; `Program.stepPrepared` is its only writer, via
the validating `EmulatedKernel.withVirtualClockTicks`. The three shim entry points the guest
sees are `systemTimeAsTicks`, `monotonicTimestampNanos` and `lowResolutionTimestampMs` in
`Native/ClockPal.fs`, each reading the kernel's `UnixClock.clockGettime` for the clock the real
shim reads on the simulated flavour. `TestSchedulerSleepFairness` pins that a sleeping thread
is observably asleep.

## The runtime's own threads have all started before `Main` runs

**CoreCLR**: once `Main` returns, `ThreadStore::WaitForOtherThreads` waits for
`ThreadStore::m_TerminationEvent`. `ThreadStore::CheckForEEShutdown` sets that event at the
first moment `OtherThreadsComplete` finds no foreground thread alive, and nothing resets it, so
it can be set while `Main` is still running: if `Main` makes itself background at such a moment,
a foreground thread it starts afterwards is not waited for. `OtherThreadsComplete` counts the
runtime's own threads as well as the program's, and two of them start asynchronously:

* the finalizer thread is foreground from its creation until it calls `SetBackground(TRUE)` in
  `FinalizerThread::FinalizerThreadStart`, and on Unix startup does not wait for it to get
  there (`EEStartupHelper` calls `WaitForFinalizerThreadStart` only on Windows);
* the tiered compilation worker, created background, still counts through
  `m_PendingThreadCount` from `Thread::CreateNewThread` until it reaches
  `ThreadStore::TransferStartedThread`.

If either is still in that state when `Main` goes background, the event is not set then. When
that thread leaves it, it runs the check again (`Thread::SetBackground` and
`ThreadStore::TransferStartedThread` both call `CheckForEEShutdown`), and the event is set
unless the program's worker has been started in the meantime. If it has, the event is never set,
and the process waits for the worker for ever. Which happens depends on how the OS schedules the
runtime's threads against `Main`.

**PawPrint**: has no threads of its own, so the guest's threads are the only ones the check
counts, and it answers as CoreCLR does when its own threads have started before `Main` runs:
the worker is abandoned and the process exits with `Main`'s exit code.

**Spec status**: outside ECMA-335. Both outcomes are CoreCLR's own; neither is a bug in it.

**Why we chose this**: it is what real .NET does unless its threads are starved. Measured on
real .NET 10, macOS arm64, with the observable example below: every one of 200 runs exited 3,
16 at a time beside 14 busy loops, while 4 of another 200 such runs hung; delaying the start of
the finalizer thread, or of the tiered compilation worker, by a second (an interposed
`pthread_create`) made each of 20 runs hang. The other lawful answer, in which a runtime thread has
not started when `Main` goes background, needs PawPrint to model threads it does not have and a
moment at which they start, and any such moment would be arbitrary.

**Observable example**:

```csharp
// CoreCLR:  almost always exits 3; sometimes, under CPU contention, never exits.
// PawPrint: exits 3, every run.
static int Main()
{
    Thread.CurrentThread.IsBackground = true;
    new Thread(() => Thread.Sleep(Timeout.Infinite)).Start();
    return 3;
}
```

**Where this lives in code**: `RunningProgram.afterStep` latches `shutdownSignalled`, PawPrint's
`m_TerminationEvent`, from the guest's thread table alone. `TestForegroundThreadsAtExit` pins
this answer; it is not a differential case in `sourcesPure`, because real .NET does not decide
it.

## A rendered stack trace names no source file or line

**CoreCLR**: `Exception.StackTrace` renders through `new StackTrace(this, fNeedFileInfo: true)`.
`StackTrace_GetStackFramesInternal` reports each frame's MethodDef token and where its module is
loaded, and `StackFrameHelper.InitializeSourceInfo` asks `System.Diagnostics.StackTraceSymbols` to
map each frame with a non-zero token to a source position through the module's portable PDB
(`StackFrameHelper.cs:115-122`). `StackTrace.ToString` then appends ` in {file}:line {n}` to every
frame it found a position for (`StackTrace.cs:339-345`).

**PawPrint**: the QCall reports token 0 for every frame, which `InitializeSourceInfo` reads as "no
source information to look up", so no frame carries a file or line, and a trace reads as real
.NET's does for a module without symbols.

**Spec status**: Outside ECMA-335, which says nothing about stack-trace text or symbols.

**Why we chose this**: a non-zero token obliges the QCall to name the module's loaded image and its
PDB, and PawPrint has no loaded PE image to name and does not read PDBs on the guest's behalf.
`Native/NativeStackTrace.fs`'s design (`docs/plans/2026-08-21-stacktrace-getstackframesinternal.md`,
D2) has the detail.

**Observable example**: a guest compiled with a portable PDB beside it, reading `e.StackTrace`,
sees `at Program.Main() in /src/Program.cs:line 12` on CoreCLR and `at Program.Main()` on PawPrint.
The guests that read traces therefore compare substrings, never whole traces.

**Where this lives in code**: `NativeStackTrace.tryExecuteQCall`, the `rgiMethodToken` array.

## A captured stack frame has no native offset

**CoreCLR**: `StackFrame.GetNativeOffset()` answers the byte offset of the frame's return address
within the JITted machine code of its method — a real quantity, and `StackTrace_GetStackFramesInternal`
fills `StackFrameHelper.rgiOffset` with it for every captured frame (`debugdebugger.cpp:461-463`).
Measured on .NET 10, a three-frame capture reported 136, 52 and 96.

**PawPrint**: there is no machine code, so there is no such offset, and every frame reports
`StackFrame.OFFSET_UNKNOWN` (`-1`, `StackFrame.cs:133`) instead. `StackFrame.ToString()` renders that
as the literal `<offset unknown>` (`StackFrame.cs:241-243`) where real .NET prints a number, so the
divergence is visible in text as well as through the accessor.

**Spec status**: Outside ECMA-335, which has no notion of a native code offset.

**Why we chose this**: the alternatives were `0` and the frame's IL offset. `-1` is CoreLib's own
word for "this offset is not known", so a guest that checks for it — as `StackFrame.ToString` does
— takes the branch written for exactly this situation. Reporting the IL offset instead would answer
a different question from the one asked, and would be indistinguishable from a real native offset
to a guest that only reads the number; the IL offset is separately and faithfully available through
`GetILOffset()`. Nothing in the common rendering path depends on this: `StackTrace.ToString` reads
only `GetILOffset()` (`StackTrace.cs:335`).

**A related case in the same handler**: a frame whose method has *no IL body* — an InternalCall,
QCall or P/Invoke — reports `OFFSET_UNKNOWN` for its **IL** offset too, because it has no IL to be
at an offset within. That matches CoreCLR, which distinguishes the two ways an IL offset can be
missing (`InitPass2`, `debugdebugger.cpp:1543-1607`): a valid jitted method whose debug info yields
no mapping reports `0`, but a frame with no managed code information at all falls through to
`(DWORD)-1`. PawPrint keeps frames for such methods (a real trace does name them), and a
`MethodState` for one carries the synthetic program counter `0`, so reporting that would present a
placeholder as a position in the first instruction. Not academic: the innermost frame of every
current-thread capture is the P/Invoke stub of this very QCall.

**Where this lives in code**: `NativeStackTrace.tryExecuteQCall`, the `rgiOffset` and `rgiILOffset`
arrays.

## A trace has a frame for every call that optimised code inlines or tail-calls

**CoreCLR**: the framework's methods run as ReadyToRun code compiled with optimisation, which
inlines some callees and turns some calls in tail position into tail calls. Either leaves the callee
with no frame of its own, so a trace through such code has fewer frames than the IL calls. Measured
on .NET 11 RC3, with the guests of stage 4 of `docs/plans/2026-11-11-runtime-async.md`:

* An exception resumed from a task has one frame of `RuntimeAsyncTaskContinuation.GetResult`, the
  static one, where the instance `GetResult` that calls it through a function pointer has none.
* An exception through `SyncTextWriter.Flush` has no frame of `StreamWriter.Flush()`, which calls
  `Flush(bool, bool)` last.

With `DOTNET_ReadyToRun=0`, so that the JIT's first tier compiles these methods, both frames are
there, and the guests' frames name PawPrint's methods, one for one. Decision 20 of the plan names two more
cases, both of runtime async. An async version that does not tail-await is inlined into its caller
by the optimising tier (measured). The wrapped `ret`'s call of `TransparentAwait` is a real tail call
when the JIT optimises fully, so an exception from a task already faulted is thrown with no frame of
the async version beneath it (read, not measured).

**PawPrint**: every call has a frame, as the JIT's first tier gives it.

**Spec status**: Outside ECMA-335, which says nothing about stack-trace contents.

**Why we chose this**: which calls optimised code inlines or tail-calls is the JIT's decision,
made from heuristics, from the version bubble the precompiler saw, and from the tier a method has
reached, none of which PawPrint models. The first tier's answer is the one CoreCLR gives for code it
has not optimised, and it is the same on every run.

**Observable example**: the frames of `new StackTrace(e, false)` for an exception that resumed a
runtime-async method from a faulted task have one more `RuntimeAsyncTaskContinuation.GetResult` than
real .NET's. The formatted trace is the same on both, since `[StackTraceHidden]` hides both
`GetResult`s.

A second, measured on .NET 10 and 11: the trace of the `InvalidProgramException` that a
restricted-skip-visibility `DynamicMethod`'s `CreateDelegate` raises for a `catch` clause naming an
open generic type. Real .NET's begins `DynamicMethod.CreateDelegate(Type, Object)`, then the caller.
PawPrint's begins `RuntimeHelpers.CompileMethod(RuntimeMethodHandleInternal)`,
`DynamicMethod.CreateDelegate(Type, Object)`, `DynamicMethod.CreateDelegate(Type)`, then the caller:
optimised CoreLib leaves the QCall's `LibraryImport` wrapper and the one-argument overload without a
frame. Neither is hidden, so the formatted traces differ too.

**Where this lives in code**: nowhere in particular: PawPrint does not inline or tail-call.
`sourcesPure/RuntimeAsync*.cs` compare their traces with real .NET 11's less the awaiter's frames,
and `RuntimeAsyncSynchronizedAsyncVersion.cs` less `StreamWriter.Flush()`'s.
`sourcesImpure/DynamicMethodCompiledAtCreateDelegate.cs` checks only what the two traces of the
second example share: a `DynamicMethod.CreateDelegate` frame, and no frame of the dynamic method.

## A frame of an optimisable method is reported at its instruction, not where its statement begins

**CoreCLR**: a frame's IL offset is read back from the debug information the JIT records, which
maps native code to the IL offsets at a set of boundaries. For a method whose module allows JIT
optimisation, which is every framework assembly and every assembly built in Release, the VM asks
for stack-empty and call-site boundaries only (`Debugger::getBoundaries`, `debugger.cpp:3199-3207`),
and the JIT marks a call-site boundary after a call that returns nothing, not at the call itself
(`importer.cpp:6648-6670`). So a frame is reported at the last of those at or before the instruction
it was at: usually where its statement begins. Measured on .NET 11 RC3, both precompiled and with
`DOTNET_ReadyToRun=0`:

| Frame | Instruction | CoreCLR reports |
|---|---|---|
| `ExceptionDispatchInfo.Throw()` | `throw` at IL_0017 | IL_0011 |
| `TaskAwaiter.ThrowForNonSuccess` | `callvirt Throw` at IL_003E | IL_0037 |
| `TaskAwaiter.ValidateEnd` | `call HandleNonSuccessAndDebuggerNotification` at IL_000A | IL_0008 |

A frame resumed from a continuation is reported at its `call Await` when the JIT's first tier
compiled it. Precompiled, some are reported earlier: `XmlTextReaderImpl.ParseXmlDeclarationAsync`,
suspended at its `call Await` at IL_026F, is reported at IL_024F. A method whose assembly disables
optimisation, as a Debug build's `DebuggableAttribute` does, is reported at the instruction, as
PawPrint reports it.

**PawPrint**: the innermost frame is reported at the instruction it was executing, and each other
frame at its call.

**Spec status**: Outside ECMA-335, which says nothing about stack-trace contents.

**Why we chose this**: deferred work. The stack-empty boundaries are a property of the IL, which
PawPrint could compute; doing so needs the rest of the JIT's rule (which other places it marks, and
how a module's optimisation setting is decided) established first, and the precompiled resumption
offsets are a property of the precompiler's code that PawPrint does not have.

**Observable example**: `new StackTrace(e, false).GetFrame(i).GetILOffset()` for a framework frame
the exception passed through. Formatted traces show no IL offsets without source information.

**Where this lives in code**: `StackFrameCapture.ofThread`, and the frames `ExceptionDispatching`
accumulates.

## A runtime-async method's async variant has no virtual slot of its own

**CoreCLR**: on .NET 11 a virtual method that returns a `Task` or a `ValueTask` has two slots, the
second for its async variant, straight after the first. Measured on .NET 11 RC1:
`abstract Task<int> V(); virtual Task W(); void N()` in a class take slots 4, 6 and 9, and
`GetNumVirtuals` is 8.

**PawPrint**: a variant has no slot. Dispatch finds the implementation of a variant as the variant
of the implementation of its ordinary sibling, so the slot numbers on .NET 11 are those of a table
without variants, as on .NET 10.

**Spec status**: Outside ECMA-335, which has no notion of slot numbers or of async variants.

**Why we chose this**: decision 19 of `docs/plans/2026-11-11-runtime-async.md`. Reflection cannot
name a variant's slot (`RuntimeTypeHandle.GetMethodAt` answers null for it), and every managed
reader of a slot number uses it only to index the same table, so a table of variants would change
nothing a program does except through these numbers.

**Observable example**: `RuntimeMethodHandle.GetSlot` and `RuntimeTypeHandle.GetNumVirtuals`,
reached by reflecting over CoreLib's internals. `RuntimeTypeHandle.GetNumVirtualsAndStaticVirtuals`
and `RuntimeTypeHandle.GetMethodAt`, reached the same way, show it too. Measured on .NET 11.0.0-rc.3,
`interface ITask { Task<int> A(); int B(); ValueTask C(); static abstract Task S(); static abstract
int T(); }` has a count of 8, and `GetMethodAt` answers `A`, null, `B`, `C`, null, `S`, null, `T`;
PawPrint answers 5 and `A`, `B`, `C`, `S`, `T`, and never a null handle. `Type.GetInterfaceMap`, the
only caller of the count in CoreLib, returns the same map on both, because it skips null handles.

**Where this lives in code**: `ConcreteVirtualDispatch` and `StaticVirtualDispatch` take the step
from a variant to its ordinary sibling (`AsyncVariantDispatch`); `MethodTableLayout` lays out
ordinary methods alone.

## An unhandled exception is reported after its cleanup runs, not before

**CoreCLR**: when the first pass of exception dispatch finds no handler on the thread, the runtime
reports the exception *immediately* — the `Unhandled exception.` banner and the complete stack
trace go to stderr — and only then does the second pass unwind, running every `finally` and
`fault` clause between the throw point and the base of the stack. Measured on .NET 10: the banner
appears first, then each cleanup clause in innermost-first order, then the process aborts (exit
134). A clause that calls `Environment.Exit` during that unwind wins, and the process exits with
its code rather than aborting.

**PawPrint**: the same cleanup runs, in the same order, with the same complete trace visible to it
— but nothing is reported until the unwind has finished, because the report *is* the terminating
`ExceptionUnhandled` outcome the second pass returns when it reaches the outermost frame. So a
guest that writes to stderr from such a `finally` sees its output ordered before the report rather
than after it.

**Spec status**: Outside ECMA-335, which specifies neither the report nor its timing.

**Why we chose this**: PawPrint has no equivalent of CoreCLR's out-of-band report. Termination is
a value returned up the interpreter loop, and the host decides what to print; emitting a report
mid-unwind would mean either giving the dispatcher a side channel to stderr — the one thing the
`ExecutionResult` design exists to avoid — or returning a terminating outcome while guest code is
still to run, which no caller could act on. The facts a guest can *observe* are unaffected: the
trace it reads inside the clause is the completed one either way, and the exit code agrees.

**Observable example**:

```csharp
static void Cleaner()
{
    try { throw new NotSupportedException(); }
    finally { Console.Error.WriteLine("cleanup"); }
}

// CoreCLR:  Unhandled exception. System.NotSupportedException ... then "cleanup"
// PawPrint: "cleanup", then the host's report
```

**Where this lives in code**: `ExceptionDispatching.secondPass`, whose `NoHandler` arm returns
`ExceptionDispatchResult.ExceptionUnhandled` once it reaches a frame with no caller.
`sourcesPure/UnhandledExceptionRunsFinally.cs` pins the parts both runtimes agree on: that the
clause runs at all, that the trace it reads names every frame including `Main`'s, and that an
`Environment.Exit` from inside it decides the exit code.

## `GC.AllocateUninitializedArray` returns a zeroed array

**CoreCLR**: `GC.AllocateUninitializedArray<T>(int, bool)` passes `GC_ALLOC_ZEROING_OPTIONAL` to
`GCInterface_AllocateNewArray`, which lets `AllocateSzArray` hand back memory that still holds
whatever the previous occupant of that heap range left behind. The whole point of the API is to
skip the zeroing pass, and for a large enough unpinned array of a reference-free `T` it really
does skip it, so a read before a write yields arbitrary bytes.

**PawPrint**: Always zeroed, exactly as `GC.AllocateArray<T>` is. A read before a write yields
`default(T)`.

**Spec status**: Compliant with the API's own contract, which states the contents are
unspecified. The flag *permits* the runtime to skip zeroing; it does not require it, and a
runtime that always zeroes is a legal implementation (the NativeAOT path already skips the
`GC_ALLOC_ZEROING_OPTIONAL` request entirely for reference-containing types).

**Why we chose this**: It is the only content PawPrint can produce. `IlMachineState.allocateArray`
fills each element from a `CliType` template, and the heap model has no representation for unset
storage — a cell either holds a value or does not exist. Modelling "uninitialized" would mean
adding a poison state to the heap and teaching every reader about it, which is a change to the
memory model rather than to this QCall. It is also the deterministic answer, which is the
project's headline goal: real garbage varies per run, so a PawPrint that reproduced it would not
be reproducible.

**Observable example**:

```csharp
byte[] a = GC.AllocateUninitializedArray<byte>(2048);
// CoreCLR:  a[0] is arbitrary.
// PawPrint: a[0] is 0.
```

**Where this lives in code**: `NativeGc.tryExecuteQCall` handles `GCInterface_AllocateNewArray`
and documents the flag handling; `sourcesPure/GcAllocateArray.cs` covers the API while
deliberately never reading an uninitialized element before writing it.

## An unwritten byte of `localloc` or `malloc` memory reads as `0xCD`

**CoreCLR**: `localloc` in a method without the `localsinit` flag (all of CoreLib, which is
compiled `[module: SkipLocalsInit]`, and any C# method marked `[SkipLocalsInit]`) hands back stack
memory that still holds whatever an earlier frame left there. `malloc` (`SystemNative_Malloc`,
`NativeMemory.Alloc`, `Marshal.AllocHGlobal`) does the same with heap memory. Reading such a byte
before writing it is legal unverifiable code, and yields arbitrary bytes that vary between runs.

**PawPrint**: Every unwritten byte of such a block reads as `0xCD`
(`MemoryBlockInitialization.unwrittenByte`). Memory that is zeroed on CoreCLR (a `localloc` under
`localsinit`, `calloc`) still reads as zero.

**Spec status**: Compliant. ECMA-335 leaves the contents of memory from `localloc` unspecified
unless the method's `localsinit` flag is set, and `0xCD` is one possible content.

**Why we chose this**: CoreLib reads such memory in code that is correct whatever it holds, and
refusing the read stops a correct program. The `LibraryImport` stub behind
`RuntimeAssembly.GetTypeCore` loads each slot of its `stackalloc` pointer buffer before
overwriting it, so every nested type-name lookup (`Type.GetType("Outer+Inner")`, a `System.Type`
attribute argument naming a nested type, formatting a stack trace through a state machine on .NET
10) reads it. `MethodBaseInvoker`'s five-argument constructor path branches on an unwritten
`stackalloc bool[]` and is correct on either branch. A fixed value rather than real garbage keeps the
run deterministic. It is not zero, so a guest that works only because memory happened to be zero is
not rescued, and the `localsinit` flag stays observable. Its high bit is set, so a length or index
read from it is negative and fails fast. As a pointer it lies outside the range of addresses
PawPrint gives native blocks (`NativeAddressSpace`), so it addresses nothing and a dereference still
stops. And it is easy to recognise in a trace.

Because a fixed value is always the same, a garbage `bool` is always `true`, and code that branches
on unwritten memory only ever takes one of its branches.

**Observable example**:

```csharp
[SkipLocalsInit]
static unsafe int ReadUnwritten()
{
    int* p = stackalloc int[1];
    return *p;
}
// CoreCLR:  arbitrary, often 0.
// PawPrint: unchecked((int)0xCDCDCDCD).
```

**Where this lives in code**: `MemoryBlockInitialization.unwrittenByte` in `MemoryPools.fs`;
`NullaryIlOp.fs`'s `Localloc` arm chooses the initialisation from the method's `localsinit` flag.
`TestStackMemoryPool.fs` and `TestMemoryPoolFill.fs` pin the law, and
`sourcesImpure/DynamicMethodInitLocals.cs` relies on the two initialisations differing.

## A negative-length `newarr` always reports the `AllocateSzArray` message

**CoreCLR**: `newarr` with a negative length raises `OverflowException` either way, but with one
of two different messages, chosen by which allocation helper the JIT emitted for the element
type. `CEEInfo::getNewArrHelperStatic` (`vm/jitinterface.cpp:5752-5806`) picks
`CORINFO_HELP_NEWARR_1_PTR` when the element is exactly pointer-sized and
`CORINFO_HELP_NEWARR_1_VC` otherwise. The pointer helper's slow path is
`RhpGcAlloc(MethodTable*, GC_ALLOC_FLAGS, uintptr_t numElements, …)`
(`vm/gchelpers.cpp:58-100`), where `numElements` is *unsigned*: the `numElements < 0` test there
is dead, and a negative length instead trips `numElements > INT_MAX`, which throws
`EEMessageException(kOverflowException, IDS_EE_ARRAY_DIMENSIONS_EXCEEDED)` — "Array dimensions
exceeded supported range.". Every other element type reaches `AllocateSzArray`'s bare
`COMPlusThrow(kOverflowException)` (`vm/gchelpers.cpp:637-638`) and so carries the parameterless
constructor's own message.

**PawPrint**: Always the `AllocateSzArray` message, for every element type.

**Spec status**: Compliant. ECMA-335 III.4.13 says only that `OverflowException` is thrown when
`numElems` is negative; it says nothing about the message, and both runtimes agree on the type.

**Why we chose this**: The CoreCLR split is not a property of the program, it is a property of
the code the JIT happened to emit. It moves with the target pointer size (on a 32-bit target
`int[]` would be the pointer-sized case), and `getNewArrHelperStatic` also falls back to the
slow helper whenever `LoggingOn(LF_GCALLOC, …)` or `TrackAllocationsEnabled()` — so the message
can change with ETW state at run time, for a fixed program on a fixed machine. PawPrint has no
JIT and no notion of a selected allocation helper, so there is nothing here to be faithful to.
Reproducing the split would mean hard-coding a rule about a compilation strategy PawPrint does
not have.

The `> MaxArrayLength()` rejection is *not* affected: it is raised inside `AllocateSzArray`
itself on every helper path, so `OutOfMemoryException` with "Array dimensions exceeded supported
range." is uniform upstream and PawPrint reproduces it exactly.

**Observable example**:

```csharp
static int Neg() => -1;

try { var a = new int[Neg()]; }    catch (OverflowException e) { Console.WriteLine(e.Message); }
try { var a = new string[Neg()]; } catch (OverflowException e) { Console.WriteLine(e.Message); }

// CoreCLR (64-bit):  Arithmetic operation resulted in an overflow.
//                    Array dimensions exceeded supported range.
// PawPrint:          Arithmetic operation resulted in an overflow.
//                    Arithmetic operation resulted in an overflow.
```

**Where this lives in code**: `SzArrayAllocation.faultFor` chooses the fault and message
for both routes into a single-dimensional allocation (`UnaryMetadataArrayOps.executeNewarr` and
`NativeGc`'s `GCInterface_AllocateNewArray`). `sourcesPure/NewarrLengthValidation.cs` asserts the
exception *type* differentially across element types on both sides of the split, and
`sourcesImpure/NewarrNegativeLengthMessage.cs` pins PawPrint's choice of message for the case
where CoreCLR would have used the other one.

## A narrow auto-layout `[InlineArray(N)]` runs instead of failing to compile

**CoreCLR**: `[StructLayout(LayoutKind.Auto)] [InlineArray(N)] struct` gets its alignment from
`MethodTable::GetFieldAlignmentRequirement` (`vm/methodtable.cpp:8853`). An auto-layout type has
no layout metadata, so that reads the *class*: the custom field alignment if one was recorded, and
otherwise `min(GetNumInstanceFieldBytes(), TARGET_POINTER_SIZE)`. The recording test is
`minAlign != min(elementSize, TARGET_POINTER_SIZE)` (`vm/methodtablebuilder.cpp:8598`) and runs
*before* the repeat count is applied, while the fallback reads the size *after* it — so a type
whose element needs no custom alignment and whose multiplied size is below the pointer size and is
not a power of two ends up with a non-power-of-two alignment. Three `byte`s give 3; three `short`s
give 6. The type loads: this is a computed alignment, not a rejection. The JIT then refuses to
compile any method that mentions it, and the program dies with
`InvalidProgramException: The metadata is corrupt.` before reaching `Main`.

**PawPrint**: Computes the same alignment, and runs the program.

**Spec status**: Neither behaviour is specified. ECMA-335 says nothing about `[InlineArray]`, which
is a .NET 8 runtime feature; and a runtime that cannot execute a type it agreed to load is a bug
rather than a contract. Reported upstream behaviour, not a documented one.

**Why we chose this**: PawPrint has no JIT, so there is no component that could refuse the program
— the refusal is not a property of the type or of the layout algorithm, it is a property of a
compilation step PawPrint does not perform. The alternative would be to reject such a type at
layout time, which would mean refusing a type CoreCLR loads on the strength of a guess about what
a JIT we do not have would have done with it. Every *observable size* here matches CoreCLR; what
differs is only whether the program starts.

**Observable example**:

```csharp
[StructLayout(LayoutKind.Auto)] [InlineArray(3)] struct ThreeBytes { private byte _item; }

Console.WriteLine(Unsafe.SizeOf<ThreeBytes>());

// CoreCLR:  System.InvalidProgramException: The metadata is corrupt.
// PawPrint: 3
```

Note the neighbours that are *not* affected, which is what makes this narrow: `[InlineArray(2)]`
over `byte` is 2 bytes and 2-aligned, and anything reaching 8 bytes or more is capped at the
pointer size. Only a total of 3, 5, 6 or 7 bytes can trip it, and only on the auto route — a
sequential type has layout metadata, so `GetFieldAlignmentRequirement` never reaches the fallback.

**Where this lives in code**: `CliValueType.InlineArraySize` in `CliType.fs` transcribes both
halves of the rule. `TestInlineArrayLayout.unrunnableCases` holds the two shapes the differential
sweep therefore cannot check, and asserts that the host runtime still refuses them — so a runtime
that fixed the upstream bug would fail that test rather than leave a stale carve-out in place.

## `[UnmanagedCallersOnly]` declarations and unmanaged call sites are not validated

**CoreCLR**: `COMDelegate::ThrowIfInvalidUnmanagedCallersOnlyUsage` (`vm/comdelegate.cpp:2029-2051`)
validates the *declaration* before the reverse-P/Invoke prologue is ever installed, and throws a
**catchable** `InvalidProgramException` for each way it can be wrong: a non-static method
(`InvalidProgram_NonStaticMethod`), a generic one (`InvalidProgram_GenericMethod`), and one whose
signature is not blittable (`InvalidProgram_NonBlittableTypes`). Only a *valid* declaration goes on
to get the prologue whose failed transition is the uncatchable
`EEPOLICY_HANDLE_FATAL_ERROR_WITH_MESSAGE` that `ReversePInvokeBadTransition` raises.

**PawPrint**: no such validation. The gate in `callMethodWithCommitment` asks only whether the
method carries the attribute and whether the call site leaves cooperative mode, so an *invalid*
declaration entered from managed code is reported as the transition failure — the wrong error, and
uncatchable where CoreCLR's is catchable.

**Spec status**: Unspecified. `UnmanagedCallersOnlyAttribute` is a runtime contract with no CLI
counterpart, and ECMA-335 says nothing about it.

The same gap has two further cases, both of which a guest *can* compile, and both measured:

- A method carrying both `[DllImport]` and `[UnmanagedCallersOnly]`. Reached through a function
  pointer (a direct call is CS8901), real .NET throws a catchable `NotSupportedException`: "Method
  'Program.getpid' cannot be marked with both DllImportAttribute and UnmanagedCallersOnlyAttribute."
  PawPrint dispatches the P/Invoke.
- A call site naming two base calling conventions, `delegate* unmanaged[Cdecl, Stdcall]<int, int>`.
  Real .NET throws a catchable `InvalidProgramException`: "Multiple unmanaged calling conventions
  are specified. Only a single calling convention is supported." (`CallConvBuilder::AddTypeName`
  refuses the second, callconvbuilder.cpp.) PawPrint runs the call. This one is not really about
  the attribute at all — it is `calli` call-site validation, and it diverges the same way for an
  ordinary target.

**Why we chose this**: validating these is a coherent piece of work, and a different one from the
transition rule. Every case here is a *catchable* exception raised before the transition is ever
attempted, so the fix is declaration- and call-site-time checking that raises into the guest — the
`raise-guest-exception` machinery — plus blittability analysis and calling-convention conflict
detection. None of it shares code with the gate, which asks only whether a thread that has arrived
at a valid target is still in cooperative mode.

Doing *part* of it would be worse than none: a check covering staticness and genericity but not
blittability, or one convention conflict but not another, leaves the divergence in place behind
something that reads as complete. The one thing that is not deferred is honesty at the boundary —
`callMethod`'s refusal says what it does not know rather than blaming the call site.

One further entry sits in the same bucket, reachable only by an image PawPrint is handed rather
than one compiled from C#:

- An **entry point** carrying the attribute. `Program` installs `Main`'s frame directly, so the
  refusal is not applied and PawPrint runs the entry type's static constructor and the method body.
  Roslyn rejects the source (CS8899), so this needs hand-authored or post-processed metadata, and
  CoreCLR's behaviour for such an image is unmeasured — which is why nothing is asserted here
  rather than a guess being encoded.

## A directory stream sees mutations by name, where each real filesystem has a rule of its own

**CoreCLR (and any Unix)**: POSIX leaves it unspecified whether an entry added to or removed from a
directory after `opendir(3)` is returned by a subsequent `readdir(3)`. Each real filesystem
nonetheless answers by an exact rule, which shows once the syscall is called one record at a time
(`getdents64` on Linux, `__getdirentries64` on Darwin) rather than through libc. Measured over 1280
random mutation scripts per filesystem, with every one of the model's predictions below matching:

| filesystem | order | what a mutation part-way through does |
| --- | --- | --- |
| tmpfs, Linux 6.18.5 | `.`, `..`, then the newest link first | Each link takes an offset from a per-directory counter; a rename takes a fresh one, and a rename over an existing name inherits the target's. The position names the *next* entry's offset, and a read resumes at the entry with the greatest offset at or below it. With none, it **restarts from the newest entry**, re-yielding names already returned: 79 of the 1280 scripts did so |
| APFS, Darwin 27 | `.`, `..`, then by a 22-bit hash of the case-folded, decomposed name | A name is seen if its key sorts after the last one returned. Once a call has returned the last entry, end-of-directory is sticky, and a name created afterwards is never seen |

Through libc, a caller sees these rules only when libc refills its buffer: glibc reads 32 KiB at a
time and Darwin's libc 8 KiB, so a small directory is in effect a snapshot taken at the first
`readdir`. A directory `rmdir` has removed yields nothing from any position on either kernel (Linux
answers ENOENT, which glibc turns into end-of-stream; Darwin answers 0). But through libc, entries
already buffered still come out, which is why reading one entry first and then removing the directory
yields the whole listing.

What both kernels guarantee is that an entry already returned can be removed without disturbing the
ones after it. Measured at 3000 entries, at every buffer size from one record to 64 KiB, deleting each
name as it is returned skips nothing and leaves the directory empty.

**PawPrint**: the stream remembers the last *name* it returned, and each `readdir` yields the least
name strictly greater than it in the directory's current state. So a name removed after being
returned is invisible; a name removed before being reached is gone from the listing; a name added
ahead of the cursor appears, and one added behind it does not. A stream over a directory `rmdir` has
since removed is at end-of-stream at once, dots included, whatever the cursor had reached.

**Spec status**: unspecified by POSIX, so this is a lawful implementation rather than a divergence
from a rule. It is written down because it is a *choice*: insertion visibility and resumption differ
from both real filesystems' rules above. The orphan answering end-of-stream from any cursor position
is not among the differences, being both kernels' own rule.

**Why we chose this**: among the lawful models it is the least convenient one that a guest could
actually meet on a real kernel, which is the standing preference here: relying on unspecified
behaviour is almost always a bug in the workload, and a model that hides mutations would let such a
bug pass under PawPrint and fail in production. The two rejected alternatives fail that test in
opposite directions. Modelling each filesystem's own rule is possible, since both are reproducible
from state the model could keep, but it would make the order a per-filesystem index, and tmpfs's rule
is one kernel version's. A *position*-indexed cursor is less forgiving than either real kernel and
breaks correct code: CoreLib's own `FileSystem.RemoveDirectoryRecursive` deletes each child inside
the `foreach` over the live enumerator and then `rmdir`s the parent, so an enumeration that skipped
entries would make `Directory.Delete(recursive: true)` throw ENOTEMPTY. A *snapshot* taken at
`opendir` is the most forgiving: it hides every mutation, so nothing a guest did could ever be
caught here.

**Observable example**:

```csharp
Directory.CreateDirectory("d");
File.Create("d/b").Dispose();

foreach (string entry in Directory.EnumerateFileSystemEntries("d"))
{
    File.Create("d/a").Dispose();  // sorts *before* "b", so behind the cursor
    File.Create("d/c").Dispose();  // sorts after it
    break;
}

// PawPrint: a subsequent step of the same enumeration yields "d/c" and never "d/a".
// A real kernel, through libc: neither, since ". .. b" fitted in the first buffer
// readdir filled. One getdents call at a time, each filesystem's rule above.
```

**Where this lives in code**: `VirtualFileSystem.nextDirectoryEntry` and the `DirectoryCursor` type
beside it. [`TestDirectoryEnumeration.fs`](https://github.com/Smaug123/WoofWare.PosixKernel/blob/main/WoofWare.PosixKernel.Test/TestDirectoryEnumeration.fs), in the kernel's repository, pins every case above, including
the property that deleting each name as it is returned always empties the directory.

## Directory enumeration order is the model's own, not any kernel's

**CoreCLR (and any Unix)**: the order `readdir(3)` returns names in is arbitrary and machine-
specific, and *no* entry has a fixed position — the dots included. Measured, the same seven names
come back as `z é a sub ls C b` on APFS and `b a C é z sub ls` on a Linux overlay. On the two
filesystems this library models, the order is an exact rule nonetheless: tmpfs yields the newest link
first and APFS orders by a hash of the name (the table in the section above), and both put the dots
first. A directory holding the single name `z` enumerates as:

| machine | order |
| --- | --- |
| macOS 26.6, APFS | `. .. z` |
| Linux 6.x arm64 container, ext4 (`/tmp` and `/var/tmp`) | `. .. z` |
| Linux 6.x arm64 container, fuse bind mount | `. .. z` |
| GitHub Actions `ubuntu-latest`, ext4 (`/home/runner/work/_temp`) | `z .. .` |
| GitHub Actions `ubuntu-latest`, ext4 (`/build`, the Nix sandbox on the same filesystem) | `z .. .` |

The last two rows are why this is written down. `EnumerateSeeded.cs` originally asserted that `.`
and `..` came first, in that order; it passed on macOS and in a Linux container and failed on CI,
where the dots come *last* and in the other order. What separates the machines was not measured —
the two that disagree are both ext4, so it is a property of the individual filesystem rather than
of the flavour, and no claim is made here about which property.

**PawPrint**: the directory's names in unsigned byte order, which is the order
`DirectoryContent.Entries` already holds them in, and *then* `..` and `.` — the dots last.
Deterministic across runs and machines, which is the whole point of the interpreter.

**Spec status**: unspecified. No portable program may depend on enumeration order, and any that does
is already broken on a real system.

**Why we chose this**: two decisions, and they have different reasons.

*Where the dots go* is the least convenient of the two orders measured above. Both are lawful, and
`readdir(3)` fixes no position for anything; putting them last refuses a guest that consumes two
entries to skip them, or that expects the first entry to be one. Such a guest is already broken on
CI's ext4, and a deterministic interpreter should say so on every machine rather than on whichever
one happens to run it. Putting them first was the original choice and was rejected once the table
above existed: it is the *more* convenient order, and it made exactly this mistake pass — the guest
that asserted dots-first was `EnumerateSeeded.cs` itself. Interleaving them among the names, which
is what an ext4 htree hash order effectively does, was also considered and rejected: it is no more
lawful, it catches only the additional assumption that the dots are *adjacent*, and it costs a
cursor that must track which dots it has already emitted alongside which name it stopped at.

*The order among the names* has no such argument, because the real orders disagree with one another:
tmpfs's follows the directory's link history, APFS's a hash of each name, and ext4's the individual
filesystem. Any one of the first two could be reproduced, but none is *the* order, so the criteria are
determinism and cost, and the map's own order is free. That order is unsigned byte order, because a name *is* its bytes: `UnixByteString`'s
comparison, lexicographic with a proper prefix first.

**Where this lives in code**: `VirtualFileSystem.nextDirectoryEntry`. Every test that compares a
listing sorts it first, and `TestVirtualFileSystemAgainstHost`'s
`the model lists exactly the names this kernel lists` compares sets rather than sequences for
exactly this reason. `sourcesPure/EnumerateSeeded.cs` sorts the shim's own walk too, dots included,
since it is the differential tier and may claim only what holds on every machine either runtime
might run on.

## On the Darwin flavour, some valid UTF-8 names can be created that APFS refuses

**CoreCLR (and any Unix)**: which names a filesystem will *bind* — create with `open(O_CREAT)`,
`mkdir` or `symlink`, or `rename` onto — is the filesystem's business. Linux's ext4 binds any
NUL-free bytes. APFS refuses a name with EILSEQ unless its bytes are valid UTF-8, and it refuses
some valid UTF-8 as well. Measured on macOS 26.6:

| name | APFS |
| --- | --- |
| `\xff`, `\xe4\xb8` (truncated), `\xc0\x80` (overlong), `\xed\xa0\x80` (an encoded surrogate) | EILSEQ |
| `a`, `中`, an emoji, `é`, U+E000, U+FFFD, U+10FFFD | binds |
| U+FDD0–U+FDEF, U+FFFE, U+FFFF, U+1FFFE, U+10FFFF and the other noncharacters | EILSEQ |
| U+1FFFD, which is unassigned (the also-unassigned U+FDCF binds) | EILSEQ |
| a combining sequence longer than 32 characters — 33 × U+0301, or `b` followed by 32 of them | EILSEQ |

Looking such a name up is plain ENOENT: it cannot be bound, so it is absent.

**PawPrint**: the Darwin flavour binds a name exactly when its bytes are strictly valid UTF-8, and
refuses anything else with EILSEQ. So it agrees with APFS on the first two rows and binds the last
three, which macOS would refuse. The Linux flavour binds any NUL-free bytes, as ext4 does. Where
EILSEQ falls among the other refusals is modelled as measured: last, after `NAME_MAX` and the parent's
write permission.

A host's filesystem seed is held to the same rule as a binding, as it is to `NAME_MAX`: a Darwin seed
holding a name that is not UTF-8 is refused with `CurrentDirectoryFault.SeedNameNotBindable`.

**Spec status**: POSIX guarantees only its portable filename character set. Which other names a
filesystem accepts is up to the filesystem.

**Why we chose this**: APFS's rule is not a property that can be written down from the table
above. Three successive closed forms were proposed and each was refuted by probing: strict UTF-8
(refuted by the noncharacters), "not a noncharacter" (refuted by U+1FFFD), and any per-code-point
rule at all (refuted by the combining-sequence limit, which is XNU's decomposition buffer). Doing
it faithfully means transcribing XNU's `utf8_decodestr` and its normalisation, which is a project of
its own, and probing suggests there are more rules to find.

The rows the approximation gets right are the ones a guest plausibly reaches. A .NET guest names
a file with a `string`, which CoreLib encodes as UTF-8 before the call. So bytes that are not UTF-8
arrive only through a hand-rolled P/Invoke, and that case is modelled exactly. A guest naming a file
after a noncharacter, or stacking 33 accents on one letter, is much rarer.

**Where this lives in code**: `BindableEntryNames.StrictUtf8`, applied as the last step of
`CreatingOpenRules.verdict`, `MkDirRules.verdict` and `RenameRules.verdict`. The three over-admitted
classes are pinned deliberately by `TestUnixPathBytes`'s
`Darwin binds the valid UTF-8 that APFS refuses, by choice`, and against a live APFS by
`TestBindingAgainstHost`'s `the model's Darwin binds what APFS refuses, and only that`, so a change on
either side is noticed. A faithful model would be a new `BindableEntryNames.AppleUnicode` case beside
`StrictUtf8`, and those two tests are the ones it would flip. The probes and the full measurement are in
`docs/plans/2026-09-20-unix-path-bytes.md` §1.1 and its sibling directory.

## A directory descriptor's position is not reported part of the way through a scan

**CoreCLR (and any Unix)**: `opendir(3)` consumes a file descriptor, and each `getdents` call moves
that descriptor's open file description's position, which `lseek(dirfd, 0, SEEK_CUR)` reports. The
position is shared by a `dup` of the descriptor, and `lseek(dirfd, 0, SEEK_SET)` rewinds it. Its value
is the filesystem's own cookie, measured one call at a time:

| filesystem | after a partial read | at the end |
| --- | --- | --- |
| tmpfs, Linux 6.18.5 | the offset of the next entry to be yielded, from a per-directory counter that starts at 3 | `0x7FFFFFFF` |
| APFS, Darwin 27 | a per-directory sequence number, advanced by every call that stops part of the way through, in the high 32 bits, and the count of entries returned in the low 32 | `0x7FFFFFFF` |

Through libc the position moves once per buffer refill, and then not at all as the guest consumes
entries out of that buffer:

| directory | after `readdir` #1 | #2 | #3 |
| --- | --- | --- | --- |
| 3 entries, Linux/ext4 | `4096` | `4096` | `4096` |
| 300 entries, Linux/ext4 | `8192` | `8192` | `8192` |
| 3 entries, macOS/APFS | `2147483647` | `2147483647` | `2147483647` |
| 300 entries, macOS/APFS | `4294967551` | `4294967551` | `4294967551` |

Both kernels accept `lseek(dirfd, v, SEEK_SET)` for any `v >= 0` and report it back, with a regular
file's arithmetic for `SEEK_CUR`. What the next read yields from an arbitrary `v` is again the
filesystem's own: tmpfs resumes at the entry with the greatest offset at or below it, and APFS skips `v`
entries or answers EAGAIN, depending on the high word.

**PawPrint**: the position lives on the open file description, as on both kernels, so a `dup` shares
it and `lseek(dirfd, 0, SEEK_SET)` rewinds. But it is a *name* (see the two sections above), not a
number. So `SEEK_CUR` is answered at the start of the directory (0) and wherever an `lseek` put the
description, and is refused part of the way through a scan. `SEEK_SET` to a nonzero offset is
answered, and the next read from there is refused.

**Spec status**: POSIX specifies neither the value nor that `readdir` moves the offset at all; it
gives `telldir`/`seekdir` as the portable interface and says their values are meaningful only to
`seekdir` on the same stream.

**Why we chose this**: there is no value to give. An entry index is a number neither kernel
produces, and a link counter or a sequence number would be inventing one filesystem's scheme on a
filesystem that has neither. Refusing costs nothing a managed caller can reach: nothing in CoreLib or
the PAL calls `dirfd(3)`, `telldir(3)` or `lseek` on a directory. A guest can only reach the descriptor
by *inferring* its number (descriptors are handed out lowest-free, so an `open` immediately after an
`opendir` returns one above it). `WoofWare.PawPrint.Test/sourcesImpure/EnumerateClosedFdSeeded.cs`
does that deliberately, to check that the interpreter's own bookkeeping survives a guest closing it,
and that a `readdir` through the closed descriptor answers EBADF as a real libc's does.

**Where this lives in code**: the directory arm of `UnixDescriptor.lseek` (`LSeekRefusal.DirectoryPosition`),
and `UnixNamespace.readDirectoryEntry` (`ReadDirectoryRefusal.UnenumerablePosition`).

## A failing `getcwd` leaves the caller's buffer untouched

**Darwin**: `getcwd(3)` writes to the destination *before* it knows whether it will succeed, so
several of its failure paths leave bytes behind and still return NULL. Measured on macOS 26.6 with
the destination prefilled `0xAA`, exactly sized by `mmap`, sweeping the capacity and reporting every
byte that changed:

| state | capacity | returns | what changed |
| --- | --- | --- | --- |
| current directory removed | 1 | ERANGE | nothing |
| current directory removed | 2 ≤ cap < 1024 | ENOENT | one NUL, at `buf[cap-1]` |
| current directory removed | ≥ 1024 (PATH_MAX) | ENOENT | that NUL, **and** the stale path at offset 0 |
| path 1418 bytes, buffer 1024 | 1024 | ERANGE | 976 bytes at offsets 48..1023 — a *suffix* of the path |
| path 1418 bytes, buffer 1400 | 1400 | ERANGE | 1342 bytes at offsets 58..1399 |

**Linux**: writes nothing on any failure path, at any capacity, in either state. Its `getcwd` is a
syscall that assembles the path in kernel memory and copies it out only on success.

**PawPrint** reports the errno — which is exact, and is the only thing any caller in the BCL reads —
and leaves the destination alone, matching the Linux flavour on both.

There is a second consequence, and it is not about residue. Because Darwin stores *before* it
decides which answer to give, a destination it cannot write kills the process on calls that would
otherwise report ERANGE or ENOENT, not only on the ones that would succeed. Whether it has stored
yet turns on the current directory's length against a libc threshold, measured at capacity 8 with an
unmapped destination on macOS 26.6:

| cwd path length | outcome |
| --- | --- |
| 80 … 1015 bytes | ERANGE, destination never touched |
| 1016 … 1418 bytes | SIGSEGV |

1016 is neither PATH_MAX (1024) nor any documented constant — it is one libc build's internal slack,
selecting between the `__getcwd` syscall and the user-space backward assembly. PawPrint models
kernels, not that route selection, so `UnixPathResolution.getcwd` **refuses** an unwritable destination for
any capacity of two or more, on that flavour, whatever the path length. This deliberately
over-refuses the top row, where the real call answers ERANGE: a refusal says "this library cannot
tell you", where encoding 1016 would answer ERANGE for calls that really die. At capacity 0 and 1 it
answers normally, Darwin having been measured to write nothing there on either side of the
threshold.

*Why not model it*: the last two rows are BSD `getcwd(3)` building the path **backwards** from the
end of the buffer and moving it to the front once it is known to fit. The residue is therefore a
function of libc's internal progress — how far the climb got, which of its paths the capacity
selected, what a `memmove` left behind — rather than of anything a kernel decides. Reproducing it
faithfully means reproducing that algorithm; reproducing it approximately means inventing bytes a
guest can read back, which is worse than writing none. Two successive attempts to model it from
partial measurements were wrong in different ways, one of them writing past the caller's capacity.

*Reachability*: `Interop.Sys.GetCwd` tests the return against NULL and decodes the buffer only on
success, so no BCL caller can see this. It takes a hand-rolled P/Invoke that ignores a NULL return
and reads its buffer anyway.

**Where this lives in code**: `UnixPathResolution.getcwd` in the kernel's [`UnixPathResolution.fs`](https://github.com/Smaug123/WoofWare.PosixKernel/blob/main/WoofWare.PosixKernel/UnixPathResolution.fs) returns
`GetCwdAnswer.Failed` carrying an errno and nothing else; the measurements are recorded on
`GetCwdOrphanAnswer.ShortestPathFirst` in `SimulatedUnixPlatform.fs`.
## A faulting `getsockname` copies out no partial address

**Both flavours** copy the address towards the caller before they discover that the destination
cannot take all of it, so a destination that is writable for only its first few bytes keeps whatever
got there. Measured against a destination writable for its leading `prefix` bytes and `PROT_NONE`
after, prefilled `0xAA`, declaring 13 bytes to a socket bound on loopback:

| prefix | macOS 26.6 leaves | Linux 6.18.5 leaves |
| --- | --- | --- |
| 0 | nothing | nothing |
| 4 | all four bytes of the address | its first byte only |
| 8 | all eight | all eight |
| 12 | all twelve | all twelve |

The two disagree at 4 because `copy_to_user` and Darwin's equivalent fault at different granularities,
which is a property of the copy routine rather than of the syscall.

**PawPrint** writes nothing when the call faults. Its buffer vocabulary has no partially-writable
destination in it — a `BufferPointer.Storage` names storage that is wholly there and a
`BufferPointer.RawAddress` names none at all — so the state these rows measure is not one a guest can
put PawPrint in, and the residue has no representable case to land in.

*Contrast the length cell*, which **is** modelled: on a fault Linux 6.18 and later has already
stored the untruncated length where Darwin and earlier Linux have stored nothing, and `GetSockNameAnswer.Failed` carries that as
`lengthOverwritten`. The difference is that the length is one value a kernel decides, where the
residue above is a partial copy's leftovers. This is the distinction `getcwd`'s entry above draws
between what a kernel decides and what an algorithm leaves behind, and `getsockname` is the syscall
that has one of each.

*Reachability*: `SystemNative_GetSockName` returns the PAL error and its managed callers decode the
blob only on success, so no BCL caller reads either. The length store is unreachable even to a
hand-rolled P/Invoke: the shim passes `getsockname(2)` a local `socklen_t` and copies it back to the
caller only when the call succeeded.

**Where this lives in code**: `UnixSocket.getsockname` in the kernel's [`UnixSocket.fs`](https://github.com/Smaug123/WoofWare.PosixKernel/blob/main/WoofWare.PosixKernel/UnixSocket.fs); the
length divergence is recorded on `GetSockNameFaultLength` in `SimulatedUnixPlatform.fs`, and is
Linux's only from 6.18: before that Linux, like Darwin, leaves the cell as the caller declared it.

## A guest buffer is taken to fit the address space for any count that could fit it

**Linux** checks the range a `read(2)` or `write(2)` names — the buffer's address plus the whole count —
against the top of the user address space before it does anything else with the buffer, so a count
that runs past the top faults even when the file has nothing to give. Where the buffer is decides
this: measured on Linux 6.18.5 aarch64, an ordinary `mmap`'d page at `0xffff840f8000` faults for any
count above `0x7bf08000`, about 1.9 GiB, and a stack buffer is closer to the top still.

**PawPrint** has no numeric address for guest storage, so it cannot make this comparison for a
buffer that names storage. It answers the one part that does not depend on the address — a count
longer than the whole address space faults wherever the buffer is — and takes every shorter range to
fit. That is exact whenever the count is within the guest's storage, which is every call the BCL
makes, since its counts are span lengths. A hand-rolled P/Invoke that passes a count far past the end
of its buffer, on a file with too little in it to reach the end, gets an answer where a real Linux
kernel might say EFAULT. Darwin checks no range up front, so it is unaffected.

**Where this lives in code**: `UserBufferCheck.faultsBeforeOperationFor` in the kernel's
[`UserBuffer.fs`](https://github.com/Smaug123/WoofWare.PosixKernel/blob/main/WoofWare.PosixKernel/UserBuffer.fs); the probe is
`docs/plans/2026-08-23-posix-kernel-extraction/transfer-counts.c`.
