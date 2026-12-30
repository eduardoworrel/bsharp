# Migrations

`to-X.Y.Z.toml` holds what `bsharp rewrite --to X.Y.Z` changes in code written for the version before it. `bsharp help rewrite` explains the
rules; `summary` says in one line what the migration does. A change in the language or the library that breaks programs comes with its rules here,
and with a test in `tests/cli/test_rewrite.py`.
