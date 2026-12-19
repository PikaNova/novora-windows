# Novora.MaintenanceCore

`Novora.MaintenanceCore` is the shared transaction layer used by `NovoraUpdater.exe`. It owns the global maintenance lock, an atomic JSON journal, ordered plan stages, and failure compensation. Each operation keeps its own sequence and recovery action; the coordinator does not interpret deployment, PostgreSQL, service, or uninstall details.

## Current plans

- Complete setup keeps separate fresh-install and existing-install plans. The existing-install plan uses the durable Windows install snapshot and service recovery scripts, preserving PostgreSQL.
- Online client and application updates and application recovery wrap their existing `UpdateEngine` work in coordinator plans.
- Managed-file repair calls `repair-install.ps1`; an interrupted repair is rolled back before another repair starts.
- Uninstall is forward-recoverable. The default plan preserves data; the explicit full-delete plan removes the data directory only after the other cleanup steps succeed. Its journal is outside that directory and is removed after successful completion.

`updater/state.json`, `windows-install-recovery.json`, and the repair marker remain operation-specific state. A stale or abandoned transaction must be resumed through its matching plan; a different plan is blocked until recovery is complete.

## API

- `MaintenanceCoordinator(journalPath)` uses `Global\\Novora.DatabaseMaintenance`.
- `RunAsync(MaintenancePlan, token)` runs stages in order and returns a durable terminal journal. Check `Status`; `RecoveryRequired` means the plan's automatic recovery did not finish. A busy lock throws `MaintenanceBusyException`.
- `ReadJournal()` and `NeedsRecovery(...)` expose persisted state. `Running`, `RollingBack`, and `RecoveryRequired` block normal plans. A plan marked `IsRecovery` may process its matching operation-specific recovery. Recovery plans can provide `RecoverablePlanIds`; the coordinator checks this allowlist after acquiring the shared lock, preventing a recovery command from taking over a different operation that started after an entry precheck.
- Each stage has an `ExecuteAsync` callback and may have a `RollbackAsync` compensation. On failure, the coordinator compensates the failing stage first, followed by completed stages in reverse order. Uninstall plans deliberately have no reverse compensation and resume forward on retry.

Journal exception messages are persisted. Do not include secrets, SQL, command lines, or raw exception dumps in them.

## Build

The project targets `net10.0`, uses only the .NET base class library, and builds through the Updater project reference. It can also be built independently with `dotnet build Novora.MaintenanceCore/Novora.MaintenanceCore.csproj`.