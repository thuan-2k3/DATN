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
using Xunit.Sdk;

namespace web.PlaywrightTests;

public sealed class OrderCreatePreviewReadOnlyTests(ITestOutputHelper output)
    : RetailFlowPageTest(output)
{
    private const string ExpectedDatabase = "RetailFlowDB_Test";
    private const string ExpectedServer = "localhost";

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-ORD-PREVIEW-001")]
    public async Task Order_CreatePreview_matches_database_price_without_post()
    {
        const decimal quantity = 2m;
        const decimal itemDiscount = 100m;
        const decimal orderDiscount = 50m;

        var observations = new List<string>();
        var status = "BLOCKED";
        Exception? failure = null;
        var postRequestCount = 0;
        EventHandler<IRequest> requestHandler = (_, request) =>
        {
            if (request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref postRequestCount);
            }
        };

        try
        {
            Page.Request += requestHandler;
            var response = await Page.GotoAsync($"{BaseUrl}/Orders/Create");
            if (response?.Status != 200)
            {
                throw new InvalidOperationException(
                    $"Orders/Create GET returned HTTP {response?.Status.ToString(CultureInfo.InvariantCulture) ?? "<no response>"}.");
            }

            await using var db = await OpenReadOnlyTestDatabaseAsync();
            var connection = db.Database.GetDbConnection();
            observations.Add(
                $"EF Core read-only preflight: database={connection.Database}; server={connection.DataSource}.");

            var productSelect = Page.Locator(
                "#productTable tbody select.product-select");
            if (await productSelect.CountAsync() != 1)
            {
                throw new InvalidOperationException(
                    "Orders/Create DOM did not contain exactly one initial product selector.");
            }

            var options = productSelect.Locator("option");
            var optionValues = await options.EvaluateAllAsync<string[]>(
                "nodes => nodes.map(node => node.value)");
            var optionTexts = await options.EvaluateAllAsync<string[]>(
                "nodes => nodes.map(node => node.textContent || '')");

            var selectedProductId = 0;
            var selectedProductCode = "";
            var selectedProductName = "";
            var selectedProductPrice = 0m;
            var selectedOptionText = "";

            for (var index = 0; index < optionValues.Length; index++)
            {
                if (!int.TryParse(
                        optionValues[index],
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out var productId))
                {
                    continue;
                }

                var product = await db.Products
                    .AsNoTracking()
                    .Where(x => x.ProductId == productId && x.IsActive)
                    .Select(x => new
                    {
                        x.ProductId,
                        x.ProductCode,
                        x.ProductName,
                        x.SellingPrice
                    })
                    .SingleOrDefaultAsync();

                if (product == null)
                {
                    continue;
                }

                selectedProductId = product.ProductId;
                selectedProductCode = product.ProductCode;
                selectedProductName = product.ProductName;
                selectedProductPrice = product.SellingPrice;
                selectedOptionText = Regex.Replace(
                    optionTexts[index],
                    @"\s+",
                    " ").Trim();
                break;
            }

            if (selectedProductId == 0)
            {
                throw new ReadOnlyDataBlockedException(
                    "BLOCKED: No active product displayed by Orders/Create could be matched to a product row in RetailFlowDB_Test.");
            }

            var priceMatch = Regex.Match(
                selectedOptionText,
                @"\((?<price>[\d.,]+)\)\s*$");
            if (!priceMatch.Success)
            {
                throw new ReadOnlyDataBlockedException(
                    $"BLOCKED: Could not identify a numeric price in the rendered option for product {selectedProductCode}.");
            }

            var rawOptionPrice = priceMatch.Groups["price"].Value;
            var javascriptParsedPrice = ParseOrderScriptPrice(rawOptionPrice);
            var expectedSubTotal = selectedProductPrice * quantity;
            var expectedDiscount = itemDiscount + orderDiscount;
            var expectedTotal = Math.Max(0m, expectedSubTotal - expectedDiscount);
            var expectedLineTotal = Math.Max(
                0m,
                selectedProductPrice * quantity - itemDiscount);

            await productSelect.SelectOptionAsync(
                selectedProductId.ToString(CultureInfo.InvariantCulture));
            await Page.Locator("#productTable tbody input.quantity")
                .FillAsync(quantity.ToString(CultureInfo.InvariantCulture));
            await Page.Locator("#productTable tbody input.discount")
                .FillAsync(itemDiscount.ToString(CultureInfo.InvariantCulture));
            await Page.GetByLabel("Giảm giá đơn hàng (VNĐ)")
                .FillAsync(orderDiscount.ToString(CultureInfo.InvariantCulture));

            var actualUnitPriceText = await Page.Locator(
                "#productTable tbody input.unit-price").InputValueAsync();
            var actualLineTotalText = await Page.Locator(
                "#productTable tbody input.line-total").InputValueAsync();
            var actualSubTotalText = await Page.Locator("#subTotal").InnerTextAsync();
            var actualDiscountText = await Page.Locator("#totalDiscount").InnerTextAsync();
            var actualTotalText = await Page.Locator("#grandTotal").InnerTextAsync();

            var actualUnitPrice = ParseVietnameseMoney(actualUnitPriceText);
            var actualLineTotal = ParseVietnameseMoney(actualLineTotalText);
            var actualSubTotal = ParseVietnameseMoney(actualSubTotalText);
            var actualDiscount = ParseVietnameseMoney(actualDiscountText);
            var actualTotal = ParseVietnameseMoney(actualTotalText);

            observations.Add(
                $"Input: product={selectedProductCode} ({selectedProductName}); rendered option price={rawOptionPrice}; DB SellingPrice={selectedProductPrice.ToString(CultureInfo.InvariantCulture)}; quantity={quantity}; item discount={itemDiscount}; order discount={orderDiscount}.");
            observations.Add(
                $"Independent expected: unit={selectedProductPrice}; line={expectedLineTotal}; subtotal={expectedSubTotal}; total discount={expectedDiscount}; total={expectedTotal}.");
            observations.Add(
                $"Actual preview: unit={actualUnitPrice} [{actualUnitPriceText}]; line={actualLineTotal} [{actualLineTotalText}]; subtotal={actualSubTotal} [{actualSubTotalText}]; discount={actualDiscount} [{actualDiscountText}]; total={actualTotal} [{actualTotalText}].");
            observations.Add(
                $"Applying the current JavaScript string normalization to '{rawOptionPrice}' gives unit price {javascriptParsedPrice}.");

            if (postRequestCount != 0)
            {
                throw new InvalidOperationException(
                    $"Read-only guard failed: observed {postRequestCount} POST request(s) during the preview test.");
            }
            observations.Add("Read-only guard: observed 0 HTTP POST requests.");

            if (actualUnitPrice != selectedProductPrice
                || actualLineTotal != expectedLineTotal
                || actualSubTotal != expectedSubTotal
                || actualDiscount != expectedDiscount
                || actualTotal != expectedTotal)
            {
                throw new XunitException(
                    $"Order preview mismatch for {selectedProductCode}: DB unit price={selectedProductPrice}; rendered price text='{rawOptionPrice}'; JavaScript-normalized unit price={javascriptParsedPrice}; quantity={quantity}; expected subtotal={expectedSubTotal}, discount={expectedDiscount}, total={expectedTotal}; actual subtotal={actualSubTotal}, discount={actualDiscount}, total={actualTotal}.");
            }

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
            Page.Request -= requestHandler;
        }

        foreach (var observation in observations)
        {
            LogSafeObservation(observation);
        }

        status = await SaveEvidenceAsync(status, observations, failure);
        LogSafeObservation($"{status}: TC-ORD-PREVIEW-001; screenshot and report saved.");

        if (status == "BLOCKED")
        {
            throw SkipException.ForSkip(
                failure == null
                    ? "BLOCKED: Evidence capture did not complete."
                    : "BLOCKED: The test database or displayed product price could not be verified.");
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

    private async Task<string> SaveEvidenceAsync(
        string status,
        IReadOnlyCollection<string> observations,
        Exception? failure)
    {
        var evidenceDirectory = Path.Combine(
            FindRepositoryRoot(),
            "TestResults",
            "Playwright");
        Directory.CreateDirectory(evidenceDirectory);
        var fileBase =
            $"TC-ORD-PREVIEW-001-{status}-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}";
        var screenshotPath = Path.Combine(evidenceDirectory, $"{fileBase}.png");
        var textPath = Path.Combine(evidenceDirectory, $"{fileBase}.txt");
        var csvPath = Path.Combine(evidenceDirectory, $"{fileBase}.csv");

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
            observations = observations.Append(
                $"Screenshot capture failed: {exception.GetType().Name}.").ToArray();
            if (status == "PASS")
            {
                status = "BLOCKED";
                failure ??= exception;
            }
        }

        var actual = string.Join(" | ", observations);
        var error = failure == null
            ? ""
            : $"{failure.GetType().Name}: {failure.Message}";
        var text = string.Join(
            Environment.NewLine,
            "TestCaseId: TC-ORD-PREVIEW-001",
            $"Status: {status}",
            $"Actual: {actual}",
            $"Error: {error}",
            $"Screenshot: {Path.GetFileName(screenshotPath)}");
        await File.WriteAllTextAsync(textPath, text);
        await File.WriteAllTextAsync(
            csvPath,
            "TestCaseId,Status,Actual,Error,Screenshot"
                + Environment.NewLine
                + string.Join(
                    ",",
                    Csv("TC-ORD-PREVIEW-001"),
                    Csv(status),
                    Csv(actual),
                    Csv(error),
                    Csv(Path.GetFileName(screenshotPath))));

        return status;
    }

    private static decimal ParseOrderScriptPrice(string rawPrice)
    {
        var normalized = rawPrice.Replace(".", "", StringComparison.Ordinal)
            .Replace(",", ".", StringComparison.Ordinal);
        if (!decimal.TryParse(
                normalized,
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out var value))
        {
            throw new ReadOnlyDataBlockedException(
                "BLOCKED: The rendered product price could not be parsed using the page's current normalization.");
        }

        return value;
    }

    private static decimal ParseVietnameseMoney(string text)
    {
        var numeric = Regex.Replace(text, @"[^\d,.-]", "");
        var normalized = numeric.Replace(".", "", StringComparison.Ordinal)
            .Replace(",", ".", StringComparison.Ordinal);
        if (!decimal.TryParse(
                normalized,
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out var value))
        {
            throw new InvalidOperationException(
                $"Could not parse rendered Vietnamese currency value '{text}'.");
        }

        return value;
    }

    private static string Csv(string value) =>
        $"\"{value.Replace("\"", "\"\"")}\"";

    private static string FindRepositoryRoot()
    {
        var configuredRoot =
            Environment.GetEnvironmentVariable("RETAILFLOW_REPO_ROOT");
        if (!string.IsNullOrWhiteSpace(configuredRoot)
            && File.Exists(Path.Combine(configuredRoot, "web.slnx")))
        {
            return Path.GetFullPath(configuredRoot);
        }

        foreach (var start in new[]
                 {
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory()
                 })
        {
            var directory = new DirectoryInfo(start);
            while (directory != null
                   && !File.Exists(Path.Combine(directory.FullName, "web.slnx")))
            {
                directory = directory.Parent;
            }

            if (directory != null)
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not locate web.slnx for Playwright evidence.");
    }

    private sealed class ReadOnlyDataBlockedException(string message)
        : Exception(message);
}
