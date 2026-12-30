# Third-party code

Unmodified sources, compiled into programs that use `System.Security.Cryptography`, `System.Net.Security` or `System.Data.Sqlite`.

| Directory | Project | Version | License |
| --- | --- | --- | --- |
| `mbedtls` | [Mbed TLS](https://github.com/Mbed-TLS/mbedtls) with TF-PSA-Crypto | 4.1.2 LTS | Apache-2.0 (chosen from Apache-2.0 or GPL-2.0-or-later) |
| `monocypher` | [Monocypher](https://monocypher.org) | 4.0.3 | BSD-2-Clause (chosen from BSD-2-Clause or CC0-1.0) |
| `sqlite` | [SQLite](https://sqlite.org) amalgamation; SHA3-256 of `sqlite3.c` checked against the one published for the release | 3.54.1 | Public domain |

Files that the configuration in `config/` leaves unused (tests, tools, DTLS timers, LMS, Camellia, ARIA, J-PAKE) were left out.
To update: replace the sources, keep the same selection, and run `./bsharp test tests/lib`.
