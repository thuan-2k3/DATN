# RetailFlow Model Training QA

Run ID: `f18d765ab5c04869990310d0b978d818`

## Safety and scope

- Read source, called only FastAPI GET endpoints and one anonymous MVC GET, and ran SELECT statements with an explicit `RetailFlowDB_Test` database target.
- Did not send any MVC or FastAPI POST, start training, select a model, run a migration/seeder, alter SQL data, or change application/model source.
- Created only the CSV fixtures and evidence files in this run directory.

## Results

| Test | Result | Evidence |
|---|---|---|
| FastAPI health, registry, active model, model info, retrain status, OpenAPI | PASS | `python-get-checks.json`, `model-v15-metrics.json` |
| Project venv packages / live listener provenance | PARTIAL: venv packages PASS; listener dependency environment BLOCKED | `python-environment.txt` |
| MVC ModelTraining route, anonymous GET | PASS: HTTP 302 to `/Account/Login` | `mvc-anonymous-get.json` |
| Authenticated MVC ModelTraining page and interactive preview | BLOCKED: no safe authenticated session was provided; no login was attempted | Controller is `[Authorize]`; see source references below |
| SQL preflight | PASS: `DB_NAME()` returned `RetailFlowDB_Test` from an explicit `localhost` connection | `sql-preflight.txt`, `sql-data-quality.txt` |
| SalesDaily training-data profile | PASS: 9,600 rows, 12 products, 2 stores; 24 product/store series, each 400 rows spanning 400 consecutive calendar days; no null/negative quantity/revenue/average price or duplicate keys | `sql-preflight.txt`, `sql-data-quality.txt` |
| CSV contract and fixtures | PASS: source contract documented; fixtures generated locally, not submitted | `csv-contract.md`, `fixtures/` |
| Actual retrain, SQL synchronization, or model selection | BLOCKED by task scope; no POST was sent | No write operations performed |
| MVC process's live EF connection identity | UNCONFIRMED directly. Source/configuration points to the test DB and no connection override was found in the inspected configuration/launch arguments; the SQL preflight itself was explicitly connected to the test DB. | See database caveat below |

## Live state observed

- MVC listener: HTTPS `localhost:7202`, process `web.exe` (PID 15952). Anonymous `GET /ModelTraining` returned 302 to Login.
- FastAPI listener: `127.0.0.1:8000`, process `python.exe` (PID 22784).
- FastAPI GETs returned HTTP 200: `healthy`, model loaded, active `v15`, `LGBMRegressor`, 32 features, retrain status `idle`; registry contains 15 versions.
- `v15` metadata reports 3,708 training rows, 336 validation rows, 12 products, validation RMSE 0.2800 and MAE 0.0619. These counts are consistent with 12 daily 400-row series after the 63-row feature warm-up and a 28-row-per-product validation split.
- `RetailFlowDB_Test` contains 2 ModelVersions (`v14` inactive and `v15` active) and one `Completed` ModelTrainingRun; no `Training` row was present in the SELECT snapshot.
- The application configuration selects `localhost/RetailFlowDB_Test`; the Development settings contain no connection-string override, launch profiles set only the Development environment, no `UserSecretsId` is configured, and no connection-string override was found in the inspected MVC process arguments. No authenticated MVC action was called to query the application's own EF session.
- The project venv is Python 3.11.9 and contains FastAPI 0.165.0, Uvicorn 0.54.0, pandas 3.1.1, NumPy 2.4.6, and LightGBM 4.7.0. However, the live API process executable is the global Python 3.11.9 installation, not the project venv; a standalone probe using that executable did not find FastAPI distribution metadata. The API itself is healthy, but its process-specific module path and exact runtime package versions remain unconfirmed. No `requirements*.txt` file was found under the API workspace.
- SQL includes 7,266 zero-quantity rows with nonpositive `AverageSellingPrice`; the service falls back to product selling price for these zero-sales dates, and every observed product has a positive `SellingPrice`.

## Implemented flow and data effects

1. MVC `UploadCsv` and `TrainFromSql` are authenticated, anti-forgery-protected POST actions. CSV upload validates a header and file size, inserts a `ModelTrainingRun` with status `Training`, then sends multipart field `file` to Python `POST /retrain/csv`. A failed API call changes that run to `Failed`.
2. Python validates the uploaded CSV before starting a background worker. The worker creates features, splits the last 28 feature rows per product for validation, evaluates old/new models with RMSE and MAE, then saves a versioned `.pkl`, metadata JSON, feature-importance CSV, and registry entry.
3. If the new model wins by RMSE (MAE breaks a tie), Python also updates `active_model.json` and switches the in-memory active model. Otherwise the new version is inactive and the old active model stays active.
4. MVC `Status` GET calls `SyncTrainingResultAsync`. If a SQL run is still `Training` and Python reports `failed`, it updates the SQL run; if Python reports `completed`, it may insert/update `ModelVersions`, synchronize SQL active flags, and complete the run. The ModelTraining page polls this GET every five seconds. This is a mutating GET path and should not be treated as strictly read-only.
5. MVC model activation calls Python model selection before updating SQL active flags in a SQL transaction; a later SQL failure does not compensate the already-completed Python activation.

## Findings and risks

- The downloadable MVC sample contains only three rows for each of two products; Python requires at least 100 rows per product, so the sample cannot be retrained as-is.
- MVC header validation trims a BOM/whitespace and compares case-insensitively, but it forwards the original bytes. Python requires exact lowercase column names. A header accepted by MVC but rejected by Python can leave a failed SQL training-run row.
- Python checks dates/numbers, missing values, negative quantity, duplicate `(product_id, date)`, and at least 100 rows per product. It does not reject negative prices or require consecutive dates. Its feature lags are built from sorted rows; unlike the SQL path, the CSV path does not densify missing calendar dates.
- MVC SQL training requires at least 100 calendar days between each product's first and last sale, then fills missing dates with quantity zero and carries/falls back to a positive price. The observed test data satisfies this rule for all 24 series.
- The current API is not an isolated training sandbox: it writes under its own `BASE_DIR/model`, appends the registry, and may switch its active model automatically. There is no transactional rollback across model files, registry, active pointer, MVC SQL rows, and SQL ModelVersions. The version is selected as `max(registry version)+1`; a stale registry or concurrent retrain could create collision/inconsistency risk.
- A separate copy of the API workspace with a copied `model/` directory and a separate process/port would isolate model files and active state. To exercise MVC end-to-end, MVC must be started with its Python API base URL targeting that copy while its SQL target remains explicitly `RetailFlowDB_Test`. MVC SQL writes still require separate approval.
- Validation failures on direct Python `/retrain/csv` are checked before the worker starts, but no such POST was made. Do not use MVC upload for validation-only probes because MVC creates the SQL run before calling Python.

## Source references

- MVC authorization and actions: `web/Controllers/ModelTrainingController.cs` lines 9, 23-27, 93-96, 123-126, 152-159, 226-234.
- MVC example CSV: `web/Controllers/ModelTrainingController.cs` lines 53-76.
- MVC 100-day rule, CSV validation, SQL CSV generation and status synchronization: `web/Services/ModelTrainingService.cs` lines 12, 232-305, 337-520, 682-825, 856-878, 938-955.
- Python client routes and multipart request: `web/Services/ModelTrainingApiClient.cs` lines 16-26, 33-60, 69-99, 123-143.
- Page sample, CSV form, and polling: `web/Views/ModelTraining/Index.cshtml` lines 378-447, 911-920, 1030-1033.
- Python contract, model writes, retrain and registry: `main.py` lines 77-81, 2494-2575, 2777-3335, 3430-3565, 3580-3860.
- Python read endpoints, model selection, and startup: `main.py` lines 3871-3890, 4041-4145, 4162-4240, 4321-4370.

## Evidence files

- `python-get-checks.json`
- `model-v15-metrics.json`
- `python-environment.txt`
- `mvc-anonymous-get.json`
- `sql-preflight.txt`
- `sql-data-quality.txt`
- `sql-final-snapshot.txt`
- `csv-contract.md`
- `fixtures/`
