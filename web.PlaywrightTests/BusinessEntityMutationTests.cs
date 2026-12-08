using System.Globalization;
using System.Runtime.ExceptionServices;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Playwright;
using web.Models.Entities;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace web.PlaywrightTests;

public sealed class BusinessEntityMutationTests(ITestOutputHelper output)
    : RetailFlowPageTest(output)
{
    private const string ExpectedDatabase = "RetailFlowDB_Test";
    private const string ExpectedServer = "localhost";
    private static readonly SemaphoreSlim ReportLock = new(1, 1);
    private static readonly string ReportRunId =
        DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

    [Fact]
    [Trait("Category", "DatabasePreflight")]
    [Trait("TestCaseId", "TC-DB-PREFLIGHT-001")]
    public async Task Ef_test_connection_targets_only_the_confirmed_test_database()
    {
        var observations = new List<string>();
        await using var db = await OpenTestDatabaseAsync(observations);

        Assert.Equal(ExpectedDatabase, db.Database.GetDbConnection().Database);
        Assert.Equal(ExpectedServer, db.Database.GetDbConnection().DataSource);
        LogSafeObservation(observations.Single());
    }

    [RequiresApprovedRetailFlowMutationFact]
    [Trait("Category", "BusinessWrite")]
    [Trait("TestCaseId", "TC-CAT-CRUD-001")]
    public Task Category_create_validate_duplicate_and_update()
    {
        return RunBusinessCaseAsync(
            "TC-CAT-CRUD-001",
            "Admin session; HTTPS localhost; EF Core preflight must resolve to RetailFlowDB_Test on localhost.",
            "Submit a missing required field; create a unique category; reject its duplicate code; update the name; verify SQL after each outcome.",
            "Required validation and duplicate code are rejected; one category remains and its updated name matches the UI.",
            async (db, observations) =>
            {
                var code = NewCode("CAT");
                var originalName = $"{code} name";
                var updatedName = $"{code} updated";
                observations.Add($"Test-owned code: {code}.");

                await Page.GotoAsync($"{BaseUrl}/Categories/Create");
                await Page.GetByLabel("Mã danh mục").FillAsync(code);
                await SubmitPostFormAsync("Lưu danh mục");
                await Expect(Page.GetByText(
                        "Vui lòng nhập tên danh mục",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();
                Assert.Equal(
                    0,
                    await db.Categories.CountAsync(x => x.CategoryCode == code));
                observations.Add("Missing category name was rejected; no row was stored.");

                await Page.GetByLabel("Tên danh mục").FillAsync(originalName);
                await SubmitPostFormAsync("Lưu danh mục");
                Assert.EndsWith(
                    "/Categories",
                    new Uri(Page.Url).AbsolutePath.TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase);

                var created = await db.Categories
                    .AsNoTracking()
                    .SingleAsync(x => x.CategoryCode == code);
                Assert.Equal(originalName, created.CategoryName);
                observations.Add("Valid category values were persisted.");

                await Page.GotoAsync($"{BaseUrl}/Categories/Create");
                await Page.GetByLabel("Mã danh mục").FillAsync(code);
                await Page.GetByLabel("Tên danh mục").FillAsync($"{code} duplicate");
                await SubmitPostFormAsync("Lưu danh mục");
                await Expect(Page.GetByText(
                        "Mã danh mục đã tồn tại.",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();
                Assert.Equal(
                    1,
                    await db.Categories.CountAsync(x => x.CategoryCode == code));
                observations.Add("Duplicate category code was rejected without an additional row.");

                await Page.GotoAsync($"{BaseUrl}/Categories/Edit/{created.CategoryId}");
                await Page.GetByLabel("Tên danh mục").FillAsync(updatedName);
                await SubmitPostFormAsync("Cập nhật");
                var updated = await db.Categories
                    .AsNoTracking()
                    .SingleAsync(x => x.CategoryId == created.CategoryId);
                Assert.Equal(updatedName, updated.CategoryName);
                observations.Add("Category update was confirmed in SQL.");
            });
    }

    [RequiresApprovedRetailFlowMutationFact]
    [Trait("Category", "BusinessWrite")]
    [Trait("TestCaseId", "TC-PROD-CRUD-001")]
    public Task Product_create_validate_duplicate_update_and_status()
    {
        return RunBusinessCaseAsync(
            "TC-PROD-CRUD-001",
            "Admin session; HTTPS localhost; one test-owned category is created as the product FK prerequisite; EF Core preflight must resolve to RetailFlowDB_Test on localhost.",
            "Create a TST_E2E_ category; reject a missing product name and selling price below cost; create a product; reject its duplicate code; update its name, price, and active state; verify SQL.",
            "Invalid submissions create no product; exactly one product is stored with the edited values, its linked category, and IsActive=false.",
            async (db, observations) =>
            {
                var categoryCode = NewCode("CAT");
                var categoryName = $"{categoryCode} support";
                var invalidProductCode = NewCode("BADPROD");
                var productCode = NewCode("PROD");
                var originalName = $"{productCode} name";
                var updatedName = $"{productCode} updated";
                observations.Add(
                    $"Test-owned codes: {categoryCode}; {invalidProductCode}; {productCode}.");

                await Page.GotoAsync($"{BaseUrl}/Categories/Create");
                await Page.GetByLabel("Mã danh mục").FillAsync(categoryCode);
                await Page.GetByLabel("Tên danh mục").FillAsync(categoryName);
                await SubmitPostFormAsync("Lưu danh mục");

                var category = await db.Categories
                    .AsNoTracking()
                    .SingleAsync(x => x.CategoryCode == categoryCode);
                Assert.Equal(categoryName, category.CategoryName);
                observations.Add("Product prerequisite category was created and verified.");

                await Page.GotoAsync($"{BaseUrl}/Products/Create");
                await FillProductFormAsync(
                    invalidProductCode,
                    "",
                    category.CategoryId,
                    costPrice: "100",
                    sellingPrice: "100");
                await SubmitPostFormAsync("Lưu sản phẩm");
                await Expect(Page.GetByText(
                        "Vui lòng nhập tên sản phẩm",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();
                Assert.Equal(
                    0,
                    await db.Products.CountAsync(
                        x => x.ProductCode == invalidProductCode));
                observations.Add("Missing product name was rejected without a row.");

                await FillProductFormAsync(
                    invalidProductCode,
                    $"{invalidProductCode} invalid",
                    category.CategoryId,
                    costPrice: "100",
                    sellingPrice: "99");
                await SubmitPostFormAsync("Lưu sản phẩm");
                await Expect(Page.GetByText(
                        "Giá bán không nên thấp hơn giá nhập.",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();
                Assert.Equal(
                    0,
                    await db.Products.CountAsync(
                        x => x.ProductCode == invalidProductCode));
                observations.Add("Selling price below cost was rejected without a row.");

                await Page.GotoAsync($"{BaseUrl}/Products/Create");
                await FillProductFormAsync(
                    productCode,
                    originalName,
                    category.CategoryId,
                    costPrice: "100",
                    sellingPrice: "120");
                await SubmitPostFormAsync("Lưu sản phẩm");

                var created = await db.Products
                    .AsNoTracking()
                    .SingleAsync(x => x.ProductCode == productCode);
                Assert.Equal(category.CategoryId, created.CategoryId);
                Assert.Equal(100m, created.CostPrice);
                Assert.Equal(120m, created.SellingPrice);
                Assert.True(created.IsActive);
                observations.Add("Valid product values and category FK were persisted.");

                await Page.GotoAsync($"{BaseUrl}/Products/Create");
                await FillProductFormAsync(
                    productCode,
                    $"{productCode} duplicate",
                    category.CategoryId,
                    costPrice: "100",
                    sellingPrice: "120");
                await SubmitPostFormAsync("Lưu sản phẩm");
                await Expect(Page.GetByText(
                        "Mã sản phẩm đã tồn tại.",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();
                Assert.Equal(
                    1,
                    await db.Products.CountAsync(x => x.ProductCode == productCode));
                observations.Add("Duplicate product code was rejected without an additional row.");

                await Page.GotoAsync($"{BaseUrl}/Products/Edit/{created.ProductId}");
                await Page.GetByLabel("Tên sản phẩm").FillAsync(updatedName);
                await Page.GetByLabel("Giá bán").FillAsync("125.75");
                await Page.GetByLabel("Trạng thái").SelectOptionAsync("false");
                await SubmitPostFormAsync("Cập nhật");

                var updated = await db.Products
                    .AsNoTracking()
                    .SingleAsync(x => x.ProductId == created.ProductId);
                Assert.Equal(updatedName, updated.ProductName);
                Assert.Equal(125.75m, updated.SellingPrice);
                Assert.False(updated.IsActive);
                observations.Add(
                    "Product name, selling price, and inactive status were confirmed in SQL.");
            });
    }

    [RequiresApprovedRetailFlowMutationFact]
    [Trait("Category", "BusinessWrite")]
    [Trait("TestCaseId", "TC-CUST-CRUD-001")]
    public Task Customer_create_validate_duplicate_and_update()
    {
        return RunBusinessCaseAsync(
            "TC-CUST-CRUD-001",
            "Admin session; HTTPS localhost; EF Core preflight must resolve to RetailFlowDB_Test on localhost.",
            "Reject a missing full name; create a unique customer; reject its duplicate code; update the name and email; verify SQL.",
            "Invalid and duplicate submissions create no extra row; the customer's updated values match SQL.",
            async (db, observations) =>
            {
                var code = NewCode("CUST");
                var originalName = $"{code} name";
                var updatedName = $"{code} updated";
                var originalEmail = $"{code.ToLowerInvariant()}@example.invalid";
                var updatedEmail = $"updated-{code.ToLowerInvariant()}@example.invalid";
                observations.Add($"Test-owned code: {code}.");

                await Page.GotoAsync($"{BaseUrl}/Customers/Create");
                await Page.GetByLabel("Mã khách hàng *").FillAsync(code);
                await SubmitPostFormAsync("Lưu khách hàng");
                await Expect(Page.GetByText(
                        "Vui lòng nhập họ tên.",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();
                Assert.Equal(
                    0,
                    await db.Customers.CountAsync(x => x.CustomerCode == code));
                observations.Add("Missing customer name was rejected; no row was stored.");

                await Page.GetByLabel("Họ và tên *").FillAsync(originalName);
                await Page.GetByLabel("Email").FillAsync(originalEmail);
                await SubmitPostFormAsync("Lưu khách hàng");

                var created = await db.Customers
                    .AsNoTracking()
                    .SingleAsync(x => x.CustomerCode == code);
                Assert.Equal(originalName, created.FullName);
                Assert.Equal(originalEmail, created.Email);
                observations.Add("Valid customer values were persisted.");

                await Page.GotoAsync($"{BaseUrl}/Customers/Create");
                await Page.GetByLabel("Mã khách hàng *").FillAsync(code);
                await Page.GetByLabel("Họ và tên *").FillAsync($"{code} duplicate");
                await SubmitPostFormAsync("Lưu khách hàng");
                await Expect(Page.GetByText(
                        "Mã khách hàng đã tồn tại.",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();
                Assert.Equal(
                    1,
                    await db.Customers.CountAsync(x => x.CustomerCode == code));
                observations.Add("Duplicate customer code was rejected without an additional row.");

                await Page.GotoAsync($"{BaseUrl}/Customers/Edit/{created.CustomerId}");
                await Page.GetByLabel("Họ và tên *").FillAsync(updatedName);
                await Page.GetByLabel("Email").FillAsync(updatedEmail);
                await SubmitPostFormAsync("Lưu thay đổi");
                var updated = await db.Customers
                    .AsNoTracking()
                    .SingleAsync(x => x.CustomerId == created.CustomerId);
                Assert.Equal(updatedName, updated.FullName);
                Assert.Equal(updatedEmail, updated.Email);
                observations.Add("Customer update was confirmed in SQL.");
            });
    }

    [RequiresApprovedRetailFlowMutationFact]
    [Trait("Category", "BusinessWrite")]
    [Trait("TestCaseId", "TC-STORE-CRUD-001")]
    public Task Store_create_validate_duplicate_update_and_status()
    {
        return RunBusinessCaseAsync(
            "TC-STORE-CRUD-001",
            "Admin session; HTTPS localhost; EF Core preflight must resolve to RetailFlowDB_Test on localhost.",
            "Reject a missing store name; create a unique store; reject its duplicate code; update its name; confirm the status dialog and deactivate it; verify SQL.",
            "Invalid and duplicate submissions create no extra row; the edited store is persisted as inactive.",
            async (db, observations) =>
            {
                var code = NewCode("STORE");
                var originalName = $"{code} name";
                var updatedName = $"{code} updated";
                observations.Add($"Test-owned code: {code}.");

                await Page.GotoAsync($"{BaseUrl}/Stores/Create");
                await Page.GetByLabel("Mã cửa hàng").FillAsync(code);
                await SubmitPostFormAsync("Lưu cửa hàng");
                await Expect(Page.GetByText(
                        "Vui lòng nhập tên cửa hàng.",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();
                Assert.Equal(
                    0,
                    await db.Stores.CountAsync(x => x.StoreCode == code));
                observations.Add("Missing store name was rejected; no row was stored.");

                await Page.GetByLabel("Tên cửa hàng").FillAsync(originalName);
                await SubmitPostFormAsync("Lưu cửa hàng");
                var created = await db.Stores
                    .AsNoTracking()
                    .SingleAsync(x => x.StoreCode == code);
                Assert.Equal(originalName, created.StoreName);
                Assert.True(created.IsActive);
                observations.Add("Valid store values were persisted.");

                await Page.GotoAsync($"{BaseUrl}/Stores/Create");
                await Page.GetByLabel("Mã cửa hàng").FillAsync(code);
                await Page.GetByLabel("Tên cửa hàng").FillAsync($"{code} duplicate");
                await SubmitPostFormAsync("Lưu cửa hàng");
                await Expect(Page.GetByText(
                        "Mã cửa hàng đã tồn tại.",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();
                Assert.Equal(
                    1,
                    await db.Stores.CountAsync(x => x.StoreCode == code));
                observations.Add("Duplicate store code was rejected without an additional row.");

                await Page.GotoAsync($"{BaseUrl}/Stores/Edit/{created.StoreId}");
                await Page.GetByLabel("Tên cửa hàng").FillAsync(updatedName);
                await SubmitPostFormAsync("Lưu thay đổi");
                var updated = await db.Stores
                    .AsNoTracking()
                    .SingleAsync(x => x.StoreId == created.StoreId);
                Assert.Equal(updatedName, updated.StoreName);
                observations.Add("Store name update was confirmed in SQL.");

                await Page.GotoAsync($"{BaseUrl}/Stores/Details/{created.StoreId}");
                Page.Dialog += async (_, dialog) =>
                {
                    if (dialog.Type == "confirm")
                    {
                        await dialog.AcceptAsync();
                    }
                };
                await Page.GetByRole(
                        AriaRole.Button,
                        new PageGetByRoleOptions { Name = "Ngừng hoạt động" })
                    .ClickAsync();
                await Expect(Page.GetByRole(
                        AriaRole.Button,
                        new PageGetByRoleOptions { Name = "Kích hoạt lại" }))
                    .ToBeVisibleAsync();

                var inactive = await db.Stores
                    .AsNoTracking()
                    .SingleAsync(x => x.StoreId == created.StoreId);
                Assert.False(inactive.IsActive);
                observations.Add("Store status toggle was confirmed as inactive in SQL.");
            });
    }

    private async Task RunBusinessCaseAsync(
        string testCaseId,
        string preconditions,
        string steps,
        string expected,
        Func<RetailFlowDBContext, List<string>, Task> test)
    {
        var observations = new List<string>();
        var status = "FAIL";
        Exception? failure = null;

        try
        {
            await using var db = await OpenTestDatabaseAsync(observations);
            await LoginAsAdminAsync();
            await test(db, observations);
            status = "PASS";
        }
        catch (DatabasePreflightBlockedException exception)
        {
            status = "BLOCKED";
            failure = exception;
            observations.Add(exception.Message);
        }
        catch (Exception exception)
        {
            failure = exception;
            observations.Add(
                $"{exception.GetType().Name}: {RedactSecrets(exception.Message)}");
        }

        var evidenceDirectory = Path.Combine(
            FindRepositoryRoot(),
            "TestResults",
            "Playwright");
        Directory.CreateDirectory(evidenceDirectory);
        var fileBase = $"{testCaseId}-{status}-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}";
        var screenshotPath = Path.Combine(evidenceDirectory, $"{fileBase}.png");
        var textPath = Path.Combine(evidenceDirectory, $"{fileBase}.txt");
        var actual = string.Join(" | ", observations);

        try
        {
            await Page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = screenshotPath,
                FullPage = true
            });
        }
        catch (PlaywrightException exception)
        {
            observations.Add(
                $"Screenshot capture failed: {exception.GetType().Name}.");
            actual = string.Join(" | ", observations);
            if (status == "PASS")
            {
                status = "BLOCKED";
                failure = exception;
            }
        }

        var textEvidence = string.Join(
            Environment.NewLine,
            $"TestCaseId: {testCaseId}",
            $"Preconditions: {preconditions}",
            $"Steps: {steps}",
            $"Expected: {expected}",
            $"Actual: {actual}",
            $"Status: {status}",
            $"Screenshot: {Path.GetFileName(screenshotPath)}");
        await File.WriteAllTextAsync(textPath, textEvidence);
        await AppendReportRowAsync(
            testCaseId,
            preconditions,
            steps,
            expected,
            actual,
            status,
            failure == null
                ? ""
                : $"{failure.GetType().Name}: {RedactSecrets(failure.Message)}",
            Path.GetRelativePath(FindRepositoryRoot(), screenshotPath));

        LogSafeObservation($"{status}: {testCaseId}; evidence saved.");

        if (status == "BLOCKED")
        {
            throw SkipException.ForSkip(
                $"BLOCKED: {testCaseId} could not meet its safe preconditions.");
        }

        if (failure != null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static async Task<RetailFlowDBContext> OpenTestDatabaseAsync(
        List<string> observations)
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
            throw new DatabasePreflightBlockedException(
                "BLOCKED: The test process could not resolve DefaultConnection.");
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
            throw new DatabasePreflightBlockedException(
                $"BLOCKED: EF Core could not open the configured test database ({exception.GetType().Name}).");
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
            throw new DatabasePreflightBlockedException(
                $"BLOCKED: EF Core resolved database '{actualDatabase}' on server '{actualServer}', not the approved test target.");
        }

        observations.Add(
            $"EF Core preflight: database={connection.Database}; server={connection.DataSource}.");
        return db;
    }

    private async Task SubmitPostFormAsync(string expectedButtonText)
    {
        var visiblePostForms = Page.Locator("form[method='post']:visible");
        var formCount = await visiblePostForms.CountAsync();
        if (formCount != 1)
        {
            throw new InvalidOperationException(
                $"Submit diagnostic: expected exactly one visible POST form at '{Page.Url}', found {formCount}.");
        }

        var submitButtons = visiblePostForms.Locator("button[type='submit']");
        var buttonCount = await submitButtons.CountAsync();
        if (buttonCount != 1)
        {
            throw new InvalidOperationException(
                $"Submit diagnostic: expected exactly one submit button in the visible POST form at '{Page.Url}', found {buttonCount}.");
        }

        if (!await submitButtons.IsVisibleAsync())
        {
            throw new InvalidOperationException(
                $"Submit diagnostic: the submit button in the visible POST form at '{Page.Url}' is not visible.");
        }

        var actualButtonText = (await submitButtons.TextContentAsync())?.Trim();
        if (!string.Equals(
                actualButtonText,
                expectedButtonText,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Submit diagnostic: expected button text '{expectedButtonText}' but found '{actualButtonText ?? "<null>"}' at '{Page.Url}'.");
        }

        await submitButtons.ClickAsync();
    }

    private async Task FillProductFormAsync(
        string code,
        string name,
        int categoryId,
        string costPrice,
        string sellingPrice)
    {
        await Page.GetByLabel("Mã sản phẩm").FillAsync(code);
        await Page.GetByLabel("Tên sản phẩm").FillAsync(name);
        await Page.GetByLabel("Danh mục").SelectOptionAsync(
            categoryId.ToString(CultureInfo.InvariantCulture));
        await Page.GetByLabel("Đơn vị tính").FillAsync("cái");
        await Page.GetByLabel("Giá nhập").FillAsync(costPrice);
        await Page.GetByLabel("Giá bán").FillAsync(sellingPrice);
        await Page.GetByLabel("Tồn kho tối thiểu").FillAsync("3");
        await Page.GetByLabel("Trạng thái").SelectOptionAsync("true");
    }

    private async Task AppendReportRowAsync(
        string testCaseId,
        string preconditions,
        string steps,
        string expected,
        string actual,
        string status,
        string error,
        string evidence)
    {
        var reportPath = Path.Combine(
            FindRepositoryRoot(),
            "TestResults",
            "Playwright",
            $"RetailFlow-Business-Writes-{ReportRunId}.csv");
        var header =
            "TestCaseId,Preconditions,Steps,Expected,Actual,Status,Error,Evidence";

        await ReportLock.WaitAsync();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
            if (!File.Exists(reportPath))
            {
                await File.WriteAllTextAsync(
                    reportPath,
                    header + Environment.NewLine);
            }

            var row = string.Join(
                ",",
                Csv(testCaseId),
                Csv(preconditions),
                Csv(steps),
                Csv(expected),
                Csv(actual),
                Csv(status),
                Csv(error),
                Csv(evidence));
            await File.AppendAllTextAsync(
                reportPath,
                row + Environment.NewLine);
        }
        finally
        {
            ReportLock.Release();
        }
    }

    private static string NewCode(string entity)
    {
        var suffix = Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        return $"TST_E2E_{entity}_{suffix}";
    }

    private static string Csv(string value)
    {
        return $"\"{value.Replace("\"", "\"\"")}\"";
    }

    private static string RedactSecrets(string message)
    {
        foreach (var name in new[]
                 {
                     "RETAILFLOW_PASSWORD",
                     "RETAILFLOW_USERNAME"
                 })
        {
            var secret = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(secret))
            {
                message = message.Replace(
                    secret,
                    "[REDACTED]",
                    StringComparison.Ordinal);
            }
        }

        return message;
    }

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

    private sealed class DatabasePreflightBlockedException(string message)
        : Exception(message);
}

public sealed class RequiresApprovedRetailFlowMutationFactAttribute
    : FactAttribute
{
    public RequiresApprovedRetailFlowMutationFactAttribute()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("RETAILFLOW_DB_CONFIRMED"),
                "RetailFlowDB_Test",
                StringComparison.OrdinalIgnoreCase))
        {
            Skip = "BLOCKED: Confirm RetailFlowDB_Test before running business-write tests.";
            return;
        }

        if (!string.Equals(
                Environment.GetEnvironmentVariable("RETAILFLOW_ALLOW_MUTATIONS"),
                "RetailFlowDB_Test",
                StringComparison.OrdinalIgnoreCase))
        {
            Skip = "BLOCKED: Set RETAILFLOW_ALLOW_MUTATIONS=RetailFlowDB_Test only after explicit approval.";
            return;
        }

        if (string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("RETAILFLOW_BASE_URL"))
            || string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("RETAILFLOW_USERNAME"))
            || string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("RETAILFLOW_PASSWORD")))
        {
            Skip = "BLOCKED: Set the localhost base URL and Admin credentials in the test shell.";
        }
    }
}
