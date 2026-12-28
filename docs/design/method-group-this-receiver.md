# A method group bound to `this`

**Status:** proposal; nothing here is implemented. It is the next shape after the [static method group](method-group-delegates.md) on top of the [captured-storage](captured-storage.md) work.

## Where the refusals are

The audit of master at `27bfeee23` (#767) has 7,357 method rows, 3,217 distinct methods, whose only label is `MethodReference`. A temporary classifier bound those methods with one target framework each and described every method-group conversion that lowering does not admit; it did not lower them. It classified 3,215. Of these, 143 hold only static source method groups that the existing increment admits except for the target's type initializer. That is the type-initialization policy, so they are not counted as solvable. The other 3,072 divide as follows. A method with conversions of two families is "mixed".

| Family of the refused conversion | Methods |
| --- | ---: |
| Instance, non-virtual, source, not generic, class receiver | 1,115 (1,078 of them `this.M`) |
| Local function that uses its owner's state | 349 |
| Static, source, generic target, type or delegate | 323 |
| Static extension method, mostly unbound (40 or so close over a value) | 247 |
| Instance, virtual, override or abstract dispatch | 211 |
| Instance, non-virtual, declared in another assembly | 183 |
| Instance, interface dispatch | 164 |
| Static, framework, not generic | 143 |
| Instance, non-virtual, source, generic | 99 |
| Mixed | 90 |
| Instance, non-virtual, framework | 59 |
| Static, other assembly, not generic | 42 |
| Static local function | 31 |
| Other | 16 |

The classifier ignores conversions inside lambdas, which lowering does not enter. A family's count is an upper bound on what admitting it can unlock, because lowering stops at the first construct it cannot model and can meet another one later.

For the 1,115, the delegate goes to: a call or constructor (about 600), an event `+=` or `-=` (about 320) or a LINQ operator (about 160). About 185 are in `async` methods.

### Measured yield

A throwaway prototype that admitted these conversions, apart from local functions, closed extension methods and struct receivers, was audited on elsa-core, Sonarr, OpenRA, Blazor.Diagrams, MudBlazor and MassTransit, one target framework per project, and compared by row with the same projects of the master report. It gained 864 exact method rows and 63 non-method rows. Of the sample's methods whose sole label was `MethodReference`:

| Family | Became exact |
| --- | ---: |
| Instance, non-virtual, source, not generic | 457 of 460 |
| Instance, non-virtual, other assembly | 112 of 112 |
| Instance, non-virtual, source, generic | 50 of 50 |
| Static extension | 69 of 70 |
| Static, source, generic | 45 of 48 |
| Instance, virtual, override or abstract | 24 of 25 |
| Instance, interface | 16 of 16 |
| Static, framework or other assembly, not generic | 20 of 20 |
| Instance, non-virtual, framework | 11 of 13 |

So a second blocker behind the conversion is rare. One previously exact method was lost, to the lowering work budget: `TenantTaskLifecycleCoordinator.ActivateTenantAsync` in elsa-core. The prototype did not restrict the new shape in callees, which is why step 3 of the implementation is required. Other repositories may behave differently, and these counts are not the corpus figures.

## The first shape

Admit an implicit method-group conversion when all of these hold:

- the target is an ordinary instance method of the compilation that is not virtual, abstract or an override, has no type parameters and is declared in a class without type parameters;
- the receiver is `this`, written or implied, in a class;
- the delegate type mentions no type parameter.

`new D(this.M)` is already admitted (`IsExplicitDelegateCreation`). The compiler emits the same `ldarg.0; ldftn; newobj` for the implicit form and does not cache it, so the implicit form takes the same lowering (`LowerExplicitDelegateCreation`): a fresh allocation of the delegate type, the certified target edge when `CanBindDelegate` allows it (`IrDelegateCaptureSite`), and the existing rule for a value an optimized build discards. No new IR and no change to the worker is needed. `this` needs no evaluation, cannot be null, and is not a variable that the method can reassign.

### Why captured storage needs nothing more

The conversion captures no variable. The delegate holds the receiver *value*, so there is no shared cell and no closure frame, and reassigning a local or parameter cannot retarget it. Running the target is possible only through an unknown call (invoking the delegate, or passing it to code that does). The decided rules already cover that call: it forgets every captured scalar and all of memory. The certificate is the delegate's own allocation and target-store pair, so it does not depend on the owner's scope, as "one certificate per delegate shape" requires.

A method that also has a lambda keeps the lambda's rules. This conversion does not expose the owner's frame, so it must not change `OwnerCapturedStorage` or `ReferenceStorageUnreadAfterExposure`.

### Implementation

1. Add the predicate beside `IsStaticSourceMethodGroupConversion` in `CSharpOperationSemantics.Allocations.cs`.
2. Add a few lines at the dispatch in `RoslynTotalExpressionLowerer` that route it to `LowerExplicitDelegateCreation`, with the body in a new partial file.
3. In callees, admit it only in the first lowering: a new `CalleeExtension` bit (`1L << 37` is free) inside `FirstLoweringOnly`, so that a callee that was an unknown call does not start to expand in a later attempt. If #768 lands first, the retry ladder is gone and only the audit guards against losses.
4. Update `SEMANTICS.md`, `docs/language-reference.md`, `docs/analyzer-audit.md` and [the method-group design](method-group-delegates.md).

The refusal pins in `MethodGroupRefusalRegressionTests` all use a static field or a local receiver, so none of them changes.

### Test plan

Frontend:

- admitted: `this.M` and `M`; passed to a source call, a metadata call and LINQ; stored to a local and a field; returned; `+=` and `-=` on an event; in an `async` method; in a loop and under a branch; next to a lambda over a scalar; in an expanded callee;
- refused, with the same label as now: virtual, override, abstract and interface targets; `base.M` of a virtual method; generic method, class or delegate; a struct receiver; a local, parameter, field or property receiver; a target in another assembly;
- the emitted IL of Debug and Release builds for a discarded, a stored and a returned conversion, to check the allocation and erasure rules against the compiler;
- line coverage of every new line.

Worker, each with a tautology control that must be `Proven`, so that a body that stops lowering cannot pass:

- the counterexamples below, none of which may be `Proven`;
- `return M;` with `[ZeroAllocations]` must be refuted;
- `[DoesNotThrow]` and `[EnforcePure]` on a method that only converts, stating the verdict explicitly;
- a callee that returns the delegate under a branch, with a claim the callee refutes;
- resource bounds: the delegate retains `this`, and a target whose binding is refused gives `Unknown`.

Audit: no previously exact method or non-method lost; report newly exact entries and inspect examples. Constructors and accessors, where `+=` of `this.M` is common, are not in the 3,217 and will move too.

## Soundness hazards

Each program makes the stated claim false at run time.

| Hazard | Program | False claim | Needed for |
| --- | --- | --- | --- |
| Invocation changes the receiver | `Count = 0; Action a = Bump; a(); return Count;` | result is 0 | first shape |
| A callee keeps it and a later call runs it | `Keep(Bump); Count = 0; Console.Read(); return Count;` | result is 0 | first shape |
| `this` escapes a constructor before the fields are assigned | `Value = 1; Register(Reset); return Value;` | result is 1 | non-methods of the first shape |
| A filter runs before a `finally` that invokes it | `try { RunThenThrow(Bump); } catch when (Count == 0) { return Count; }` | result is 0 | first shape |
| A local receiver reachable only through the delegate | `var b = new Box(); Run(b.Bump); return b.Count;` | result is 0 | local receivers |
| Reassignment does not retarget | `var b = x; Action a = b.Bump; b = y; a(); return x.Count;` | `x` is unchanged | local receivers |
| Null receiver | `Box b = null; Action a = b.Bump; return 1;` | result is 1 | local receivers |
| Specialized collection facts survive the call | `var l = new List<int> { 1 }; Run(l.Clear); return l.Count;` | result is 1 | framework targets |
| Null receiver of a virtual or interface method throws `NullReferenceException` (`ldvirtftn`), not `ArgumentException` | `try { Action a = b.V; } catch (ArgumentException) { return 1; } return 0;` with `b == null` | result can be 1 | virtual and interface |
| Dispatch chooses an override that writes | `Base b = new Derived(); Action a = b.Bump; a(); return b.Count;` | result is 0 | virtual and interface |
| A struct receiver is boxed, so the delegate changes a copy | `var s = new S(); Action a = s.Bump; a(); return s.Count;` | result is 1 | struct receivers |
| An extension method closes over the value at conversion, and accepts null | `string s = null; Func<int> f = s.Ext; return 1;` | the conversion throws | closed extensions |
| A local function shares the owner's frame | `int x = 0; void Set() { x = 1; } Run(Set); return x;` | result is 0 | local functions |
| Delegates compare by target and method, not by reference | `Action x = Bump, y = Bump; return x == y;` | result is `false` | first shape |

The third row's conversion and the fifth row differ only in the receiver: the same havoc covers both.

### What a throwaway prototype showed

A prototype, not part of this branch, routed every instance method group on a reference receiver, including virtual, interface and framework targets, to the explicit-creation lowering. Worker claims were run on 28 programs of the kinds above (local receivers; a list, dictionary, hash set, stack, queue and `StringBuilder` receiver; virtual and interface targets; a filter, a loop, a branch-returning callee; equality; purity, no-throw and allocation). No false claim was `Proven`. The unchanged-state claims came back `Unknown` with a proven tautology control; a null receiver, reference identity and the branch-returning callee were refuted correctly. For a conversion of `this.M`, a method that only converts was proven `[DoesNotThrow]` and `[EnforcePure]`, and one that returns the delegate was refuted `[ZeroAllocations]`. The `ArgumentException` against `NullReferenceException` row, the constructor, struct, extension and local-function rows were not run. The prototype does not replace the tests of the plan.

## Order after the first shape

One PR each, re-measured after each:

1. The static shape with a wider predicate: generic targets and delegates (323), static extension methods used unbound (about 200), then static framework and other-assembly targets (185).
2. The instance shape with a wider predicate: other receivers (37 of the 1,115), generic targets (99) and targets in other assemblies and the framework (242). This adds the null path, already modeled for explicit creation, and needs the collection cases as tests. It turns the two instance refusal pins into "lowers, value claim not proven" tests.
3. Virtual and interface dispatch (375), after the exception kind above is fixed.

Local functions (380) capture storage and belong with the lambda work, not here. Closed extension methods and struct receivers are too few to matter.

## Decisions

Already made by the owner and applied unchanged: forget every captured value after an unknown call, one certificate per delegate shape, one PR per shape, and the type-initialization policy. The first shape needs no new decision.

One decision is open, though it predates this shape and does not block it. A delegate invocation is an unknown call, and a conversion of a method with `Requires` checks nothing. On master, `Action a = NeedStatic; a();` and `var a = new Action(Need); a();`, where the target's precondition is false, leave the unchecked call count at 0, while the direct call `NeedStatic();` counts 1. Nothing false is proven about the caller, but the precondition is neither checked nor reported. The options are:

1. Count each admitted conversion of a method with `Requires` as an unchecked call site (recommended: the report stays honest and no method stops lowering).
2. Refuse such conversions, which makes methods that lower today stop lowering.
3. Leave it and document that delegate targets' preconditions are outside the count.
