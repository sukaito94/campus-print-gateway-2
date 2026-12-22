# Windows Gatekeeper & Field Diagnostics (.NET 10 LTS)

Contains:

1. **`src/CampusPrint.Gatekeeper.Core` (`net10.0`)**:
   - `LOCKED` / `UNLOCKED` / `DRAINING` gatekeeper state machine with immutable session+student job binding at job acceptance.
   - `GatekeeperWorkerCoordinator`: periodic watchdog expiration, outbox flush, roster cache sync, and station heartbeat loop.
   - `GatekeeperIpcDispatcher`, `NamedPipeIpcServer` & `NamedPipeIpcClient`: Named Pipe JSON-lines IPC (`get_status`, `unlock`, `request_lock`) for the future desktop kiosk UI.
   - `DryRunNoOpPrinterGateController`: explicit non-blocking placeholder pending Matrix B validation.
   - SQLite local store (WAL mode): cached roster for offline card authorization, session state, in-flight jobs, and persistent Outbox with `event_uid` generated once and preserved across retries and restart recovery.
   - HTTP client & idempotent `OutboxSyncWorker` talking to `linux-accounting`.
   - Pure managed diagnostics helpers: Event 307 XML parser (explicitly strips `DocumentName`), Spooler + Event 307 side-by-side correlator (never assumes `TotalPages * dmCopies`), and printer SDDL ACL backup/diff/restore logic.

2. **`src/CampusPrint.Gatekeeper.Service` (`net10.0-windows`)**:
   - Windows Service host skeleton (`AddWindowsService`), startup recovery (`RecoverOnStartupAsync`), periodic maintenance loop (`GatekeeperWorkerCoordinator`), and ACL-protected Named Pipe IPC listener (`Interactive` + `SYSTEM` + `Administrators`).
   - Currently wires `DryRunNoOpPrinterGateController` and `appsettings.example.json` (no real printer blocking until Matrix B passes).

3. **`src/CampusPrint.Gatekeeper.Diagnostics` (`net10.0-windows`)**:
   - Win32 Spooler watcher (`EnumJobsW` `JOB_INFO_2W` + `DEVMODEW` byte-offset inspection, never reading `pDocument`).
   - Windows `Microsoft-Windows-PrintService/Operational` Event ID 307 reader.
   - Printer ACL inspection, SHA-256 verified backup, dry-run/apply test-lock, and restore CLI.
   - Defaults to read-only / `--dry-run`; never modifies live Windows settings unless `--apply` and a verified `--backup-file` are supplied.

4. **`scripts/`**:
   - `verify-field-prereqs.ps1`: read-only check of Windows printers, user privilege level, .NET runtime, Event Log status, and optional Linux API health probe.
   - `run-matrix-a-capture.ps1`: guides Matrix A capture (`watch-spooler` -> `read-event307` -> `correlate`).

5. **`tests/CampusPrint.Gatekeeper.Core.Tests` (`net10.0`, xUnit)**:
   - Automated unit tests, Named Pipe E2E tests, and live cross-stack HTTP integration test against `linux-accounting`.

See [docs/field_validation_matrix.md](../docs/field_validation_matrix.md) for field commands and HP M751 validation matrices.


