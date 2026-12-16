# Development tools

Use [build-release.ps1](../build-release.ps1) for routine work. The [build guide](../README.md#build) lists the tasks. No separate tools build is required.

| Tool | Purpose | Used by |
| --- | --- | --- |
| [ContractVerifier](ContractVerifier/) | Compare the public .NET APIs with the saved JSON snapshots | Test |
| [generate.py](generate.py) and [generate_legacy.py](generate_legacy.py) | Generate C# sources from project metadata | Generate, Test |
| [finalize_pe.py](finalize_pe.py) | Post-process the Windows build output | Build, Release, Test |
| [generate_flat_registry.py](generate_flat_registry.py) | Standalone metadata utility | Manual only |
| [HookBench](HookBench/) | Performance measurements | Manual only |
| [SteamApiHost](SteamApiHost/) | Diagnostic host | Manual only |

The two manual .NET projects stay outside the normal solution build. All three .NET tools inherit the framework and compiler defaults from [Directory.Build.props](../Directory.Build.props).

## API snapshots

The reference files are [api-core.json](../tests/Shared/Contracts/api-core.json) and [api-native.json](../tests/Shared/Contracts/api-native.json). The protocol snapshot in the same directory has a separate check.

- `Test` passes `--verify` explicitly. A difference reports the first affected type or member and returns exit code 1. Object property order and whitespace do not affect comparisons. Array order matters.
- `--capture` updates the two API files after both assemblies have been read. It reports how many files changed. Review the diff before committing an intentional API change.
- With no flag, the original three-argument command still honors `STEAMSHIM_CAPTURE_CONTRACTS=1`. Explicit flags take precedence. Invalid command lines return exit code 2.

Run `dotnet run --project tools/ContractVerifier -- --help` for the argument order. Run `pwsh -File tests/Check-ContractVerifier.ps1` to test the verifier in a temporary directory without building the rest of the solution.
