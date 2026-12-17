---
title: Reminder implementation
description: Explain reminder ownership, durable table reconciliation, scheduling, and delivery behavior inside Orleans.
ms.date: 08/21/2026
ms.topic: concept-article
---

# Reminder implementation

Reminders are durable schedules with volatile local execution. A reminder row is stored in an `IReminderTable`; the silo responsible for the grain's consistent-ring range loads that row into `LocalReminderService` and runs the schedule locally. The table is the source of truth for registration, while the local `ReminderData` state is a cache and timer.

## Registration and ownership

`ReminderRegistry` validates names, due times, periods, and the configured minimum period before forwarding the operation to the grain service for the grain's current owner. After the responsibility check and any startup wait, `LocalReminderService` adds the requested due time to the current UTC time to set the first occurrence. It upserts the row and reconciles its local entry using the returned ETag. Conditional removal succeeds for the matching ETag and preserves newer registrations.

The reminder service is a grain service attached to the consistent ring. Ownership changes when membership changes. Each service immediately stops reminders outside its new ownership and queues reads of newly acquired ranges. Notifications which preserve or reduce ownership reuse the already loaded schedules.

## Refresh and reconciliation

After the reminder table starts successfully, the service loads its owned ranges, staggers the first periodic refresh, and refreshes healthy ranges at <xref:Orleans.Hosting.ReminderOptions.RefreshReminderListPeriod>. Each read compares the table sequence with local mutations, starts or updates owned entries whose next tick is within <xref:Orleans.Hosting.ReminderOptions.ReminderLoadingWindow>, and stops entries which disappeared or no longer fall within the loading window. A local sequence prevents a concurrent registration or removal from being overwritten by an older read result.

Startup, ownership changes, and periodic refreshes share one reconciliation worker per silo, with one range read in flight at a time. During startup, registration and removal can proceed as soon as the service loads the grain's range. Updates can continue for ranges the silo retains across ownership changes. Updates to reacquired ranges wait for a fresh read. If the silo loses ownership while an update waits, the update can proceed against the table and the current owner reconciles the schedule.

The 20-second startup wait measures stalls. Loading new coverage renews the wait, so an update can outlast the caller's response timeout and still reach storage. Pass a cancellation token to bound the wait. The service announces readiness once every currently owned range has loaded at least once during continuous ownership. Successful reads count across startup attempts. If a later refresh of a loaded range fails, the service retains its schedules and retries the refresh.

Full refresh requests coalesce and subsume queued reads. Membership changes clip pending and in-flight work to continuously owned coverage. When ownership changes during a read, the worker discards the snapshot and requeues the retained portion. A failed read puts only that retained portion on cooldown. Each acquisition queues a fresh read, including when a range returns to the same silo.

Startup and periodic refreshes advance when table reads finish. Reconciliation callers also wait for stopped deliveries to drain. Failed ranges wait for the next startup attempt during initialization. After startup, each failed range backs off independently from the time its read fails. The worker interleaves eligible retries with ongoing scans. Membership notifications and full refreshes respect each cooldown while newly acquired ranges can load immediately.

Retry cooldowns use monotonic elapsed time, so adjusting the silo's UTC clock preserves the remaining delay. When every owned range has failed, the silo waits for all cooldowns to expire and retries one range at a time with shared backoff. A successful read lets the remaining ranges resume independent retries.

The service tracks the earliest tick outside the loading window for each range, including local registrations and the next occurrence of recurring reminders. It retains these deadlines for ranges it continues to own. When a tick comes within half a loading window, a timer wakes an idle worker or the running worker revisits the range between ordinary reads. The worker interleaves at most one revisit per ordinary read so the scan keeps progressing. Size the window for the provider's read latency and backlog: an individual slow read or sustained overload can still delay delivery.

The reminder table contract returns every row in the owner's consistent-hash range. A refresh therefore transfers and materializes all owned rows before applying the loading window. Resident schedules scale with reminders due within the window, while refresh I/O, deserialization, and peak allocations scale with all reminders owned by the silo.

Reminder ownership uses periodic reconciliation. A brief ownership overlap during membership convergence is possible; ETags, responsibility checks, and the service's delivery state converge the overlap toward the current owner.

## Tick delivery

Each local reminder reports one of three states: stopped, running, or tombstone. A stopped reminder keeps its run task inactive. A running reminder computes the next due time from the stored start time and period, waits using the reminder `TimeProvider`, and invokes the target grain through the normal messaging path. A tombstone records a stop reason while refresh reconciliation observes the scheduling decision.

On each silo, deliveries for the same grain and reminder name run one at a time. If reconciliation evicts a reminder during its callback, a replacement waits for that callback to finish before scheduling the next occurrence on the persisted cadence. Other reminders continue independently.

Each delivery owns an `AdmissionGate` token through callback completion and outcome reporting. Pausing delivery closes admission, waits for admitted deliveries to finish, and then stops the local reminder loops. Cancellation of a stop wait releases the caller while draining and cleanup continue. The service continues tracking ownership during the pause. A concurrent start waits for cleanup, reconciles the current ring range, and refreshes local schedules from durable rows.

The provider durably stores the schedule, while owners generate individual ticks in memory. After owner or process failure, the next owner reconstructs the schedule and calculates the next delivery from current time. Applications reconcile timing gaps from durable business state, and idempotent callbacks tolerate duplicate execution.

## Storage and operational boundaries

The in-memory table is suitable for development only. Production tables provide the durability and concurrency behavior required for ownership changes, but their consistency and availability characteristics remain provider-specific. Table startup is part of silo lifecycle initialization; failure to open the configured table prevents normal reminder service startup.

The [reminders guide](../grains/reminders.md) covers registration and application behavior. Reminder persistence, ring movement, refresh intervals, and callback failures determine observed scheduling behavior.

Source: [`LocalReminderService`](https://github.com/dotnet/orleans/blob/main/src/Orleans.Reminders/ReminderService/LocalReminderService.cs), [`ReminderRegistry`](https://github.com/dotnet/orleans/blob/main/src/Orleans.Reminders/ReminderService/ReminderRegistry.cs), and [`IReminderTable`](https://github.com/dotnet/orleans/blob/main/src/Orleans.Reminders/SystemTargetInterfaces/IReminderTable.cs).
