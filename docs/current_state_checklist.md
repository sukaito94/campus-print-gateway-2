# Site validation / go-no-go checklist

- [ ] Confirm HP Color LaserJet Enterprise M751, device identity, actual FutureSmart firmware and installed mass storage. Do not change firmware without authorization.
- [ ] In EWS, inspect Security > Access Control / Device User Accounts and General > Job Statistics Settings (labels may vary). Confirm user capacity and supported report export.
- [ ] Export a sanitized sample Device User Statistics Log. Record exact headers, encoding, delimiter, units, cumulative vs per-job semantics, identity field, reset behavior and report scope.
- [ ] Determine whether reliable access-code attribution works without allowance-based limits. HP documents Local Quota alongside access-code enforcement; this is an unresolved gate, not an assumed capability.
- [ ] Test approved Windows HP UPD driver and any other required OS/driver. Valid user, wrong/missing code, guest, shared workstation, alternate direct protocol, mono/color, duplex, copies, cancellation, jam and retry.
- [ ] Verify student with zero/negative external balance continues printing. Verify Linux disconnected does not interrupt printing.
- [ ] Verify device report matches physical output and stable individual identity; compare total counters where available. Check reset, missing row and duplicate report behavior.
- [ ] For FutureSmart 5.5+ with supported storage, inspect scheduled statistics email and test approved SMTP/mailbox; manual export is fallback.
- [ ] Confirm academic term boundary, units, allowance/tariff, school collection authority, dispute handling, retention and data access. Do not charge students before approval.
- [ ] Inventory legacy services and backups. No live changes until approved.
- [ ] Record pass/fail evidence. If identity or counter accuracy fails, no automated individual billing; investigate supported device-side alternatives.
