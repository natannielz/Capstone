# Unit Toko progress

- **Done:** 20 Dec on feat/linux-evidence (PR 11 into staging, contains PR 10): private evidence storage and OCR/PDF/image/video helpers run on Linux with the same guarantees (cgroup v2, Landlock, seccomp, owner+mode storage, pinned Tesseract 5.5.3); all 8 Linux test classes green in CI, Windows classes unchanged. Unit Toko runs on the owner's Ubuntu VPS (https://unittoko.222.167.203.79.sslip.io, release1, login and evidence off, empty database). Still 13/15.
- **Done (23 Dec):** first-admin command `bootstrap-access-admins` (two invitations, maker-checker kept, 6/6 tests), pidfd_send_signal denied in the helper sandbox (CI green), resumable Mongo bootstrap, second review 8/10 posted on PR 11; VPS runs 1c82c591 with identity keys prepared, Auth0 still off.
- **Done (23 Dec, later):** security check. ASP.NET packages 10.0.12 → 10.0.16 (December patch), dev-tool npm advisories fixed (cross-spawn, minimatch); production npm and NuGet have no known vulnerabilities; frontend 1570/1570, identity tests 94/94. VPS: app config, Mongo (localhost, auth on), TLS and backups are fine. SSH hardened the same day with the owner's yes: root signs in by key only, fail2ban bans after 5 failed tries for 1 hour (owner IP exempt). The VPS API and worker were redeployed with 10.0.16 the same day (28147701, no migration; health ready, login reaches Auth0; old dirs kept as `*.prev-20261223T141023Z`). On 24 Dec, with the owner's yes, Ubuntu was fully updated (98 packages, kernel 6.8.0-163) and rebooted; every service incl. Minecraft and the bots came back.
- **Next:** (1) Auth0 login is on; owner picks two verified emails (owner + approver), creates them in Auth0, then `bootstrap-access-admins` runs the same day. (2) Merge PR 10, then PR 11 (review 8/10 posted), after dispatching Focused quality for the authority regression. (3) Open decisions: sample data on the VPS, tesserocr wheel as a release asset, PdfRasterProtocol.WheelSha256 schema fix, the Linux-failing Unsupported_host test. (4) Then switch evidence/OCR on in the VPS.
- **Blockers:** first admins need the owner's two emails. Open review notes: aging reports have no read audit of their own; the payment audit trail leaves out procurement settlement, disbursement and supplier-bank decisions.

## 13/15 passing

| ID | Journey | Passes | Evidence |
| --- | --- | --- | --- |
| J01 | Guest browses the sample catalog and signs in | **yes** | 1 Nov on feat/j01-guest-catalog: CatalogPublicSampleTests 12/12 (samples only, no price, no private photo, non-sample hidden). Signed-out staff URL redirect proven by the catalog identifier and stock release browser rehearsals; buyer redirect by the frontend unit tests |
| J02 | Buyer fills the keranjang and checks out an order | **yes** | 31 Oct on main: OrderSubmission, OrderView and FunctionGap (second order, buyer cancellation) browser tests green |
| J03 | Order to dispatch to receipt across personas | **yes** | 31 Oct on main: Golden A1 (`Golden_order_to_receipt_across_personas_shows_each_result_and_order_number`) green |
| J04 | Invoice release to verified buyer payment | **yes** | 1 Nov on feat/j04-buyer-paid: Golden A2 (`Golden_invoice_release_to_verified_payment_across_personas_shows_each_result_and_invoice_number`) green, j04-paid-a2-green: release by two people, numbered invoice, proof + advisory OCR, checker correction and verification, keuangan-tagihan allocation (F-007), buyer sees Lunas on `/billing/invoices`; money end state asserted in Mongo |
| J05 | Procurement request to received and valued goods | **yes** | 1 Nov on feat/j05-procurement: Golden B (request → SP- → arrival → koli received) plus Funding, Disbursement, Inspection, QualityAcceptance, StockReceipt, StockValuation, SupplierPayable and Settlement browser tests green |
| J06 | Substitution proposal and buyer consent | **yes** | 31 Oct on main: OrderSubstitutionBrowserTests green |
| J07 | Returns, replacement, credit and refund | **yes** | 18 Dec on feat/finish-journeys-ui: OrderReplacement (store approves, buyer confirms, stock reserved, no invoice or payment), CaseRejection, Invoice 10/10, ReturnLot and SupplierClaim browser tests green; OrderReplacementApproval/Confirmation/Http and AfterSalesCaseRejection tests green under the unchanged 60 s limit. A return inspected as another product is never replaced |
| J08 | Branch requests, spending policy and approvals | **yes** | 17 Dec on feat/finish-journeys-ui: FunctionGap branch request, OrderSpendingPolicy browser test, staff journey W2 (branch approver), OrderDecisionTests and HistoricalOrderReadEndpointTests 5/5 (red when the grant filter or the hash check is removed) |
| J09 | Bank statement, receipts and reconciliation | **yes** | 18 Dec: BankStatement (second-person approval, maker refused), BankReceipt, ReceivingAccount, PaymentVerification and PaymentAllocation (duplicate signals explained, rejection in the trail) browser tests green; BankStatementApproval, PaymentAuditTrail and RefundSettlement 12/12 (every decision from verification to settled refund is in the trail) |
| J10 | Reports and read-only auditor | **yes** | 18 Dec: AgingAuditor (receivable and payable aging, auditor opens 36 pages and can change none), AccountingBookSetup and AccountingReport (recorded CSV export) browser tests 3/3; AgingReport, AuditorRole and RoleTemplateJob tests 57/57 |
| J11 | Staff workspaces: one shell, one queue, consistent pages | **yes** | 18 Dec: FunctionGapBrowserTests 4/4 (ten staff roles share one shell; Pekerjaan saya lists the earliest deadline first; review panel is the confirmation; 390 px without sideways scroll); WorkSources, WorkSummary and HistoricalOrderRead tests 28/28; records are picked by name on case, refund, access and stock source screens |
| J12 | Accounts, sign-in, delegation and access review | no | 18 Dec: steps 4 and 5 green (TemporaryDelegation, AccessIdentitySuspension and AccessPeople browser tests: join, move and leave with the effective-access list). Steps 1 and 3 wait for the Auth0 tenant: invitation delivery, MFA setup and account recovery. Step 2 is exercised by the valuation step-up script, not by a J12 test |
| J13 | Catalog, identifiers, photos and prices | **yes** | 17 Dec on feat/finish-journeys-ui: CatalogAuthoring (steps 1, 2), Identifier, Photo, Price, PackConversionRule and PackConversion browser tests 7/7. Package content changes through a replacement SKU. Photo scanning uses a synthetic scanner. Step 5 is proven in two tests: rule approval, then conversion under a rule approved through the same service |
| J14 | Warehouse: scanning, stock sources and counts | **yes** | 1 Nov on feat/j14-warehouse (8801e831): receiving, fulfillment, stock count, source reconciliation and replenishment browser tests plus Replenishment(Service)Tests green, 27/27 |
| J15 | Operations: release, monitoring and restore | no | 18 Dec: backup now includes the key directories (RestoreKeyDirectory tests), the operator health page lists every dependency (OperatorHealth tests and browser test), a crash mid-write leaves no duplicate effect (CommitFault tests), 13/13; clean checkout build by `backend/tools/verify-clean-build.ps1`. Still open: hosting choice, a hosted restore run, named responders |

J02, J03 and J06 were rerun on main on 31 Oct. J14 ran green on its slice branch, which goes to pc-sync by PR. The other rows still rest on commit evidence. Branch-only runs don't count, except a slice branch on its way to pc-sync.

## Next

J12 and J15 are the two journeys left; both wait for owner inputs (see Blockers).

## Parked work (not resumed)

These come from the 21 Oct multi-agent program. Its plan checkboxes are not status.
- **wr/follow-fe:** buyer polish follow-ups, 3 commits. It stopped on an OrderView rehearsal failure.
- **wr/follow-be:** backend and rules follow-ups, uncommitted, in Capstone-wt/fix-order.
- **wr/perf step 4:** seal backfill command, owned by a separate session, uncommitted. Don't run it on the owner's full pilot without a backup of both mongo-data and session-keys.
- **Throwaway worktree:** Capstone-wt/pc-main. Remove it with tmp/website-ready/remove-worktree.ps1.
