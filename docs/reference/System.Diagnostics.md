# System.Diagnostics

## Debug

```csharp
static class Debug
{
    /// Ends the program when something that has to be true is not. For what a caller can get wrong, use `fails`.
    static void Assert(bool condition, string message = "an assertion failed");
}
```

## ExitStatus

How a process ended. `Signal` is 0 unless a signal ended it, and then the code is 128 plus the signal, as shells show it.

```csharp
readonly record struct ExitStatus(int Code, int Signal)
{
    bool IsSuccess { get; }
}
```

## HostProcesses

```csharp
layer HostProcesses : Processes
{
    Process Start(ProcessStart start) fails IoError;
    ExitStatus Execute(ProcessStart start) fails IoError;
    ProcessResult Run(ProcessStart start, byte[] input, TimeSpan? timeout) fails IoError;
}
```

## Process

A running program. If its owner's scope ends first, it is killed: a child does not outlive what started it, unless detached.

```csharp
abstract class Process
{
    abstract long Id { get; }
    /// The pipes asked for in `ProcessStart`, once each. Dropping the input tells the child that it has ended.
    abstract mut Option<Stream> TakeInput();
    abstract mut Option<Stream> TakeOutput();
    abstract mut Option<Stream> TakeErrors();
    /// Waits for the end. After `timeout` fails with `TimedOut`, and the child goes on.
    abstract mut ExitStatus Wait(TimeSpan? timeout = null) fails IoError;
    /// Asks the child to end. It may take its time or refuse, except on Windows, which has no such request and ends it at once.
    abstract mut void Terminate() fails IoError;
    abstract mut void Kill() fails IoError;
    /// Lets the child live on its own.
    abstract mut void Detach();
}
```

## ProcessResult

```csharp
class ProcessResult
{
    readonly ExitStatus Status;
    readonly byte[] Output;
    readonly byte[] Errors;
    ProcessResult(ExitStatus status, move byte[] output, move byte[] errors);
    ProcessResult(int code, string output, string errors = "");
    string OutputText();
    string ErrorText();
}
```

## ProcessStart

A program to run. Arguments go to it as they are: no shell reads them, so nothing needs quoting.

```csharp
class ProcessStart
{
    /// A path, or a name looked up in `PATH`.
    string Program;
    List<string> Arguments;
    /// Null keeps this program's directory.
    string? WorkingDirectory;
    /// Variables to set for the child; a null value removes one.
    List<(string, string?)> Variables;
    /// Whether the child also sees this program's variables.
    bool InheritVariables;
    /// Used by `Start`; `Run` captures and `Execute` inherits.
    StreamMode Input;
    StreamMode Output;
    StreamMode Errors;
    ProcessStart(string program, params string[] arguments);
    mut void Add(string argument);
    mut void SetVariable(string name, string value);
    mut void RemoveVariable(string name);
    /// For messages: arguments with spaces are quoted.
    string ToString();
}
```

## Processes

Other programs as a service. `HostProcesses` runs them; `ScriptedProcesses` answers what the test says.

```csharp
shareable service Processes
{
        Process Start(ProcessStart start) fails IoError;
        /// Runs to the end, giving `input` and collecting the output and the errors. After `timeout` the child is killed.
    ProcessResult Run(ProcessStart start, byte[] input, TimeSpan? timeout) fails IoError;
    
    ProcessResult Run(ProcessStart start) fails IoError;
        ProcessResult Run(ProcessStart start, string input) fails IoError;
        /// Runs to the end with this program's own input and output.
    ExitStatus Execute(ProcessStart start) fails IoError;
}
```

## ScriptedProcesses

Answers instead of running anything. A command without an answer fails with `NotFound`.

```csharp
layer ScriptedProcesses : Processes
{
    /// Answers any command line that starts with these words. The last answer added that fits is used.
    void On(string command, string output, int code = 0, string errors = "");
    void FailOn(string command, IoErrorKind kind);
    /// Command lines run so far.
    List<string> Calls();
    /// What each of them received as input through `Run`.
    List<string> Inputs();
    ProcessResult Run(ProcessStart start, byte[] input, TimeSpan? timeout) fails IoError;
    ExitStatus Execute(ProcessStart start) fails IoError;
    Process Start(ProcessStart start) fails IoError;
}
```

## StreamMode

Where a stream of a child process goes.

```csharp
enum StreamMode
{
    /// The same place as this program's.
    Inherit,
    /// To this program, through `TakeInput`, `TakeOutput` and `TakeErrors`.
    Pipe,
    Discard,
    /// Only for errors: into the output, in the order written.
    WithOutput,
}
```
