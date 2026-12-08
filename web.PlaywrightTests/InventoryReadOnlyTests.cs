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

public sealed class InventoryReadOnlyTests(ITestOutputHelper output)
    : RetailFlowPageTest(output)
{
    private const string ExpectedDatabase = "RetailFlowDB_Test";
    private const string ExpectedServer = "localhost";
    private const string ReferenceColumn = "Mã tham chiếu";

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-INV-READ-001")]
    public async Task Inventory_existing_in_and_out_movements_are_read_only_and_visible()
    {
        var expectations = new[]
        {
            new MovementExpectation(
                "TST_E2E_IN_C9CA977897",
                "IN",
                2.500m,
                null,
                2.500m,
                "TST_E2E_CAT_58F733D68B",
                "TST_E2E_PROD_0E7EB9279F",
                "TST_E2E_STORE_E971571A0D",
                "TST_E2E_WAREHOUSE_8606D9CBB8"),
            new MovementExpectation(
                "TST_E2E_OUT_23836E1263",
                "OUT",
                1.250m,
                5.500m,
                4.250m,
                "TST_E2E_CAT_4A310E7FF4",
                "TST_E2E_PROD_F07BB11116",
                "TST_E2E_STORE_9DA1E4613D",
                "TST_E2E_WAREHOUSE_86A0565997")
        };
        var observations = new List<string>();
        var evidenceRows = new List<MovementEvidence>();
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
            await using var db = await OpenReadOnlyTestDatabaseAsync();
            var connection = db.Database.GetDbConnection();
            observations.Add(
                $"EF Core preflight: database={connection.Database}; server={connection.DataSource}.");

            var movements = new List<MovementSnapshot>();
            foreach (var expectation in expectations)
            {
                movements.Add(await ReadMovementAsync(db, expectation));
            }

            await Page.RouteAsync("**/*", postBlocker);
            routeInstalled = true;

            foreach (var movement in movements)
            {
                var detailsScreenshot = ScreenshotPath(
                    movement.Expectation.ReferenceCode,
                    "Details");
                var detailsResponse = await Page.GotoAsync(
                    $"{BaseUrl}/Inventory/Details/{movement.ProductId}");
                AssertGetResponse(
                    detailsResponse,
                    $"/Inventory/Details/{movement.ProductId}");
                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions
                        {
                            Name = "Chi tiết tồn kho",
                            Exact = true
                        }))
                    .ToBeVisibleAsync();

                await AssertTransactionCellAsync(
                    movement.Expectation.ReferenceCode,
                    ReferenceColumn,
                    movement.Expectation.ReferenceCode);
                await AssertTransactionCellAsync(
                    movement.Expectation.ReferenceCode,
                    "Loại",
                    DisplayTransactionType(movement.Expectation.TransactionType));
                await AssertTransactionCellAsync(
                    movement.Expectation.ReferenceCode,
                    "Số lượng",
                    FormatQuantity(movement.Expectation.Quantity));
                await AssertBalanceCellAsync(
                    movement.WarehouseCode,
                    FormatBalance(movement.Balance, movement.Unit));
                await Page.ScreenshotAsync(new PageScreenshotOptions
                {
                    Path = detailsScreenshot,
                    FullPage = true
                });

                var historyUrl =
                    $"{BaseUrl}/Inventory/History?keyword={Uri.EscapeDataString(movement.Expectation.ReferenceCode)}";
                var historyResponse = await Page.GotoAsync(historyUrl);
                AssertGetResponse(historyResponse, "/Inventory/History");
                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions
                        {
                            Name = "Lịch sử nhập xuất kho",
                            Exact = true
                        }))
                    .ToBeVisibleAsync();

                await AssertTransactionCellAsync(
                    movement.Expectation.ReferenceCode,
                    ReferenceColumn,
                    movement.Expectation.ReferenceCode);
                await AssertTransactionCellAsync(
                    movement.Expectation.ReferenceCode,
                    "Loại giao dịch",
                    DisplayTransactionType(movement.Expectation.TransactionType));
                await AssertTransactionCellAsync(
                    movement.Expectation.ReferenceCode,
                    "Số lượng",
                    FormatBalance(movement.Expectation.Quantity, movement.Unit));
                await Page.ScreenshotAsync(new PageScreenshotOptions
                {
                    Path = ScreenshotPath(
                        movement.Expectation.ReferenceCode,
                        "History"),
                    FullPage = true
                });

                evidenceRows.Add(new MovementEvidence(
                    movement.Expectation,
                    movement.Unit,
                    movement.Balance,
                    Path.GetFileName(detailsScreenshot),
                    Path.GetFileName(ScreenshotPath(
                        movement.Expectation.ReferenceCode,
                        "History"))));
                observations.Add(
                    $"{movement.Expectation.ReferenceCode}: SQL type={movement.Expectation.TransactionType}, quantity={movement.Expectation.Quantity.ToString("F3", CultureInfo.InvariantCulture)}, balance={movement.Balance.ToString("F3", CultureInfo.InvariantCulture)}; Details and filtered History GETs verified.");
            }

            Assert.Empty(blockedPostPaths);
            observations.Add(
                "No POST request was sent; the test performed only EF Core reads and page GETs.");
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

            try
            {
                await SaveEvidenceAsync(
                    status,
                    expectations,
                    evidenceRows,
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

        LogSafeObservation($"{status}: TC-INV-READ-001.");

        if (status == "BLOCKED")
        {
            throw SkipException.ForSkip(
                failure == null
                    ? "BLOCKED: The test prerequisites or evidence could not be verified."
                    : $"BLOCKED: {failure.Message}");
        }

        if (failure != null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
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
                $"BLOCKED: EF Core resolved database '{actualDatabase}' on server '{actualServer}', not the expected test target.");
        }

        return db;
    }

    private static async Task<MovementSnapshot> ReadMovementAsync(
        RetailFlowDBContext db,
        MovementExpectation expectation)
    {
        var transactions = await db.InventoryTransactions
            .AsNoTracking()
            .Where(item => item.ReferenceCode == expectation.ReferenceCode)
            .Select(item => new
            {
                item.TransactionType,
                item.Quantity,
                item.ProductId,
                item.WarehouseId,
                ProductCode = item.Product.ProductCode,
                ProductUnit = item.Product.Unit,
                CategoryCode = item.Product.Category.CategoryCode,
                WarehouseCode = item.Warehouse.WarehouseCode,
                StoreCode = item.Warehouse.Store.StoreCode
            })
            .ToListAsync();

        Assert.Single(transactions);
        var transaction = transactions.Single();
        Assert.Equal(expectation.TransactionType, transaction.TransactionType);
        Assert.Equal(expectation.Quantity, transaction.Quantity);
        Assert.Equal(expectation.ProductCode, transaction.ProductCode);
        Assert.Equal(expectation.CategoryCode, transaction.CategoryCode);
        Assert.Equal(expectation.StoreCode, transaction.StoreCode);
        Assert.Equal(expectation.WarehouseCode, transaction.WarehouseCode);

        var balances = await db.InventoryBalances
            .AsNoTracking()
            .Where(item =>
                item.ProductId == transaction.ProductId
                && item.WarehouseId == transaction.WarehouseId)
            .Select(item => item.Quantity)
            .ToListAsync();
        Assert.Single(balances);
        var balance = balances.Single();
        Assert.Equal(expectation.EndingBalance, balance);

        if (expectation.StartingBalance.HasValue)
        {
            Assert.Equal(
                expectation.StartingBalance.Value - expectation.Quantity,
                balance);
        }
        else
        {
            Assert.Equal(0m + expectation.Quantity, balance);
        }

        return new MovementSnapshot(
            expectation,
            transaction.ProductId,
            transaction.WarehouseId,
            transaction.WarehouseCode,
            transaction.ProductUnit ?? "",
            balance);
    }

    private async Task AssertTransactionCellAsync(
        string referenceCode,
        string columnHeader,
        string expectedText)
    {
        var table = await FindUniqueTableAsync(ReferenceColumn);
        var headerTexts = await table
            .GetByRole(AriaRole.Columnheader)
            .AllTextContentsAsync();
        var targetColumnIndex = FindHeaderIndex(headerTexts, columnHeader);
        var rows = table
            .Locator("tbody tr")
            .Filter(new LocatorFilterOptions { HasText = referenceCode });
        var rowCount = await rows.CountAsync();
        if (rowCount != 1)
        {
            throw new InvalidOperationException(
                $"Inventory read-only diagnostic: expected one row for '{referenceCode}' in the '{ReferenceColumn}' table at '{Page.Url}', found {rowCount}.");
        }

        await AssertCellTextAsync(
            rows,
            targetColumnIndex,
            expectedText,
            referenceCode,
            columnHeader);
    }

    private async Task AssertBalanceCellAsync(
        string warehouseCode,
        string expectedText)
    {
        const string balanceColumn = "Số lượng tồn";
        var table = await FindUniqueTableAsync(balanceColumn);
        var headerTexts = await table
            .GetByRole(AriaRole.Columnheader)
            .AllTextContentsAsync();
        var targetColumnIndex = FindHeaderIndex(headerTexts, balanceColumn);
        var rows = table
            .Locator("tbody tr")
            .Filter(new LocatorFilterOptions { HasText = warehouseCode });
        var rowCount = await rows.CountAsync();
        if (rowCount != 1)
        {
            throw new InvalidOperationException(
                $"Inventory read-only diagnostic: expected one balance row for warehouse '{warehouseCode}' at '{Page.Url}', found {rowCount}.");
        }

        await AssertCellTextAsync(
            rows,
            targetColumnIndex,
            expectedText,
            warehouseCode,
            balanceColumn);
    }

    private async Task<ILocator> FindUniqueTableAsync(string identifyingColumn)
    {
        var tables = Page.Locator("table").Filter(
            new LocatorFilterOptions
            {
                Has = Page.GetByRole(
                    AriaRole.Columnheader,
                    new PageGetByRoleOptions
                    {
                        Name = identifyingColumn,
                        Exact = true
                    })
            });
        var tableCount = await tables.CountAsync();
        if (tableCount != 1)
        {
            throw new InvalidOperationException(
                $"Inventory read-only diagnostic: expected one table containing the '{identifyingColumn}' column at '{Page.Url}', found {tableCount}.");
        }

        return tables;
    }

    private static int FindHeaderIndex(
        IReadOnlyList<string> headerTexts,
        string columnHeader)
    {
        var index = headerTexts.ToList().FindIndex(
            text => string.Equals(
                text.Trim(),
                columnHeader,
                StringComparison.Ordinal));
        if (index < 0)
        {
            throw new InvalidOperationException(
                $"Inventory read-only diagnostic: the '{columnHeader}' column was not found.");
        }

        return index;
    }

    private static async Task AssertCellTextAsync(
        ILocator row,
        int columnIndex,
        string expectedText,
        string rowMarker,
        string columnHeader)
    {
        var cells = row.Locator("td");
        if (await cells.CountAsync() <= columnIndex)
        {
            throw new InvalidOperationException(
                $"Inventory read-only diagnostic: row '{rowMarker}' has no cell for column '{columnHeader}'.");
        }

        var actualText = NormalizeText(
            await cells.Nth(columnIndex).InnerTextAsync());
        Assert.Equal(NormalizeText(expectedText), actualText);
    }

    private static void AssertGetResponse(
        IResponse? response,
        string expectedPath)
    {
        Assert.NotNull(response);
        Assert.Equal(
            "GET",
            response!.Request.Method,
            ignoreCase: true);
        Assert.Equal(200, response.Status);
        Assert.Equal(
            expectedPath,
            new Uri(response.Url).AbsolutePath,
            ignoreCase: true);
    }

    private static string DisplayTransactionType(string transactionType) =>
        transactionType == "IN" ? "Nhập kho" : "Xuất kho";

    private static string FormatQuantity(decimal quantity) =>
        quantity.ToString("N3", CultureInfo.InvariantCulture);

    private static string FormatBalance(decimal quantity, string unit) =>
        $"{FormatQuantity(quantity)} {unit}".Trim();

    private static string NormalizeText(string value) =>
        string.Join(
            " ",
            value.Split(
                (char[]?)null,
                StringSplitOptions.RemoveEmptyEntries));

    private string ScreenshotPath(string referenceCode, string pageName)
    {
        var directory = Path.Combine(
            FindRepositoryRoot(),
            "TestResults",
            "Playwright");
        Directory.CreateDirectory(directory);
        return Path.Combine(
            directory,
            $"TC-INV-READ-001-{referenceCode}-{pageName}-{RunId}.png");
    }

    private async Task SaveEvidenceAsync(
        string status,
        IReadOnlyCollection<MovementExpectation> expectations,
        IReadOnlyCollection<MovementEvidence> evidenceRows,
        IReadOnlyCollection<string> observations,
        IReadOnlyCollection<string> blockedPostPaths,
        Exception? failure)
    {
        var directory = Path.Combine(
            FindRepositoryRoot(),
            "TestResults",
            "Playwright");
        Directory.CreateDirectory(directory);
        var fileBase = $"TC-INV-READ-001-{RunId}";
        var error = failure == null
            ? ""
            : $"{failure.GetType().Name}: {failure.Message}";
        var logLines = new List<string>
        {
            "TestCaseId: TC-INV-READ-001",
            $"Status: {status}",
            "Operation: EF Core SELECT and HTTP GET only; POST requests are blocked before reaching the server.",
            $"Blocked POST attempts: {blockedPostPaths.Count}",
            $"Error: {error}"
        };
        logLines.AddRange(observations);
        foreach (var evidence in evidenceRows)
        {
            logLines.Add(
                $"{evidence.Expectation.ReferenceCode}: SQL quantity={evidence.Expectation.Quantity.ToString("F3", CultureInfo.InvariantCulture)}; ending balance={evidence.EndingBalance.ToString("F3", CultureInfo.InvariantCulture)}; opening balance={(evidence.Expectation.StartingBalance?.ToString("F3", CultureInfo.InvariantCulture) ?? "no prior balance row")}.");
            logLines.Add($"Details screenshot: {evidence.DetailsScreenshot}");
            logLines.Add($"History screenshot: {evidence.HistoryScreenshot}");
        }

        await File.WriteAllTextAsync(
            Path.Combine(directory, $"{fileBase}.txt"),
            string.Join(Environment.NewLine, logLines));

        const string header =
            "TestCaseId,Status,ReferenceCode,TransactionType,Quantity,StartingBalance,EndingBalance,DetailsScreenshot,HistoryScreenshot,Error";
        var csvRows = new List<string> { header };
        foreach (var expectation in expectations)
        {
            var evidence = evidenceRows.SingleOrDefault(
                item => item.Expectation.ReferenceCode
                    == expectation.ReferenceCode);
            csvRows.Add(string.Join(
                ",",
                Csv("TC-INV-READ-001"),
                Csv(status),
                Csv(expectation.ReferenceCode),
                Csv(expectation.TransactionType),
                Csv(expectation.Quantity.ToString("F3", CultureInfo.InvariantCulture)),
                Csv(expectation.StartingBalance?.ToString("F3", CultureInfo.InvariantCulture) ?? "no prior balance row"),
                Csv(evidence?.EndingBalance.ToString("F3", CultureInfo.InvariantCulture) ?? ""),
                Csv(evidence?.DetailsScreenshot ?? ""),
                Csv(evidence?.HistoryScreenshot ?? ""),
                Csv(error)));
        }

        await File.WriteAllTextAsync(
            Path.Combine(directory, $"{fileBase}.csv"),
            string.Join(Environment.NewLine, csvRows));
    }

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

    private static readonly string RunId =
        DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);

    private sealed record MovementExpectation(
        string ReferenceCode,
        string TransactionType,
        decimal Quantity,
        decimal? StartingBalance,
        decimal EndingBalance,
        string CategoryCode,
        string ProductCode,
        string StoreCode,
        string WarehouseCode);

    private sealed record MovementSnapshot(
        MovementExpectation Expectation,
        int ProductId,
        int WarehouseId,
        string WarehouseCode,
        string Unit,
        decimal Balance);

    private sealed record MovementEvidence(
        MovementExpectation Expectation,
        string Unit,
        decimal EndingBalance,
        string DetailsScreenshot,
        string HistoryScreenshot);

    private sealed class ReadOnlyDataBlockedException(string message)
        : Exception(message);
}
