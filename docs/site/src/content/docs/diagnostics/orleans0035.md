---
title: "ORLEANS0035: Serialized field ID changed"
description: Understand and resolve ORLEANS0035 when a serialized member moves to another field ID or section.
ms.date: 08/28/2026
ms.topic: reference
---

# ORLEANS0035: Serialized field ID changed

| Property | Value |
| --- | --- |
| Category | Versioning |
| Severity | Warning |
| Code fix | Not available |

## Cause

A member recorded in `OrleansContracts.txt` now uses a different field ID, or moved between the primary-constructor section and the type body. Reordering primary-constructor parameters without explicit `[Id]` attributes also changes their IDs.

## Impact

Silos and clients which use the recorded schema read the member's value from the wrong field, or ignore it.

## How to fix

Restore the recorded field ID and section, for example by adding an explicit `[Id]` attribute. The analyzer matches recorded fields by member name, so removing a member and adding a new member with the same name reports the same diagnostic. For an intentional removal, mark the recorded field as `*RETIRED*` in the manifest. See the [contract compatibility guidance](../grains/grain-versioning/contract-compatibility-analyzer.md#serializable-type-schemas).

## Suppress the diagnostic

Suppression is appropriate only when no deployed silo, client, or stored data uses the recorded schema.

```ini
[*.cs]
dotnet_diagnostic.ORLEANS0035.severity = none
```
