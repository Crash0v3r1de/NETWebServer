# Contributing

For everybody who wants to build, test or change NETWebServer.

NETWebServer is under the [Apache License 2.0](LICENSE). What you contribute is under the same licence, as its section 5 says, and you keep your copyright. Contribute only what you have written yourself or may pass on under it, and name the source of anything by others.

## Build and test

What to install is in [getting started](docs/getting-started.md#1-what-you-need).

| | Linux | Windows |
|---|---|---|
| Build and all tests | `tools/build/build.sh --quick` | `.\tools\build\build.ps1 -Quick` |
| The same, then the finished program with its tests | `tools/build/build.sh` | `.\tools\build\build.ps1` |
| Only the finished program | `tools/build/publish.sh` | `.\tools\build\publish.ps1` |
| Packages | `tools/build/package.sh deb rpm` | `.\tools\build\package.ps1` |
| Random input for the parsers | `tools/build/fuzz.sh http1-head 10` | `.\tools\build\fuzz.ps1 http1-head 10` |

One project, or one test:

```bash
dotnet test --project tests/NETWebServer.Http.Tests -c Release
dotnet build tests/NETWebServer.Http.Tests -c Release
artifacts/linux/bin/NETWebServer.Http.Tests/release/NETWebServer.Http.Tests -method "*Location*"
```

- Everything that is built goes to `artifacts/windows` or `artifacts/linux`, so both can use one folder.
- `fuzz` for `all` and the tests of load use every processor. Better run them on a machine that you do not need.
- **Antivirus software that inspects HTTP** changes requests even inside one machine, and makes tests of the network fail or slow. If only those fail on Windows, that is the likely reason.

## Where things are

| Folder | Contents |
|---|---|
| `src` | The program, in layers. [Architecture](docs/architecture.md) explains them |
| `tests` | Tests that need nothing else, and folders with tests for several machines: [browsers](tests/browsers/README.md), [nginx](tests/nginx-compare/README.md), [cache](tests/cache/README.md), [applications](tests/app-servers/README.md), [the long test](tests/soak/README.md) |
| `bench` | [Measuring](bench/README.md) |
| `tools` | [Scripts](tools/README.md) for building and installing |
| `docs` | [Documentation](docs/README.md) |

## Rules

The first ones are checked by the build or by tests.

- **No warnings.** They are errors.
- **No packages in `src`.** Only tests and benchmarks may use some.
- **A project uses only lower layers.** The table is in `Directory.Build.targets`.
- **Native calls and `unsafe` only in `NETWebServer.Platform` and `NETWebServer.Platform.Process`.**
- **No static fields that change, no environment variables.**
- **Every project in `src` has a README** that says what it trusts, what it limits and what it must not do. Change it together with the code.
- **Every directive and every message has a row** in [directives](docs/directives.md) and [messages](docs/messages.md), and every configuration in the documentation must be valid.
- **Memory that a client can make grow needs a limit** and is counted in the memory budget.
- **No allocation for each request** on the usual way through the server.
- **A mistake of a client is not an error of the server.** It must not end the process, and is logged with a level that does not wake anybody.

## A change

1. For something larger, open an issue first.
2. Write the test that fails without the change. For a parser, add an example to `tests/NETWebServer.Fuzz/corpus`.
3. If it behaves differently from nginx, say so in the guide for that part.
4. If it should be faster, measure it before and after, and write down how.
5. Run `build` on the system you have, and say in the description which one it was.

### A new project in `src`

It needs a `README.md`, a row in `Directory.Build.targets` and an entry in `NETWebServer.slnx`.

### A new test package

Tests have lock files. After changing a package run `dotnet restore NETWebServer.slnx --force-evaluate` and add the changed `packages.lock.json`.

## A release

Pushing a tag with a version builds, tries and publishes everything:

```bash
git tag v0.2.0
git push origin v0.2.0
```

- **The tag decides the version.** With a hyphen, as in `v0.2.0-rc.1`, it becomes a pre-release. Set `<Version>` in `Directory.Build.props` to the same number, for builds without a tag.
- **[The workflow](.github/workflows/release.yml)** runs the tests, builds for each system, installs every package and asks the server for a page. If any of it fails, nothing is published.
- **What is new** goes to `docs/releases/v0.2.0.md` before the tag, with full addresses in links. Without this file GitHub lists the commits.
- **To try it without a release,** choose "Run workflow" on the Actions page. The packages are at the end of the page of the run.

| System | Files |
|---|---|
| Windows x64, x86 | Installer, zip |
| Linux x64, arm64 | `.deb`, `.rpm` for `dnf` and `yum`, zip |

`SHA256SUMS` has the hashes. The files are not signed, so Windows warns about the installer.

## Style

`.editorconfig` has the rules for formatting. Comments say why, not what. Texts for users, in messages and documentation, are short and use plain words.
