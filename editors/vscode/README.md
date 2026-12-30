# B# for VS Code

Diagnostics with ownership and effects, completion, navigation, rename, formatting, quick fixes, tests in the Test Explorer and debugging for [B#](https://github.com/eduardoworrel/bsharp).

It needs the `bsharp` program. The extension looks for it in the `bsharp.path` setting, the root of the workspace, `~/.bsharp/bin` and `PATH`. Debugging also needs LLDB 18 or newer.

See [Editors and debugging](https://github.com/eduardoworrel/bsharp/blob/main/docs/editors.md) for what each feature does and for the launch options.

## Working on the extension

```sh
npm install
npm test                        # types, bundle, grammar and manifest
node test/run.mjs               # the extension inside a downloaded VS Code
BSHARP_CODE_SERVER=$(which code-server) node test/run.mjs   # or inside code-server, with Playwright
npm run package
```
