# process-monitor
Process monitoring and system analysis tool with real-time statistics, process blocking, event logging, and silent alerts.

## Process lifecycle and history (PROC-13–16)

- [ProcessEventDetector](ProcPilot.Infrastructure/Services/ProcessEventDetector.cs) compares process samples using PID and UTC start time when available. The first successful sample is a baseline; its already-running processes do not produce start events. Missing details preserve known identity. A failed sample leaves the baseline intact.
- [ProcessHistoryCoordinator](ProcPilot.Infrastructure/Services/ProcessHistoryCoordinator.cs) polls independently of the UI every second while the application is open. It writes starts and exits through the existing history service. Stable instance IDs and a unique SQLite index prevent duplicate writes on retries. Pending writes are retried in memory with a fresh database scope; they are not a durable queue and may be lost if the application closes while the database remains unavailable.
- [ProcessHistoryStatisticsService](ProcPilot.Infrastructure/Services/ProcessHistoryStatisticsService.cs) counts all recorded launches, sums valid completed durations, and returns the last recorded start. Open rows contribute to the count but not to completed duration. An unknown process has zero launches and no last start.
- The History page reads SQLite, refreshes automatically, and supports an exact process-name filter and statistics. Monitored names normally omit `.exe`. Name lookup uses SQLite `NOCASE`. UTC timestamps are displayed in local time. If Windows cannot provide a start time, the observation time is saved and marked estimated; missing names use `Unknown (PID …)`.

The new migration adds an optional instance ID and an estimated-time flag without deleting existing history. Unique indexes protect both the event instance ID and the PID/start-time pair when the start time is known, including observations from another app instance. Migrations are applied when the application starts.

Polling cannot observe processes that start and exit between samples. If a PID is reused while its start time is unavailable, the detector cannot reliably distinguish the instances. An absent exit time means no exit was recorded, including when ProcPilot was closed; it does not prove a process is still running. Unknown names/times saved at start remain marked as such in history even if later samples can read more details.

### Verify locally

```powershell
dotnet test ProcPilot.Tests/ProcPilot.Tests.csproj
dotnet build ProcPilot.Desktop/ProcPilot.Desktop.csproj
dotnet run --project ProcPilot.Desktop/ProcPilot.Desktop.csproj
```

After opening ProcPilot, start an application, wait at least two seconds, close it, and open History. Enter the process name to see its launch count, completed duration, and last start. The new unit tests use controlled snapshots/events; integration tests use an isolated in-memory SQLite database. Some pre-existing tests still inspect or launch real system processes.
