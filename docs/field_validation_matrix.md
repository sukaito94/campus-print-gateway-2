# Field Validation Matrix & Windows Diagnostics Guide

**Status: PENDING REAL-HARDWARE FIELD VALIDATION (Windows + HP M751) — Handed off via [HANDOFF.md](../HANDOFF.md).**

This document defines the exact commands and on-site verification matrices required on a real **Windows workstation (standard user + admin elevation for ACL test only)** connected to the target **HP Color LaserJet Enterprise M751**.

> **Important safety rule:** The diagnostics tool never modifies printer settings automatically. All mutating `acl` commands (`test-lock`, `restore`) default to `--dry-run` and require both `--apply` and a SHA-256 verified `--backup-file`.

---

## 1. Build & Prepare Field Diagnostic Binary

On a development machine or the Windows test host (with .NET 10 SDK installed):

```powershell
cd windows-gatekeeper
dotnet publish src\CampusPrint.Gatekeeper.Diagnostics\CampusPrint.Gatekeeper.Diagnostics.csproj -c Release -r win-x64 --self-contained false -o .\publish\diagnostics
```

Or run directly with `dotnet run --project src\CampusPrint.Gatekeeper.Diagnostics -- <args>`.

Verify Windows Event Log channel is enabled before testing Event 307:

```powershell
wevtutil gl Microsoft-Windows-PrintService/Operational
# If enabled: false, enable in an elevated PowerShell prompt:
wevtutil sl Microsoft-Windows-PrintService/Operational /e:true
```

---

## 2. Exact Field Diagnostic Commands

Replace `"HP Color LaserJet M751"` with the exact Windows printer queue name shown in `Get-Printer`.

### 2.1 Capture Raw Spooler + Event 307 + Side-by-Side CSV

```powershell
# Terminal 1 (leave running while performing Matrix A test prints):
.\CampusPrint.Gatekeeper.Diagnostics.exe watch-spooler `
  --printer "HP Color LaserJet M751" `
  --output .\field_data\spooler.jsonl

# After finishing Matrix A test prints (press Ctrl+C in Terminal 1), export Event 307 records:
.\CampusPrint.Gatekeeper.Diagnostics.exe read-event307 `
  --printer "HP Color LaserJet M751" `
  --since-minutes 120 `
  --output .\field_data\event307.jsonl

# Generate side-by-side comparison CSV (never computes TotalPages * dmCopies):
.\CampusPrint.Gatekeeper.Diagnostics.exe correlate `
  --spooler .\field_data\spooler.jsonl `
  --event307 .\field_data\event307.jsonl `
  --output .\field_data\comparison.csv
```

Fill in the `physical_sheets_observed_by_tester` and `notes` columns manually after checking the physical paper tray output.

### 2.2 Safe Printer ACL Inspection, Backup, Test-Lock & Restore

```powershell
# Step 1: Read-only inspection of current SDDL and parsed DACL ACEs
.\CampusPrint.Gatekeeper.Diagnostics.exe acl inspect `
  --printer "HP Color LaserJet M751"

# Step 2: Mandatory backup (stores original DACL SDDL + SHA-256 checksum)
.\CampusPrint.Gatekeeper.Diagnostics.exe acl backup `
  --printer "HP Color LaserJet M751" `
  --backup-file .\field_data\m751_acl_backup.json

# Step 3a: Dry-run preview (default) using remove-allow mode
.\CampusPrint.Gatekeeper.Diagnostics.exe acl test-lock `
  --printer "HP Color LaserJet M751" `
  --backup-file .\field_data\m751_acl_backup.json `
  --mode remove-allow `
  --target-sid WD,BU

# Step 3b: Apply test-lock (elevated Admin prompt only; verify backup exists first!)
.\CampusPrint.Gatekeeper.Diagnostics.exe acl test-lock `
  --printer "HP Color LaserJet M751" `
  --backup-file .\field_data\m751_acl_backup.json `
  --mode remove-allow `
  --target-sid WD,BU `
  --apply

# Step 4: Dry-run and apply exact restore immediately after Matrix B tests
.\CampusPrint.Gatekeeper.Diagnostics.exe acl restore `
  --printer "HP Color LaserJet M751" `
  --backup-file .\field_data\m751_acl_backup.json
.\CampusPrint.Gatekeeper.Diagnostics.exe acl restore `
  --printer "HP Color LaserJet M751" `
  --backup-file .\field_data\m751_acl_backup.json `
  --apply

# Step 5: Confirm restored SDDL matches Step 1
.\CampusPrint.Gatekeeper.Diagnostics.exe acl inspect `
  --printer "HP Color LaserJet M751"
```

*(If `remove-allow` still permits standard-user printing due to an inherited/group ALLOW ACE, repeat Step 3 with `--mode deny-sid --target-sid BU` or the specific standard kiosk account SID, then immediately restore with Step 4. `deny-sid` refuses `WD`/`S-1-1-0` and `AU`/`S-1-5-11`, because SYSTEM and Administrators are members of those groups and a DENY would hit them too.)*

---

## 3. Field Test Matrices

### Matrix A — Page / Copy / Duplex / Color / Cancel / Jam Counting Verification

Goal: determine what `JOB_INFO_2W` (`TotalPages`, `PagesPrinted`), `DEVMODEW` (`dmCopies`, `dmDuplex`, `dmColor`), Event 307 (`PagesPrinted`), and M751 physical output actually report. **Do NOT assume `TotalPages * dmCopies` is reliable.**

| Case | Application | Logical Pages | Copies | Duplex | Color | Special Action | Check in `comparison.csv` vs Physical Output |
|---|---|---|---|---|---|---|---|
| A1 | Word | 3 | 1 | Simplex | BW | Normal | Does `TotalPages` == `Event307` == 3? |
| A2 | Word | 3 | 3 | Simplex | BW | Normal | Does driver emit `TotalPages=3, dmCopies=3` or `TotalPages=9, dmCopies=1`? What does Event 307 report? |
| A3 | Adobe Reader / Edge PDF | 4 | 2 | Duplex | BW | Normal | Compare `Event307Pages` vs physical sheets (4 vs 8 impressions vs 4 sheets). |
| A4 | Chrome (HTML/PDF) | 3 (2 BW + 1 Color) | 1 | Simplex | Auto/Color | Normal | Verify whether Windows/M751 queue separation (`M751-BW` vs `M751-Color`) is required for tariff accuracy. |
| A5 | Word | 5 | 2 | Duplex | Color | Cancel mid-print on printer/Windows | Record what Spooler `PagesPrinted`, status flags, and Event 307 report vs sheets actually ejected. |
| A6 | Word | 6 | 1 | Simplex | BW | Simulate out-of-paper / jam recovery | Verify whether retry creates a second `windows_job_id` or inflates Event 307. |

### Matrix B — Standard-User Printer ACL & Gate Interception Verification

Goal: validate whether printer ACL toggling can actually block a standard Windows user from submitting jobs—and test bypass paths. **Do not treat ACL refresh or job deletion as reliable until every row passes.**

| Case | Test Scenario | Expected Pass Criterion | Observe & Record |
|---|---|---|---|
| B1 | Standard user prints while ACL is `remove-allow` locked | App shows access denied or job never enters spooler; 0 sheets leave M751 | Check if any ACE (`Authenticated Users` `AU`, custom group) still grants print. |
| B2 | Standard user prints while ACL is `deny-sid` locked | Print fails immediately without spooling to M751 | Confirm Administrator session is not permanently locked out (`acl restore --apply` works). |
| B3 | App has print dialog open BEFORE lock flips from `UNLOCKED` to `LOCKED` | Submitting after lock is blocked or caught without charging next user | Test Word / Chrome kept open across lock transition. |
| B4 | Standard user tries adding a second IP/WSD/IPP printer pointing to M751 | Blocked by Windows standard-user policy + network/printer ACL | Verify if `SeLoadDriverPrivilege` / Point-and-Print allows bypass. |
| B5 | Direct network bypass (laptop/phone via RAW 9100, IPP 631, LPR 515, AirPrint) | Network/M751 ACL allows ONLY approved kiosk IP(s) | Record which M751 ports remain open from student subnet. |
| B6 | Post-test restore | `acl inspect` SDDL matches pre-test backup SHA-256 exactly | Confirm normal printing works again. |

### Matrix C — On-Site Operational Flow Checks

| Case | Scenario | Verification |
|---|---|---|
| C1 | Two-user switch (Student A still printing -> Student B swipes) | Confirm station stays `DRAINING`, Student B cannot start until A finishes, and A's job stays billed to A. |
| C2 | Linux accounting server unreachable during swipe & print | Confirm cached student unlocks (`OFFLINE_CACHE`), job stores in local outbox, and catch-up sync posts once Linux returns without duplicating `event_uid`. |
| C3 | Student with negative confirmed balance swipes | Confirm Linux `/authorize` returns `allowed=true` and printing proceeds normally. |
| C4 | Stuck drain: Student A's job paused/jammed in the queue, A requests lock | Station stays `DRAINING`; after `DrainStallTimeout` (default 10 min) with no progress it locks by itself, the job appears in Linux `EXCEPTION_REVIEW` as `INTERRUPTED_BY_DRAIN_TIMEOUT` with the original `event_uid`, and Student B can then unlock. Record whether the real watcher keeps updating telemetry during a long legitimate job (it must, or long jobs would be cut off). |
| C5 | Operator runs `deactivate-station` for this kiosk, then a cached student swipes | Unlock is denied with `STATION_REJECTED_HTTP_401` (no offline-cache fallback); queued events stay in the local outbox and post after `activate-station`. |
| C6 | Unknown card swiped while Student A is unlocked | A's session stays `UNLOCKED` and is not drained or closed. |
| C7 | 5 unknown cards within 1 minute, then a valid card | Valid card gets `TOO_MANY_FAILED_UNLOCKS` until the cooldown (default 60 s) ends, then unlocks normally. |

---

## 4. Current Implementation vs Verification Status

> **Helper Scripts, CI Bundle & Synthetic Fixtures:**
> - Prebuilt `windows-diagnostics-win-x64` bundle (with `.exe` + `.ps1` + this matrix) is published on GitHub Actions by [.github/workflows/ci.yml](../.github/workflows/ci.yml).
> - Read-only Windows prereq check: [windows-gatekeeper/scripts/verify-field-prereqs.ps1](../windows-gatekeeper/scripts/verify-field-prereqs.ps1)
> - Matrix A automated capture wrapper: [windows-gatekeeper/scripts/run-matrix-a-capture.ps1](../windows-gatekeeper/scripts/run-matrix-a-capture.ps1)
> - Synthetic roster fixtures (for smoke tests): [samples/sample_roster.csv](../samples/sample_roster.csv) and [samples/sample_roster_card_replacement.csv](../samples/sample_roster_card_replacement.csv)

| Component / Requirement | Implemented | Automatically Verified (Dev Environment) | Pending Windows + HP M751 Field Test |
|---|---|---|---|
| Linux SQLite ledger (`students`, `student_cards`, `raw_print_events`, `confirmed_charges`, `adjustments`, `exceptions`, `balances` view) | Yes | Yes (`pytest`, 18/18 passed) | Production sizing & backup schedule |
| Roster CSV import/update & card replacement preserving `student_id` history | Yes | Yes (`test_roster_import.py`) | Real department CSV format check |
| Station API auth (`scrypt` hashed keys, activate/deactivate), ops CLI, `verify-batch`, `reject-event`, WAL-safe `backup-db` + TLS/systemd/Docker templates | Yes | Yes (`test_station_auth_and_privacy.py`, `test_ops_and_backup.py`, Docker container smoke test) | Production TLS / reverse proxy setup |
| Idempotent `/usage-events` (`200` duplicate ignore, `409` conflict exception) & raw-vs-confirmed separation | Yes | Yes (`test_idempotent_events_and_verification.py`) | Tariff policy approval (`policy_version`) |
| Negative balance continuation, settlement CSV & unverified raw CSV export | Yes | Yes (`test_negative_balance_and_settlement.py`, `test_ops_and_backup.py`, `LiveLinuxIntegrationTests`) | School administrative collection rules |
| Windows `LOCKED` / `UNLOCKED` / `DRAINING` state machine, immutable job binding, Named Pipe IPC, worker coordinator & `Service` host skeleton | Yes (`Core` + `Service` skeleton) | Yes (`GatekeeperStateMachineTests`, `IpcAndCoordinatorTests` incl. Named Pipe E2E; `Service` published `win-x64`) | Integration with live Windows Service host + real `IPrinterGateController` + NFC UI |
| Windows SQLite Outbox, persisted `event_uid`, offline cache unlock, restart recovery | Yes (`Core`) | Yes (`OutboxAndRestartRecoveryTests`, `LiveLinuxIntegrationTests`) | Live power-loss test on kiosk PC |
| Cross-stack C# -> FastAPI HTTP end-to-end & real offline outage recovery | Yes | Yes (`LiveLinuxIntegrationTests`) | Production LAN latency / firewall check |
| Windows Spooler `JOB_INFO_2W` + `DEVMODEW` watcher & Event 307 XML reader (privacy-safe) | Yes (`Diagnostics`, published `win-x64`) | Partial (XML stripping, SDDL helper, CSV correlator tested via xUnit; `win-x64` publish verified) | **Required:** Live Matrix A test on Windows + HP M751 driver |
| Printer SDDL ACL backup, dry-run/apply test-lock & restore tool | Yes (`Diagnostics` + `Core`) | Partial (SDDL parser, SHA-256 backup check, `RemoveAllow`/`DenySid` guards tested via xUnit) | **Required:** Live Matrix B test under Windows standard user + HP M751 |


