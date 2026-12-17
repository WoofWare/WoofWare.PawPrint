---
name: probe-methodology
description: How to measure ground truth with a throwaway probe without measuring the wrong thing. Use before writing any claim about runtime ordering, 'runs once', or that a branch is unreachable; before recording what real .NET or the host kernel answered; before scoping a fix from one repro; and before quoting a timing.
---

# Probing this codebase before implementing

A "probe" is a throwaway measurement — a temporary `failwith`, a minimal repro compiled and run against real .NET or PawPrint — used to establish ground truth before writing a fix or a comment about behaviour. Each section below is a way a probe looked successful here while measuring the wrong thing.

## Re-entrant branches look like straight-line code

A native handler that returns `SuspendedForClassInit` / `BlockedOnClassInit` / `PushedManagedCallee` gets re-entered later, so *any* branch that can reach one of those results is re-entrant — including the "first entry" branch, which re-runs from the top with the eval stack empty. This is invisible at the point you read the code: the arm looks like a normal early return. Three successive comments in `NativeReflectionInvocation.fs` claiming when `resolveTarget` ran were each accurate about the lines in front of them and wrong about control flow, because guest code (a `.cctor`) runs between the two reads.

**How to apply:** before writing any claim about ordering, "runs once", or that a re-entry point is unreachable, temporarily instrument the suspicious arm and run the test you think exercises it. An unconditional `failwith "PROBE: <arm> really happens here"` only proves the arm is reached on *some* visit — it aborts execution before any later suspend/resume can occur, so it can't distinguish "runs once" from "reruns on resumption". To settle ordering or repeat-visit questions, increment a counter (or `printfn`) on each entry and `failwith` only once the counter shows a second visit, or trace and inspect the log after a normal run. Thirty seconds either way, and it settles both whether the path is live and whether the claim is true.

## A newer measurement doesn't supersede an older one about the same mechanism

Probing dynamic `ldstr` interning, probe 1 showed the emitted object came back from `ReferenceEquals`. Probe 2 then showed a previously-interned literal wins over the emitted object, and the natural move was to rewrite the model around "interns by value" — true but incomplete, since the miss path interns *the guest's own object*. Probe 1's row was the disproof, and it had already been run.

**How to apply:** when a new measurement changes your conclusion, re-read every earlier row and check the new model predicts each one — write the rows into a table so the check is forced. When a conclusion has two candidate poles, suspect the real answer is a rule that picks between them by state, and design the probe to hit each side deliberately.

## A probe can address the wrong entity, or never read it

Measuring what real .NET does when a dynamic method's `DynamicScope` slot is rewritten, `ldstr "abcd"; callvirt String.get_Length; ret` was used with `tokens[Count - 1]` rewritten — but `callvirt` appends a *method* entry after the string, so "the last slot" was the method, not the string, and the recorded exception types were wrong. Fixing the entity, the probe then failed the *other* way: `ldstr "abcd"; pop` never materialises the literal on real .NET, so every rewrite came back as a pass regardless of whether it worked. Only `ldstr "abcd"; ret` — where the value is actually used — measured the thing.

A probe has two failure modes that look identical to success: it can address the wrong entity (the index/handle/slot computed is not the one named), or it can address the right entity but never cause it to be read. Both yield clean, plausible numbers, and neither is caught by a control that only checks "the untouched case still works" — that control passes in both wrong versions.

**How to apply:**
1. Print the fixture itself, not just the result — dumping a scope's contents by index would have shown the mismatch immediately.
2. Confirm the perturbation actually reaches the code under test: at least one perturbation must *change the answer*. If every mutation gives the same result, the target is dead.
3. Name the index/entity explicitly rather than by position (`Count - 1` is a guess about layout).
4. For a path, check which object it resolves to: compare the device and inode numbers together (an inode number is unique only within one filesystem), or resolve the path and read the result. A row meant to be "the mount root reached by a final `..`" was written as the mount directory joined with `..`, which is the directory *containing* the mount; its EXDEV was a fact about that directory. The right shape descends first and climbs back. An errno you did not predict is as likely to mean "wrong operand" as "new rule".
5. On real .NET, use every value the probe loads: store it in a static or return it. The JIT may drop an unused indirection or turn it into a null check, even under `volatile.`. A table of Arm64 misaligned loads showed no fault at any offset until the loaded value was stored.

A probe is a test, and an unfalsifiable one is worth nothing.

## An observation can run the mechanism it observes

A zero-timeout `epoll_wait` placed between a peer's FIN and the ordering check, "to show nothing was delivered", walked the ready list and consumed the stale entry under measurement. The probe refuted a true conjecture three runs out of three; without the intermediate wait the verdict reversed, three out of three.

A failure injected on *every* attempt has the same defect: it also fires inside whatever recovery the runtime runs. A culture that threw on every read made .NET 11 look as though it ends the process when the VM's making of an exception raises. With a culture that threw once, the raise escaped normally; the crash had been the recovery re-reading the culture and recursing.

**How to apply:**
- Ask of every step between setup and measurement: does it run the machinery being measured? Prefer one terminal observation. If something must be drained first, drain it *before* the event under test.
- When an injected failure produces a crash or an abort, rerun with the failure firing once before writing that the outcome is fatal. Keep both modes in the oracle.

## One run of the host is one sample

- **Races.** On macOS, renaming a symlink named with a trailing slash, whose absolute target was a regular file, was usually ENOTDIR and succeeded between 1% and 20% of the time, depending on how many components the target traversed. One run would have recorded either answer as the rule. Run a cheap row a few hundred times on fresh fixtures before it becomes a table entry, keep that sampling in the committed probe, and choose fixture shapes that avoid the race for the rows meant to pin the rule. A racy row never goes in a test that compares against the host; pin the chosen answer with a unit test.
- **Earlier rows in the same process.** CoreCLR's binder caches every failed and every successful assembly bind, so one program measuring many `Assembly.Load` names reported that a name never binds when a fresh process bound it: an earlier row had poisoned the cache. Give the measurement program a switch and run one sequence per process. A row that depends on earlier rows is a sequence, and the sequence is what a guest must reproduce.
- **JIT tier.** An `[Intrinsic]` BCL method that also has an IL body has two implementations, and which one runs depends on how the *call site* was compiled. On Apple arm64, `Math.Truncate` under full optimisation is an instruction that quietens a signalling NaN; unoptimised, its managed body ran and returned the NaN unquietened. A build configuration does not choose the route: a short-lived Release probe can run entirely unoptimised. Run the same binary twice, once with `DOTNET_TieredCompilation=0` (optimised from the first call) and once with `DOTNET_JITMinOpts=1`, and diff the output. `DOTNET_JitDisasm` prints the emitted code, and its header says which of the two was measured. Dispatch outcomes can depend on the tier too: an exact-match conflict between default interface bodies, reached through a variant interface, threw under default tiering and returned the first body with tiered compilation off. An oracle running inside a collectible `AssemblyLoadContext` in the test host ran optimised code, so it is not an oracle for anything the tier decides.
<!-- external: DOTNET_JitDisasm -->

## A row that was not measured is not a row

- **A derived column.** When one platform cannot be measured (it needs root, say), do not quietly fill its column from the other platform's. Derive it, label it as a derivation, and state what would falsify it. Then ask for the privileged run: write the probe so it is safe as root, smoke-test it unprivileged so its control column reproduces the existing measurements, and state the prediction before the run. The rows worth deriving are the rows where the platforms already disagree.
- **A mirror.** A C program that restates a shim's logic and then calls the syscall is an outside oracle for the syscall only. If the F# and the C were both transcribed from one source by one reader, a misreading sits in both and cancels. Add a test that calls the real entry point; the `emulated-posix-kernel` skill's testing reference says how.
- **A number.** Do not write a figure into a comment, a commit message or a PR description until a run has printed it. Leave the sentence out and fill it in afterwards. A figure of the right shape that was typed in to be "confirmed later" passes every build and every test, and a reviewer cannot tell it from a measured one.

## Scope from the cause, not from the first repro

- **The repro you were handed is the narrowest symptom.** A finding about one reflection property on a struct with a field in an unloaded assembly traced to a policy hardcoded in a shared helper, which a plain array allocation also reached. A fix at the property left that broken. Read the stack trace of every probe instead of assuming it failed where you predicted, and when the cause is in a shared helper, probe a few of its other callers directly.
- **Make the repro boring.** Vary one axis at a time (exotic value to ordinary value, exotic type to primitive, library call to a hand-written equivalent) and keep going while the failure is unchanged. The last variant that still fails is the real slice. A blocker recorded as pointer provenance inside Reflection.Emit failed identically with a plain `long` and no emit at all: a separate, more general gap underneath, which wanted its own PR.
- **Sweep the shape space before scoping a divergence.** Enumerate the axes, write a battery of guests in `sourcesPure/` crossing them, and include controls that must *not* diverge. The harness runs both runtimes and compares. A table of two-field structs supported "field order is separable from size"; a three-field struct disproved it.
- **Find the next blocker before planning a native.** A throwaway handler arm that keeps the real argument decoding and hardcodes plausible outputs shows where a guest stops next. That decides whether the PR can carry an active end-to-end test or only a parked one.
- **Check what the probe was built from.** Run the repro against plain `origin/main` before calling a bug a regression of your change. A probe built from a checkout behind main reported a gap that had already been implemented; a probe run on a branch lacking the change under test passed and proved nothing.

## A written claim is a prediction until it is run

- **A parking comment.** Its first clause, the observed failure, was measured. Its second, "and fixing that will not be enough, because...", is usually reasoning, and no test run executes it while the guest stays parked. Try the cheapest fix the comment names first, even when it says that fix is insufficient. To tell a claim that went stale from one that was never true, apply the fix at the commit that wrote the comment and run the one test.
- **"Unreachable".** One failing route to a member says nothing about the others. `default(T)` constructs nothing, so it reaches a member of a type whose conversions are all unimplemented. Before writing "no closed argument can satisfy this constraint", construct the contravariant case: with the type parameter constrained to `class`, a comparer of `object` satisfies a constraint that names the comparer of the unbound parameter.
- **Overflow behaviour.** Arithmetic mode is per file here. Some files `open Checked`, so integer overflow there throws; others wrap. `List.sumBy` is checked whatever the calling file says. Read the file's opening lines, or run the expression in `dotnet fsi`, before describing an overflow as a wrap or as a crash: the two need opposite fixes.
- **A sentinel or fallback.** What a zero means is decided by the code that reads it, often several files from the code that produces it. Follow the value to its consumer before describing it, then confirm with a `failwith` probe that the branch is reached at all.
- **A change to what an arm returns.** "No guest reaches this arm differently" is a statement about inputs. "No guest is broken" is about outputs: ask what consumes the new shape, and run a differential probe on the branch *and* on the merge base.

## A search that comes back empty

- A conditional-compilation symbol used by one file is usually defined in that file. Read the head of the consuming file first, and never filter the file under study out of the results. In the sparse checkout of the runtime source, an empty result from the build files is not evidence of absence.
- `NativeHandlerResult` is built almost everywhere through lowercase helper functions, so a case-sensitive search for a case's name finds almost nothing, and "no handler returns this outcome" looks true when it is false. To ask whether anything produces a case, first check whether the type has a module of helpers; then search case-insensitively, or search the type name and read the arms.
- To size a refactor, search for the type whose shape is changing, not a constructor or an opcode that shares its name, and count the hits that use the payload separately from those that discard it with `_`. An issue's estimate of about two hundred sites was about ten.

## Timing

- Machine load is not constant across a run. Build the baseline from `origin/main` in a scratch worktree, run the two binaries alternately in one script for at least three repetitions, and report the spread. One sequential pair read as a 15% regression where three interleaved pairs read as a small improvement.
- Never benchmark while a `dotnet test` is running on the machine.
- Allocated bytes do not depend on load, and for this interpreter they are identical from run to run. Prefer them when the question is how much work is done, not how long it takes.
