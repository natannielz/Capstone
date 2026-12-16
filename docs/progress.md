# Unit Toko progress

- **Done:** 17 Dec on feat/finish-journeys-ui: J08 passes (8/15) with the new read-only page `/ordering/history` for approved readers of inactive branches. Workspace home on a phone went from 10,211 to 2,037 px, long menus fold, long notes open with "Selengkapnya", dates and money read one way; 92 screens checked at 360/768/1024/1280 px with mocked data, none scrolls sideways. Reads that lose a race are run again on the server instead of answering 409, so Golden A2 no longer retries. Next.js 16.5.2. Tests copy one migrated schema (80 access tests: about 70 to 23.5 min). White-box UAT workbook in `docs/uat/`.
- **Next:** J10 (AR/AP aging, period report, auditor role), J07 replacement delivery, J09 statement-import approval and payment audit screen; J12 and J13 only lack browser tests for steps 1, 3, 4, 5 and 1, 2. Owner to decide J11 step 2: the queue is ordered by longest waiting, the step says deadline.
- **Blockers:** Phase F (D01–D08) needs owner inputs: hosting, Auth0 tenant, named responders. J15 also needs the key directories in the backup and a hosted run. The host must run .NET runtime 10.0.16 or later (CVE-2026-128145); the pinned SDK 10.0.401 still brings 10.0.12.

## 8/15 passing

| ID | Journey | Passes | Evidence |
| --- | --- | --- | --- |
| J01 | Guest browses the sample catalog and signs in | **yes** | 1 Nov on feat/j01-guest-catalog: CatalogPublicSampleTests 12/12 (samples only, no price, no private photo, non-sample hidden). Signed-out staff URL redirect proven by the catalog identifier and stock release browser rehearsals; buyer redirect by the frontend unit tests |
| J02 | Buyer fills the keranjang and checks out an order | **yes** | 31 Oct on main: OrderSubmission, OrderView and FunctionGap (second order, buyer cancellation) browser tests green |
| J03 | Order to dispatch to receipt across personas | **yes** | 31 Oct on main: Golden A1 (`Golden_order_to_receipt_across_personas_shows_each_result_and_order_number`) green |
| J04 | Invoice release to verified buyer payment | **yes** | 1 Nov on feat/j04-buyer-paid: Golden A2 (`Golden_invoice_release_to_verified_payment_across_personas_shows_each_result_and_invoice_number`) green, j04-paid-a2-green: release by two people, numbered invoice, proof + advisory OCR, checker correction and verification, keuangan-tagihan allocation (F-007), buyer sees Lunas on `/billing/invoices`; money end state asserted in Mongo |
| J05 | Procurement request to received and valued goods | **yes** | 1 Nov on feat/j05-procurement: Golden B (request → SP- → arrival → koli received) plus Funding, Disbursement, Inspection, QualityAcceptance, StockReceipt, StockValuation, SupplierPayable and Settlement browser tests green |
| J06 | Substitution proposal and buyer consent | **yes** | 31 Oct on main: OrderSubstitutionBrowserTests green |
| J07 | Returns, replacement, credit and refund | no | Product gaps: delivery of the replacement (step 2); rejecting a case is untested |
| J08 | Branch requests, spending policy and approvals | **yes** | 17 Dec on feat/finish-journeys-ui: FunctionGap branch request, OrderSpendingPolicy browser test, staff journey W2 (branch approver), OrderDecisionTests and HistoricalOrderReadEndpointTests 5/5 (red when the grant filter or the hash check is removed) |
| J09 | Bank statement, receipts and reconciliation | no | 17 Dec: bank statement, bank receipt, receiving account and payment verification browser tests green. Product gaps: approval of a statement import (step 1), payment audit screen (step 5) |
| J10 | Reports and read-only auditor | no | 17 Dec: accounting report and book setup browser tests green. Product gaps: AR/AP aging and period report (step 2), auditor role (step 3) |
| J11 | Staff workspaces: one shell, one queue, consistent pages | no | 17 Dec: `FunctionGapBrowserTests.Staff_roles_share_one_shell_one_queue_and_pages_that_fit_every_width` green, but the queue is ordered by longest waiting, not by deadline (step 2) |
| J12 | Accounts, sign-in, delegation and access review | no | 17 Dec: delegation, suspension and account contact browser tests green. Steps 1, 3, 4 and 5 have no browser test |
| J13 | Catalog, identifiers, photos and prices | no | 17 Dec: price, photo, identifier and pack conversion browser tests green. Steps 1 and 2 have no browser test |
| J14 | Warehouse: scanning, stock sources and counts | **yes** | 1 Nov on feat/j14-warehouse (8801e831): receiving, fulfillment, stock count, source reconciliation and replenishment browser tests plus Replenishment(Service)Tests green, 27/27 |
| J15 | Operations: release, monitoring and restore | no | 17 Dec: restore drill passed on 20,000 synthetic rows and 200 evidence objects (back up and verified in 4.7 s, a removed object is detected); clean checkout build run. Still open: key directories are not in the backup, no hosted run, no named responders |

J02, J03 and J06 were rerun on main on 31 Oct. J14 ran green on its slice branch, which goes to pc-sync by PR. The other rows still rest on commit evidence. Branch-only runs don't count, except a slice branch on its way to pc-sync.

## Next 3 slices

These are ordered by what unblocks order to dispatch (F03, V06, V07, U04, Q05).

1. **J08, branch requests and approvals.**
   - Its branch-request rehearsal was green only on the fix-order branch, which is now merged; rerun it on staging.
2. **J13, catalog, identifiers, photos and prices.**
   - CatalogIdentifierBrowserTests is green again since the J01 slice (G-012 redirect).
3. **J09, bank statement, receipts and reconciliation.**
   - Follows J04's verified payment into the bank side; no recent run.

## Parked work (not resumed)

These come from the 21 Oct multi-agent program. Its plan checkboxes are not status.
- **wr/follow-fe:** buyer polish follow-ups, 3 commits. It stopped on an OrderView rehearsal failure.
- **wr/follow-be:** backend and rules follow-ups, uncommitted, in Capstone-wt/fix-order.
- **wr/perf step 4:** seal backfill command, owned by a separate session, uncommitted. Don't run it on the owner's full pilot without a backup of both mongo-data and session-keys.
- **Throwaway worktree:** Capstone-wt/pc-main. Remove it with tmp/website-ready/remove-worktree.ps1.
