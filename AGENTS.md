# AGENTS instructions

C# bindings for RocksDB. See [global.json](./global.json) and [src](./src/) directory for the project requirements and configuration.

## Project structure

- [src](./src/): The main codebase. The C# API was originally derived from [rocksdb-sharp](https://github.com/curiosity-ai/rocksdb-sharp), and has since been substantially rewritten.
- [Nethermind.RocksDbBindings.CompatibilityTests](./src/Nethermind.RocksDbBindings.CompatibilityTests/): Checks that databases written by the current sources open with the latest published package and vice versa, using Nethermind's option sets. `-p:BaselineVersion=<version>` builds it against that package. In CI, it runs only when the linux-x64 native library differs from the latest release; upgrade failures fail the job and downgrade failures only warn.
- [generation](./generation/): RocksDB bindings generation with ClangSharp.
- [native](./native/): Async, decoded-batch, read and multi-range scan C API extensions, included in upstream `db/c.cc` during the native build. On Linux it also defines `RocksDbIOUringEnable`, without which RocksDB never reads with io_uring, so that `DbOptions.SetIoUring` can turn io_uring reads on for one database. Async declarations generate `RocksDbNative.Async.g.cs`. Batch bindings are declared in `RocksDb.MultiGet.Native.cs`.
- [build-rocksdb.yml](./.github/workflows/build-rocksdb.yml): Builds RocksDB and generates bindings for the specified version.
- [test-publish.yml](./.github/workflows/test-publish.yml): Runs the tests and optionally publishes on NuGet.

## Coding guidelines

- Follow [.editorconfig](./.editorconfig).
- Do not assume; measure, research, ask if unsure.
- Keep comments short and to the point.
- Add tests for new code and bug fixes.
- Use conventional commits; keep scoped and imperative.
- Do not edit `RocksDbNative*.g.cs`; regenerate it if needed using the [Dockerfile](./generation/Dockerfile). Do not install ClangSharp locally.
- Prefer the latest versions of GitHub Actions and runners.
- Keep native binaries within the [CPU requirements](./README.md#cpu-requirements).
- Update [THIRD-PARTY-NOTICES](./THIRD-PARTY-NOTICES) when introducing a dependency if needed.
- Keep [AGENTS.md](./AGENTS.md) in sync with the ongoing development.
