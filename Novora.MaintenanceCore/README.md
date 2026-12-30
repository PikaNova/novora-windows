# Novora.MaintenanceCore

`Novora.MaintenanceCore` is the shared transaction layer used by `NovoraUpdater.exe`. It owns the global maintenance lock, an atomic JSON journal, ordered plan stages, and failure compensation. Each operation keeps its own sequence and recovery action; the coordinator does not interpret deployment, PostgreSQL, service, or uninstall details.

## Current plans

- Complete setup keeps separate fresh-install and existing-install plans. The existing-install plan uses the durable Windows install snapshot and service recovery scripts, preserving PostgreSQL.
- Online client and application updates and application recovery wrap their existing `UpdateEngine` work in coordinator plans.
- Web/API component updates, Windows management-component updates, and Node.js runtime updates each enter through their own plans. Windows management files use a signed per-file package and durable snapshots; ServiceHost returns to its prior running state, and Updater replacement is handed to `NovoraUpdateHelper.exe`, which waits for the parent process and takes the same global coordinator lock before replacing files. Node.js runtime uses versioned directories and an active pointer; interrupted runtime deployment restores the prior pointer and service state.
- When a Web/API release requires a specific control-center version, the UI can run both compatible updates in order and reports a partial commit if the second plan fails. The two updates still have separate coordinator journals; there is no durable combination journal to resume the second step after a power loss.
- Managed-file repair calls `repair-install.ps1`; an interrupted repair is rolled back before another repair starts.
- Uninstall is forward-recoverable. The default plan preserves data; the explicit full-delete plan removes the data directory only after the other cleanup steps succeed. Its journal is outside that directory and is removed after successful completion.

`updater/state.json`, `windows-install-recovery.json`, and the repair marker remain operation-specific state. A stale or abandoned transaction must be resumed through its matching plan; a different plan is blocked until recovery is complete.

## API

- `MaintenanceCoordinator(journalPath)` uses `Global\\Novora.DatabaseMaintenance`.
- `RunAsync(MaintenancePlan, token)` runs stages in order and returns a durable terminal journal. Check `Status`; `RecoveryRequired` means the plan's automatic recovery did not finish. A busy lock throws `MaintenanceBusyException`.
- `ReadJournal()` and `NeedsRecovery(...)` expose persisted state. `Running`, `RollingBack`, and `RecoveryRequired` block normal plans. A plan marked `IsRecovery` may process its matching operation-specific recovery. Recovery plans can provide `RecoverablePlanIds`; the coordinator checks this allowlist after acquiring the shared lock, preventing a recovery command from taking over a different operation that started after an entry precheck.
- Each stage has an `ExecuteAsync` callback and may have a `RollbackAsync` compensation. When a normal plan fails, the coordinator compensates the failing stage first, followed by completed stages in reverse order. If a recovery plan itself fails, the coordinator keeps the journal at `RecoveryRequired`, records the recovery exception in `RecoveryFailure`, and does not compensate the recovery stage; the original transaction failure remains in `Failure`. Uninstall plans deliberately have no reverse compensation and resume forward on retry.

Journal exception messages are persisted. Do not include secrets, SQL, command lines, or raw exception dumps in them.

## Build

The project targets `net10.0`, uses only the .NET base class library, and builds through the Updater project reference. It can also be built independently with `dotnet build Novora.MaintenanceCore/Novora.MaintenanceCore.csproj`.
