---
title: Orleans contract compatibility analyzer
description: Track grain RPC contracts and serialization schemas during development to identify changes which can break rolling upgrades.
ms.date: 08/28/2026
ms.topic: concept-article
---

# Orleans contract compatibility analyzer

The Orleans contract compatibility analyzer compares the grain interfaces, concrete grain classes, and `[GenerateSerializer]` types in a project with a checked-in contract manifest. It helps reviewers identify changes to RPC identities, RPC signatures, and serialization schemas which can break rolling upgrades.

The analyzer is **disabled by default**. Enable it explicitly in a project file or a shared `Directory.Build.props`:

```xml
<PropertyGroup>
  <EnableOrleansContractsAnalyzer>true</EnableOrleansContractsAnalyzer>
</PropertyGroup>
```

Projects which use `Microsoft.Orleans.Sdk`, `Microsoft.Orleans.Client`, or `Microsoft.Orleans.Server` already receive the Orleans analyzers through those packages. A project which references `Microsoft.Orleans.Analyzers` directly can use the same property. Scope this property to projects which own Orleans contracts. In a large repository, set it in those projects or in a shared props file for their subtree instead of enabling contract analysis at the repository root.

To promote every contract diagnostic, configure the standard `Versioning` category:

```ini
[*.cs]
dotnet_analyzer_diagnostic.category-Versioning.severity = error
```

This also promotes informational diagnostics such as `ORLEANS0020`. Configure `dotnet_diagnostic.ORLEANS####.severity` entries instead when only selected contract diagnostics should change severity.

## Configure the manifest path

By default, the analyzer tracks `OrleansContracts.txt` beside the project file. During design-time builds used by IDEs and `dotnet format`, the analyzer package registers the configured path as a compiler `AdditionalFile` before the file exists, allowing regeneration to create it. Regular builds register an existing manifest and report `ORLEANS0020` when the configured manifest is absent. No explicit `AdditionalFiles` item or seed file is required.

Set `OrleansContractsPath` to use another location or filename:

```xml
<PropertyGroup>
  <EnableOrleansContractsAnalyzer>true</EnableOrleansContractsAnalyzer>
  <OrleansContractsPath>$(MSBuildProjectDirectory)/contracts/rpc-contracts.txt</OrleansContractsPath>
</PropertyGroup>
```

The path can also be set in `Directory.Build.props` to apply a repository convention. Each project needs its own manifest because the analyzer evaluates the contracts compiled into that project.

## Create and update the manifest

After opting in, build the project. If no manifest exists, diagnostic `ORLEANS0020` identifies the missing file at the first contract declaration. Apply **Regenerate OrleansContracts.txt** to create and populate the manifest for the project.

The regeneration code fix rebuilds every active interface, method, grain-class, and serializable type entry from the project compilation. It preserves existing `*RETIRED*` entries and marks declarations which are no longer in source as retired. The generated header, line endings, and ordinal entry order are deterministic.

### Regenerate the manifest

Apply **Regenerate OrleansContracts.txt** from `ORLEANS0016`, `ORLEANS0017`, `ORLEANS0018`, `ORLEANS0019`, `ORLEANS0020`, `ORLEANS0022`, `ORLEANS0023`, `ORLEANS0024`, `ORLEANS0031`, or `ORLEANS0036`. One application regenerates the entire project manifest. In an IDE, use **Fix all in project**.

`ORLEANS0027`, `ORLEANS0032`, `ORLEANS0033`, `ORLEANS0034`, and `ORLEANS0035` report wire-compatibility breaks, so regeneration isn't offered for them. Regeneration keeps the recorded entry of a serializable type with such a break unchanged, so the diagnostic remains until the source change is reverted or the recorded entry is explicitly edited or deleted. `ORLEANS0027` intentionally retains a removed method signature. If it is the only remaining diagnostic, restore the source method or explicitly delete the retained signature after reviewing and accepting the wire-compatibility break.

Agents and command-line workflows can regenerate manifests without an IDE:

```dotnetcli
dotnet format PATH_TO_PROJECT.csproj analyzers --severity info --diagnostics ORLEANS0016 ORLEANS0017 ORLEANS0018 ORLEANS0019 ORLEANS0020 ORLEANS0022 ORLEANS0023 ORLEANS0024 ORLEANS0031 ORLEANS0036
```

Run the command from the repository root. Replace `PATH_TO_PROJECT.csproj` with the owning project path to regenerate one manifest. The `--severity info` option includes `ORLEANS0020`, allowing the command to create the default manifest or a configured `OrleansContractsPath`, including its parent directory.

Run the command once for each project which owns an Orleans contract manifest. Do not pass a `.sln` or `.slnx` path: `dotnet format` analyzes the complete solution before applying Fix All, which can consume substantial time and memory in large repositories. Automation can invoke the project command for each contract project with bounded parallelism.

Regeneration edits `OrleansContracts.txt` files only. Source `[Alias]`, `[Id]`, `[GrainType]`, and `[GrainInterfaceType]` attributes remain unchanged.

> [!IMPORTANT]
> Contract analyzers from Orleans releases which predate serializable type entries ignore `serializable` blocks, and their regeneration removes those blocks from the manifest. Regenerate a manifest which contains serializable type entries only with an Orleans analyzer version which records them.

Every method line places the effective wire identity before a colon, followed by the CLR method name and signature. The identity is the source `[Id]` value, source `[Alias]` value, or the generated xxHash32 method ID already used by the Orleans code generator. The stable identity appears first so contract-breaking changes are prominent in diffs, while CLR-only renames keep the same leading value.

After the command completes:

1. Inspect `git diff -- "*OrleansContracts.txt"` and account for every changed identity, version, and method signature.
2. Preserve all `*RETIRED*` declarations and retained removed-method signatures unless the compatibility break is intentional.
3. Run `dotnet build PATH_TO_PROJECT.csproj` and resolve all Orleans contract diagnostics. `ORLEANS0027` remains until a removed method is restored or its retained signature is explicitly deleted after compatibility review.

Add the generated file to source control and review its diff before committing. Treat every changed contract line as a potential wire-compatibility change:

- A changed `GrainInterfaceType`, `GrainType`, method identity, parameter type, or return type changes a wire identity or signature.
- A removed source contract becomes `*RETIRED*`, preserving its identity history and preventing accidental reuse.
- A removed RPC method remains in the manifest and reports `ORLEANS0027` until the method is restored or the wire break is explicitly accepted by removing the retained signature.
- A `[Version]` change affects version-aware routing and must align with the rolling-upgrade design.
- A changed `serializable` entry records a changed serialization schema. Regeneration records added fields and changes the analyzer accepts, and retires removed fields.
- A changed CLR method name with an unchanged identity records a refactor while the Orleans wire contract remains stable.

Coding agents should regenerate the manifest instead of hand-editing active entries, retain retired history, and explain the compatibility impact of each contract diff in the change description.

## Manifest format

Interface methods are indented beneath their interface:

```text
# This file is generated by the Orleans contract analyzer.
# To regenerate this project from the repository root:
# dotnet format PATH_TO_PROJECT.csproj analyzers --severity info --diagnostics ORLEANS0016 ORLEANS0017 ORLEANS0018 ORLEANS0019 ORLEANS0020 ORLEANS0022 ORLEANS0023 ORLEANS0024 ORLEANS0031 ORLEANS0036
# Run the command once per contract project; do not pass a .sln or .slnx path.
# Verify with: dotnet build PATH_TO_PROJECT.csproj
# The regeneration command edits this manifest only; it does not change source attributes.
# OrleansContracts format: 2
# Method lines use: wire-identity: CLR-signature.
# Serializable type lines use: [primary ]field-id: member-name field-type.
# Contract analyzers from earlier Orleans releases ignore serializable type entries, and their regeneration removes them.
# The identity is the identifier Orleans uses at runtime, whether generated or declared in source.
# Review every diff: identity or signature changes can break wire compatibility during rolling upgrades.
# Details: https://aka.ms/orleans/OrleansContracts.txt

interface [GrainInterfaceType("Contoso.Grains.ICartGrain")] Contoso.Grains.ICartGrain [Version(1)]
  15793847: AddAsync(Contoso.Grains.Item) -> Task
  857AC6B2: GetAsync() -> Task<Contoso.Grains.Cart>

class [GrainType("cart")] Contoso.Grains.CartGrain
```

Each declaration includes both its Orleans identity and CLR type name. A diff which changes the Orleans identity changes the wire contract. A diff which changes only the CLR type name preserves an explicit Orleans identity.

Explicit identities remain visible alongside their CLR names:

```text
# Contoso.Grains.ICartGrain
interface [GrainInterfaceType("cart")] Contoso.Grains.ICartGrain [Version(1)]
  add: AddAsync(Contoso.Grains.Item) -> Task

# Contoso.Grains.CartGrain
class [GrainType("cart")] Contoso.Grains.CartGrain
```

The value before the colon is the effective runtime identity. A source `[Id(42)]`, source `[Alias("42")]`, and generated method ID `42` describe the same wire identity. The manifest records that result as `42:` and keeps source provenance in source code. Syntax-sensitive characters in aliases are backslash-escaped.

Grain interface identities are recorded verbatim. Source <xref:Orleans.Runtime.GrainInterfaceTypeAttribute>, <xref:Orleans.GrainTypeAttribute>, and <xref:Orleans.AliasAttribute> values must be non-empty and contain no quotes, whitespace, control characters, or reserved type-name delimiters (`[](),*&`). [`ORLEANS0028`](../../diagnostics/orleans0028.md) reports invalid values during compilation, and attribute construction and configured type-alias registration validate the same contract at runtime.

Generic arity suffixes use a backtick followed by ASCII decimal digits at the end of each nested type name, totaling at most 64. See [Migrate Orleans contract identities](../../migration/contract-identities.md) for baseline and persisted-alias upgrade procedures.

`*RETIRED*` marks an intentionally removed contract:

```text
*RETIRED* interface [GrainInterfaceType("Contoso.Grains.ILegacyGrain")] Contoso.Grains.ILegacyGrain [Version(0)]

*RETIRED* class [GrainType("legacy")] Contoso.Grains.LegacyGrain
```

Retired entries preserve contract history and prevent a removed identity from being unintentionally reused.

## Serializable type schemas

The manifest records the serialization schema of every class and struct in the project which has <xref:Orleans.GenerateSerializerAttribute>. The analyzer derives each schema from the same member selection and field ID assignment rules that the Orleans code generator uses, including implicit IDs from `GenerateFieldIds.PublicProperties`:

```text
serializable [Alias("order")] Contoso.Orders.Order
  base Contoso.Orders.Document
  kind record
  layout primary-constructor
  primary 0: Customer string
  primary 1: Total decimal
  0: Notes string
  *RETIRED* 1: Discount int
```

- The declaration line contains the type's <xref:Orleans.AliasAttribute> value, when present, followed by its CLR metadata name. The alias is the type's identity, so renaming an aliased type preserves its entry. Metadata names include generic arity and use `+` for nested types.
- `base` records the serialized base type. The generated serializer writes base-type fields before the type's own fields.
- `kind record` records that the type is a `record class` or `record struct`.
- `layout primary-constructor` records that the generated serializer writes a primary-constructor section. Records include this section by default, and `[GenerateSerializer(IncludePrimaryConstructorParameters = ...)]` selects it explicitly for records, classes, and structs.
- `primary` lines are members in the primary-constructor section. Other field lines are members of the body section. Each section has its own field ID space.
- Each field line contains the field ID, member name, and field type. Type expressions use the alias or CLR metadata identity, including generic arity and nested-type names. Nullable reference annotations are omitted because they don't affect the wire format.
- Generic type parameters in field and base types are recorded by declaring-type depth and ordinal, so renaming a parameter preserves its identity.
- `*RETIRED*` field lines record field IDs which source no longer uses. A retired field ID can be reused only with a compatible type.
- `*RETIRED* serializable` marks a serializable type which source no longer defines.

The analyzer applies the [serialization versioning rules](../../host/configuration-guide/serialization.md#versioning-rules) to each recorded schema:

| Change | Diagnostic |
| --- | --- |
| A serializable type, field, or compatible field type change isn't recorded. | [`ORLEANS0031`](../../diagnostics/orleans0031.md) |
| The serialized base type is added, removed, or changed. | [`ORLEANS0032`](../../diagnostics/orleans0032.md) |
| The type changes between a record and a non-record type, or its primary-constructor section is added or removed. | [`ORLEANS0033`](../../diagnostics/orleans0033.md) |
| A recorded field ID, including a retired field ID, holds a type outside the recorded type's numeric family. | [`ORLEANS0034`](../../diagnostics/orleans0034.md) |
| A recorded member moves to another field ID or section. | [`ORLEANS0035`](../../diagnostics/orleans0035.md) |
| A recorded serializable type is no longer defined. | [`ORLEANS0036`](../../diagnostics/orleans0036.md) |

Adding a field, removing a field, and changing a field between numeric types of the same family (`byte`, `ushort`, `uint`, `ulong`, `UInt128`; `sbyte`, `short`, `int`, `long`, `Int128`; or `Half`, `float`, `double`, `decimal`) with the same value-type nullability report only `ORLEANS0031`, which regeneration resolves. Regeneration keeps the recorded entry of a type with a breaking change, so accepting an intentional break requires editing or deleting that entry explicitly after reviewing the mixed-version deployment impact.

After enabling the analyzer for a project whose manifest has no serializable type entries, `ORLEANS0031` reports each `[GenerateSerializer]` type until the manifest is regenerated.

Serializable type analysis has these constraints:

- The analyzer compares schemas statically. A narrowing numeric change can still throw <xref:System.OverflowException> at runtime when a value is out of range.
- Fields are matched by section, field ID, and member name. Renaming a field with an unchanged ID requires only regeneration, and removing a field and adding another field with the same name at a different ID is reported as a moved field.
- The analyzer tracks types declared in the project's source. Types from referenced assemblies, F# types, and types serialized by custom serializers, copiers, or surrogates require separate review.

## Refactor-safe identities

The analyzer uses Orleans identities before CLR names:

- <xref:Orleans.GrainTypeAttribute> identifies grain classes.
- <xref:Orleans.Runtime.GrainInterfaceTypeAttribute> identifies grain interfaces. Without it, the interface's <xref:Orleans.AliasAttribute>, or an alias on a containing type, replaces the CLR type name, matching the identity Orleans resolves at runtime.
- <xref:Orleans.IdAttribute> or <xref:Orleans.AliasAttribute> identifies grain methods.
- <xref:Orleans.AliasAttribute> identifies serialized parameter and return types.

When these identities remain unchanged, a CLR class, interface, method, parameter, or aliased data type can be renamed while preserving the wire identity. Changing an Orleans identity produces a contract diff and diagnostic.

Without an explicit stable identity, Orleans derives the identity from the CLR type name. Renaming the CLR type therefore changes the derived identity and the contract.

## Diagnostics

| Diagnostic | Default severity | Meaning |
| --- | --- | --- |
| [`ORLEANS0016`](../../diagnostics/orleans0016.md) | Warning | A grain interface has no active manifest declaration. |
| [`ORLEANS0017`](../../diagnostics/orleans0017.md) | Warning | The interface version differs from the manifest. |
| [`ORLEANS0018`](../../diagnostics/orleans0018.md) | Warning | An RPC method signature isn't declared. |
| [`ORLEANS0019`](../../diagnostics/orleans0019.md) | Warning | A removed interface isn't marked `*RETIRED*`. |
| [`ORLEANS0020`](../../diagnostics/orleans0020.md) | Info | The opted-in project has no manifest. |
| [`ORLEANS0021`](../../diagnostics/orleans0021.md) | Warning | An interface is declared more than once. |
| [`ORLEANS0022`](../../diagnostics/orleans0022.md) | Warning | A concrete grain class has no active declaration. |
| [`ORLEANS0023`](../../diagnostics/orleans0023.md) | Warning | A grain class identity differs from the manifest. |
| [`ORLEANS0024`](../../diagnostics/orleans0024.md) | Warning | A removed grain class isn't marked `*RETIRED*`. |
| [`ORLEANS0025`](../../diagnostics/orleans0025.md) | Warning | A grain class is declared more than once. |
| [`ORLEANS0027`](../../diagnostics/orleans0027.md) | Warning | An RPC method remains in the manifest after it is removed from source. |
| [`ORLEANS0031`](../../diagnostics/orleans0031.md) | Warning | A serializable type schema isn't recorded or is out of date. |
| [`ORLEANS0032`](../../diagnostics/orleans0032.md) | Warning | A serialized base type differs from the manifest. |
| [`ORLEANS0033`](../../diagnostics/orleans0033.md) | Warning | The record kind or primary-constructor serialization layout differs from the manifest. |
| [`ORLEANS0034`](../../diagnostics/orleans0034.md) | Warning | A serialized field type changed incompatibly. |
| [`ORLEANS0035`](../../diagnostics/orleans0035.md) | Warning | A serialized member moved to another field ID or section. |
| [`ORLEANS0036`](../../diagnostics/orleans0036.md) | Warning | A removed serializable type isn't marked `*RETIRED*`. |

Standard `.editorconfig` diagnostic configuration can change these severities. Prefer fixing contract drift instead of suppressing diagnostics.

## Scope

The analyzer tracks RPC interface signatures, numeric interface versions, concrete grain class identities, and the serialization schemas of `[GenerateSerializer]` types, including types used for persisted state. Behavioral compatibility requires separate review using the [backward compatibility guidelines](backward-compatibility-guidelines.md) and mixed-version deployment tests.

Identity analysis uses source attributes and CLR naming conventions. At runtime, configured <xref:Orleans.Runtime.IGrainInterfaceTypeProvider> registrations take precedence over naming conventions, and configured type aliases participate in type formatting. Verify application-specific identity configuration with <xref:Orleans.Metadata.GrainInterfaceTypeResolver.GetGrainInterfaceType*>.
