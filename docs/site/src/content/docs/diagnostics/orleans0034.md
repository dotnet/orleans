---
title: "ORLEANS0034: Serialized field type changed incompatibly"
description: Understand and resolve ORLEANS0034 when a serialized field ID holds a type which is incompatible with OrleansContracts.txt.
ms.date: 08/28/2026
ms.topic: reference
---

# ORLEANS0034: Serialized field type changed incompatibly

| Property | Value |
| --- | --- |
| Category | Versioning |
| Severity | Warning |
| Code fix | Not available |

## Cause

A member uses a field ID whose type recorded in `OrleansContracts.txt` belongs to a different type or numeric family. The recorded field can be active or `*RETIRED*`. Numeric types are compatible within these families: `byte`, `ushort`, `uint`, `ulong`, and `UInt128`; `sbyte`, `short`, `int`, `long`, and `Int128`; and `Half`, `float`, `double`, and `decimal`.

## Impact

Silos and clients which use the recorded type fail to read the field, or read it as a different value.

## How to fix

Restore the recorded field type, or assign a new, unused field ID to the member with the new type. Accept an intentional break by editing or deleting the recorded field after reviewing the [mixed-version deployment impact](../grains/grain-versioning/contract-compatibility-analyzer.md#serializable-type-schemas).

## Suppress the diagnostic

Suppression is appropriate only when no deployed silo, client, or stored data uses the recorded schema.

```ini
[*.cs]
dotnet_diagnostic.ORLEANS0034.severity = none
```
