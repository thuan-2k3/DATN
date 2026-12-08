# RetailFlow Final QA

## Scope and safety

- Read-only source review and `SELECT` queries explicitly connected to `RetailFlowDB_Test`.
- No MVC/FastAPI startup, login, business POST, migration, seeder, or SQL write was performed.
- One test-only file was added: `web.PlaywrightTests/ForecastExceptionHandlingTests.cs`. Its HTTP requests are intercepted by an in-memory handler; it does not contact the application or Python API.
- Existing modified files were left untouched.

## Results

| TestCaseId | Function | Result | Evidence | Action |
|---|---|---|---|---|
| TC-FC-MOCK-001 | Forecast timeout, HTTP 400/500, malformed/empty responses, invalid IDs/horizons | PASS | `forecast-exception-tests.trx` — 10/10 | Add database-isolated tests for history limits, response dates, and transaction rollback. |
| TC-FC-LIVE-001 | SQL rollback on forecast persistence failure | BLOCKED | Source review only | Test against a disposable database or a transaction-capable test double; no real write was attempted. |
| TC-FC-DATE-001 | Forecast response date sequence | FAIL (source finding) | `web/Services/ForecastService.cs` | Validate that dates are consecutive and begin the day after the last history date; also validate response metadata where required. |
| TC-SEC-AUTH-001 | Admin/Staff authorization separation | FAIL (source finding) | Controller attributes and role-claim search | Define the permission matrix and enforce role/policy authorization. Current controllers use general authentication without role restrictions. |
| TC-SEC-CSRF-001 | Antiforgery on POST actions | PASS (source review) | `web/Program.cs`; controller attributes | All active POST actions found have antiforgery validation. A tokenless HTTP POST was intentionally not sent. |
| TC-SEC-SESSION-001 | Anonymous access and session expiry | BLOCKED (runtime) | Cookie config: 8-hour sliding expiry | Verify with a disposable test session; no login/session mutation was attempted. |
| TC-SEC-GET-001 | GET endpoints causing business writes | PASS (source review) | Controller action scan | Destructive/update actions found are POST actions; GET delete routes are confirmation pages. |
| TC-SQL-FC-001 | Forecast rows, horizon/date consistency, duplicates, negative quantities, active model count | PASS | `sql-integrity.txt` | No corrective SQL action indicated. |
| TC-SQL-ORDINV-001 | Order arithmetic, inventory ledger, cancellation returns | FAIL | `sql-integrity.txt` | Reconcile the test data before synchronizing it: 66 of 67 cancelled order/product groups have no matching inventory `IN` return. Do not patch by deleting or rewriting rows without a reviewed reconciliation. |
| TC-DEP-001 | NuGet package vulnerability audit | FAIL — Critical | `nuget-vulnerability-audit.txt` | Resolve the high and moderate advisories for transitive `System.Security.Cryptography.Pkcs` 9.0.11 before release; no package was changed here. |
| TC-CONFIG-001 | SMTP secret, bootstrap seeder, database configuration | FAIL — Critical | Sanitized source/config review | Rotate and remove the tracked SMTP secret; remove or securely gate hardcoded bootstrap credentials and startup seeding before deployment. Ensure deployment config explicitly selects its intended database. |
| TC-PACK-001 | Submission artifacts and ignore rules | FAIL — Major | `.gitignore` review | `bin/obj` are ignored, but `TestEvidence` is not. Exclude evidence/results, Python virtual environment, training datasets/archive, and non-runtime artifacts from the submission. Keep only model files required to run the API. |

## Database integrity snapshot

- SQL Server returned `DB_NAME() = RetailFlowDB_Test`.
- Forecasts: 11 runs / 147 details; no run without details, horizon-count mismatch, date-range/gap mismatch, duplicate run-date group, or negative prediction. There are 2 model versions and exactly 1 active.
- 56 forecast detail values exceed the maximum observed quantity for their product/store history. No domain threshold was supplied, so this is a review signal, not a confirmed defect.
- Inventory: 31 balances, no negative balances; 6 do not reconcile to the transaction ledger (absolute difference sum 37). Opening stock may explain some differences, but that has not been proven.
- Orders: 1,202 orders; no missing details or subtotal/total arithmetic mismatch. All completed-order outflows matched. The cancelled-order return discrepancy above remains unresolved.
- Inventory transaction rows had no non-positive quantities or unknown transaction types.

## Source/configuration findings

- The working-tree `web/appsettings.json` selects `RetailFlowDB_Test`; `HEAD` selects `RetailFlowDB`. `appsettings.Development.json` and both launch profiles contain no connection-string override, and no matching process environment override was detected. The direct SQL check proves the SQL session targeted the test DB; MVC runtime connectivity was not independently proven because the app was not started.
- `web.csproj` has no `UserSecretsId`; ASP.NET Core still permits environment variables and command-line arguments to override JSON settings at deployment.
- `Program.cs` invokes the user seeder on every startup. The seeder only inserts bootstrap users whose usernames are absent, hashes the configured passwords with `PasswordHasher<User>`, and does not update existing users. It calls `SaveChangesAsync`; therefore app startup may write user rows. No migration, `Migrate`, or `EnsureCreated` call was found.
- A plaintext SMTP app-password setting is present in tracked configuration. Its value is intentionally omitted from this report.
- Authentication uses a cookie with an 8-hour sliding expiry. Active controllers require authentication, but no role-based authorization policy/attribute was found; an account role claim alone does not restrict actions.
- Forecast API non-success response bodies are logged, and `ForecastController` puts raw exception text into the view model. Avoid returning/logging upstream bodies or internal exception details to users.
- `ForecastService` checks minimum history and input identifiers/horizons, rejects NaN/Infinity and duplicate dates, clamps negative predictions to zero, checks detail count, and wraps SQL persistence in a transaction. It does not verify that returned forecast dates form the expected consecutive range.
- The source checks do not prove runtime authorization, token rejection, log contents, or transaction rollback under an actual SQL failure.
- The separate `api - Copy` workspace is outside this repository and contains a Python virtual environment, large training data/archive files, and model artifacts. Do not package the whole workspace; include only runtime-required API/model assets.
- No UI screenshots or app console logs were produced because neither app was started and no browser tests were run.

## Severity and next steps

- **Critical:** Rotate/remove the tracked SMTP secret; eliminate or securely gate bootstrap credentials/seeding; resolve the high-severity vulnerable dependency before release.
- **Major:** Reconcile cancellation/inventory records and the six balance-ledger differences; enforce the Admin/Staff permission matrix; stop exposing/logging raw API errors; validate forecast date continuity; configure the correct deployment database explicitly.
- **Minor/review:** Investigate forecast values exceeding historical maxima and document any accepted domain range.

No forecast CRUD/E2E, Model Training, CSV upload, retraining, model selection, account changes, cleanup, or SQL writes were performed.
