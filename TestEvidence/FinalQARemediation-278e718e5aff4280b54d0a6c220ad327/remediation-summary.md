# RetailFlow Final QA Remediation

## Scope and safety

- Work was limited to source/configuration review, isolated unit tests, and package auditing.
- No application startup/restart, UserSeeder execution, business POST, migration, SQL write, account change, or access to `RetailFlowDB` occurred.
- `web.exe` was already running and its output file was locked during the first test build. It was not stopped; the targeted test run then built to a separate temporary artifacts directory.
- `appsettings.json` parses successfully and its configured catalog is `RetailFlowDB_Test`. SMTP credentials are absent from that file. Runtime database selection was not re-probed in this remediation.

## Inventory and order investigation

`inventory-reconciliation.txt` contains the SELECT-only evidence captured from `RetailFlowDB_Test`.

Six of 31 inventory balances have a nonzero amount implied by `CurrentBalance - (TotalIn - TotalOut)`. These amounts total 37 units:

| Inventory / warehouse / product | Current balance | IN | OUT | Implied opening amount |
|---|---:|---:|---:|---:|
| 25 / 3 / 14 | 8 | 0 | 2 | 10 |
| 26 / 4 / 15 | 10 | 0 | 0 | 10 |
| 27 / 5 / 16 | 4.25 | 0 | 1.25 | 5.5 |
| 28 / 7 / 18 | 1 | 0 | 0 | 1 |
| 29 / 8 / 19 | 0.5 | 0 | 0 | 0.5 |
| 31 / 10 / 21 | 10 | 1 | 1 | 10 |

`InventoryBalance` has no explicit opening-stock field and no repository seed source was found for these values. Their provenance is unconfirmed; the evidence does not establish a source-code defect or justify changing SQL.

Among 67 cancelled-order/product groups, 66 have no OUT movement and no IN movement; one has OUT 1 and matching IN 1. The earlier “missing return” interpretation was incomplete because it did not first require an OUT to reverse. Those 66 groups do not demonstrate missing stock restoration. `OrderService` creates OUT and order state atomically; cancellation checks for the OUT, quantity match, and already-cancelled state before restoring stock in a serializable transaction. No source defect was confirmed; no database correction is recommended from this evidence.

## Changes made

- Removed SMTP credential values from tracked `web/appsettings.json`. The JSON remains valid and the test database catalog was preserved. Email sending now fails explicitly with a safe configuration error when sender or app-password settings are absent.
- Removed hardcoded seeder passwords. Seeding now requires opt-in `BootstrapUsers:Enabled=true`, only runs in Development, and reads passwords from configuration for users that do not already exist. Existing users are skipped; their hashes and roles are not changed. No seeder was run.
- Added forecast response validation before opening the SQL transaction: allowed horizon and response metadata/count must match; dates must be exact-format, unique, ordered, consecutive, and start the day after the last SQL history date; predictions must be finite, nonnegative, and representable as SQL decimals.
- Pinned `System.Security.Cryptography.Pkcs` to 9.0.21 to override the prior transitive 9.0.11 dependency. The vulnerable dependency was transitive through `Microsoft.EntityFrameworkCore.SqlServer` / `Microsoft.Data.SqlClient`.
- No role policy was implemented because the permission matrix has not been approved.

## Verification

- Targeted xUnit run: **PASS, 23/23** across `ForecastExceptionHandlingTests`, `ForecastResponseValidationTests`, and `EmailServiceConfigurationTests`. These are mock/pure-unit tests; no SQL or external SMTP/API call was made.
- Test result: `TestResults/remediation-unit-tests.trx`.
- Application and test-project vulnerability audits: **PASS**; no vulnerable packages reported by the configured NuGet source. Both resolve `System.Security.Cryptography.Pkcs` 9.0.21.
- `appsettings.json`: valid JSON; database catalog is `RetailFlowDB_Test`; SMTP sender and app-password settings are absent.

## Credentials requiring manual rotation

- Rotate the SMTP app password previously present in tracked configuration, and any reused credential associated with that SMTP account. The old value is not included here and was not copied elsewhere.
- If any previously seeded bootstrap passwords were used on a live or shared environment, rotate those accounts manually. No passwords were reset in this work.

## Proposed authorization matrix (not applied)

| Capability | Admin | Staff |
|---|---|---|
| User/role administration | Allow | Deny |
| Product, category, and store maintenance | Allow | Deny |
| Manual stock adjustments and inventory movements | Allow | Confirm policy |
| Customer and order operations | Allow | Allow |
| Order cancellation | Allow | Confirm policy |
| Forecast and operational reports | Allow | Allow |
| Model training and model activation | Allow | Deny |

Anonymous self-registration currently creates Staff accounts. Decide whether it should remain enabled. Do not apply route-level role restrictions until these open policy choices and the matrix are approved.

## Remaining actions

1. Rotate the SMTP credential and any affected bootstrap credentials manually.
2. Approve the Admin/Staff matrix, especially Staff stock movements, order cancellation, and anonymous registration; then add focused authorization tests.
3. If opening inventory balances must be auditable, define their authoritative source and opening-balance representation before any data correction.
4. Re-run a clean diff review before submission, preserving unrelated existing worktree changes. Historical Git revisions may still contain previously tracked credentials, so rotation is necessary even though the current configuration no longer does.
