---
title: "ORLEANS0031: Serializable type schema not recorded"
description: Understand and resolve ORLEANS0031 when OrleansContracts.txt lacks the current serialization schema of a [GenerateSerializer] type.
ms.date: 08/28/2026
ms.topic: reference
---

# ORLEANS0031: Serializable type schema not recorded

| Property | Value |
| --- | --- |
| Category | Versioning |
| Severity | Warning |
| Code fix | Available |

## Cause

A source type with `[GenerateSerializer]` has no active `serializable` entry in `OrleansContracts.txt`, or its entry differs from the current schema in a compatible way. Compatible differences include an added field, a removed field, a renamed field with an unchanged ID, and a numeric field type changed within its family.

## Impact

The manifest doesn't record the current schema, so later changes to the type can't be compared with the schema that is already deployed.

## How to fix

Apply **Regenerate OrleansContracts.txt** to record the current schema of every serializable type in the project. Regeneration retires removed fields so their IDs remain reserved for compatible types. Review the generated diff using the [contract compatibility guidance](../grains/grain-versioning/contract-compatibility-analyzer.md#serializable-type-schemas).

## Suppress the diagnostic

Suppression is appropriate only when another process tracks the serialization schemas of the project.

```ini
[*.cs]
dotnet_diagnostic.ORLEANS0031.severity = none
```
