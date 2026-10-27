---
title: Orleans migration guides
description: Plan upgrades to Orleans 11 or Orleans 10, preserving application, provider, deployment, and rollback compatibility.
ms.date: 12/16/2026
ms.topic: how-to
ms.custom: migration-guide
---

# Orleans migration guides

Use the guide that matches the Orleans major version currently deployed in production.

| Starting version | Recommended path | Guide |
|------------------|------------------|-------|
| Orleans 10.x | Validate 10.4.2, preserving existing directory partition identities, then upgrade to Orleans 11 | [Upgrade Orleans 10.x to 11](migration/10-to-11.md) |
| Orleans 9.x | Update to the latest 9.x patch, then upgrade to Orleans 10.x | [Upgrade Orleans 9.x to 10.x](migration/9-to-10.md) |
| Orleans 8.x | Update to Orleans 8.2, validate Orleans 9.2, then upgrade to Orleans 10.x | [Upgrade Orleans 8.x to 10.x](migration/8-to-10.md) |
| Orleans 7.x | Update to the latest 7.2 patch, then validate each supported major-version checkpoint | [Upgrade Orleans 7.x to 10.x](migration/7-to-10.md) |
| Orleans 3.x or earlier | Migrate to Orleans 7 in a separate cluster before continuing sequentially | [Archived Orleans 3.x to 7.x notes](migration/3-to-7-archive.md) |

> [!IMPORTANT]
> Use a parallel (blue-green) deployment by default when crossing major versions. Orleans limits its mixed-runtime compatibility guarantee to one major-version family. Qualify the exact runtime, provider, directory, and application versions before considering a mixed-major rollout.

## What every upgrade must preserve

Before changing packages, record the following compatibility contract:

- The Orleans, .NET, provider, and database versions currently deployed.
- The grain interface and serialized type assemblies used by every silo and client.
- Stable serializer member IDs and type aliases for data in grain storage, streams, reminders, and queued messages.
- The clustering, persistence, reminder, stream, and grain-directory providers and their schema versions.
- Explicit values for behavior-sensitive options, including request cancellation, placement, grain directory caching, and timer interleaving.
- A backup or recovery point for durable state and provider metadata.

See [Upgrade deployment and rollback](migration/deployment-and-rollback.md) before choosing a deployment strategy.

## Activation metric schema update

**Release note for the next release:** Activation lifecycle counters, latency histograms, and population gauges now include `grain_type`, using the canonical `GrainId.Type.ToString()` identity. `orleans-grains` migrates from the `type` key containing a CLR implementation name to `grain_type` containing that canonical identity. Explicitly named grains and constructed generic grains can therefore have different values as well as a different key.

Update dashboard groupings, filters, recording rules, and OpenTelemetry views to retain `grain_type`. For a mixed-version rollout, use the emitting service version to select the old or new schema. Map old CLR names to canonical names using the deployment's grain-type registrations before combining series. Count each emitter's series once in combined views.

Activation gauges now emit a snapshot for each cached type, including zero after the last activation leaves. Obtain cluster totals by summing the latest fresh observation from each silo and type. Preserve emitter identity through export and configure stale-series expiry in the backend. Lifecycle counters retain additive event semantics: summing their per-type increases over the same interval recovers total event volume.

The shutdown counter retains its historical additional event for each nonempty collection batch with only `via=collection`; individual shutdown events carry their activation's canonical type. Include both typed and untyped contributions when aggregating total shutdown events. The collection-scan counter retains scan-level measurements. `orleans-system-targets` retains its `type` key, and management grain statistics retain CLR display names with per-silo accounting.

See the [metrics catalog](host/monitoring/metrics-catalog.md#grain-type-identity-and-aggregation) for units, lifecycle outcomes, population scopes, and aggregation.

## MySQL provider scripts in Orleans 11.0.0-preview.1

The ADO.NET MySQL scripts support MySQL 8.4 and MariaDB. Streaming procedures lock message batches before dequeueing, confirming, or evicting them, and apply the configured retry limit, eviction batch size, and dead-letter retention. Membership insertion advances the membership version only when a new silo row is inserted.

For a new or existing database, run `src/AdoNet/Shared/MySQL-Main.sql`, then the canonical script for each provider in use from the same release:

- Clustering: `src/AdoNet/Orleans.Clustering.AdoNet/MySQL-Clustering.sql`.
- Streaming: `src/AdoNet/Orleans.Streaming.AdoNet/MySQL-Streaming.sql`.

Schedule a maintenance window and stop all silos using the affected databases. Run each complete script with a MySQL-compatible client that supports `DELIMITER`, then restart the silos after every required script succeeds. The scripts create missing tables and refresh the provider's procedures and query catalog while preserving membership data, message sequence numbers, queued messages, and dead letters. Each procedure replacement commits through separate DDL statements; if execution is interrupted, rerun the complete script before restarting the silos.

## Package version policy

Keep `Microsoft.Orleans.*` packages on the same release. Use one patch version for regular packages and the corresponding alpha builds for experimental packages. See the [Orleans 11 package set and .NET requirements](migration/10-to-11.md#align-packages-and-rebuild). For solutions that use NuGet Central Package Management, declare the versions in `Directory.Packages.props` and omit versions from project-level `PackageReference` items. Select provider dependencies supported by the target runtime and provider.

For related guidance, see:

- [Orleans serialization](host/configuration-guide/serialization.md)
- [Deploy new versions of grains](grains/grain-versioning/deploying-new-versions-of-grains.md)
- [ADO.NET provider configuration](host/configuration-guide/configuring-ado-dot-net-providers.md)
- [Deployment troubleshooting](deployment/troubleshooting-deployments.md)
