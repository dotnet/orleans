---
title: "ORLEANS0032: Serialized base type changed"
description: Understand and resolve ORLEANS0032 when the serialized base type of a [GenerateSerializer] type differs from OrleansContracts.txt.
ms.date: 08/28/2026
ms.topic: reference
---

# ORLEANS0032: Serialized base type changed

| Property | Value |
| --- | --- |
| Category | Versioning |
| Severity | Warning |
| Code fix | Not available |

## Cause

The `base` line recorded for a serializable type in `OrleansContracts.txt` differs from the type's current serialized base type. The diagnostic reports an added, removed, or changed base type.

## Impact

Serialized data contains the fields of each type in the hierarchy, starting with the base type. Silos and clients which use the recorded hierarchy can't read data written with the new hierarchy, and the reverse.

## How to fix

Restore the recorded base type. To use a new hierarchy, define a new type with a distinct identity and migrate the data to it. Accept an intentional break by editing or deleting the recorded entry after reviewing the [mixed-version deployment impact](../grains/grain-versioning/contract-compatibility-analyzer.md#serializable-type-schemas).

## Suppress the diagnostic

Suppression is appropriate only when no deployed silo, client, or stored data uses the recorded schema.

```ini
[*.cs]
dotnet_diagnostic.ORLEANS0032.severity = none
```
