# Examples

Each program shows one thing that B# takes from [Blood](https://github.com/anomalyco/blood), and has tests. `eng/run-guide.py` runs them all.

```sh
bsharp run examples/ownership.bs
bsharp test examples/ownership.bs
```

| What Blood offers | In B# |
|---|---|
| Memory safety at compile time, without a garbage collector or lifetimes | [ownership.bs](ownership.bs) |
| Functions list the services they use, and tests replace them | [services.bs](services.bs) |
| Typed failures, `?`, `??`, `defer` and `errdefer` | [errors.bs](errors.bs) |
| Sum types with complete matching | [sum_types.bs](sum_types.bs) |
| Refinement types | [refinements.bs](refinements.bs) |
| Structured concurrency, with tests that repeat the order of the tasks | [concurrency.bs](concurrency.bs) |
| Property tests: values drawn by the runner, and failures made small | [property_tests.bs](property_tests.bs), and the report of a mistake: [failing/pages.bs](failing/pages.bs) |
| Model checking: a design proved over every state, and the real code compared with it | [model_checking.bs](model_checking.bs) |
| Code generated for JSON and command lines | [json_tool.bs](json_tool.bs) |
| An HTTP API with typed JSON, tested without a socket | [http_api.bs](http_api.bs) |
| Typed SQL: an API with a database, concurrent orders and tests | [shop_api.bs](shop_api.bs) |
| Property tests that cut a failure down to the simplest case | [properties.bs](properties.bs) |
| Model checking of a finite design | [model.bs](model.bs) |
| One app for terminal, window and browser | [ui/tasks.bs](ui/tasks.bs), [ui/counter.bs](ui/counter.bs), [ui/gallery.bs](ui/gallery.bs) |
| Mistakes found before the program runs | [rejected/](rejected/) |
