using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Playwright;
using web.Models.Entities;
using Xunit.Abstractions;

namespace web.PlaywrightTests;

public sealed class RfmAnalyticsReadOnlyTests(ITestOutputHelper output)
    : RetailFlowPageTest(output)
{
    private const string ExpectedDatabase = "RetailFlowDB_Test";
    private const string ExpectedServer = "localhost";
    private const string RfmCodeHeader = "Mã KH";
    private static readonly SemaphoreSlim ReportLock = new(1, 1);
    private static readonly string RunId =
        DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-RFM-001")]
    public Task Rfm_independent_select_matches_sample_scores_segments_and_no_order()
    {
        return RunReadOnlyCaseAsync(
            "TC-RFM-001",
            async (observations, reportRows) =>
            {
                await using var db = await OpenReadOnlyTestDatabaseAsync();
                observations.Add(PreflightObservation(db));

                var today = DateTime.Today;
                var universe = await ReadRfmUniverseAsync(db, today);
                var expectedByCode = universe.ToDictionary(
                    item => item.CustomerCode,
                    StringComparer.Ordinal);
                var sampleCodes = new[]
                {
                    "TST26_K001",
                    "TST26_K003",
                    "TST26_K005",
                    "TST26_K066"
                };
                foreach (var code in sampleCodes)
                {
                    Assert.True(
                        expectedByCode.ContainsKey(code),
                        $"Expected sample customer '{code}' was not returned by the independent SELECT.");
                }

                var activeCustomers = universe
                    .Where(item => item.LastOrderDate.HasValue)
                    .ToList();
                Assert.NotEmpty(activeCustomers);
                var tst26Customers = universe
                    .Where(item => item.CustomerCode.StartsWith(
                        "TST26_",
                        StringComparison.Ordinal))
                    .ToList();
                var tst26WithoutCompletedOrder = tst26Customers
                    .Count(item => !item.LastOrderDate.HasValue);
                Assert.NotEmpty(tst26Customers);
                Assert.Null(expectedByCode["TST26_K066"].LastOrderDate);
                Assert.Equal(0, expectedByCode["TST26_K066"].Frequency);

                await NavigateGetAsync("/Rfm");
                var baseScreenshot = await CaptureScreenshotAsync(
                    "TC-RFM-001",
                    "base");
                observations.Add(
                    $"RFM reference date: {today:yyyy-MM-dd}; SQL customers={universe.Count}; completed-order customers={activeCustomers.Count}; no-completed-order customers={universe.Count - activeCustomers.Count}; TST26 customers={tst26Customers.Count}, without completed orders={tst26WithoutCompletedOrder}.");
                reportRows.Add(new ReadOnlyReportRow(
                    "TC-RFM-001",
                    "TST26 fixture population",
                    $"K066 has no Completed order; TST26 customers={tst26Customers.Count}; no Completed order={tst26WithoutCompletedOrder}",
                    $"K066 Frequency={expectedByCode["TST26_K066"].Frequency}; TST26 customers={tst26Customers.Count}; no Completed order={tst26WithoutCompletedOrder}",
                    ""));

                await AddRfmSummaryReportRowAsync(
                    reportRows,
                    "Tổng khách hàng",
                    universe.Count,
                    baseScreenshot);
                await AddRfmSummaryReportRowAsync(
                    reportRows,
                    "Đã từng mua hàng",
                    activeCustomers.Count,
                    baseScreenshot);
                await AddRfmSummaryReportRowAsync(
                    reportRows,
                    "Chưa từng mua hàng",
                    universe.Count - activeCustomers.Count,
                    baseScreenshot);
                await AddRfmSummaryReportRowAsync(
                    reportRows,
                    "Champions",
                    universe.Count(item => item.Segment == "Champions"),
                    baseScreenshot);

                foreach (var code in sampleCodes)
                {
                    var expected = expectedByCode[code];
                    var actual = await VerifyRfmCustomerRowAsync(expected);
                    reportRows.Add(new ReadOnlyReportRow(
                        "TC-RFM-001",
                        code,
                        $"R={expected.Recency?.ToString(CultureInfo.InvariantCulture) ?? "null"}; F={expected.Frequency}; M={expected.Monetary.ToString("F2", CultureInfo.InvariantCulture)}; scores={expected.RScore}{expected.FScore}{expected.MScore}; segment={expected.Segment}",
                        actual,
                        baseScreenshot));
                }

                var filterCustomer = expectedByCode["TST26_K001"];
                var filteredUrl =
                    $"/Rfm?segment={Uri.EscapeDataString(filterCustomer.Segment)}";
                await NavigateGetAsync(filteredUrl);
                var filteredScreenshot = await CaptureScreenshotAsync(
                    "TC-RFM-001",
                    "segment-filter");
                var segmentSelect = Page.Locator("select[name='segment']");
                Assert.Equal(
                    filterCustomer.Segment,
                    await segmentSelect.InputValueAsync());

                var table = await FindUniqueTableByHeaderAsync(RfmCodeHeader);
                var actualCodes = await ReadTableColumnValuesAsync(
                    table,
                    RfmCodeHeader);
                var expectedCodes = universe
                    .Where(item => item.Segment == filterCustomer.Segment)
                    .Select(item => item.CustomerCode)
                    .OrderBy(code => code, StringComparer.Ordinal)
                    .ToArray();
                Assert.Equal(
                    expectedCodes,
                    actualCodes
                        .OrderBy(code => code, StringComparer.Ordinal)
                        .ToArray());
                reportRows.Add(new ReadOnlyReportRow(
                    "TC-RFM-001",
                    $"segment={filterCustomer.Segment}",
                    $"Exactly {expectedCodes.Length} customers from the independent SQL-derived segment",
                    $"Exactly {actualCodes.Count} UI rows; customer-code sets match",
                    $"{baseScreenshot}; {filteredScreenshot}"));
                observations.Add(
                    $"Segment GET filter '{filterCustomer.Segment}' returned {actualCodes.Count} rows and matched the independent SQL-derived customer set.");

            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-RFM-SEARCH-001")]
    public Task Rfm_search_is_blocked_because_no_search_control_exists()
    {
        return RunReadOnlyCaseAsync(
            "TC-RFM-SEARCH-001",
            async (observations, reportRows) =>
            {
                await using var db = await OpenReadOnlyTestDatabaseAsync();
                observations.Add(PreflightObservation(db));
                await NavigateGetAsync("/Rfm");

                var searchControls = Page.Locator(
                    "input[type='search'], input[name='search'], input[name='keyword']");
                var searchControlCount = await searchControls.CountAsync();
                Assert.Equal(0, searchControlCount);
                var screenshot = await CaptureScreenshotAsync(
                    "TC-RFM-SEARCH-001",
                    "search-unavailable");
                const string reason =
                    "BLOCKED: RfmController.Index accepts only the segment parameter and the Razor view has no search input.";
                observations.Add(reason);
                reportRows.Add(new ReadOnlyReportRow(
                    "TC-RFM-SEARCH-001",
                    "RFM customer search",
                    "A supported search control and controller parameter",
                    "No search control or search parameter is implemented.",
                    screenshot));
                throw new ReadOnlyDataBlockedException(reason);
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-RFM-RAW-F-001")]
    public Task Rfm_raw_frequency_is_blocked_because_only_score_is_rendered()
    {
        return RunReadOnlyCaseAsync(
            "TC-RFM-RAW-F-001",
            async (observations, reportRows) =>
            {
                await using var db = await OpenReadOnlyTestDatabaseAsync();
                observations.Add(PreflightObservation(db));
                await NavigateGetAsync("/Rfm");

                var table = await FindUniqueTableByHeaderAsync(RfmCodeHeader);
                var headers = await table
                    .GetByRole(AriaRole.Columnheader)
                    .AllTextContentsAsync();
                Assert.Contains("F", headers.Select(NormalizeText));
                Assert.DoesNotContain(
                    "Frequency",
                    headers.Select(NormalizeText));

                var screenshot = await CaptureScreenshotAsync(
                    "TC-RFM-RAW-F-001",
                    "raw-frequency-unavailable");
                const string reason =
                    "BLOCKED: The UI exposes FScore in the F column, but not the raw count of completed orders.";
                observations.Add(reason);
                reportRows.Add(new ReadOnlyReportRow(
                    "TC-RFM-RAW-F-001",
                    "Raw Frequency visibility",
                    "Raw completed-order count in the RFM table",
                    "Only FScore is rendered; raw Frequency is absent.",
                    screenshot));
                throw new ReadOnlyDataBlockedException(reason);
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-ANA-001")]
    public Task Analytics_totals_daily_products_and_stores_match_independent_select()
    {
        return RunReadOnlyCaseAsync(
            "TC-ANA-001",
            async (observations, reportRows) =>
            {
                await using var db = await OpenReadOnlyTestDatabaseAsync();
                observations.Add(PreflightObservation(db));

                var toDate = DateTime.Today;
                var fromDate = toDate.AddDays(-29);
                var snapshot = await ReadAnalyticsSnapshotAsync(
                    db,
                    fromDate,
                    toDate);
                var query =
                    $"fromDate={fromDate:yyyy-MM-dd}&toDate={toDate:yyyy-MM-dd}";
                await NavigateGetAsync($"/Analytics?{query}");
                var screenshot = await CaptureScreenshotAsync(
                    "TC-ANA-001",
                    "date-range");

                Assert.Equal(
                    fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    await Page.Locator("input[name='fromDate']").InputValueAsync());
                Assert.Equal(
                    toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    await Page.Locator("input[name='toDate']").InputValueAsync());

                var revenueText = await AssertAnalyticsSummaryCardAsync(
                    "Tổng doanh thu",
                    snapshot.CompletedRevenue);
                var ordersText = await AssertAnalyticsSummaryCardAsync(
                    "Đơn hàng hoàn thành",
                    snapshot.CompletedOrderCount);
                var customersText = await AssertAnalyticsSummaryCardAsync(
                    "Khách hàng đã mua",
                    snapshot.CompletedCustomerCount);
                var averageText = await AssertAnalyticsSummaryCardAsync(
                    "Giá trị đơn trung bình",
                    snapshot.AverageOrderValue);
                reportRows.Add(new ReadOnlyReportRow(
                    "TC-ANA-001",
                    "summary cards",
                    $"revenue={snapshot.CompletedRevenue.ToString("F2", CultureInfo.InvariantCulture)}; completed orders={snapshot.CompletedOrderCount}; customers={snapshot.CompletedCustomerCount}; average={snapshot.AverageOrderValue.ToString("F2", CultureInfo.InvariantCulture)}",
                    $"revenue={revenueText}; completed orders={ordersText}; customers={customersText}; average={averageText}",
                    screenshot));

                var actualDaily = await ReadDailyRowsFromPageAsync();
                Assert.Equal(snapshot.DailyRevenue.Count, actualDaily.Count);
                for (var index = 0; index < snapshot.DailyRevenue.Count; index++)
                {
                    var expected = snapshot.DailyRevenue[index];
                    var actual = actualDaily[index];
                    Assert.Equal(
                        expected.Date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
                        actual.Date);
                    Assert.Equal(expected.OrderCount, actual.OrderCount);
                    Assert.Equal(
                        DigitsOnly(expected.Revenue.ToString("F0", CultureInfo.InvariantCulture)),
                        DigitsOnly(actual.RevenueText));
                    reportRows.Add(new ReadOnlyReportRow(
                        "TC-ANA-001",
                        $"daily {expected.Date:yyyy-MM-dd}",
                        $"revenue={expected.Revenue.ToString("F2", CultureInfo.InvariantCulture)}; completed orders={expected.OrderCount}",
                        $"revenue display={NormalizeText(actual.RevenueText)}; completed orders={actual.OrderCount}",
                        screenshot));
                }

                await AssertTopProductsAsync(snapshot.TopProducts, reportRows, screenshot);
                await AssertStoreRevenueAsync(snapshot.StoreRevenue, reportRows, screenshot);

                Assert.True(
                    snapshot.CancelledOrderCount > 0,
                    "The selected 30-day window has no cancelled order, so runtime exclusion could not be exercised.");
                Assert.NotEqual(
                    snapshot.CompletedRevenue + snapshot.CancelledRevenue,
                    snapshot.CompletedRevenue);
                Assert.Equal(
                    snapshot.CompletedAndCancelledRevenue,
                    snapshot.CompletedRevenue + snapshot.CancelledRevenue);
                reportRows.Add(new ReadOnlyReportRow(
                    "TC-ANA-001",
                    "revenue sources and cancelled orders",
                    $"Completed Orders.TotalAmount={snapshot.CompletedRevenue.ToString("F2", CultureInfo.InvariantCulture)}; cancelled={snapshot.CancelledOrderCount} orders / {snapshot.CancelledRevenue.ToString("F2", CultureInfo.InvariantCulture)}; OrderDetails.LineTotal={snapshot.CompletedDetailRevenue.ToString("F2", CultureInfo.InvariantCulture)}; SalesDaily.Revenue={snapshot.SalesDailyRevenue.ToString("F2", CultureInfo.InvariantCulture)}",
                    $"UI total matches Completed Orders only; top products match completed OrderDetails; SalesDaily is separate and not added.",
                    screenshot));

                observations.Add(
                    $"Period {fromDate:yyyy-MM-dd} through {toDate:yyyy-MM-dd}: Completed orders={snapshot.CompletedOrderCount}; completed revenue={snapshot.CompletedRevenue.ToString("F2", CultureInfo.InvariantCulture)}; cancelled orders={snapshot.CancelledOrderCount} with revenue={snapshot.CancelledRevenue.ToString("F2", CultureInfo.InvariantCulture)}.");
                observations.Add(
                    $"Independent source totals kept separate: OrderDetails.LineTotal={snapshot.CompletedDetailRevenue.ToString("F2", CultureInfo.InvariantCulture)}; SalesDaily rows={snapshot.SalesDailyRowCount}, revenue={snapshot.SalesDailyRevenue.ToString("F2", CultureInfo.InvariantCulture)}.");
                reportRows.Add(new ReadOnlyReportRow(
                    "TC-ANA-001",
                    "Cancelled-order exclusion",
                    $"Exclude {snapshot.CancelledOrderCount} cancelled orders totaling {snapshot.CancelledRevenue.ToString("F2", CultureInfo.InvariantCulture)}",
                    $"UI revenue equals completed-only Orders.TotalAmount {snapshot.CompletedRevenue.ToString("F2", CultureInfo.InvariantCulture)}",
                    screenshot));
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-ANA-002")]
    public Task Analytics_invalid_date_range_is_reported_on_get()
    {
        return RunReadOnlyCaseAsync(
            "TC-ANA-002",
            async (observations, reportRows) =>
            {
                await using var db = await OpenReadOnlyTestDatabaseAsync();
                observations.Add(PreflightObservation(db));

                var today = DateTime.Today;
                var fromDate = today.AddDays(1);
                await NavigateGetAsync(
                    $"/Analytics?fromDate={fromDate:yyyy-MM-dd}&toDate={today:yyyy-MM-dd}");
                var screenshot = await CaptureScreenshotAsync(
                    "TC-ANA-002",
                    "invalid-date-range");
                const string expected =
                    "Ngày bắt đầu không được lớn hơn ngày kết thúc.";
                await Expect(Page.GetByText(
                        expected,
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();
                reportRows.Add(new ReadOnlyReportRow(
                    "TC-ANA-002",
                    "invalid date range",
                    expected,
                    expected,
                    screenshot));
                observations.Add(
                    $"GET with fromDate={fromDate:yyyy-MM-dd} and toDate={today:yyyy-MM-dd} displayed the expected validation message.");
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-ANA-MONTHLY-001")]
    public Task Analytics_monthly_aggregation_is_blocked_because_page_is_daily_only()
    {
        return RunReadOnlyCaseAsync(
            "TC-ANA-MONTHLY-001",
            async (observations, reportRows) =>
            {
                await using var db = await OpenReadOnlyTestDatabaseAsync();
                observations.Add(PreflightObservation(db));
                await NavigateGetAsync("/Analytics");

                var monthlyHeading = Page.GetByRole(
                    AriaRole.Heading,
                    new PageGetByRoleOptions
                    {
                        Name = "Doanh thu theo tháng",
                        Exact = true
                    });
                Assert.Equal(0, await monthlyHeading.CountAsync());
                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions
                        {
                            Name = "Doanh thu theo ngày",
                            Exact = true
                        }))
                    .ToBeVisibleAsync();
                var screenshot = await CaptureScreenshotAsync(
                    "TC-ANA-MONTHLY-001",
                    "monthly-unavailable");
                const string reason =
                    "BLOCKED: AnalyticsController and its view provide daily aggregation only; monthly revenue exists in DashboardService as a current-month KPI, not as Analytics monthly aggregation.";
                observations.Add(reason);
                reportRows.Add(new ReadOnlyReportRow(
                    "TC-ANA-MONTHLY-001",
                    "Analytics monthly aggregation",
                    "Monthly aggregation or month selector in Analytics",
                    "Analytics page contains daily aggregation only.",
                    screenshot));
                throw new ReadOnlyDataBlockedException(reason);
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-ANA-STORE-FILTER-001")]
    public Task Analytics_store_filter_is_blocked_because_only_breakdown_exists()
    {
        return RunReadOnlyCaseAsync(
            "TC-ANA-STORE-FILTER-001",
            async (observations, reportRows) =>
            {
                await using var db = await OpenReadOnlyTestDatabaseAsync();
                observations.Add(PreflightObservation(db));
                await NavigateGetAsync("/Analytics");

                var storeFilter = Page.Locator(
                    "select[name='storeId'], input[name='storeId']");
                Assert.Equal(0, await storeFilter.CountAsync());
                var storeRevenueTable = await FindTableInCardAsync(
                    "Doanh thu theo cửa hàng",
                    "Cửa hàng");
                Assert.Equal(
                    1,
                    await storeRevenueTable.CountAsync());
                var screenshot = await CaptureScreenshotAsync(
                    "TC-ANA-STORE-FILTER-001",
                    "store-filter-unavailable");
                const string reason =
                    "BLOCKED: Analytics supports a per-store revenue breakdown, but has no storeId filter parameter or input.";
                observations.Add(reason);
                reportRows.Add(new ReadOnlyReportRow(
                    "TC-ANA-STORE-FILTER-001",
                    "Analytics store filter",
                    "Store-specific filtering control and controller parameter",
                    "Only a per-store breakdown is implemented.",
                    screenshot));
                throw new ReadOnlyDataBlockedException(reason);
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-DEC-RFM-001")]
    public Task Decision_support_RFM_segments_match_independent_select()
    {
        return RunReadOnlyCaseAsync(
            "TC-DEC-RFM-001",
            async (observations, reportRows) =>
            {
                await using var db = await OpenReadOnlyTestDatabaseAsync();
                observations.Add(PreflightObservation(db));
                Assert.DoesNotContain(
                    await Context.CookiesAsync(BaseUrl),
                    cookie => cookie.Name == "RetailFlow.Auth");

                var today = DateTime.Today;
                var universe = await ReadRfmUniverseAsync(db, today);
                var tst26Customers = universe
                    .Where(item => item.CustomerCode.StartsWith(
                        "TST26_",
                        StringComparison.Ordinal))
                    .ToArray();
                if (tst26Customers.Length == 0)
                {
                    throw new ReadOnlyDataBlockedException(
                        "BLOCKED: No TST26_ customer records are available for the RFM comparison.");
                }

                await NavigateGetAsync("/Rfm");
                var baseScreenshot = await CaptureScreenshotAsync(
                    "TC-DEC-RFM-001",
                    "segments");

                var activeCustomers = universe
                    .Where(item => item.LastOrderDate.HasValue)
                    .ToArray();
                var summaryChecks = new[]
                {
                    ("Tổng khách hàng", universe.Count),
                    ("Đã từng mua hàng", activeCustomers.Length),
                    ("Chưa từng mua hàng", universe.Count - activeCustomers.Length),
                    ("Champions", universe.Count(item => item.Segment == "Champions"))
                };
                foreach (var (label, expected) in summaryChecks)
                {
                    var actual = await AssertRfmSummaryCardAsync(label, expected);
                    reportRows.Add(new ReadOnlyReportRow(
                        "TC-DEC-RFM-001",
                        $"summary {label}",
                        expected.ToString(CultureInfo.InvariantCulture),
                        actual,
                        baseScreenshot));
                }

                var sample = tst26Customers.Take(4).ToList();
                var noOrderCustomer = tst26Customers
                    .FirstOrDefault(item => !item.LastOrderDate.HasValue);
                if (noOrderCustomer != null
                    && sample.All(item => item.CustomerCode != noOrderCustomer.CustomerCode))
                {
                    sample.Add(noOrderCustomer);
                }

                foreach (var expected in sample)
                {
                    var actual = await VerifyRfmCustomerRowAsync(expected);
                    reportRows.Add(new ReadOnlyReportRow(
                        "TC-DEC-RFM-001",
                        expected.CustomerCode,
                        $"R={expected.Recency?.ToString(CultureInfo.InvariantCulture) ?? "null"}; "
                        + $"F={expected.Frequency}; M={expected.Monetary.ToString("F2", CultureInfo.InvariantCulture)}; "
                        + $"score={expected.RfmCode}; segment={expected.Segment}",
                        actual,
                        baseScreenshot));
                }

                var selectedSegment = sample[0].Segment;
                await NavigateGetAsync(
                    $"/Rfm?segment={Uri.EscapeDataString(selectedSegment)}");
                var filteredScreenshot = await CaptureScreenshotAsync(
                    "TC-DEC-RFM-001",
                    "segment-filter");
                Assert.Equal(
                    selectedSegment,
                    await Page.Locator("select[name='segment']").InputValueAsync());
                var table = await FindUniqueTableByHeaderAsync(RfmCodeHeader);
                var actualCodes = await ReadTableColumnValuesAsync(table, RfmCodeHeader);
                var expectedCodes = universe
                    .Where(item => item.Segment == selectedSegment)
                    .Select(item => item.CustomerCode)
                    .OrderBy(item => item, StringComparer.Ordinal)
                    .ToArray();
                Assert.Equal(
                    expectedCodes,
                    actualCodes.OrderBy(item => item, StringComparer.Ordinal).ToArray());
                reportRows.Add(new ReadOnlyReportRow(
                    "TC-DEC-RFM-001",
                    $"segment={selectedSegment}",
                    $"{expectedCodes.Length} customer codes from independent SQL calculation",
                    $"{actualCodes.Count} UI rows; customer-code sets match",
                    $"{baseScreenshot}; {filteredScreenshot}"));
                observations.Add(
                    $"Reference date={today:yyyy-MM-dd}; SQL customers={universe.Count}; TST26 customers={tst26Customers.Length}; RFM sample rows and segment filter matched.");
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-DEC-ANA-001")]
    public Task Decision_support_analytics_matches_independent_select()
    {
        return RunReadOnlyCaseAsync(
            "TC-DEC-ANA-001",
            async (observations, reportRows) =>
            {
                await using var db = await OpenReadOnlyTestDatabaseAsync();
                observations.Add(PreflightObservation(db));
                Assert.DoesNotContain(
                    await Context.CookiesAsync(BaseUrl),
                    cookie => cookie.Name == "RetailFlow.Auth");

                var toDate = DateTime.Today;
                var fromDate = toDate.AddDays(-29);
                var snapshot = await ReadAnalyticsSnapshotAsync(
                    db,
                    fromDate,
                    toDate);
                await NavigateGetAsync(
                    $"/Analytics?fromDate={fromDate:yyyy-MM-dd}&toDate={toDate:yyyy-MM-dd}");
                var screenshot = await CaptureScreenshotAsync(
                    "TC-DEC-ANA-001",
                    "analytics");

                var revenueText = await AssertAnalyticsSummaryCardAsync(
                    "Tổng doanh thu",
                    snapshot.CompletedRevenue);
                var ordersText = await AssertAnalyticsSummaryCardAsync(
                    "Đơn hàng hoàn thành",
                    snapshot.CompletedOrderCount);
                var customersText = await AssertAnalyticsSummaryCardAsync(
                    "Khách hàng đã mua",
                    snapshot.CompletedCustomerCount);
                var averageText = await AssertAnalyticsSummaryCardAsync(
                    "Giá trị đơn trung bình",
                    snapshot.AverageOrderValue);
                reportRows.Add(new ReadOnlyReportRow(
                    "TC-DEC-ANA-001",
                    "completed-order summary",
                    $"revenue={snapshot.CompletedRevenue.ToString("F2", CultureInfo.InvariantCulture)}; "
                    + $"orders={snapshot.CompletedOrderCount}; customers={snapshot.CompletedCustomerCount}; "
                    + $"average={snapshot.AverageOrderValue.ToString("F2", CultureInfo.InvariantCulture)}",
                    $"revenue={revenueText}; orders={ordersText}; customers={customersText}; average={averageText}",
                    screenshot));

                var actualDaily = await ReadDailyRowsFromPageAsync();
                Assert.Equal(snapshot.DailyRevenue.Count, actualDaily.Count);
                for (var index = 0; index < snapshot.DailyRevenue.Count; index++)
                {
                    var expected = snapshot.DailyRevenue[index];
                    var actual = actualDaily[index];
                    Assert.Equal(
                        expected.Date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
                        actual.Date);
                    Assert.Equal(expected.OrderCount, actual.OrderCount);
                    Assert.Equal(
                        DigitsOnly(expected.Revenue.ToString("F0", CultureInfo.InvariantCulture)),
                        DigitsOnly(actual.RevenueText));
                }

                await AssertTopProductsAsync(
                    snapshot.TopProducts,
                    reportRows,
                    screenshot,
                    "TC-DEC-ANA-001");
                await AssertStoreRevenueAsync(
                    snapshot.StoreRevenue,
                    reportRows,
                    screenshot,
                    "TC-DEC-ANA-001");

                reportRows.Add(new ReadOnlyReportRow(
                    "TC-DEC-ANA-001",
                    "source separation",
                    $"UI revenue uses Completed Orders.TotalAmount={snapshot.CompletedRevenue.ToString("F2", CultureInfo.InvariantCulture)}; "
                    + $"top products use OrderDetails.LineTotal={snapshot.CompletedDetailRevenue.ToString("F2", CultureInfo.InvariantCulture)}; "
                    + $"SalesDaily is separate ({snapshot.SalesDailyRowCount} rows)",
                    "Summary, daily totals, top products, and store breakdown matched their independent SELECT results; SalesDaily was not added to Orders revenue.",
                    screenshot));
                observations.Add(
                    $"Period={fromDate:yyyy-MM-dd}..{toDate:yyyy-MM-dd}; Completed orders={snapshot.CompletedOrderCount}; "
                    + $"revenue={snapshot.CompletedRevenue.ToString("F2", CultureInfo.InvariantCulture)}; "
                    + $"cancelled orders={snapshot.CancelledOrderCount}; SalesDaily rows={snapshot.SalesDailyRowCount}.");
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-DEC-INV-001")]
    public Task Decision_support_inventory_low_stock_matches_independent_select()
    {
        return RunReadOnlyCaseAsync(
            "TC-DEC-INV-001",
            async (observations, reportRows) =>
            {
                await using var db = await OpenReadOnlyTestDatabaseAsync();
                observations.Add(PreflightObservation(db));
                Assert.DoesNotContain(
                    await Context.CookiesAsync(BaseUrl),
                    cookie => cookie.Name == "RetailFlow.Auth");

                const string summarySql = """
                    SELECT COUNT_BIG(DISTINCT b.ProductId),
                           COALESCE(SUM(b.Quantity), CONVERT(decimal(18,3),0)),
                           COUNT_BIG(CASE WHEN b.Quantity <= p.MinStock THEN 1 END)
                    FROM dbo.InventoryBalances b
                    JOIN dbo.Products p ON p.ProductId = b.ProductId;
                    """;
                long productCount;
                decimal totalQuantity;
                long lowStockBalanceCount;
                await using (var command = db.Database.GetDbConnection().CreateCommand())
                {
                    command.CommandText = summarySql;
                    await using var reader = await command.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    productCount = reader.GetInt64(0);
                    totalQuantity = reader.GetDecimal(1);
                    lowStockBalanceCount = reader.GetInt64(2);
                }

                var expectedLowStockCodes = new List<string>();
                const string lowStockSql = """
                    SELECT p.ProductCode
                    FROM dbo.InventoryBalances b
                    JOIN dbo.Products p ON p.ProductId = b.ProductId
                    JOIN dbo.Warehouses w ON w.WarehouseId = b.WarehouseId
                    WHERE b.Quantity <= p.MinStock
                    ORDER BY p.ProductName, w.WarehouseName;
                    """;
                await using (var command = db.Database.GetDbConnection().CreateCommand())
                {
                    command.CommandText = lowStockSql;
                    await using var reader = await command.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        expectedLowStockCodes.Add(reader.GetString(0));
                    }
                }

                await NavigateGetAsync("/Inventory");
                var baseScreenshot = await CaptureScreenshotAsync(
                    "TC-DEC-INV-001",
                    "inventory-summary");
                var summaryChecks = new[]
                {
                    ("Số sản phẩm", productCount.ToString(CultureInfo.InvariantCulture)),
                    ("Tổng số lượng tồn", DigitsOnly(totalQuantity.ToString("N3", CultureInfo.InvariantCulture))),
                    ("Sản phẩm cần chú ý", lowStockBalanceCount.ToString(CultureInfo.InvariantCulture))
                };
                foreach (var (label, expected) in summaryChecks)
                {
                    var card = await FindSummaryCardAsync(
                        ".row.g-3.mb-4 .col-md-4 .card",
                        label);
                    var headings = card.Locator("h3");
                    Assert.Equal(1, await headings.CountAsync());
                    var actual = DigitsOnly(await headings.InnerTextAsync());
                    Assert.Equal(expected, actual);
                    reportRows.Add(new ReadOnlyReportRow(
                        "TC-DEC-INV-001",
                        label,
                        expected,
                        actual,
                        baseScreenshot));
                }

                await NavigateGetAsync("/Inventory?stockStatus=low");
                var lowStockScreenshot = await CaptureScreenshotAsync(
                    "TC-DEC-INV-001",
                    "low-stock-filter");
                Assert.Equal(
                    "low",
                    await Page.Locator("select[name='stockStatus']").InputValueAsync());
                var table = await FindUniqueTableByHeaderAsync("Mã sản phẩm");
                var actualLowStockCodes = await ReadTableColumnValuesAsync(
                    table,
                    "Mã sản phẩm");
                Assert.Equal(
                    expectedLowStockCodes.OrderBy(item => item, StringComparer.Ordinal).ToArray(),
                    actualLowStockCodes.OrderBy(item => item, StringComparer.Ordinal).ToArray());
                reportRows.Add(new ReadOnlyReportRow(
                    "TC-DEC-INV-001",
                    "low-stock balance rows",
                    $"{expectedLowStockCodes.Count} SQL rows where balance quantity <= product minimum",
                    $"{actualLowStockCodes.Count} UI rows; product-code multiset matches",
                    $"{baseScreenshot}; {lowStockScreenshot}"));
                observations.Add(
                    $"Independent InventoryBalances SELECT: products={productCount}; total quantity={totalQuantity.ToString("F3", CultureInfo.InvariantCulture)}; low-stock balance rows={lowStockBalanceCount}.");
            });
    }

    private async Task RunReadOnlyCaseAsync(
        string testCaseId,
        Func<List<string>, List<ReadOnlyReportRow>, Task> testCase)
    {
        var observations = new List<string>();
        var reportRows = new List<ReadOnlyReportRow>();
        var blockedPostPaths = new List<string>();
        var status = "BLOCKED";
        Exception? failure = null;
        var routeInstalled = false;

        Func<IRoute, Task> postBlocker = async route =>
        {
            if (route.Request.Method.Equals(
                    "POST",
                    StringComparison.OrdinalIgnoreCase))
            {
                blockedPostPaths.Add(
                    new Uri(route.Request.Url).AbsolutePath);
                await route.AbortAsync();
                return;
            }

            await route.ContinueAsync();
        };

        try
        {
            await Page.RouteAsync("**/*", postBlocker);
            routeInstalled = true;
            await testCase(observations, reportRows);
            Assert.Empty(blockedPostPaths);
            status = "PASS";
        }
        catch (ReadOnlyDataBlockedException exception)
        {
            status = "BLOCKED";
            failure = exception;
            observations.Add(exception.Message);
        }
        catch (Exception exception)
        {
            status = "FAIL";
            failure = exception;
            observations.Add(
                $"{exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            if (routeInstalled)
            {
                await Page.UnrouteAsync("**/*", postBlocker);
            }

            reportRows.Add(new ReadOnlyReportRow(
                testCaseId,
                "overall",
                "All applicable read-only checks complete",
                status == "PASS"
                    ? $"PASS; blocked POST requests={blockedPostPaths.Count}"
                    : $"{status}; {failure?.GetType().Name}: {failure?.Message}",
                ""));

            try
            {
                await SaveCaseEvidenceAsync(
                    testCaseId,
                    status,
                    reportRows,
                    observations,
                    blockedPostPaths,
                    failure);
            }
            catch (Exception evidenceException)
            {
                LogSafeObservation(
                    $"BLOCKED: evidence could not be saved ({evidenceException.GetType().Name}).");
                if (failure == null)
                {
                    status = "BLOCKED";
                    failure = evidenceException;
                }
            }
        }

        foreach (var observation in observations)
        {
            LogSafeObservation(observation);
        }

        LogSafeObservation(
            $"{status}: {testCaseId}; intercepted POST attempts={blockedPostPaths.Count}.");

        if (status == "BLOCKED")
        {
            return;
        }

        if (failure != null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private async Task<AnalyticsSnapshot> ReadAnalyticsSnapshotAsync(
        RetailFlowDBContext db,
        DateTime fromDate,
        DateTime toDate)
    {
        var toExclusive = toDate.Date.AddDays(1);
        var summarySql = @"
SELECT
    COUNT_BIG(CASE WHEN Status = N'Completed' THEN 1 END) AS CompletedOrderCount,
    COALESCE(SUM(CASE WHEN Status = N'Completed' THEN TotalAmount ELSE CONVERT(decimal(18,2),0) END),0) AS CompletedRevenue,
    COUNT(DISTINCT CASE WHEN Status = N'Completed' THEN CustomerId END) AS CompletedCustomerCount,
    COUNT_BIG(CASE WHEN Status = N'Cancelled' THEN 1 END) AS CancelledOrderCount,
    COALESCE(SUM(CASE WHEN Status = N'Cancelled' THEN TotalAmount ELSE CONVERT(decimal(18,2),0) END),0) AS CancelledRevenue,
    COALESCE(SUM(CASE WHEN Status = N'Completed' THEN TotalAmount ELSE CONVERT(decimal(18,2),0) END),0)
      + COALESCE(SUM(CASE WHEN Status = N'Cancelled' THEN TotalAmount ELSE CONVERT(decimal(18,2),0) END),0) AS CompletedAndCancelledRevenue
FROM dbo.Orders
WHERE OrderDate >= @FromDate AND OrderDate < @ToExclusive;";
        decimal completedRevenue;
        decimal cancelledRevenue;
        decimal completedAndCancelledRevenue;
        int completedOrderCount;
        int completedCustomerCount;
        int cancelledOrderCount;

        await using (var command = CreateDateCommand(
                         db,
                         summarySql,
                         fromDate.Date,
                         toExclusive))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync())
            {
                throw new InvalidOperationException(
                    "Independent Analytics summary SELECT returned no row.");
            }

            completedOrderCount = checked((int)reader.GetInt64(0));
            completedRevenue = reader.GetDecimal(1);
            completedCustomerCount = reader.GetInt32(2);
            cancelledOrderCount = checked((int)reader.GetInt64(3));
            cancelledRevenue = reader.GetDecimal(4);
            completedAndCancelledRevenue = reader.GetDecimal(5);
        }

        var dailySql = @"
SELECT CONVERT(date, OrderDate) AS OrderDay,
       SUM(TotalAmount) AS Revenue,
       COUNT_BIG(*) AS OrderCount
FROM dbo.Orders
WHERE Status = N'Completed'
  AND OrderDate >= @FromDate
  AND OrderDate < @ToExclusive
GROUP BY CONVERT(date, OrderDate)
ORDER BY OrderDay;";
        var dailyRevenue = new List<DailyRevenueSnapshot>();
        await using (var command = CreateDateCommand(
                         db,
                         dailySql,
                         fromDate.Date,
                         toExclusive))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                dailyRevenue.Add(new DailyRevenueSnapshot(
                    reader.GetDateTime(0).Date,
                    reader.GetDecimal(1),
                    checked((int)reader.GetInt64(2))));
            }
        }

        var productsSql = @"
SELECT p.ProductCode,
       SUM(od.Quantity) AS QuantitySold,
       SUM(od.LineTotal) AS Revenue
FROM dbo.OrderDetails od
JOIN dbo.Orders o ON o.OrderId = od.OrderId
JOIN dbo.Products p ON p.ProductId = od.ProductId
WHERE o.Status = N'Completed'
  AND o.OrderDate >= @FromDate
  AND o.OrderDate < @ToExclusive
GROUP BY p.ProductCode
ORDER BY SUM(od.Quantity) DESC;";
        var products = new List<ProductRevenueSnapshot>();
        await using (var command = CreateDateCommand(
                         db,
                         productsSql,
                         fromDate.Date,
                         toExclusive))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                products.Add(new ProductRevenueSnapshot(
                    reader.GetString(0),
                    reader.GetDecimal(1),
                    reader.GetDecimal(2)));
            }
        }

        var storesSql = @"
SELECT s.StoreCode,
       SUM(o.TotalAmount) AS Revenue,
       COUNT_BIG(*) AS OrderCount
FROM dbo.Orders o
JOIN dbo.Stores s ON s.StoreId = o.StoreId
WHERE o.Status = N'Completed'
  AND o.OrderDate >= @FromDate
  AND o.OrderDate < @ToExclusive
GROUP BY s.StoreCode
ORDER BY SUM(o.TotalAmount) DESC;";
        var stores = new List<StoreRevenueSnapshot>();
        await using (var command = CreateDateCommand(
                         db,
                         storesSql,
                         fromDate.Date,
                         toExclusive))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                stores.Add(new StoreRevenueSnapshot(
                    reader.GetString(0),
                    reader.GetDecimal(1),
                    checked((int)reader.GetInt64(2))));
            }
        }

        const string salesDailySql = @"
SELECT COUNT_BIG(*) AS SalesDailyRows,
       COALESCE(SUM(Revenue),0) AS Revenue
FROM dbo.SalesDaily
WHERE SalesDate >= @FromDate AND SalesDate < @ToExclusive;";
        long salesDailyRowCount;
        decimal salesDailyRevenue;
        await using (var command = CreateDateCommand(
                         db,
                         salesDailySql,
                         fromDate.Date,
                         toExclusive))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            await reader.ReadAsync();
            salesDailyRowCount = reader.GetInt64(0);
            salesDailyRevenue = reader.GetDecimal(1);
        }

        var averageOrderValue = completedOrderCount == 0
            ? 0m
            : completedRevenue / completedOrderCount;

        return new AnalyticsSnapshot(
            completedOrderCount,
            completedRevenue,
            completedCustomerCount,
            averageOrderValue,
            cancelledOrderCount,
            cancelledRevenue,
            completedAndCancelledRevenue,
            products.Sum(item => item.Revenue),
            dailyRevenue,
            products,
            stores,
            salesDailyRowCount,
            salesDailyRevenue);
    }

    private async Task<string> AssertAnalyticsSummaryCardAsync(
        string label,
        decimal expectedValue)
    {
        var card = await FindSummaryCardAsync(
            ".row.g-3.mb-4 .card",
            label);
        var headings = card.Locator("h3");
        Assert.Equal(1, await headings.CountAsync());
        var actualText = NormalizeText(await headings.InnerTextAsync());
        var expectedDigits = DigitsOnly(
            expectedValue.ToString("N0", CultureInfo.InvariantCulture));
        Assert.Equal(expectedDigits, DigitsOnly(actualText));
        return actualText;
    }

    private async Task AssertTopProductsAsync(
        IReadOnlyList<ProductRevenueSnapshot> expectedProducts,
        List<ReadOnlyReportRow> reportRows,
        string screenshot,
        string testCaseId = "TC-ANA-001")
    {
        var table = await FindTableInCardAsync(
            "Top 10 sản phẩm bán chạy",
            "Sản phẩm");
        var productColumn = await FindHeaderIndexAsync(table, "Sản phẩm");
        var quantityColumn = await FindHeaderIndexAsync(table, "Số lượng");
        var revenueColumn = await FindHeaderIndexAsync(table, "Doanh thu");
        var rows = table.Locator("tbody tr");
        var rowCount = await rows.CountAsync();
        var expectedRowCount = Math.Min(10, expectedProducts.Count);
        Assert.Equal(expectedRowCount, rowCount);

        if (expectedRowCount == 0)
        {
            return;
        }

        var cutoffQuantity = expectedProducts
            .OrderByDescending(item => item.QuantitySold)
            .ThenBy(item => item.ProductCode, StringComparer.Ordinal)
            .ElementAt(expectedRowCount - 1)
            .QuantitySold;
        var allowedAtCutoff = expectedProducts
            .Where(item => item.QuantitySold >= cutoffQuantity)
            .ToDictionary(item => item.ProductCode, StringComparer.Ordinal);
        var seenCodes = new HashSet<string>(StringComparer.Ordinal);

        for (var index = 0; index < rowCount; index++)
        {
            var cells = rows.Nth(index).Locator("td");
            var actualCode = NormalizeText(
                await cells.Nth(productColumn).Locator("small").InnerTextAsync());
            Assert.True(
                seenCodes.Add(actualCode),
                $"Analytics top-products table contains duplicate product '{actualCode}'.");
            Assert.True(
                allowedAtCutoff.ContainsKey(actualCode),
                $"Product '{actualCode}' is below the independent SQL top-10 quantity cutoff.");

            var expected = allowedAtCutoff[actualCode];
            var actualQuantity = NormalizeText(
                await cells.Nth(quantityColumn).InnerTextAsync());
            var actualRevenue = NormalizeText(
                await cells.Nth(revenueColumn).InnerTextAsync());
            Assert.Equal(
                DigitsOnly(expected.QuantitySold.ToString("F2", CultureInfo.InvariantCulture)),
                DigitsOnly(actualQuantity));
            Assert.Equal(
                DigitsOnly(expected.Revenue.ToString("F0", CultureInfo.InvariantCulture)),
                DigitsOnly(actualRevenue));
            reportRows.Add(new ReadOnlyReportRow(
                testCaseId,
                $"top product {actualCode}",
                $"quantity={expected.QuantitySold.ToString("F3", CultureInfo.InvariantCulture)}; line revenue={expected.Revenue.ToString("F2", CultureInfo.InvariantCulture)}",
                $"quantity display={actualQuantity}; line revenue display={actualRevenue}",
                screenshot));
        }
    }

    private async Task AssertStoreRevenueAsync(
        IReadOnlyList<StoreRevenueSnapshot> expectedStores,
        List<ReadOnlyReportRow> reportRows,
        string screenshot,
        string testCaseId = "TC-ANA-001")
    {
        var table = await FindTableInCardAsync(
            "Doanh thu theo cửa hàng",
            "Cửa hàng");
        var storeColumn = await FindHeaderIndexAsync(table, "Cửa hàng");
        var orderColumn = await FindHeaderIndexAsync(table, "Đơn");
        var revenueColumn = await FindHeaderIndexAsync(table, "Doanh thu");
        var rows = table.Locator("tbody tr");
        Assert.Equal(expectedStores.Count, await rows.CountAsync());

        var expectedByCode = expectedStores.ToDictionary(
            item => item.StoreCode,
            StringComparer.Ordinal);
        var actualCodes = new List<string>();
        var actualStores = new List<(string Code, int Orders, string Revenue)>();

        var rowCount = await rows.CountAsync();
        for (var index = 0; index < rowCount; index++)
        {
            var cells = rows.Nth(index).Locator("td");
            var code = NormalizeText(
                await cells.Nth(storeColumn).Locator("small").InnerTextAsync());
            var orderText = NormalizeText(
                await cells.Nth(orderColumn).InnerTextAsync());
            var revenueText = NormalizeText(
                await cells.Nth(revenueColumn).InnerTextAsync());
            Assert.True(
                expectedByCode.TryGetValue(code, out var expected),
                $"Analytics store table contains unexpected store '{code}'.");
            Assert.Equal(
                expected.OrderCount.ToString(CultureInfo.InvariantCulture),
                DigitsOnly(orderText));
            Assert.Equal(
                DigitsOnly(expected.Revenue.ToString("F0", CultureInfo.InvariantCulture)),
                DigitsOnly(revenueText));
            actualCodes.Add(code);
            actualStores.Add((code, expected.OrderCount, revenueText));
        }

        Assert.Equal(
            expectedByCode.Keys.OrderBy(code => code, StringComparer.Ordinal),
            actualCodes.OrderBy(code => code, StringComparer.Ordinal));
        foreach (var store in actualStores)
        {
            var expected = expectedByCode[store.Code];
            reportRows.Add(new ReadOnlyReportRow(
                testCaseId,
                $"store {store.Code}",
                $"orders={expected.OrderCount}; revenue={expected.Revenue.ToString("F2", CultureInfo.InvariantCulture)}",
                $"orders={store.Orders}; revenue display={store.Revenue}",
                screenshot));
        }
    }

    private async Task<List<DailyRevenueFromPage>> ReadDailyRowsFromPageAsync()
    {
        var card = await FindUniqueCardByHeadingAsync("Doanh thu theo ngày");
        var rows = card.Locator(".card-body > .mb-3");
        var result = new List<DailyRevenueFromPage>();
        var rowCount = await rows.CountAsync();
        for (var index = 0; index < rowCount; index++)
        {
            var spans = await rows
                .Nth(index)
                .Locator(".d-flex > span")
                .AllInnerTextsAsync();
            Assert.Equal(2, spans.Count);

            var amountAndCount = NormalizeText(spans[1]);
            var countMatch = Regex.Match(
                amountAndCount,
                @"\((?<count>\d+)\s+đơn\)");
            Assert.True(
                countMatch.Success,
                $"Daily revenue row did not display an order count: '{amountAndCount}'.");
            var orderCount = int.Parse(
                countMatch.Groups["count"].Value,
                CultureInfo.InvariantCulture);
            var revenueText = Regex.Replace(
                amountAndCount,
                @"\s*\(\d+\s+đơn\)",
                "",
                RegexOptions.CultureInvariant).Trim();
            result.Add(new DailyRevenueFromPage(
                NormalizeText(spans[0]),
                revenueText,
                orderCount));
        }

        return result;
    }

    private async Task<IReadOnlyList<ExpectedRfmCustomer>> ReadRfmUniverseAsync(
        RetailFlowDBContext db,
        DateTime referenceDate)
    {
        const string sql = @"
SELECT c.CustomerId,
       c.CustomerCode,
       stats.LastOrderDate,
       COALESCE(stats.Frequency, CONVERT(bigint,0)) AS Frequency,
       COALESCE(stats.Monetary, CONVERT(decimal(18,2),0)) AS Monetary
FROM dbo.Customers c
LEFT JOIN
(
    SELECT CustomerId,
           MAX(OrderDate) AS LastOrderDate,
           COUNT_BIG(*) AS Frequency,
           SUM(TotalAmount) AS Monetary
    FROM dbo.Orders
    WHERE CustomerId IS NOT NULL
      AND Status = N'Completed'
    GROUP BY CustomerId
) stats ON stats.CustomerId = c.CustomerId
ORDER BY c.CustomerCode;";
        var rawCustomers = new List<RawRfmCustomer>();
        await using (var command = db.Database.GetDbConnection().CreateCommand())
        {
            command.CommandText = sql;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                rawCustomers.Add(new RawRfmCustomer(
                    reader.GetInt32(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetDateTime(2),
                    checked((int)reader.GetInt64(3)),
                    reader.GetDecimal(4)));
            }
        }

        var customers = rawCustomers
            .Select(item => item.LastOrderDate.HasValue
                ? new ExpectedRfmCustomer(
                    item.CustomerId,
                    item.CustomerCode,
                    item.LastOrderDate,
                    Math.Max(0, (referenceDate.Date - item.LastOrderDate.Value.Date).Days),
                    item.Frequency,
                    item.Monetary,
                    0,
                    0,
                    0,
                    "",
                    "")
                : new ExpectedRfmCustomer(
                    item.CustomerId,
                    item.CustomerCode,
                    null,
                    null,
                    0,
                    0m,
                    1,
                    1,
                    1,
                    "111",
                    "Chưa mua hàng"))
            .ToList();

        var purchased = customers
            .Where(item => item.LastOrderDate.HasValue)
            .ToList();
        var recencies = purchased.Select(item => item.Recency!.Value).ToArray();
        var frequencies = purchased.Select(item => (decimal)item.Frequency).ToArray();
        var monetaryValues = purchased.Select(item => item.Monetary).ToArray();
        var scoredById = new Dictionary<int, ExpectedRfmCustomer>();

        foreach (var customer in purchased)
        {
            var rScore = ScoreLowerMetric(customer.Recency!.Value, recencies);
            var fScore = ScoreHigherMetric(customer.Frequency, frequencies);
            var mScore = ScoreHigherMetric(customer.Monetary, monetaryValues);
            var rfmCode = $"{rScore}{fScore}{mScore}";
            scoredById.Add(
                customer.CustomerId,
                customer with
                {
                    RScore = rScore,
                    FScore = fScore,
                    MScore = mScore,
                    RfmCode = rfmCode,
                    Segment = SegmentFor(rScore, fScore)
                });
        }

        return customers
            .Select(item => item.LastOrderDate.HasValue
                ? scoredById[item.CustomerId]
                : item)
            .ToList();
    }

    private static int ScoreHigherMetric(
        decimal value,
        IReadOnlyCollection<decimal> population)
    {
        var rankedValues = population
            .Distinct()
            .OrderBy(item => item)
            .ToArray();
        if (rankedValues.Length <= 1)
        {
            return 3;
        }

        var rank = Array.BinarySearch(rankedValues, value);
        if (rank < 0)
        {
            throw new InvalidOperationException(
                "Independent RFM ranking could not locate a value in its population.");
        }

        var percentile = (double)rank / (rankedValues.Length - 1);
        return Math.Clamp(
            (int)Math.Ceiling(percentile * 4) + 1,
            1,
            5);
    }

    private static int ScoreLowerMetric(
        int value,
        IReadOnlyCollection<int> population)
    {
        var rankedValues = population
            .Distinct()
            .OrderBy(item => item)
            .ToArray();
        if (rankedValues.Length <= 1)
        {
            return 3;
        }

        var rank = Array.BinarySearch(rankedValues, value);
        if (rank < 0)
        {
            throw new InvalidOperationException(
                "Independent RFM ranking could not locate a value in its population.");
        }

        var percentile = (double)rank / (rankedValues.Length - 1);
        return Math.Clamp(
            5 - (int)Math.Ceiling(percentile * 4),
            1,
            5);
    }

    private static string SegmentFor(int rScore, int fScore)
    {
        if (rScore >= 4 && fScore >= 4)
        {
            return "Champions";
        }

        if (rScore >= 3 && fScore >= 4)
        {
            return "Loyal";
        }

        if (rScore >= 4 && fScore <= 2)
        {
            return "New Customers";
        }

        if (rScore >= 3 && fScore >= 3)
        {
            return "Potential";
        }

        if (rScore <= 2 && fScore >= 3)
        {
            return "At Risk";
        }

        if (rScore <= 2 && fScore <= 2)
        {
            return "Hibernating";
        }

        return "Needs Attention";
    }

    private async Task<string> VerifyRfmCustomerRowAsync(
        ExpectedRfmCustomer expected)
    {
        var table = await FindUniqueTableByHeaderAsync(RfmCodeHeader);
        var actualValues = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Mã KH"] = await ReadTableCellAsync(
                table,
                expected.CustomerCode,
                "Mã KH"),
            ["Ngày mua gần nhất"] = await ReadTableCellAsync(
                table,
                expected.CustomerCode,
                "Ngày mua gần nhất"),
            ["R"] = await ReadTableCellAsync(
                table,
                expected.CustomerCode,
                "R"),
            ["F"] = await ReadTableCellAsync(
                table,
                expected.CustomerCode,
                "F"),
            ["M"] = await ReadTableCellAsync(
                table,
                expected.CustomerCode,
                "M"),
            ["RFM"] = await ReadTableCellAsync(
                table,
                expected.CustomerCode,
                "RFM"),
            ["Nhóm"] = await ReadTableCellAsync(
                table,
                expected.CustomerCode,
                "Nhóm"),
            ["Tổng chi tiêu"] = await ReadTableCellAsync(
                table,
                expected.CustomerCode,
                "Tổng chi tiêu")
        };

        var expectedDate = expected.LastOrderDate.HasValue
            ? $"{expected.LastOrderDate.Value.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)} {expected.Recency} ngày trước"
            : "Chưa mua";
        Assert.Equal(expected.CustomerCode, actualValues["Mã KH"]);
        Assert.Equal(NormalizeText(expectedDate), actualValues["Ngày mua gần nhất"]);
        Assert.Equal(expected.RScore.ToString(CultureInfo.InvariantCulture), actualValues["R"]);
        Assert.Equal(expected.FScore.ToString(CultureInfo.InvariantCulture), actualValues["F"]);
        Assert.Equal(expected.MScore.ToString(CultureInfo.InvariantCulture), actualValues["M"]);
        Assert.Equal(expected.RfmCode, actualValues["RFM"]);
        Assert.Equal(expected.Segment, actualValues["Nhóm"]);
        Assert.Equal(
            DigitsOnly(expected.Monetary.ToString("N0", CultureInfo.InvariantCulture)),
            DigitsOnly(actualValues["Tổng chi tiêu"]));

        return
            $"UI Recency='{actualValues["Ngày mua gần nhất"]}', scores={actualValues["R"]}{actualValues["F"]}{actualValues["M"]}, RFM={actualValues["RFM"]}, segment={actualValues["Nhóm"]}, monetary digits={DigitsOnly(actualValues["Tổng chi tiêu"])}; raw Frequency={expected.Frequency} is independently derived but not rendered.";
    }

    private async Task<string> AssertRfmSummaryCardAsync(
        string label,
        int expectedValue)
    {
        var card = await FindSummaryCardAsync(
            ".row.g-3.mb-4 .col-xl-3 .card",
            label);
        var headings = card.Locator("h3");
        Assert.Equal(1, await headings.CountAsync());
        var actual = DigitsOnly(await headings.InnerTextAsync());
        Assert.Equal(
            expectedValue.ToString(CultureInfo.InvariantCulture),
            actual);
        return actual;
    }

    private async Task AddRfmSummaryReportRowAsync(
        ICollection<ReadOnlyReportRow> reportRows,
        string label,
        int expectedValue,
        string screenshot)
    {
        var actual = await AssertRfmSummaryCardAsync(label, expectedValue);
        reportRows.Add(new ReadOnlyReportRow(
            "TC-RFM-001",
            $"summary {label}",
            expectedValue.ToString(CultureInfo.InvariantCulture),
            actual,
            screenshot));
    }

    private async Task<string> ReadTableCellAsync(
        ILocator table,
        string rowMarker,
        string columnHeader)
    {
        var headerTexts = await table
            .GetByRole(AriaRole.Columnheader)
            .AllTextContentsAsync();
        var columnIndex = FindHeaderIndex(headerTexts, columnHeader);
        var rows = table
            .Locator("tbody tr")
            .Filter(new LocatorFilterOptions { HasText = rowMarker });
        var rowCount = await rows.CountAsync();
        if (rowCount != 1)
        {
            throw new InvalidOperationException(
                $"RFM UI diagnostic: expected exactly one row for '{rowMarker}', found {rowCount}.");
        }

        var cells = rows.Locator("td");
        if (await cells.CountAsync() <= columnIndex)
        {
            throw new InvalidOperationException(
                $"RFM UI diagnostic: row '{rowMarker}' has no cell for '{columnHeader}'.");
        }

        return NormalizeText(
            await cells.Nth(columnIndex).InnerTextAsync());
    }

    private async Task<ILocator> FindUniqueTableByHeaderAsync(string header)
    {
        var tables = Page.Locator("table");
        var tableCount = await tables.CountAsync();
        if (tableCount != 1)
        {
            throw new InvalidOperationException(
                $"UI table diagnostic: expected one table containing header '{header}', found {tableCount} at '{Page.Url}'.");
        }

        await FindHeaderIndexAsync(tables, header);
        return tables;
    }

    private async Task<ILocator> FindTableInCardAsync(
        string heading,
        string identifyingColumn)
    {
        var card = await FindUniqueCardByHeadingAsync(heading);
        var tables = card.Locator("table");
        var tableCount = await tables.CountAsync();
        if (tableCount != 1)
        {
            throw new InvalidOperationException(
                $"Analytics table diagnostic: expected one table with column '{identifyingColumn}' under '{heading}', found {tableCount}.");
        }

        await FindHeaderIndexAsync(tables, identifyingColumn);
        return tables;
    }

    private async Task<ILocator> FindUniqueCardByHeadingAsync(string heading)
    {
        var cards = Page.Locator(".card")
            .Filter(new LocatorFilterOptions { HasText = heading });
        var count = await cards.CountAsync();
        if (count != 1)
        {
            throw new InvalidOperationException(
                $"UI card diagnostic: expected one card headed '{heading}', found {count}.");
        }

        return cards;
    }

    private async Task<ILocator> FindSummaryCardAsync(
        string cardSelector,
        string label)
    {
        var cards = Page.Locator(cardSelector);
        var matchingCards = new List<ILocator>();
        var cardCount = await cards.CountAsync();
        for (var index = 0; index < cardCount; index++)
        {
            var card = cards.Nth(index);
            var labels = await card
                .Locator(".card-body > div.text-muted")
                .AllTextContentsAsync();
            if (labels.Any(value => string.Equals(
                    NormalizeText(value),
                    label,
                    StringComparison.Ordinal)))
            {
                matchingCards.Add(card);
            }
        }

        if (matchingCards.Count != 1)
        {
            throw new InvalidOperationException(
                $"Summary-card diagnostic: expected one exact '{label}' label, found {matchingCards.Count}.");
        }

        return matchingCards[0];
    }

    private async Task<IReadOnlyList<string>> ReadTableColumnValuesAsync(
        ILocator table,
        string columnHeader)
    {
        var headers = await table
            .GetByRole(AriaRole.Columnheader)
            .AllTextContentsAsync();
        var columnIndex = FindHeaderIndex(headers, columnHeader);
        var values = await table
            .Locator($"tbody tr td:nth-of-type({columnIndex + 1})")
            .AllTextContentsAsync();
        return values
            .Select(NormalizeText)
            .Where(value => value.Length > 0)
            .ToArray();
    }

    private async Task<int> FindHeaderIndexAsync(
        ILocator table,
        string columnHeader)
    {
        var headers = await table
            .GetByRole(AriaRole.Columnheader)
            .AllTextContentsAsync();
        return FindHeaderIndex(headers, columnHeader);
    }

    private async Task NavigateGetAsync(string pathAndQuery)
    {
        var response = await Page.GotoAsync($"{BaseUrl}{pathAndQuery}");
        Assert.NotNull(response);
        Assert.Equal("GET", response!.Request.Method, ignoreCase: true);
        Assert.Equal(200, response.Status);
    }

    private static int FindHeaderIndex(
        IReadOnlyList<string> headers,
        string target)
    {
        var index = headers.ToList().FindIndex(
            header => string.Equals(
                NormalizeText(header),
                target,
                StringComparison.Ordinal));
        if (index < 0)
        {
            throw new InvalidOperationException(
                $"UI table diagnostic: column '{target}' was not found.");
        }

        return index;
    }

    private static DbCommand CreateDateCommand(
        RetailFlowDBContext db,
        string sql,
        DateTime fromDate,
        DateTime toExclusive)
    {
        var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        var fromParameter = command.CreateParameter();
        fromParameter.ParameterName = "@FromDate";
        fromParameter.DbType = DbType.DateTime2;
        fromParameter.Value = fromDate;
        command.Parameters.Add(fromParameter);

        var endParameter = command.CreateParameter();
        endParameter.ParameterName = "@ToExclusive";
        endParameter.DbType = DbType.DateTime2;
        endParameter.Value = toExclusive;
        command.Parameters.Add(endParameter);
        return command;
    }

    private static async Task<RetailFlowDBContext> OpenReadOnlyTestDatabaseAsync()
    {
        var repositoryRoot = FindRepositoryRoot();
        var environmentName =
            Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
            ?? "Development";
        var hostBuilder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings
            {
                ContentRootPath = Path.Combine(repositoryRoot, "web"),
                EnvironmentName = environmentName,
                Args = Array.Empty<string>()
            });
        var connectionString =
            hostBuilder.Configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ReadOnlyDataBlockedException(
                "BLOCKED: DefaultConnection could not be resolved.");
        }

        var options = new DbContextOptionsBuilder<RetailFlowDBContext>()
            .UseSqlServer(connectionString)
            .Options;
        var db = new RetailFlowDBContext(options);
        try
        {
            await db.Database.OpenConnectionAsync();
        }
        catch (SqlException exception)
        {
            await db.DisposeAsync();
            throw new ReadOnlyDataBlockedException(
                $"BLOCKED: EF Core could not open the configured database ({exception.GetType().Name}).");
        }

        var connection = db.Database.GetDbConnection();
        if (!string.Equals(
                connection.Database,
                ExpectedDatabase,
                StringComparison.OrdinalIgnoreCase)
            || !string.Equals(
                connection.DataSource,
                ExpectedServer,
                StringComparison.OrdinalIgnoreCase))
        {
            var actualDatabase = connection.Database;
            var actualServer = connection.DataSource;
            await db.DisposeAsync();
            throw new ReadOnlyDataBlockedException(
                $"BLOCKED: EF Core resolved database '{actualDatabase}' on server '{actualServer}', not the required test target.");
        }

        return db;
    }

    private static string PreflightObservation(RetailFlowDBContext db)
    {
        var connection = db.Database.GetDbConnection();
        return $"EF Core preflight: database={connection.Database}; server={connection.DataSource}.";
    }

    private async Task<string> CaptureScreenshotAsync(
        string testCaseId,
        string label)
    {
        var directory = Path.Combine(
            FindRepositoryRoot(),
            "TestResults",
            "Playwright");
        Directory.CreateDirectory(directory);
        var fileName = $"{testCaseId}-{label}-{RunId}.png";
        var fullPath = Path.Combine(directory, fileName);
        IElementHandle? redactionStyle = null;
        try
        {
            if (testCaseId.StartsWith("TC-RFM", StringComparison.Ordinal)
                || testCaseId.StartsWith("TC-DEC-RFM", StringComparison.Ordinal))
            {
                redactionStyle = await Page.AddStyleTagAsync(
                    new PageAddStyleTagOptions
                    {
                        Content = ".table th:nth-child(2), .table td:nth-child(2) { visibility: hidden !important; }"
                    });
            }

            await Page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = fullPath,
                FullPage = true
            });
        }
        finally
        {
            if (redactionStyle != null)
            {
                await redactionStyle.EvaluateAsync("element => element.remove()");
                await redactionStyle.DisposeAsync();
            }
        }

        return fileName;
    }

    private async Task SaveCaseEvidenceAsync(
        string testCaseId,
        string status,
        IReadOnlyCollection<ReadOnlyReportRow> reportRows,
        IReadOnlyCollection<string> observations,
        IReadOnlyCollection<string> blockedPostPaths,
        Exception? failure)
    {
        var directory = Path.Combine(
            FindRepositoryRoot(),
            "TestResults",
            "Playwright");
        Directory.CreateDirectory(directory);
        var error = failure == null
            ? ""
            : $"{failure.GetType().Name}: {failure.Message}";
        var logLines = new List<string>
        {
            $"TestCaseId: {testCaseId}",
            $"Status: {status}",
            "Database access: EF Core preflight plus SELECT statements only.",
            "Browser access: GET only; all POST requests are intercepted and aborted.",
            $"Intercepted POST attempts: {blockedPostPaths.Count}",
            $"Error: {error}"
        };
        logLines.AddRange(observations);
        foreach (var row in reportRows)
        {
            logLines.Add(
                $"{row.TestCaseId} {row.Record}: expected={row.Expected}; actual={row.Actual}; evidence={row.Evidence}");
        }

        var logName = $"{testCaseId}-{RunId}.txt";
        await File.WriteAllTextAsync(
            Path.Combine(directory, logName),
            string.Join(Environment.NewLine, logLines));
        var caseCsvName = $"{testCaseId}-{RunId}.csv";
        await WriteCsvAsync(
            Path.Combine(directory, caseCsvName),
            status,
            reportRows,
            error);
        await AppendAggregateCsvAsync(
            status,
            reportRows,
            error);
    }

    private static async Task WriteCsvAsync(
        string path,
        string status,
        IReadOnlyCollection<ReadOnlyReportRow> reportRows,
        string error)
    {
        const string header =
            "TestCaseId,Check,Expected,Actual,Status,Evidence,Error";
        var lines = new List<string> { header };
        foreach (var row in reportRows)
        {
            lines.Add(ToCsvLine(status, row, error));
        }

        await File.WriteAllTextAsync(path, string.Join(Environment.NewLine, lines));
    }

    private static async Task AppendAggregateCsvAsync(
        string status,
        IReadOnlyCollection<ReadOnlyReportRow> reportRows,
        string error)
    {
        var path = Path.Combine(
            FindRepositoryRoot(),
            "TestResults",
            "Playwright",
            $"RetailFlow-Rfm-Analytics-{RunId}.csv");
        const string header =
            "TestCaseId,Check,Expected,Actual,Status,Evidence,Error";

        await ReportLock.WaitAsync();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path))
            {
                await File.WriteAllTextAsync(path, header + Environment.NewLine);
            }

            var lines = reportRows
                .Select(row => ToCsvLine(status, row, error));
            await File.AppendAllTextAsync(
                path,
                string.Join(Environment.NewLine, lines) + Environment.NewLine);
        }
        finally
        {
            ReportLock.Release();
        }
    }

    private static string ToCsvLine(
        string status,
        ReadOnlyReportRow row,
        string error) =>
        string.Join(
            ",",
            Csv(row.TestCaseId),
            Csv(row.Record),
            Csv(row.Expected),
            Csv(row.Actual),
            Csv(status),
            Csv(row.Evidence),
            Csv(error));

    private static string DigitsOnly(string value) =>
        new(value.Where(char.IsDigit).ToArray());

    private static string NormalizeText(string value) =>
        string.Join(
            " ",
            value.Split(
                (char[]?)null,
                StringSplitOptions.RemoveEmptyEntries));

    private static string Csv(string value) =>
        $"\"{value.Replace("\"", "\"\"")}\"";

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null
               && !File.Exists(Path.Combine(directory.FullName, "web.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new DirectoryNotFoundException(
                "Could not locate web.slnx for Playwright evidence.");
    }

    private sealed record RawRfmCustomer(
        int CustomerId,
        string CustomerCode,
        DateTime? LastOrderDate,
        int Frequency,
        decimal Monetary);

    private sealed record ExpectedRfmCustomer(
        int CustomerId,
        string CustomerCode,
        DateTime? LastOrderDate,
        int? Recency,
        int Frequency,
        decimal Monetary,
        int RScore,
        int FScore,
        int MScore,
        string RfmCode,
        string Segment);

    private sealed record AnalyticsSnapshot(
        int CompletedOrderCount,
        decimal CompletedRevenue,
        int CompletedCustomerCount,
        decimal AverageOrderValue,
        int CancelledOrderCount,
        decimal CancelledRevenue,
        decimal CompletedAndCancelledRevenue,
        decimal CompletedDetailRevenue,
        IReadOnlyList<DailyRevenueSnapshot> DailyRevenue,
        IReadOnlyList<ProductRevenueSnapshot> TopProducts,
        IReadOnlyList<StoreRevenueSnapshot> StoreRevenue,
        long SalesDailyRowCount,
        decimal SalesDailyRevenue);

    private sealed record DailyRevenueSnapshot(
        DateTime Date,
        decimal Revenue,
        int OrderCount);

    private sealed record ProductRevenueSnapshot(
        string ProductCode,
        decimal QuantitySold,
        decimal Revenue);

    private sealed record StoreRevenueSnapshot(
        string StoreCode,
        decimal Revenue,
        int OrderCount);

    private sealed record DailyRevenueFromPage(
        string Date,
        string RevenueText,
        int OrderCount);

    private sealed record ReadOnlyReportRow(
        string TestCaseId,
        string Record,
        string Expected,
        string Actual,
        string Evidence);

    private sealed class ReadOnlyDataBlockedException(string message)
        : Exception(message);
}
