# System.Testing

## Call<Op, R>

One finished operation: who did it, its answer, and when it started and ended.

```csharp
class Call<[Owned] Op, [Owned] R>
{
    readonly int Task;
    readonly Op Operation;
    readonly R Answer;
    readonly long Began;
    readonly long Ended;
    Call(int task, move Op operation, move R answer, long began, long ended);
    string ToString();
}
```

## Fairness

Whether an action that can happen must happen in the end.

```csharp
enum Fairness
{
    /// It may never happen.
    None,
    /// It happens if it stays possible from some point on.
    Weak,
    /// It happens if it is possible again and again.
    Strong,
}
```

## History<Op, R>

Operations recorded by several tasks at once.

```csharp
class History<[Owned] Op, [Owned] R>
{
    History();
    /// Runs the operation and records it.
    void Record(int task, move Op operation, Func<R> body);
    /// The calls recorded so far; the history becomes empty.
    List<Call<Op, R>> Take();
}
```

## IArbitrary<T>

How to draw a value of a type that is not plain data: one with private fields or rules of its own.

```csharp
interface IArbitrary<T>
{
    static abstract T Arbitrary(mut Tape t);
}
```

## IImplementation<S, A>

Real code that a model describes.

```csharp
interface IImplementation<[Owned] S, [Owned] A>
{
    /// Back to the starting state.
    mut void Reset();
    /// Does the action. False when it refuses it.
    mut bool Apply(A action);
    /// Its state, in the terms of the model.
    S Observe();
}
```

## Linear

Checks that tasks using an object at once see answers that some order, one at a time, would give. The order keeps
real time: an operation that ended before another began comes first (Wing and Gong's search, with Lowe's memory of
the situations already tried).

```csharp
static class Linear
{
    static Report Check<[Owned] S, [Owned] Op, [Owned] R>(Sequential<S, Op, R> spec, List<Call<Op, R>> calls);
}
```

## Model

```csharp
static class Model
{
    /// Visits every reachable state, the nearest first, so the failure it reports has the fewest steps.
    static Space<S, A> Explore<[Owned] S, [Owned] A>(Model<S, A> model, int maxStates = 1000000);
    /// Fails the test unless every rule of the model holds in every reachable state.
    static Space<S, A> Check<[Owned] S, [Owned] A>(Model<S, A> model, int maxStates = 1000000);
    /// Runs the real code through every transition of the model, and every action the model refuses.
    static Report Conforms<[Owned] S, [Owned] A, [Owned] C>(Model<S, A> model, Space<S, A> space, mut C code) where C : IImplementation<S, A>;
    /// One random walk of up to `steps` actions, checking the rules and the real code at each one. For models too big
    /// to visit whole: call it from a property test, which shortens a walk that fails.
    static void Walk<[Owned] S, [Owned] A, [Owned] C>(Model<S, A> model, mut C code, mut Tape t, int steps = 50) where C : IImplementation<S, A>;
}
```

## Model<S, A>

A finite model: the states something can be in and the actions that change them. `Explore` visits every reachable
state. States are compared by content, so use records, enums, numbers, text and collections of these.

```csharp
abstract class Model<[Owned] S, [Owned] A>
{
    /// Adds the states it can start in.
    abstract void Start(mut List<S> states);
    /// Adds the actions to try in this state.
    abstract void Actions(S state, mut List<A> actions);
    /// The state after the action, or None when it cannot happen there.
    abstract Option<S> Step(S state, A action);
    /// What is wrong with the state, or null.
    virtual string? Check(S state);
    /// Whether it may stop here. Any other state without a possible action is a deadlock.
    virtual bool MayStop(S state);
    virtual Fairness FairnessOf(A action);
    /// One state that stands for all the equivalent ones (two workers swapped, for example), to visit fewer.
    virtual Option<S> Canonical(S state);
}
```

## Property

What a property test says about its cases.

```csharp
static class Property
{
    /// Discards the case unless the condition holds.
    static void Assume(bool condition);
    /// The test fails if this is not true in at least one case: it shows that the cases reach what matters.
    static void Sometimes(string name, bool condition);
    /// Text shown only with the case that failed.
    static void Note(string text);
    /// Fails unless both functions give the same answer: a fast version against an obvious one.
    static void Same<T, [Owned] R>(T input, Func<T, R> actual, Func<T, R> expected);
}
```

## ReplayAttribute

Before a `test`: cases that failed once, as printed after `--replay`. They run before the others.

```csharp
class ReplayAttribute : Attribute
{
    ReplayAttribute(string token);
}
```

## Report

Answer of a check, with the steps that lead to a failure.

```csharp
class Report
{
    readonly Verdict Verdict;
    /// What failed; empty when nothing did.
    readonly string Message;
    /// The failure step by step: the starting state, then one line for each action.
    readonly List<string> Steps;
    /// Index of the step where a failure that never ends starts to repeat, or -1.
    readonly int LoopStart;
    readonly int States;
    readonly int Transitions;
    string ToString();
    void AssertProved();
    /// For a model with a planted mistake: shows that the check would notice it.
    void AssertViolated(string message = "");
}
```

## Sequential<S, Op, R>

What an object does when only one task uses it: the reference for `Linear.Check`.

```csharp
abstract class Sequential<[Owned] S, [Owned] Op, [Owned] R>
{
    abstract S Start();
    /// Changes the state and returns the answer of the operation.
    abstract R Apply(mut S state, Op op);
}
```

## Space<S, A>

Every state reached by a model, for checks that need the whole graph.

```csharp
class Space<[Owned] S, [Owned] A>
{
    int Count { get; }
    int Transitions { get; }
    view S State(int index);
    /// Whether some reachable state satisfies the condition: a check that the model does not prove things by never getting there.
    bool Reaches(Func<S, bool> condition);
    /// The rules of the model and the absence of deadlocks.
    Report Safety();
    /// From every starting state, the condition becomes true sooner or later.
    Report Eventually(Func<S, bool> goal);
    /// The condition becomes true again and again, forever.
    Report AlwaysEventually(Func<S, bool> goal);
    /// Whenever `cause` is true, `effect` is true then or later.
    Report LeadsTo(Func<S, bool> cause, Func<S, bool> effect);
    /// From some point on, the condition stays true.
    Report EventuallyAlways(Func<S, bool> goal);
}
```

## Tape

Source of the random choices of a property test. A `test` with parameters runs many times, with other values each
time; a parameter `mut Tape t` lets the body draw its own. When a case fails, the runner looks for a simpler tape
that still fails, so a value drawn from small choices is reduced without any code for it.

```csharp
class Tape
{
    /// Any value of the type.
    mut T Draw<T>();
    /// From `min` to `max`, both included. The closest to zero is the simplest.
    mut int Int(int min, int max);
    mut long Long(long min, long max);
    /// Finite, from `min` to `max`.
    mut double Double(double min, double max);
    mut bool Bool();
    /// Index from 0 to `count - 1`. Zero is the simplest.
    mut int Pick(int count);
    /// One of the items, borrowed. The first is the simplest.
    mut view T OneOf<T>(List<T> items);
    /// A list with up to `max` items, each made by `item`.
    mut List<T> List<[Owned] T>(int max, MutFunc<Tape, T> item);
}
```

## TimeoutAttribute

Before a `test`: milliseconds one run may take (60 seconds without it).

```csharp
class TimeoutAttribute : Attribute
{
    TimeoutAttribute(int milliseconds);
}
```

## TrialsAttribute

Before a `test`: how many cases a property runs (100 without it).

```csharp
class TrialsAttribute : Attribute
{
    TrialsAttribute(int count);
}
```

## Verdict

```csharp
enum Verdict
{
    /// True in every reachable state.
    Proved,
    /// No failure found, but the limit of states came first: this proves nothing.
    Bounded,
    Violated,
}
```
