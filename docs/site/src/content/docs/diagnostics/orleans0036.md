---
title: "ORLEANS0036: Removed serializable type is not retired"
description: Understand and resolve ORLEANS0036 when OrleansContracts.txt contains an active serializable type which source no longer defines.
ms.date: 08/28/2026
ms.topic: reference
---

# ORLEANS0036: Removed serializable type is not retired

| Property | Value |
| --- | --- |
| Category | Versioning |
| Severity | Warning |
| Code fix | Available |

## Cause

An active `serializable` entry in `OrleansContracts.txt` doesn't match any `[GenerateSerializer]` type in the project. The type was removed, or renamed without an `[Alias]` which preserves its recorded identity.

## Impact

Serialized data and deployed silos and clients identify the type by its recorded identity, and the removal isn't recorded as intentional.

## How to fix

For a rename, add `[Alias]` with the recorded identity to the renamed type. Restore the type if its removal was accidental. Otherwise apply **Regenerate OrleansContracts.txt** to mark the entry as `*RETIRED*`. Review the generated diff using the [contract compatibility guidance](../grains/grain-versioning/contract-compatibility-analyzer.md#regenerate-the-manifest).

## Suppress the diagnostic

Suppression is appropriate only when the manifest intentionally contains types owned by another compilation. Prefer one manifest per project so ownership remains explicit.

```ini
[*.cs]
dotnet_diagnostic.ORLEANS0036.severity = none
```
