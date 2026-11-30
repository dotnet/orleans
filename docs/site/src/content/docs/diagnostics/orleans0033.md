---
title: "ORLEANS0033: Record kind or primary-constructor serialization layout changed"
description: Understand and resolve ORLEANS0033 when a [GenerateSerializer] type changes between a record and a non-record type, or gains or loses its primary-constructor section.
ms.date: 08/28/2026
ms.topic: reference
---

# ORLEANS0033: Record kind or primary-constructor serialization layout changed

| Property | Value |
| --- | --- |
| Category | Versioning |
| Severity | Warning |
| Code fix | Not available |

## Cause

The `kind record` or `layout primary-constructor` line recorded in `OrleansContracts.txt` differs from the type's current declaration. Converting a record to a non-record type or a non-record type to a record, such as `record class` to `class` or `record struct` to `struct`, changes the recorded kind. Adding or removing a primary constructor, or changing `IncludePrimaryConstructorParameters`, can change the layout.

## Impact

The generated serializer writes primary-constructor members in their own section, before and independently of the members declared in the type body. Adding or removing that section changes the wire format of every field in the type. The [serialization versioning rules](../host/configuration-guide/serialization.md#versioning-rules) treat record and non-record types as incompatible representations, so a record kind change is reported even when the layout is held constant with `IncludePrimaryConstructorParameters`.

## How to fix

Restore the recorded record kind and layout: keep the type a record or a non-record type as recorded, and keep its effective `IncludePrimaryConstructorParameters` value. A record can set `[GenerateSerializer(IncludePrimaryConstructorParameters = false)]` to keep a body-only layout, and a class or struct can set `IncludePrimaryConstructorParameters = true` to keep a primary-constructor layout. Accept an intentional break by editing or deleting the recorded entry after reviewing the [mixed-version deployment impact](../grains/grain-versioning/contract-compatibility-analyzer.md#serializable-type-schemas).

## Suppress the diagnostic

Suppression is appropriate only when no deployed silo, client, or stored data uses the recorded schema.

```ini
[*.cs]
dotnet_diagnostic.ORLEANS0033.severity = none
```
