# RetailFlow AI integration QA

Run evidence: `AIIntegration-15ce369a200b44e78b16f710d90f54fc`.

## Runtime and data

- FastAPI listener: PID 22784, `0.0.0.0:8000`; current process answers local requests. The source `main.py` also binds `0.0.0.0`, not loopback-only.
- GET `/health`, `/models`, `/models/active`, `/model/info`, `/openapi.json`: all HTTP 200.
- Runtime loaded `v15` (`LGBMRegressor`, 32 features); `v14` exists but is inactive. `/health` says retrain status `idle`.
- MVC HTTPS 7202 has no listener. A read-only GET to `/Forecast/Index` could not connect; MVC-to-Python live flow is therefore not verified.
- `appsettings.json` target is `localhost/RetailFlowDB_Test` with integrated security; Development appsettings and the HTTPS launch profile contain no DB/API override. No matching connection/API override variables were present in this shell. Because MVC is stopped, its effective runtime EF target is not observable in this run.
- An explicit read-only SQL connection to `localhost/RetailFlowDB_Test` returned `DB_NAME() = RetailFlowDB_Test`. It found 9,600 SalesDaily rows and 24 active product/store pairs; all 24 span at least 63 and 100 calendar days.
- Before/after SELECT counts for SalesDaily, ForecastRuns, ForecastDetails and ModelVersions were unchanged. Active-model, registry and v15 artifact file timestamps/sizes were also unchanged.

## Test results

| Test | Result | Evidence |
|---|---|---|
| GET health/models/active/model-info/OpenAPI | PASS, each HTTP 200 | `api-get-results.json` |
| Forecast 7 days, 63-row SQL-test fixture | PASS, HTTP 200, 7 sequential dates, finite nonnegative predictions, valid statistics | `forecast-api-tests.json` |
| Forecast 14 days | PASS, HTTP 200, 14 sequential dates, finite nonnegative predictions, valid statistics | `forecast-api-tests.json` |
| Forecast 28 days | PASS, HTTP 200, 28 sequential dates, finite nonnegative predictions, valid statistics | `forecast-api-tests.json` |
| Reject horizon 29 | PASS, HTTP 400 | `forecast-api-tests.json` |
| Reject history of 62 rows | PASS, HTTP 400 | `forecast-api-tests.json` |
| MVC POST /Forecast/Run and SQL persistence | BLOCKED/not run: MVC listener absent; this action writes SQL | No POST sent |

Five HTTP POSTs to Python `/forecast` were used in the confirmed run. No `/retrain/csv`, `/models/select/{version}`, MVC forecast POST, migration, seeder, or SQL write was run.

The first PowerShell response recorder failed to capture its three valid-response cases; its file is preserved as `forecast-api-tests-attempt-01-harness-error.json`. The confirmed results above were captured in a separate run using `HttpClient`; the initial file is not treated as API test evidence.

## Contract and persistence boundary

C# and Python request names/types match: `product_id` string, `history` list containing string product/date and numeric quantity/price, and integer `days`. C# sends exactly 63 calendar-day rows, filling missing sale dates with quantity zero and carrying the previous valid price. Python requires at least 63 rows, matching product IDs, valid unique dates, and nonnegative quantity. Output JSON fields map to the C# response DTO. API integration tests proved 7/14/28-day output lengths and date sequences.

The Python `/forecast` route only prepares input, invokes the loaded model and returns JSON. The MVC `ForecastService.RunForecastAsync` subsequently opens an EF transaction and can create/update ModelVersions and insert ForecastRuns/ForecastDetails. Therefore direct API inference is verified, but end-to-end MVC persistence still requires a separately approved run against a re-confirmed test DB.

## Risks and next steps

1. The API listens on all interfaces (`0.0.0.0:8000`) although MVC is configured to call `127.0.0.1:8000`; restrict binding to loopback before exposing the service on a network.
2. The API folder has no requirements/pyproject manifest. The selected venv is Python 3.11.9 and has LightGBM/pandas/numpy but lacks FastAPI/Uvicorn; a direct import probe against the observed system Python also did not find the required libraries. The already-running API is healthy, but its inherited runtime environment is not reproducible from the inspected shell. Do not restart or install packages until that environment is identified.
3. Do not test MVC forecast persistence without explicit approval for the possible ModelVersions, ForecastRuns and ForecastDetails writes and a fresh proof that the app is using RetailFlowDB_Test.
4. CSV/SQL retraining and model activation were not exercised; they can mutate SQL and model files and require separate approval.
5. A plaintext SMTP credential setting exists in appsettings source. Its value was not copied to evidence; move it to a secret store and rotate it.

No application/source code was changed. No migration, seeder, retraining, model selection, or database write was performed.

## Source locations reviewed

- `web/Controllers/ForecastController.cs`
- `web/Services/ForecastService.cs`
- `web/Services/ForecastApiClient.cs`
- `web/Services/ForecastApiDtos.cs`
- `web/Services/ForecastApiOptions.cs`
- `web/Controllers/ModelTrainingController.cs`
- `web/Services/ModelTrainingService.cs`
- `web/Services/ModelTrainingApiClient.cs`
- `web/Services/ModelTrainingApiDtos.cs`
- `web/Program.cs`, `web/appsettings.json`, `web/appsettings.Development.json`, `web/Properties/launchSettings.json`
- `api - Copy/main.py`, `api - Copy/model/active_model.json`, `api - Copy/model/model_v15_metadata.json`
