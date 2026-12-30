# Editors and debugging

`bsharp lsp` is a language server and `bsharp dap` is a debug adapter. Both speak the standard protocols over stdin and stdout, so any editor that knows them works.

## VS Code

The extension is in `editors/vscode`. Until it is published, build it and install the file:

```sh
cd editors/vscode && npm install && npx vsce package --no-dependencies
code --install-extension bsharp-*.vsix
```

It uses the `bsharp` in the `bsharp.path` setting, in the root of the workspace, in `~/.bsharp/bin` or in `PATH`, in this order.

Tests are in the Test Explorer, and **Run** and **Debug** appear above programs and tests. F5 debugs the open file without any configuration.

## Other editors

| Editor | Configuration |
|---|---|
| Neovim 0.11 | `vim.filetype.add({ extension = { bs = 'bsharp' } })`<br>`vim.lsp.config('bsharp', { cmd = { 'bsharp', 'lsp' }, filetypes = { 'bsharp' }, root_markers = { 'bsharp.toml', '.git' } })`<br>`vim.lsp.enable('bsharp')` |
| Neovim, nvim-dap | `dap.adapters.bsharp = { type = 'executable', command = 'bsharp', args = { 'dap' } }`<br>`dap.configurations.bsharp = { { type = 'bsharp', request = 'launch', name = 'Debug', program = '${file}' } }` |
| Emacs, eglot | `(define-derived-mode bsharp-mode csharp-mode "B#")`<br>`(add-to-list 'auto-mode-alist '("\\.bs\\'" . bsharp-mode))`<br>`(with-eval-after-load 'eglot (add-to-list 'eglot-server-programs '(bsharp-mode . ("bsharp" "lsp"))))` |

Helix, in `languages.toml`:

```toml
[language-server.bsharp]
command = "bsharp"
args = ["lsp"]

[[language]]
name = "bsharp"
scope = "source.bsharp"
file-types = ["bs"]
roots = ["bsharp.toml"]
comment-token = "//"
indent = { tab-width = 4, unit = "    " }
language-servers = ["bsharp"]
grammar = "c-sharp"

[language.debugger]
name = "bsharp"
transport = "stdio"
command = "bsharp"
args = ["dap"]

[[language.debugger.templates]]
name = "file"
request = "launch"
completion = [{ name = "program", completion = "filename" }]
args = { program = "{0}" }
```

## Language server

It reports every error `bsharp check` does, ownership and effects included, while you type. It also has completion, signature help, hover, go to definition and implementation, references, rename, call and type hierarchies, outline, workspace symbols, folding, semantic colors, inlay hints, formatting and quick fixes.

- Hover on `var` says whether the variable owns or borrows.
- Completion writes `mut` and `move` in arguments that need them, and offers the cases of the expected enum.
- Quick fixes add `mut`, `move`, `.Clone()`, `needs`, `fails`, `?`, missing cases, missing members and `using`.
- .NET libraries are completed from their metadata, with the names B# gives them.

Files under `src`, `tests` and `benchmarks` of a package are compiled together, with the dependencies in its `bsharp.toml`, and unsaved changes of one package are seen by the others in the workspace. Mistakes in `bsharp.toml` and in dependencies appear in that file. The server never downloads packages: run `bsharp pkg lock` or any other command for that.

Outside a package, a file with top-level statements is a program together with the files of its folder that have none. A file that repeats a name of its neighbours stands alone.

Besides the protocol, it answers `bsharp/tests` (the tests of a document), `bsharp/workspaceTests` and `bsharp/files` (the files compiled together with a document).

## Debugger

The debugger builds the program and shows B#: functions, variables, `List` items, enum cases, errors, closures, services and tasks. It needs LLDB 18 or newer (`apt install lldb`, `xcode-select --install`, or the LLVM installer on Windows). `BSHARP_LLDB_DAP` sets the path of `lldb-dap`.

| Launch option | |
|---|---|
| `program` | a `.bs` file, a folder, a package, or a program built with `bsharp build` |
| `test` | debugs the test with this name |
| `args`, `cwd`, `env` | as usual |
| `stopOnEntry` | stops at the first line |
| `justMyCode` | `false` steps into the base library |
| `console` | `integratedTerminal` for programs that read the keyboard |

`attach` takes `pid` and `program`.

- Breakpoints can have a condition, a hit count or a message with `{expressions}`. Function breakpoints take B# names, as in `List<int>.Add`.
- The program stops at a panic, with its message, where it happened. Turn this off in the breakpoint list.
- Expressions read variables, members, items and one-line properties, with operators and patterns. They never call functions, so looking at a value cannot change the program.
- Numbers, `bool`, `char` and simple enums can be changed. Values that own memory cannot.
- `<moved>` marks a variable whose value was moved away.
- In the debug console, a line that starts with `` ` `` goes to LLDB.

`bsharp build` without `--release` writes `program.bsdbg` next to the program. The debugger needs that file for a program it did not build.
