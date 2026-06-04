# ZenithVM

.NET IL virtualization and protection toolkit: analyzer, bytecode emitter, VM interpreter, protector CLI, and optional WPF GUI.

## Projects

| Project | Role |
|---------|------|
| `ZenithVM.Core` | Core crypto / hardware helpers |
| `ZenithVM.Shared` | Opcodes, VM state, shared utilities |
| `ZenithVM.Virtualization` | IL analysis, lowering, protection passes |
| `ZenithVM.VM` | Runtime VM interpreter |
| `ZenithVM.Protector` | CLI to protect assemblies |
| `ZenithVM.GUI` | WPF front-end |
| `ZenithVM.SemanticCorpus` | Semantic test corpus runner |

## Requirements

- [.NET SDK 9.0](https://dotnet.microsoft.com/download) (and .NET Framework 4.7.2 target packs for `ZenithVM.VM` / `ZenithVM.Core` net472 builds)

## Build

```powershell
cd ZenithVM.Protector
dotnet build -c Release
```

Build the full solution from the repo root:

```powershell
dotnet build ZenithVM.Protector/ZenithVM.Protector.csproj -c Release
dotnet build ZenithVM.GUI/ZenithVM.GUI.csproj -c Release
```

## Scripts

- `scripts/run_semantic_corpus.ps1` — run semantic corpus tests
- `scripts/run_delegate_audit.ps1` — delegate audit
- `scripts/run_blueprint_status.ps1` — blueprint status

## Docs

See `docs/ZenithBlueprintExecutionPlan.md` for the execution blueprint.
