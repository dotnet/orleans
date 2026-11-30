---
title: "ORLEANS0033: Primary-constructor serialization layout changed"
description: Understand and resolve ORLEANS0033 when a [GenerateSerializer] type gains or loses its primary-constructor section.
ms.date: 08/28/2026
ms.topic: reference
---

# ORLEANS0033: Primary-constructor serialization layout changed

| Property | Value |
| --- | --- |
| Category | Versioning |
| Severity | Warning |
| Code fix | Not available |

## Cause

The `layout primary-constructor` line recorded in `OrleansContracts.txt` differs from the type's current effective layout. Converting a record to a class or a class to a record, adding or removing a primary constructor, or changing `IncludePrimaryConstructorParameters` can change the layout.

## Impact

The generated serializer writes primary-constructor members in their own section, before and independently of the members declared in the type body. Adding or removing that section changes the wire format of every field in the type.

## How to fix

Restore the recorded layout. A record can set `[GenerateSerializer(IncludePrimaryConstructorParameters = false)]` to keep a body-only layout, and a class or struct can set `IncludePrimaryConstructorParameters = true` to keep a primary-constructor layout. Accept an intentional break by editing or deleting the recorded entry after reviewing the [mixed-version deployment impact](../grains/grain-versioning/contract-compatibility-analyzer.md#serializable-type-schemas).

## Suppress the diagnostic

Suppression is appropriate only when no deployed silo, client, or stored data uses the recorded schema.

```ini
[*.cs]
dotnet_diagnostic.ORLEANS0033.severity = none
```
