# Testing and verification

## Tests

```csharp
test "a list grows" { var l = new List<int>(); l.Add(1); Assert.Equal(1, l.Count); }
```

`bsharp test FILES` runs each `test` in its own process, so a panic, a leak or an endless loop fails only that test. Tasks run in a fixed order with virtual time.

Only the tests that a change affects run again. The compiler hashes the code each test reaches; a test that passed with the same hash is reported as unchanged. Comments, moved lines and code the test does not use make no difference. Tests that touch files, the network or other processes always run. `--all` runs everything, and so does naming a test.

Attributes go before the test: `[Skip("why")]`, `[Timeout(500)]` (milliseconds; 60 seconds without it), `[Trials(1000)]`, `[Replay("bs1_…")]`.

## Property tests

A test with parameters runs 100 times with different values:

```csharp
using System.Testing;

test "reversing twice changes nothing" (List<int> xs)
{
    var ys = xs.Clone();
    ys.Reverse(); ys.Reverse();
    Assert.Equal(xs, ys);
}
```

When a case fails, the runner looks for a simpler one that fails in the same way, and prints it with a command that repeats it:

```
  x = 1000
panic: expected true
  replay: bsharp test a.bs -k "number" --replay bs1_Ac8P
FAIL number (case 1)
```

Paste the token in `[Replay("bs1_Ac8P")]` to run that case first from then on.

Numbers, text, enums, sum types, records, tuples, arrays, `T?`, `Option`, the collections, `decimal`, `DateTime`, `TimeSpan`, refinement types and structs with public fields are drawn without any code. A refined value always obeys its rule. Any other class says how to draw itself:

```csharp
class Account : IArbitrary<Account>
{
    public static Account Arbitrary(mut Tape t) => new Account(t.Int(0, 1000));
}
```

A parameter `mut Tape t` draws inside the body: `t.Int(1, 50)`, `t.Pick(n)`, `t.Bool()`, `t.Double(0.0, 1.0)`, `t.OneOf(items)`, `t.List(5, (mut Tape u) => u.Int(0, 9))`, `t.Draw<T>()`.

- `Property.Assume(condition)` discards the case.
- `Property.Sometimes("empty", xs.Count == 0)` fails if no case gets there.
- `Property.Same(input, fast, obvious)` compares two functions.
- `Property.Note(text)` shows text with the case that failed.

The task order is part of the case: it is replayed and simplified too, down to the task switches that matter.

## Models

A `Model<S, A>` describes the states something can be in and the actions that change them. `Model.Explore` visits every reachable state:

```csharp
class Lift : Model<int, Move>
{
    public override void Start(mut List<int> states) { states.Add(0); }
    public override void Actions(int floor, mut List<Move> actions) { actions.Add(Move.Up); actions.Add(Move.Down); }
    public override Option<int> Step(int floor, Move m) => …;                  // None: it cannot happen here
    public override string? Check(int floor) => floor > 9 ? "above the top" : null;
}
test "the lift stays in the building" { Model.Check(new Lift()); }
```

A failure comes with the shortest list of steps that leads to it. A state without actions is a deadlock unless `MayStop` allows it. Reaching the limit of states gives `Verdict.Bounded`, never `Proved`.

`Model.Check` returns the space of states, which answers questions about progress:

| | |
|---|---|
| `space.Eventually(goal)` | every run gets there |
| `space.AlwaysEventually(goal)` | every run gets there again and again |
| `space.EventuallyAlways(goal)` | from some point on it stays true |
| `space.LeadsTo(cause, effect)` | after a cause, the effect comes |
| `space.Reaches(condition)` | some state satisfies it |

The first four return a `Report`; call `AssertProved()` on it. `FairnessOf(action)` says which actions cannot be put off forever: `Weak` if they stay possible, `Strong` if they are possible again and again. `Canonical` maps equivalent states to one, to visit fewer. To see that a check can fail, plant a mistake in the model and call `AssertViolated("message")`.

### Real code against a model

Code that implements `IImplementation<S, A>` (`Reset`, `Apply`, `Observe`) can be compared with its model:

- `Model.Conforms(model, space, mut code)` runs every transition, and every action the model refuses.
- `Model.Walk(model, mut code, mut t)` takes a random walk inside a property test, for models too big to visit.

### Concurrent objects

`History` records the calls several tasks make, and `Linear.Check(spec, history.Take())` looks for an order of those calls, one at a time, that gives the same answers. `spec` is a `Sequential<S, Op, R>`: the object as one task would see it. Run it with `--explore` to cover every task order.

## Options

`-k TEXT` chooses the tests with that name, or that contain the text. The others:

| | |
|---|---|
| `--trials N`, `--for SECONDS` | how many cases, or for how long |
| `--seed N` | other cases, or another task order |
| `--seeds N` | tests without parameters under N task orders |
| `--explore [N]` | every task order with up to N preemptions (2) |
| `--replay TOKEN` | one case |
| `--shrink N` | how many runs to spend simplifying (4000; 0 turns it off) |
| `--timeout SECONDS` | limit for one run (0: none) |
| `--threads` | real threads and real time |
| `--all` | also the tests no change affects |
| `--list` | names only |

On WebAssembly each run is a new instance of the module, and `--timeout` has no effect.
