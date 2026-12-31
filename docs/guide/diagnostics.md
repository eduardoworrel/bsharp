# Diagnostics

Codes that start with `BS` are B#'s own. Codes with `CS` come from the C# part of the compiler and mean what the [C# documentation](https://learn.microsoft.com/dotnet/csharp/language-reference/compiler-messages/) says. A message shows the place, often the other place involved, and a way out.

| Code | What happened | What to do |
|---|---|---|
| `BS1001` | The value was moved, so the variable is empty. | Move it last, assign a new value first, or move a `.Clone()`. |
| `BS1002` | A plain parameter or method only reads, and so does a variable that borrows a value. | Mark the parameter `mut T x` or the method `mut`. For a variable that borrows, use the place that owns the value: `Put(mut box.Item)`. |
| `BS1003` | Only the owner can give a value away, and here it is borrowed. | Take the parameter by `move`, move a `.Clone()`, or put another value there with `Memory.Replace(mut place, other)`. |
| `BS1004` | Something changes, moves or frees a value that is still being looked at. | Finish using the borrow before the change, or keep a `.Clone()`. |
| `BS1005` | The value is lent as `mut`, so nobody else may read it meanwhile. | Read it before, or after the `mut` borrow ends. For a task, after `Join`. |
| `BS1006` | A view, closure or task would outlive what it points to. | Return an owned value, declare the source further out, or write `move () => …`. |
| `BS1007` | The place needs its own value, and got a borrowed one. | Write `move x` or `x.Clone()`. |
| `BS1008` | One call uses the same value as `mut` and in another way. | Split the call, or clone one of the arguments. |
| `BS1009` | `mut` needs something that can be changed: a variable, field or element. | Put the value in a variable first. |
| `BS1010` | An element cannot be taken out and leave a hole. | Use `RemoveAt`, `Memory.Replace`, or clone the element. |
| `BS1011` | A `move` closure owns what it uses, and this value is only borrowed. | Clone into a local first, or drop `move`. |
| `BS1013` | The result may borrow what a lock or another guard protects. | Return an owned value with `.Clone()`. |
| `BS1014` | An implementation keeps or returns a borrow that its base does not mention. | Return an owned value, or write `view` in the base. |
| `BS1015` | A generic function receives a borrow, or a service that may hold one, for a type parameter that does not say so. | Mark the parameter `[HoldsBorrows] T`, or pass an owned value. |
| `BS1016` | A property computes a new value, and the base class or interface that declares it gives a borrow. | Mark the declaration `[Owned]`: `[Owned] string Title { get; }`. |
| `BS1017` | `get;` lends the value that the object keeps, and the base class or interface asks for a new one with `[Owned]`. | Write the getter: `get => field.Clone();`. |
| `BS1018` | A function keeps an argument that its type only lends for the call, such as `Action<string>`. | Keep a `.Clone()`, or use a type that shows the borrow: `Action<view string>`. |
| `BS1019` | A value was moved out of something lent as `mut`, and some way out of the function leaves nothing there. | Put another value there before every `return` and every call that may fail, or use `Memory.Replace`. |
| `BS2001` | The function uses a service that it does not declare. | Add it to `needs`, or `provide` it. |
| `BS2002` | The object given to `provide` is not a layer. | Declare the class as `layer Name : Service`. |
| `BS2003` | An implementation needs a service that the base method does not declare. | Add `needs` to the base method, or keep the service out. |
| `BS2004` | The method where the program starts declares `needs`. | Give the service inside it, with `provide`. |
| `BS3001` | An error can leave the function without being declared. | Add it to `fails`, or handle it with `??` or `catch`. |
| `BS3002` | A result that may be an error is thrown away. | Use `?`, `??` or `catch`; write `_ = call();` to ignore it on purpose. |
| `BS3003` | `?` was used on a value that is neither `Result` nor `Option`. | Remove the `?`. |
| `BS4001` | The value can never meet the condition of its type. | Use a value that does. |
| `BS4003` | A value starts as the default of its type, zero, and zero does not meet the condition of the type. | Give the value where it is made, or use `Port?`. |
| `BS4004` | The initializer of a static reads the same static, itself or through the functions it calls. | Compute it from something else, or read it later. |
| `BS4005` | Something would start without an object that its type says is always there: `new C[3]`, `default`, `null!`, or generic code that uses `default!` with that type. | Give the objects where they are made, or use `C?`. A function that calls itself is a local function. |
| `BS4006` | A constructor uses a member before setting it. Calling a method of the object counts. | Set the member first, or in its declaration. |
| `BS4002` | The value may not meet the condition of its type. | Compare it or call `Check` first, or write the conversion, `(Port)x`, to check it while the program runs. |
| `BS5001` | A `switch` does not cover every case. | Add the missing cases, or `_`. |
| `BS6001` | Nobody waits for this task. | Put it in a `scope`, or keep it: `var task = fork …`. |
| `BS6002` | A value that is not safe to share reaches several tasks. | Give each task its own, or use `Mutex<T>`, `Atomic<T>` or `Channel<T>`. |
| `BS6003` | A function that many tasks run at once changes a variable from outside. | Return a value from each call, or use `Atomic<T>`. |
| `BS6004` | A `static` can be changed by any task. | Make it `readonly`, protect it, or pass the state as a service. |
| `BS6005` | A shareable service has a `mut` method. | Keep the state in `Mutex<T>` or `Atomic<T>`. |
| `BS7001` | A trait cannot be derived because of this member. | Derive the trait for the member's type, or mark the member `[Skip]`. |
| `BS7002` | A call needs a trait that the type does not derive. | Add `@derive(…)` to the type. |
| `BS7003` | The name in `@derive` is not a trait. | Use a trait from [derived code](derive.md). |
| `BS7004` | `{x:format}` with a value whose type has no formats, such as `bool`. | Write it without a format, or implement `IFormattable`. |
| `BS8001` | A function with `yield` returns something other than `Seq<T>`. | Return `Seq<T>`. |
| `BS8501` | A package uses a service that the project has not allowed. | If you trust it, add the service to the dependency in `bsharp.toml`. |
| `BS8502` | A package uses native code or raw memory. | Only the base library may; use a package that does not. |
| `BS9002` | C# has this and B# does not, such as `event` and `typeof`. | The message says what to use. |

## Null

Using a `T?` that may be null is an error (`CS8602` and its relatives), where C# gives a warning. Test it first, or give another value with `??`. So is a type that hides one: `List<string?>` where `List<string>` is expected (`CS8619`, `CS8620`).
