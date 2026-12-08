# CSV Contract and Prepared Fixtures

## Source contract

| Rule | MVC upload | FastAPI `/retrain/csv` |
|---|---|---|
| Required columns | Exact order `product_id,date,quantity,price`; trims tokens/BOM and compares case-insensitively | Requires lowercase names `product_id`, `date`, `quantity`, `price`; selects these columns and ignores extras |
| Date | Header/sample documents `yyyy-MM-dd` | `pandas.to_datetime(..., errors="coerce")`; invalid dates are rejected, but no single strict format is enforced |
| Quantity | No row-level validation in MVC | Numeric, non-null, and must be `>= 0` |
| Price | No row-level validation in MVC | Numeric and non-null; negative values are not rejected |
| Duplicate key | No row-level validation in MVC | Rejects duplicate `(product_id, date)` |
| Minimum history | SQL training uses at least 100 calendar days per product | At least 100 rows per `product_id`; does not require continuous dates |
| Size | 100 MiB service limit and approximately 105 MiB request limit | No separate Python API file-size check was found |
| Request | Multipart form field `file` | Upload file named `file` |

Python feature generation sorts by `product_id,date`, uses 28/35/42/49/56/63-row lags and rolling windows, and drops the first 63 rows without the required lag features. Validation takes the last 28 feature rows per product; each product must have more than 28 remaining feature rows. The model uses LightGBM regression with `num_leaves=125`, `n_estimators=100`, `learning_rate=0.075`, `random_state=42`, and `n_jobs=-1`. Reported metrics are RMSE and MAE; RMSSE is not computed by this retrain path.

The SQL training path is not identical to CSV ingestion: it groups one selected store at a time, identifies eligible products by calendar span, fills missing calendar days with quantity zero, and uses `P{ProductCode}_S{StoreId}` as the Python series ID. A 120-row daily fixture is included as a valid shape and leaves 57 feature rows after the 63-row warm-up (29 training, 28 validation rows for one product); no fixture was uploaded.

## Fixture inventory

All files are synthetic and local to this evidence folder. They were not sent to either application.

| File | Expected validation outcome |
|---|---|
| `fixtures/valid_daily_120.csv` | Meets source checks: 120 daily rows, positive price, non-negative quantity, unique dates |
| `fixtures/invalid_under_100_rows.csv` | Rejected: fewer than 100 rows for the product |
| `fixtures/invalid_negative_quantity.csv` | Rejected: negative quantity |
| `fixtures/invalid_duplicate_product_date.csv` | Rejected: duplicate product/date |
| `fixtures/invalid_date.csv` | Rejected: date parse failure |
| `fixtures/invalid_null_quantity.csv` | Rejected: quantity parses as missing |
| `fixtures/invalid_missing_price_column.csv` | Rejected: required `price` column missing |

These are source-derived expectations, not endpoint execution results. No POST was sent.
