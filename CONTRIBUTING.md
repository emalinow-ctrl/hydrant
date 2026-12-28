# Contributing to Hydrant

Thanks for being here. Hydrant gets better every time someone tries it, finds something confusing, and says so. You don't need to know anything about the Windows kernel to help.

## Ways to help

- **Try it and report what happened.** An issue that says "I mounted X and Y went wrong" is genuinely useful, even without a fix.
- **Pick a piece from the [roadmap](ROADMAP.md).** Pieces marked **good first issue** are C#, docs or CI work with no kernel knowledge needed.
- **Improve the docs.** If a sentence in the README or the [Field Guide](docs/cldflt-field-guide.md) made you stop and reread it, it can be clearer.
- **Ask questions.** If something about Windows or the code doesn't make sense, open an issue. Someone else is probably wondering too.

Before you start on anything bigger than a small fix, comment on the issue (or open one) so we can agree on the approach and avoid two people building the same thing.

## Building and testing

You need the .NET 11 SDK. Windows is needed to mount anything, but most of the code and all unit tests also build and run on Linux.

```powershell
git clone https://github.com/emalinow-ctrl/hydrant
cd hydrant
dotnet build Hydrant.slnx -c Release
dotnet test tests/Hydrant.Tests/Hydrant.Tests.csproj -c Release
```

To build the single-file `hydrant.exe`:

```powershell
dotnet publish src/Hydrant.Cli/Hydrant.Cli.csproj -c Release -r win-x64 -o artifacts/win-x64
```

To run only the 64-reader stress suite:

```powershell
dotnet test tests/Hydrant.Tests/Hydrant.Tests.csproj -c Release --filter "Category=Stress"
```

Warnings are treated as errors, so a clean build is part of passing.

## You don't need Windows to test against Windows

Every pull request runs the full CI, including live jobs that mount real sync roots against `cldflt.sys` on a hosted Windows runner. If your change touches the kernel boundary and you don't have a Windows machine, push it and let CI tell you. The job logs show each hydration event.

## Where things live

| Folder | What's in it |
|---|---|
| `src/Hydrant.Core` | The engine: range math, demand tracking, stores (local, HTTP, ZIP, S3, cache). Cross-platform |
| `src/Hydrant.Interop` | Bindings to the Windows Cloud Files API. Ships as `Hydrant.CfApi` |
| `src/Hydrant.Cli` | `hydrant.exe`: commands, the provider, the daemon and service, the torture harness |
| `tests/Hydrant.Tests` | Unit, property and stress tests |
| `tests/abi-check` | C++ check that our struct layouts match the Windows SDK |
| `benchmarks` | BenchmarkDotNet suite |
| `docs` | Field Guide, how-it-works, release notes, posts |

[How Hydrant works](docs/how-it-works.md) explains the architecture in depth.

## Sending a pull request

1. Keep it focused on one thing. Small pull requests get reviewed faster.
2. Add or update a test that shows the change works. A bug fix is best with a test that fails before the fix.
3. Say in the description what was wrong or missing before, and what's different after.
4. If you change how Hydrant behaves for users, update the README or the relevant doc in the same pull request.

## Using AI tools

You're welcome to use AI tools. The rule is the same for everyone: only send code you understand and can explain in review.

## Code of conduct

Be kind and assume good intent. Critique code, not people. Maintainers may close issues or pull requests that don't follow this.
