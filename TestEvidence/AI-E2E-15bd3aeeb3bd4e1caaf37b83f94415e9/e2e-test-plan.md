# RetailFlow MVC → FastAPI → SQL E2E preparation

Run ID: `15bd3aeeb3bd4e1caaf37b83f94415e9`

## Current status

- MVC is running with the HTTPS launch profile in Development.
- Listener: `https://localhost:7202`, process `web.exe` PID `15952` (started by `dotnet run` PID `23964`).
- `GET /Account/Login` returned 200. No login POST was sent; authenticated testing is BLOCKED pending an approved credentialed run.
- `GET /Forecast` without cookies returned 302 to `/Account/Login?ReturnUrl=%2FForecast`.
- After startup, the MVC process's SQL session was observed only in `RetailFlowDB_Test`. An explicit SELECT preflight also returned `DB_NAME() = RetailFlowDB_Test`.
- Python API health is healthy; active model is v15 with 32 features.
- UserSeeder baseline before and after startup: 10 users, all 10 expected seed usernames already present and active, both required roles present. Existing usernames are skipped by the seeder; no new users or user updates were expected or observed.
- Baseline counts: `ForecastRuns=8`, `ForecastDetails=98`, `ModelVersions=2`, `SalesDaily=9600`. No forecast POST was sent.

## Verified fixture

- `ProductId=1`, `StoreId=1`; both are active.
- Sales history spans `2025-10-21` through `2026-11-24` (400 rows across 400 calendar days).
- A contiguous 63-day MVC input window is available ending on `2026-11-24`.
- SQL model versions: v15 active, v14 inactive.
- Expected forecast start date: `2026-11-25`.

The fixture must be revalidated with SELECT immediately before any approved POST. Abort if the database, model version, active flags, or history window differs.

## Proposed sequential browser cases

Use one authenticated browser session for all three cases. Do not run in parallel. The marker is evidence-only: the current schema has no test-marker field, so correlate each result by its redirected `ForecastRunId`, product/store, horizon, and sequential before/after snapshots.

| TestCaseId | Evidence marker | Horizon | Expected dates | Expected writes after a successful run |
|---|---|---:|---|---|
| `TC-AI-E2E-FC-007` | `AI-E2E-15bd3aeeb3bd4e1caaf37b83f94415e9-FC-007` | 7 days | 2026-11-25–2026-12-01 | +1 ForecastRun, +7 ForecastDetails |
| `TC-AI-E2E-FC-014` | `AI-E2E-15bd3aeeb3bd4e1caaf37b83f94415e9-FC-014` | 14 days | 2026-11-25–2026-12-08 | +1 ForecastRun, +14 ForecastDetails |
| `TC-AI-E2E-FC-028` | `AI-E2E-15bd3aeeb3bd4e1caaf37b83f94415e9-FC-028` | 28 days | 2026-11-25–2026-12-22 | +1 ForecastRun, +28 ForecastDetails |

### Per-case procedure and assertions

1. Before submitting, use read-only SQL to assert `DB_NAME() = RetailFlowDB_Test`, server `localhost`, v15 exists and is active, and the fixture remains eligible.
2. Record total and fixture-scoped counts for `ModelVersions`, `ForecastRuns`, and `ForecastDetails`, plus the existing v14/v15 active flags. Record `SalesDaily` count as a no-change sentinel.
3. Through the UI, select product 1, store 1, and the case horizon. Submit exactly once.
4. Capture the redirect to `/Forecast/Details/{ForecastRunId}` and the rendered details page. Do not log credentials, cookies, antiforgery values, or raw request headers.
5. Query that `ForecastRunId` and its `ForecastDetails`; assert product/store/horizon, model version v15, exactly the requested number of rows, unique consecutive dates from `2026-11-25`, and matching UI values after accounting for SQL's 3-decimal storage and the view's 2-decimal display.
6. Compare after-counts with the immediate before-snapshot. Expected increments are one run and exactly the horizon's number of detail rows. `SalesDaily` must remain unchanged. Current baseline has v15 active and v14 inactive, so no ModelVersions change is expected; abort if active flags or model row count change unexpectedly.
7. Keep all created forecast rows. Do not perform cleanup or retries. Save screenshots and sanitized result data under this run's evidence folder.

## Approval required before any POST

No POST was sent during preparation. A future approval should explicitly cover:

- At most one `/Account/Login` POST and three `/Forecast/Run` POSTs, sequentially against `RetailFlowDB_Test`, using the three cases above.
- The possibility that `AccountService.AuthenticateAsync` updates the test Admin's `PasswordHash` if `PasswordHasher<User>` returns `SuccessRehashNeeded`.
- Up to three new `ForecastRuns` and 49 `ForecastDetails`. Current v15 is already active, but the service can insert a `ModelVersion` if the version is absent or change active flags if the database state differs at run time.
- No migration, seeding beyond the already verified startup, retraining, model selection, cleanup, or operations against `RetailFlowDB`.

Before each case, repeat the database and model preflight. If it does not pass, do not submit. Do not retry a failed POST because the server may have committed before a client-side timeout.

## Source-reviewed flow

`ForecastController.Index` loads active products/stores and checks API health. Its protected `Run` POST accepts only 7, 14, or 28 days. `ForecastService` queries `SalesDaily` for the chosen product/store, requires at least 63 calendar days, builds the last 63 days (zero quantity for missing dates and previous valid price fallback), and sends the numeric SQL ProductId as an invariant-culture string. FastAPI accepts 1–28 days and at least 63 unique history dates; the direct API horizon tests have already passed.

The MVC client deserializes the response, validates forecast count/date/numeric values, then the service opens an EF transaction. It resolves or creates `ModelVersions`, may switch the active flag, inserts one `ForecastRun`, and inserts one `ForecastDetail` per forecast day. After commit, the controller redirects to `Details`; that action reloads saved SQL data, and the Razor view displays the model, horizon, summary statistics, and forecast rows.

Potential failure classes to report separately: DB/config target mismatch; invalid/inactive product or store; fewer than 63 calendar days; API/network/model unavailable; JSON or response mismatch; invalid dates/predictions; SQL transaction failure; and UI/SQL value mismatch.

## Evidence files

- `pre-start.json` — sanitized configuration, UserSeeder and database preflight.
- `post-start-status.json` — listener/process, Python health, post-start SQL and runtime SQL-session verification.
- `http-smoke.json` — Login and protected Forecast GET outcomes.
- `mvc-startup.stdout.log` / `mvc-startup.stderr.log` — startup output.

No source or business code was changed.
