using Microsoft.Playwright;
using Microsoft.Playwright.Xunit;
using Xunit.Abstractions;

namespace web.PlaywrightTests;

public sealed class ReadOnlyFeaturePageTests(ITestOutputHelper output)
    : RetailFlowPageTest(output)
{
    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-CAT-SEARCH-001")]
    public async Task Categories_search_preserves_filter_and_empty_state()
    {
        await RunWithEvidenceAsync(
            nameof(Categories_search_preserves_filter_and_empty_state),
            async () =>
            {
                var keyword = CreateNoMatchKeyword();
                await Page.GotoAsync(
                    $"{BaseUrl}/Categories?keyword={Uri.EscapeDataString(keyword)}");

                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions { Name = "Quản lý danh mục" }))
                    .ToBeVisibleAsync();
                await Expect(Page.Locator("input[name='keyword']"))
                    .ToHaveValueAsync(keyword);
                await Expect(Page.GetByText(
                        "Không tìm thấy danh mục.",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-CAT-PAGING-001")]
    public async Task Categories_page_two_renders_read_only_list()
    {
        await RunWithEvidenceAsync(
            nameof(Categories_page_two_renders_read_only_list),
            async () =>
            {
                await Page.GotoAsync($"{BaseUrl}/Categories?page=2");

                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions { Name = "Danh sách danh mục" }))
                    .ToBeVisibleAsync();
                await Expect(Page.Locator("table thead"))
                    .ToBeVisibleAsync();
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-CAT-CSV-001")]
    public async Task Categories_export_returns_csv()
    {
        await RunWithEvidenceAsync(
            nameof(Categories_export_returns_csv),
            async () =>
            {
                await Page.GotoAsync($"{BaseUrl}/Categories");

                var download = await Page.RunAndWaitForDownloadAsync(
                    async () => await Page.Locator(
                            "a[href*='/Categories/Export']")
                        .ClickAsync());

                Assert.EndsWith(
                    ".csv",
                    download.SuggestedFilename,
                    StringComparison.OrdinalIgnoreCase);
                Assert.Null(await download.FailureAsync());
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-STORE-FILTER-001")]
    public async Task Stores_status_and_keyword_filters_are_read_only()
    {
        await RunWithEvidenceAsync(
            nameof(Stores_status_and_keyword_filters_are_read_only),
            async () =>
            {
                var keyword = CreateNoMatchKeyword();
                await Page.GotoAsync(
                    $"{BaseUrl}/Stores?keyword={Uri.EscapeDataString(keyword)}&status=inactive");

                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions { Name = "Quản lý cửa hàng" }))
                    .ToBeVisibleAsync();
                await Expect(Page.Locator("input[name='keyword']"))
                    .ToHaveValueAsync(keyword);
                await Expect(Page.Locator("select[name='status']"))
                    .ToHaveValueAsync("inactive");
                await Expect(Page.Locator("table thead"))
                    .ToBeVisibleAsync();
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-ORDER-FILTER-PAGING-001")]
    public async Task Orders_filters_and_pagination_render_read_only_list()
    {
        await RunWithEvidenceAsync(
            nameof(Orders_filters_and_pagination_render_read_only_list),
            async () =>
            {
                var keyword = CreateNoMatchKeyword();
                await Page.GotoAsync(
                    $"{BaseUrl}/Orders?keyword={Uri.EscapeDataString(keyword)}&status=Cancelled&page=2&pageSize=20");

                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions { Name = "Quản lý đơn hàng" }))
                    .ToBeVisibleAsync();
                await Expect(Page.Locator("input[name='keyword']"))
                    .ToHaveValueAsync(keyword);
                await Expect(Page.Locator("select[name='status']"))
                    .ToHaveValueAsync("Cancelled");
                await Expect(Page.Locator("table thead"))
                    .ToBeVisibleAsync();
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-ORDER-CSV-001")]
    public async Task Orders_export_returns_csv()
    {
        await RunWithEvidenceAsync(
            nameof(Orders_export_returns_csv),
            async () =>
            {
                await Page.GotoAsync($"{BaseUrl}/Orders");

                var download = await Page.RunAndWaitForDownloadAsync(
                    async () => await Page.Locator(
                            "a[href*='/Orders/Export']")
                        .ClickAsync());

                Assert.EndsWith(
                    ".csv",
                    download.SuggestedFilename,
                    StringComparison.OrdinalIgnoreCase);
                Assert.Null(await download.FailureAsync());
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-INVENTORY-FILTER-001")]
    public async Task Inventory_filters_render_read_only_list()
    {
        await RunWithEvidenceAsync(
            nameof(Inventory_filters_render_read_only_list),
            async () =>
            {
                var keyword = CreateNoMatchKeyword();
                await Page.GotoAsync(
                    $"{BaseUrl}/Inventory?keyword={Uri.EscapeDataString(keyword)}&stockStatus=out");

                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions { Name = "Quản lý tồn kho" }))
                    .ToBeVisibleAsync();
                await Expect(Page.Locator("input[name='keyword']"))
                    .ToHaveValueAsync(keyword);
                await Expect(Page.Locator("select[name='stockStatus']"))
                    .ToHaveValueAsync("out");
                await Expect(Page.Locator("table thead"))
                    .ToBeVisibleAsync();
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-ANALYTICS-001")]
    public async Task Analytics_displays_read_only_summary()
    {
        await RunWithEvidenceAsync(
            nameof(Analytics_displays_read_only_summary),
            async () =>
            {
                await Page.GotoAsync($"{BaseUrl}/Analytics");

                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions { Name = "Phân tích kinh doanh" }))
                    .ToBeVisibleAsync();
                await Expect(Page.GetByText("Tổng doanh thu"))
                    .ToBeVisibleAsync();
                await Expect(Page.GetByText("Doanh thu theo ngày"))
                    .ToBeVisibleAsync();
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-ANALYTICS-INVALID-DATE-001")]
    public async Task Analytics_rejects_reversed_date_range_without_writing()
    {
        await RunWithEvidenceAsync(
            nameof(Analytics_rejects_reversed_date_range_without_writing),
            async () =>
            {
                await Page.GotoAsync(
                    $"{BaseUrl}/Analytics?fromDate=2026-11-26&toDate=2026-11-25");

                await Expect(Page.GetByText(
                        "Ngày bắt đầu không được lớn hơn ngày kết thúc.",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-RFM-001")]
    public async Task Rfm_page_displays_read_only_scores_and_segments()
    {
        await RunWithEvidenceAsync(
            nameof(Rfm_page_displays_read_only_scores_and_segments),
            async () =>
            {
                await Page.GotoAsync($"{BaseUrl}/Rfm");

                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions { Name = "Phân tích khách hàng RFM" }))
                    .ToBeVisibleAsync();
                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions { Name = "Danh sách phân nhóm khách hàng" }))
                    .ToBeVisibleAsync();
                await Expect(Page.Locator("table thead"))
                    .ToContainTextAsync("RFM");
                await Expect(Page.Locator("table thead"))
                    .ToContainTextAsync("Tổng chi tiêu");
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-RFM-FILTER-001")]
    public async Task Rfm_segment_filter_is_read_only()
    {
        await RunWithEvidenceAsync(
            nameof(Rfm_segment_filter_is_read_only),
            async () =>
            {
                await Page.GotoAsync($"{BaseUrl}/Rfm?segment=Champions");

                await Expect(Page.Locator("select[name='segment']"))
                    .ToHaveValueAsync("Champions");
                await Expect(Page.Locator("table thead"))
                    .ToBeVisibleAsync();
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-FORECAST-API-001")]
    public async Task Forecast_page_reports_python_api_and_model_state()
    {
        await RunWithEvidenceAsync(
            nameof(Forecast_page_reports_python_api_and_model_state),
            async () =>
            {
                await Page.GotoAsync($"{BaseUrl}/Forecast");

                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions { Name = "Trạng thái Python API" }))
                    .ToBeVisibleAsync();

                var available = await Page.GetByText(
                        "Đang hoạt động",
                        new PageGetByTextOptions { Exact = true })
                    .IsVisibleAsync();
                var unavailable = await Page.GetByText(
                        "Chưa kết nối hoặc model chưa sẵn sàng",
                        new PageGetByTextOptions { Exact = true })
                    .IsVisibleAsync();

                Assert.NotEqual(available, unavailable);
                LogSafeObservation(
                    available
                        ? "Observed: Python API reports healthy and a model loaded."
                        : "Observed: Python API is unavailable or no model is loaded.");
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-PROD-SEARCH-001")]
    public async Task Products_search_with_no_match_is_read_only()
    {
        await RunWithEvidenceAsync(
            nameof(Products_search_with_no_match_is_read_only),
            async () =>
            {
                var keyword = CreateNoMatchKeyword();
                await Page.GotoAsync(
                    $"{BaseUrl}/Products?keyword={Uri.EscapeDataString(keyword)}");

                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions { Name = "Quản lý sản phẩm" }))
                    .ToBeVisibleAsync();
                await Expect(Page.Locator("input[name='keyword']"))
                    .ToHaveValueAsync(keyword);
                await Expect(Page.GetByText(
                        "Không tìm thấy sản phẩm.",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-PROD-PAGING-001")]
    public async Task Products_page_two_renders_read_only_list()
    {
        await RunWithEvidenceAsync(
            nameof(Products_page_two_renders_read_only_list),
            async () =>
            {
                await Page.GotoAsync($"{BaseUrl}/Products?page=2");

                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions { Name = "Danh sách sản phẩm" }))
                    .ToBeVisibleAsync();
                await Expect(Page.Locator("table thead"))
                    .ToBeVisibleAsync();
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-PROD-CSV-001")]
    public async Task Products_export_returns_csv()
    {
        await RunWithEvidenceAsync(
            nameof(Products_export_returns_csv),
            async () =>
            {
                await Page.GotoAsync($"{BaseUrl}/Products");

                var download = await Page.RunAndWaitForDownloadAsync(
                    async () => await Page.Locator(
                            "a[href*='/Products/Export']")
                        .ClickAsync());

                Assert.EndsWith(
                    ".csv",
                    download.SuggestedFilename,
                    StringComparison.OrdinalIgnoreCase);
                Assert.Null(await download.FailureAsync());
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-CUST-SEARCH-001")]
    public async Task Customers_search_with_no_match_is_read_only()
    {
        await RunWithEvidenceAsync(
            nameof(Customers_search_with_no_match_is_read_only),
            async () =>
            {
                var keyword = CreateNoMatchKeyword();
                await Page.GotoAsync(
                    $"{BaseUrl}/Customers?keyword={Uri.EscapeDataString(keyword)}");

                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions { Name = "Quản lý khách hàng" }))
                    .ToBeVisibleAsync();
                await Expect(Page.Locator("input[name='keyword']"))
                    .ToHaveValueAsync(keyword);
                await Expect(Page.Locator("table thead"))
                    .ToBeVisibleAsync();
            });
    }

    private static string CreateNoMatchKeyword()
    {
        return $"RF-NO-MATCH-{Guid.NewGuid():N}";
    }
}
