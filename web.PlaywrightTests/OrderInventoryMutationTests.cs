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

public sealed class OrderInventoryMutationTests(ITestOutputHelper output)
    : RetailFlowPageTest(output)
{
    private const string ExpectedDatabase = "RetailFlowDB_Test";
    private const string ExpectedServer = "localhost";
    private static readonly SemaphoreSlim ReportLock = new(1, 1);
    private static readonly string ReportRunId =
        DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

    [RequiresApprovedRetailFlowMutationFact]
    [Trait("Category", "BusinessWrite")]
    [Trait("TestCaseId", "TC-ORD-001")]
    public Task Order_create_calculates_totals_and_decrements_inventory()
    {
        return RunBusinessCaseAsync(
            "TC-ORD-001",
            "Admin credentials; HTTPS localhost; EF Core preflight must resolve to RetailFlowDB_Test on localhost before setup writes.",
            "Create test-owned category, product, store, warehouse, and opening balance; create an order through the UI; compare preview, detail view, SQL totals, transaction, and remaining stock.",
            "One completed order and detail plus one OUT transaction are stored; subtotal=2000, combined discount=150, total=1850, and stock falls from 10 to 8. Expected DML: 8 INSERT, 1 UPDATE.",
            async (db, observations) =>
            {
                var fixture = await CreateFixtureAsync(db, 10m, observations);
                var orderMarker = NewCode("ORDER");
                var form = await FillOrderFormAsync(
                    fixture,
                    orderMarker,
                    quantity: 2m,
                    itemDiscount: 100m,
                    orderDiscount: 50m);

                observations.Add(
                    $"Order marker: {orderMarker}; generated order code: {form.OrderCode}.");
                observations.Add(
                    $"Create-page preview: subtotal={form.PreviewSubTotal}; discount={form.PreviewDiscount}; total={form.PreviewTotal}.");

                var response = await SubmitPostFormAndWaitAsync(
                    "/Orders/Create",
                    "Lưu đơn hàng");
                Assert.InRange(response.Status, 300, 399);
                Assert.Contains("/Orders/Details/", new Uri(Page.Url).AbsolutePath);

                var order = await db.Orders
                    .AsNoTracking()
                    .SingleAsync(x => x.OrderCode == form.OrderCode);
                Assert.Equal(orderMarker, order.Note);
                Assert.Equal("Completed", order.Status);
                Assert.Equal(2000m, order.SubTotal);
                Assert.Equal(150m, order.DiscountAmount);
                Assert.Equal(1850m, order.TotalAmount);

                var detail = await db.OrderDetails
                    .AsNoTracking()
                    .SingleAsync(x => x.OrderId == order.OrderId);
                Assert.Equal(fixture.ProductId, detail.ProductId);
                Assert.Equal(2m, detail.Quantity);
                Assert.Equal(1000m, detail.UnitPrice);
                Assert.Equal(100m, detail.DiscountAmount);
                Assert.Equal(1900m, detail.LineTotal);

                var transaction = await db.InventoryTransactions
                    .AsNoTracking()
                    .SingleAsync(x =>
                        x.ReferenceCode == order.OrderCode
                        && x.TransactionType == "OUT");
                Assert.Equal(fixture.WarehouseId, transaction.WarehouseId);
                Assert.Equal(fixture.ProductId, transaction.ProductId);
                Assert.Equal(2m, transaction.Quantity);

                var balance = await db.InventoryBalances
                    .AsNoTracking()
                    .SingleAsync(x =>
                        x.WarehouseId == fixture.WarehouseId
                        && x.ProductId == fixture.ProductId);
                Assert.Equal(8m, balance.Quantity);

                await Expect(Page.GetByText(order.OrderCode, new PageGetByTextOptions
                    {
                        Exact = true
                    }))
                    .ToBeVisibleAsync();
                await Expect(Page.GetByText("Hoàn thành", new PageGetByTextOptions
                    {
                        Exact = true
                    }))
                    .ToBeVisibleAsync();

                var renderedTotals = await Page.Locator(
                        ".row.justify-content-end strong, .row.justify-content-end h5.text-primary")
                    .AllTextContentsAsync();
                Assert.Equal(3, renderedTotals.Count);
                Assert.Equal(
                    new[] { 2000m, 150m, 1850m },
                    renderedTotals.Select(ParseDisplayedWholeAmount));

                observations.Add(
                    "SQL confirmed the order, line, OUT transaction, and balance decrement; details view showed server totals.");

                Assert.Equal(2000m, form.PreviewSubTotal);
                Assert.Equal(150m, form.PreviewDiscount);
                Assert.Equal(1850m, form.PreviewTotal);
            });
    }

    [RequiresApprovedRetailFlowMutationFact]
    [Trait("Category", "BusinessWrite")]
    [Trait("TestCaseId", "TC-ORD-002")]
    public Task Order_cancel_changes_status_and_restores_inventory()
    {
        return RunBusinessCaseAsync(
            "TC-ORD-002",
            "Admin credentials; HTTPS localhost; EF Core preflight must resolve to RetailFlowDB_Test on localhost before setup writes.",
            "Create a test-owned order through the UI; verify stock deduction; accept the actual cancellation confirmation; verify status, restored balance, and IN/OUT history in SQL.",
            "Order status becomes Cancelled; stock returns to 10; the original OUT and compensating IN transactions remain. Expected DML: 9 INSERT, 3 UPDATE.",
            async (db, observations) =>
            {
                var fixture = await CreateFixtureAsync(db, 10m, observations);
                var orderMarker = NewCode("ORDER");
                var form = await FillOrderFormAsync(
                    fixture,
                    orderMarker,
                    quantity: 1m,
                    itemDiscount: 0m,
                    orderDiscount: 0m);
                observations.Add(
                    $"Order marker: {orderMarker}; generated order code: {form.OrderCode}.");

                var createResponse = await SubmitPostFormAndWaitAsync(
                    "/Orders/Create",
                    "Lưu đơn hàng");
                Assert.InRange(createResponse.Status, 300, 399);

                var order = await db.Orders
                    .AsNoTracking()
                    .SingleAsync(x => x.OrderCode == form.OrderCode);
                var afterCreate = await db.InventoryBalances
                    .AsNoTracking()
                    .SingleAsync(x =>
                        x.WarehouseId == fixture.WarehouseId
                        && x.ProductId == fixture.ProductId);
                Assert.Equal(9m, afterCreate.Quantity);

                var dialogObserved = false;
                Page.Dialog += async (_, dialog) =>
                {
                    if (dialog.Type == "confirm")
                    {
                        dialogObserved = true;
                        await dialog.AcceptAsync();
                    }
                };

                var cancelResponse = await SubmitPostFormAndWaitAsync(
                    "/Orders/Cancel",
                    "Hủy đơn hàng và hoàn kho");
                Assert.InRange(cancelResponse.Status, 300, 399);
                Assert.True(dialogObserved, "The order cancellation confirmation was not shown.");
                await Expect(Page.GetByText("Đã hủy", new PageGetByTextOptions
                    {
                        Exact = true
                    }))
                    .ToBeVisibleAsync();

                var cancelledOrder = await db.Orders
                    .AsNoTracking()
                    .SingleAsync(x => x.OrderId == order.OrderId);
                Assert.Equal("Cancelled", cancelledOrder.Status);

                var restoredBalance = await db.InventoryBalances
                    .AsNoTracking()
                    .SingleAsync(x =>
                        x.WarehouseId == fixture.WarehouseId
                        && x.ProductId == fixture.ProductId);
                Assert.Equal(10m, restoredBalance.Quantity);

                var transactions = await db.InventoryTransactions
                    .AsNoTracking()
                    .Where(x => x.ReferenceCode == order.OrderCode)
                    .OrderBy(x => x.TransactionType)
                    .ToListAsync();
                Assert.Equal(2, transactions.Count);
                Assert.Contains(transactions, x =>
                    x.TransactionType == "OUT" && x.Quantity == 1m);
                Assert.Contains(transactions, x =>
                    x.TransactionType == "IN" && x.Quantity == 1m);
                observations.Add(
                    "SQL confirmed Cancelled status, restored stock, and retained matching OUT/IN transactions.");
            });
    }

    [RequiresApprovedRetailFlowMutationFact]
    [Trait("Category", "BusinessWrite")]
    [Trait("TestCaseId", "TC-ORD-003")]
    public Task Order_insufficient_stock_is_rejected_without_business_writes()
    {
        return RunBusinessCaseAsync(
            "TC-ORD-003",
            "Admin credentials; HTTPS localhost; EF Core preflight must resolve to RetailFlowDB_Test on localhost before setup writes.",
            "Prepare a test-owned product with 0.5 stock; submit a valid one-unit order; verify the service rejection and reconcile all business tables.",
            "Order is rejected for insufficient stock; no Order, OrderDetail, or InventoryTransaction is added and the 0.5 balance is unchanged. Expected DML: 5 fixture INSERT, 0 business INSERT/UPDATE.",
            async (db, observations) =>
            {
                var fixture = await CreateFixtureAsync(db, 0.5m, observations);
                var orderMarker = NewCode("ORDER");
                var form = await FillOrderFormAsync(
                    fixture,
                    orderMarker,
                    quantity: 1m,
                    itemDiscount: 0m,
                    orderDiscount: 0m);
                observations.Add(
                    $"Rejected-order marker: {orderMarker}; generated code: {form.OrderCode}.");

                var response = await SubmitPostFormAndWaitAsync(
                    "/Orders/Create",
                    "Lưu đơn hàng");
                Assert.Equal(200, response.Status);
                await Expect(Page.GetByText(
                        $"Không đủ tồn kho sản phẩm: {fixture.ProductName}",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();

                Assert.Equal(
                    0,
                    await db.Orders.CountAsync(x => x.Note == orderMarker));
                Assert.Equal(
                    0,
                    await db.OrderDetails.CountAsync(x =>
                        x.ProductId == fixture.ProductId));
                Assert.Equal(
                    0,
                    await db.InventoryTransactions.CountAsync(x =>
                        x.ReferenceCode == form.OrderCode));
                var balance = await db.InventoryBalances
                    .AsNoTracking()
                    .SingleAsync(x =>
                        x.WarehouseId == fixture.WarehouseId
                        && x.ProductId == fixture.ProductId);
                Assert.Equal(0.5m, balance.Quantity);
                observations.Add(
                    "Insufficient-stock rejection occurred before order/detail/transaction writes; balance stayed at 0.5.");
            });
    }

    [RequiresApprovedRetailFlowMutationFact]
    [Trait("Category", "BusinessWrite")]
    [Trait("TestCaseId", "TC-ORD-004")]
    public Task Order_rejects_invalid_quantity_and_discounts_without_business_writes()
    {
        return RunBusinessCaseAsync(
            "TC-ORD-004",
            "Admin credentials; HTTPS localhost; EF Core preflight must resolve to RetailFlowDB_Test on localhost before setup writes.",
            "Submit zero quantity and negative item discount through the real form with only native browser validation bypassed; then submit item and order discounts greater than their allowed subtotals.",
            "MVC/service validation rejects every attempt; no order, detail, transaction, or stock update occurs. Expected DML: 5 fixture INSERT, 0 business INSERT/UPDATE.",
            async (db, observations) =>
            {
                var fixture = await CreateFixtureAsync(db, 10m, observations);
                var attemptedOrderCodes = new List<string>();

                var zeroQuantity = await FillOrderFormAsync(
                    fixture,
                    NewCode("ORDER"),
                    quantity: 0m,
                    itemDiscount: 0m,
                    orderDiscount: 0m);
                attemptedOrderCodes.Add(zeroQuantity.OrderCode);
                observations.Add(
                    "Submitted quantity=0 after setting form.noValidate in the test DOM; application source and server validation remained unchanged.");
                var quantityResponse = await SubmitPostFormAndWaitAsync(
                    "/Orders/Create",
                    "Lưu đơn hàng",
                    bypassNativeValidation: true);
                Assert.Equal(200, quantityResponse.Status);
                await Expect(Page.GetByText(
                        "Số lượng phải lớn hơn 0",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();

                var negativeItemDiscount = await FillOrderFormAsync(
                    fixture,
                    NewCode("ORDER"),
                    quantity: 1m,
                    itemDiscount: -1m,
                    orderDiscount: 0m);
                attemptedOrderCodes.Add(negativeItemDiscount.OrderCode);
                var negativeDiscountResponse = await SubmitPostFormAndWaitAsync(
                    "/Orders/Create",
                    "Lưu đơn hàng",
                    bypassNativeValidation: true);
                Assert.Equal(200, negativeDiscountResponse.Status);
                await Expect(Page.GetByText(
                        "Giảm giá không hợp lệ",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();

                var excessiveItemDiscount = await FillOrderFormAsync(
                    fixture,
                    NewCode("ORDER"),
                    quantity: 1m,
                    itemDiscount: 1001m,
                    orderDiscount: 0m);
                attemptedOrderCodes.Add(excessiveItemDiscount.OrderCode);
                var itemDiscountResponse = await SubmitPostFormAndWaitAsync(
                    "/Orders/Create",
                    "Lưu đơn hàng");
                Assert.Equal(200, itemDiscountResponse.Status);
                await Expect(Page.GetByText(
                        "Giảm giá sản phẩm vượt quá thành tiền.",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();

                var excessiveOrderDiscount = await FillOrderFormAsync(
                    fixture,
                    NewCode("ORDER"),
                    quantity: 1m,
                    itemDiscount: 0m,
                    orderDiscount: 1001m);
                attemptedOrderCodes.Add(excessiveOrderDiscount.OrderCode);
                var orderDiscountResponse = await SubmitPostFormAndWaitAsync(
                    "/Orders/Create",
                    "Lưu đơn hàng");
                Assert.Equal(200, orderDiscountResponse.Status);
                await Expect(Page.GetByText(
                        "Tổng giảm giá không được lớn hơn tổng tiền hàng.",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();

                foreach (var marker in new[]
                         {
                             zeroQuantity,
                             negativeItemDiscount,
                             excessiveItemDiscount,
                             excessiveOrderDiscount
                         }.Select(x => x.OrderCode))
                {
                    Assert.Equal(
                        0,
                        await db.Orders.CountAsync(x => x.OrderCode == marker));
                }

                Assert.Equal(
                    0,
                    await db.OrderDetails.CountAsync(x =>
                        x.ProductId == fixture.ProductId));
                Assert.Equal(
                    0,
                    await db.InventoryTransactions.CountAsync(x =>
                        attemptedOrderCodes.Contains(x.ReferenceCode)));

                var balance = await db.InventoryBalances
                    .AsNoTracking()
                    .SingleAsync(x =>
                        x.WarehouseId == fixture.WarehouseId
                        && x.ProductId == fixture.ProductId);
                Assert.Equal(10m, balance.Quantity);
                observations.Add(
                    "All four invalid-order attempts were rejected; SQL contained no matching orders/details/transactions and stock remained 10.");
            });
    }

    [RequiresApprovedRetailFlowMutationFact]
    [Trait("Category", "BusinessWrite")]
    [Trait("TestCaseId", "TC-INV-001")]
    public Task Inventory_import_creates_balance_and_history()
    {
        return RunBusinessCaseAsync(
            "TC-INV-001",
            "Admin credentials; HTTPS localhost; EF Core preflight must resolve to RetailFlowDB_Test on localhost before setup writes.",
            "Create test-owned category, product, store, and warehouse without an opening balance; submit an IN movement with a unique reference; verify balance, transaction, details, and filtered history.",
            "One 2.5-unit balance and one IN transaction are stored and visible in history. Expected DML: 6 INSERT, 0 UPDATE.",
            async (db, observations) =>
            {
                var fixture = await CreateFixtureAsync(db, null, observations);
                var referenceCode = NewCode("IN");
                await FillMovementFormAsync(
                    fixture,
                    "IN",
                    quantity: 2.5m,
                    referenceCode,
                    note: referenceCode);

                Assert.Equal(
                    0,
                    await db.InventoryBalances.CountAsync(x =>
                        x.WarehouseId == fixture.WarehouseId
                        && x.ProductId == fixture.ProductId));
                var response = await SubmitPostFormAndWaitAsync(
                    "/Inventory/Movement",
                    "Xác nhận nhập kho");
                Assert.InRange(response.Status, 300, 399);

                var balance = await db.InventoryBalances
                    .AsNoTracking()
                    .SingleAsync(x =>
                        x.WarehouseId == fixture.WarehouseId
                        && x.ProductId == fixture.ProductId);
                Assert.Equal(2.5m, balance.Quantity);
                var transaction = await db.InventoryTransactions
                    .AsNoTracking()
                    .SingleAsync(x => x.ReferenceCode == referenceCode);
                Assert.Equal("IN", transaction.TransactionType);
                Assert.Equal(2.5m, transaction.Quantity);

                await AssertReferenceCodeInTableColumnAsync(referenceCode);
                await Page.GotoAsync(
                    $"{BaseUrl}/Inventory/History?keyword={Uri.EscapeDataString(referenceCode)}");
                await AssertReferenceCodeInTableColumnAsync(referenceCode);
                observations.Add(
                    $"IN reference {referenceCode} created the missing balance and appears in Details and filtered History.");
            });
    }

    [RequiresApprovedRetailFlowMutationFact]
    [Trait("Category", "BusinessWrite")]
    [Trait("TestCaseId", "TC-INV-002")]
    public Task Inventory_export_updates_balance_and_history()
    {
        return RunBusinessCaseAsync(
            "TC-INV-002",
            "Admin credentials; HTTPS localhost; EF Core preflight must resolve to RetailFlowDB_Test on localhost before setup writes.",
            "Create a test-owned fixture with 5.5 units; submit an OUT movement of 1.25 with a unique reference; verify the resulting balance and transaction in Details and filtered History.",
            "Balance changes from 5.5 to 4.25 and one OUT transaction is stored. Expected DML: 6 INSERT, 1 UPDATE.",
            async (db, observations) =>
            {
                var fixture = await CreateFixtureAsync(db, 5.5m, observations);
                var referenceCode = NewCode("OUT");
                await FillMovementFormAsync(
                    fixture,
                    "OUT",
                    quantity: 1.25m,
                    referenceCode,
                    note: referenceCode);

                var before = await db.InventoryBalances
                    .AsNoTracking()
                    .SingleAsync(x =>
                        x.WarehouseId == fixture.WarehouseId
                        && x.ProductId == fixture.ProductId);
                Assert.Equal(5.5m, before.Quantity);

                var response = await SubmitPostFormAndWaitAsync(
                    "/Inventory/Movement",
                    "Xác nhận xuất kho");
                Assert.InRange(response.Status, 300, 399);

                var after = await db.InventoryBalances
                    .AsNoTracking()
                    .SingleAsync(x =>
                        x.WarehouseId == fixture.WarehouseId
                        && x.ProductId == fixture.ProductId);
                Assert.Equal(4.25m, after.Quantity);
                var transaction = await db.InventoryTransactions
                    .AsNoTracking()
                    .SingleAsync(x => x.ReferenceCode == referenceCode);
                Assert.Equal("OUT", transaction.TransactionType);
                Assert.Equal(1.25m, transaction.Quantity);

                await AssertReferenceCodeInTableColumnAsync(referenceCode);
                await Page.GotoAsync(
                    $"{BaseUrl}/Inventory/History?keyword={Uri.EscapeDataString(referenceCode)}");
                await AssertReferenceCodeInTableColumnAsync(referenceCode);
                observations.Add(
                    $"OUT reference {referenceCode} changed balance 5.5 -> 4.25 and appears in Details and filtered History.");
            });
    }

    [RequiresApprovedRetailFlowMutationFact]
    [Trait("Category", "BusinessWrite")]
    [Trait("TestCaseId", "TC-INV-003")]
    public Task Inventory_export_exceeding_balance_is_rejected_without_writes()
    {
        return RunBusinessCaseAsync(
            "TC-INV-003",
            "Admin credentials; HTTPS localhost; EF Core preflight must resolve to RetailFlowDB_Test on localhost before setup writes.",
            "Create a test-owned fixture with one unit; submit an OUT movement of two units; verify the application rejection and unchanged SQL state.",
            "Movement is rejected; no transaction is added and balance remains 1. Expected DML: 5 fixture INSERT, 0 movement INSERT/UPDATE.",
            async (db, observations) =>
            {
                var fixture = await CreateFixtureAsync(db, 1m, observations);
                var referenceCode = NewCode("OUT");
                await FillMovementFormAsync(
                    fixture,
                    "OUT",
                    quantity: 2m,
                    referenceCode,
                    note: referenceCode);

                var response = await SubmitPostFormAndWaitAsync(
                    "/Inventory/Movement",
                    "Xác nhận xuất kho");
                Assert.Equal(200, response.Status);
                await Expect(Page.GetByText(
                        "Không đủ hàng trong kho.",
                        new PageGetByTextOptions { Exact = false }))
                    .ToBeVisibleAsync();

                Assert.Equal(
                    0,
                    await db.InventoryTransactions.CountAsync(x =>
                        x.ReferenceCode == referenceCode));
                var balance = await db.InventoryBalances
                    .AsNoTracking()
                    .SingleAsync(x =>
                        x.WarehouseId == fixture.WarehouseId
                        && x.ProductId == fixture.ProductId);
                Assert.Equal(1m, balance.Quantity);
                observations.Add(
                    "Insufficient-stock movement was rejected before writes; balance remained 1 and no transaction was stored.");
            });
    }

    [RequiresApprovedRetailFlowMutationFact]
    [Trait("Category", "BusinessWrite")]
    [Trait("TestCaseId", "TC-INV-004")]
    public Task Inventory_rejects_zero_quantity_without_writes()
    {
        return RunBusinessCaseAsync(
            "TC-INV-004",
            "Admin credentials; HTTPS localhost; EF Core preflight must resolve to RetailFlowDB_Test on localhost before setup writes.",
            "Create test-owned category, product, store, and warehouse without a balance; submit quantity zero through the form with only native browser validation bypassed.",
            "MVC rejects quantity zero and creates neither a balance nor an inventory transaction. Expected DML: 4 fixture INSERT, 0 movement INSERT/UPDATE.",
            async (db, observations) =>
            {
                var fixture = await CreateFixtureAsync(db, null, observations);
                var referenceCode = NewCode("IN");
                await FillMovementFormAsync(
                    fixture,
                    "IN",
                    quantity: 0m,
                    referenceCode,
                    note: referenceCode);
                observations.Add(
                    "Submitted quantity=0 after setting form.noValidate in the test DOM; MVC server validation remained active.");

                var response = await SubmitPostFormAndWaitAsync(
                    "/Inventory/Movement",
                    "Xác nhận nhập kho",
                    bypassNativeValidation: true);
                Assert.Equal(200, response.Status);
                await Expect(Page.GetByText(
                        "Số lượng phải lớn hơn 0.",
                        new PageGetByTextOptions { Exact = true }))
                    .ToBeVisibleAsync();

                Assert.Equal(
                    0,
                    await db.InventoryBalances.CountAsync(x =>
                        x.WarehouseId == fixture.WarehouseId
                        && x.ProductId == fixture.ProductId));
                Assert.Equal(
                    0,
                    await db.InventoryTransactions.CountAsync(x =>
                        x.ReferenceCode == referenceCode));
                observations.Add(
                    "Zero-quantity movement was rejected before any balance or transaction write.");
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
            if (!string.Equals(
                    Environment.GetEnvironmentVariable("RETAILFLOW_DB_CONFIRMED"),
                    ExpectedDatabase,
                    StringComparison.OrdinalIgnoreCase)
                || !string.Equals(
                    Environment.GetEnvironmentVariable("RETAILFLOW_ALLOW_MUTATIONS"),
                    ExpectedDatabase,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new DatabasePreflightBlockedException(
                    "BLOCKED: Both RetailFlowDB_Test confirmation and explicit mutation approval are required.");
            }

            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var baseUri)
                || baseUri.Scheme != Uri.UriSchemeHttps)
            {
                throw new DatabasePreflightBlockedException(
                    "BLOCKED: Business-write tests require an HTTPS localhost base URL.");
            }

            if (string.IsNullOrWhiteSpace(
                    Environment.GetEnvironmentVariable("RETAILFLOW_USERNAME"))
                || string.IsNullOrWhiteSpace(
                    Environment.GetEnvironmentVariable("RETAILFLOW_PASSWORD")))
            {
                throw new DatabasePreflightBlockedException(
                    "BLOCKED: Admin credentials are not configured in the test process.");
            }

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
        var fileBase =
            $"{testCaseId}-{status}-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}";
        var screenshotPath = Path.Combine(evidenceDirectory, $"{fileBase}.png");
        var textPath = Path.Combine(evidenceDirectory, $"{fileBase}.txt");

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
            if (status == "PASS")
            {
                status = "BLOCKED";
                failure = exception;
            }
        }

        var actual = string.Join(" | ", observations);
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

    private async Task<TestFixture> CreateFixtureAsync(
        RetailFlowDBContext db,
        decimal? openingStock,
        List<string> observations)
    {
        var categoryCode = NewCode("CAT");
        var productCode = NewCode("PROD");
        var storeCode = NewCode("STORE");
        var warehouseCode = NewCode("WAREHOUSE");

        var category = new Category
        {
            CategoryCode = categoryCode,
            CategoryName = $"{categoryCode} category",
            IsActive = true
        };
        var store = new Store
        {
            StoreCode = storeCode,
            StoreName = $"{storeCode} store",
            IsActive = true,
            CreatedAt = DateTime.Now
        };
        var warehouse = new Warehouse
        {
            Store = store,
            WarehouseCode = warehouseCode,
            WarehouseName = $"{warehouseCode} warehouse",
            IsActive = true
        };
        var product = new Product
        {
            Category = category,
            ProductCode = productCode,
            ProductName = $"{productCode} product",
            Unit = "item",
            CostPrice = 500m,
            SellingPrice = 1000m,
            MinStock = 0,
            IsActive = true,
            CreatedAt = DateTime.Now
        };

        db.AddRange(category, store, warehouse, product);
        if (openingStock.HasValue)
        {
            db.InventoryBalances.Add(new InventoryBalance
            {
                Warehouse = warehouse,
                Product = product,
                Quantity = openingStock.Value,
                UpdatedAt = DateTime.Now
            });
        }

        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        observations.Add(
            $"Fixture codes: category={categoryCode}; product={productCode}; store={storeCode}; warehouse={warehouseCode}; opening stock={openingStock?.ToString(CultureInfo.InvariantCulture) ?? "none"}.");

        return new TestFixture(
            categoryCode,
            productCode,
            product.ProductName,
            product.ProductId,
            storeCode,
            store.StoreId,
            warehouseCode,
            warehouse.WarehouseId);
    }

    private async Task<OrderFormValues> FillOrderFormAsync(
        TestFixture fixture,
        string orderMarker,
        decimal quantity,
        decimal itemDiscount,
        decimal orderDiscount)
    {
        await Page.GotoAsync($"{BaseUrl}/Orders/Create");
        var orderCode = await Page.GetByLabel("Mã đơn hàng").InputValueAsync();
        if (string.IsNullOrWhiteSpace(orderCode))
        {
            throw new InvalidOperationException(
                "Order form diagnostic: generated order code was blank.");
        }

        await Page.GetByLabel("Cửa hàng").SelectOptionAsync(
            fixture.StoreId.ToString(CultureInfo.InvariantCulture));

        var warehouseOption = Page.Locator(
            $"#WarehouseId option[value='{fixture.WarehouseId}']");
        await warehouseOption.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Attached
        });
        if (await warehouseOption.CountAsync() != 1)
        {
            throw new InvalidOperationException(
                "Order form diagnostic: selected store did not load exactly one expected warehouse option.");
        }

        await Page.GetByLabel("Kho xuất hàng").SelectOptionAsync(
            fixture.WarehouseId.ToString(CultureInfo.InvariantCulture));
        await Page.GetByLabel("Ghi chú").FillAsync(orderMarker);

        var productSelect = Page.Locator(
            "#productTable tbody select.product-select");
        if (await productSelect.CountAsync() != 1)
        {
            throw new InvalidOperationException(
                "Order form diagnostic: expected one initial product selector.");
        }

        await productSelect.SelectOptionAsync(
            fixture.ProductId.ToString(CultureInfo.InvariantCulture));
        var quantityInput = Page.Locator(
            "#productTable tbody input.quantity");
        var itemDiscountInput = Page.Locator(
            "#productTable tbody input.discount");
        if (await quantityInput.CountAsync() != 1
            || await itemDiscountInput.CountAsync() != 1)
        {
            throw new InvalidOperationException(
                "Order form diagnostic: expected one quantity and one item-discount input.");
        }

        await quantityInput.FillAsync(
            quantity.ToString(CultureInfo.InvariantCulture));
        await itemDiscountInput.FillAsync(
            itemDiscount.ToString(CultureInfo.InvariantCulture));
        await Page.GetByLabel("Giảm giá đơn hàng (VNĐ)").FillAsync(
            orderDiscount.ToString(CultureInfo.InvariantCulture));

        return new OrderFormValues(
            orderCode,
            await ReadDisplayedWholeAmountAsync("#subTotal"),
            await ReadDisplayedWholeAmountAsync("#totalDiscount"),
            await ReadDisplayedWholeAmountAsync("#grandTotal"));
    }

    private async Task FillMovementFormAsync(
        TestFixture fixture,
        string transactionType,
        decimal quantity,
        string referenceCode,
        string note)
    {
        await Page.GotoAsync(
            $"{BaseUrl}/Inventory/Movement?type={Uri.EscapeDataString(transactionType)}");
        await Page.GetByLabel("Kho hàng").SelectOptionAsync(
            fixture.WarehouseId.ToString(CultureInfo.InvariantCulture));
        await Page.GetByLabel("Sản phẩm").SelectOptionAsync(
            fixture.ProductId.ToString(CultureInfo.InvariantCulture));
        await Page.GetByLabel("Số lượng").FillAsync(
            quantity.ToString(CultureInfo.InvariantCulture));
        await Page.GetByLabel("Mã tham chiếu").FillAsync(referenceCode);
        await Page.GetByLabel("Ghi chú").FillAsync(note);
    }

    private async Task AssertReferenceCodeInTableColumnAsync(string referenceCode)
    {
        const string referenceHeader = "Mã tham chiếu";
        var tables = Page.Locator("table").Filter(
            new LocatorFilterOptions
            {
                Has = Page.GetByRole(
                    AriaRole.Columnheader,
                    new PageGetByRoleOptions
                    {
                        Name = referenceHeader,
                        Exact = true
                    })
            });
        var tableCount = await tables.CountAsync();
        if (tableCount != 1)
        {
            throw new InvalidOperationException(
                $"Inventory history diagnostic: expected one table with the '{referenceHeader}' column at '{Page.Url}', found {tableCount}.");
        }

        var headerTexts = await tables
            .GetByRole(AriaRole.Columnheader)
            .AllTextContentsAsync();
        var referenceColumnIndex = headerTexts.ToList().FindIndex(
            text => string.Equals(
                text.Trim(),
                referenceHeader,
                StringComparison.Ordinal));
        if (referenceColumnIndex < 0)
        {
            throw new InvalidOperationException(
                $"Inventory history diagnostic: the '{referenceHeader}' column was not found at '{Page.Url}'.");
        }

        var matchingRows = tables
            .Locator("tbody tr")
            .Filter(new LocatorFilterOptions { HasText = referenceCode });
        var matchingRowCount = await matchingRows.CountAsync();
        if (matchingRowCount != 1)
        {
            throw new InvalidOperationException(
                $"Inventory history diagnostic: expected one transaction row for '{referenceCode}' at '{Page.Url}', found {matchingRowCount}.");
        }

        var cells = matchingRows.Locator("td");
        if (await cells.CountAsync() <= referenceColumnIndex)
        {
            throw new InvalidOperationException(
                $"Inventory history diagnostic: the transaction row for '{referenceCode}' has no cell for column '{referenceHeader}'.");
        }

        var actualReferenceCode = (await cells
                .Nth(referenceColumnIndex)
                .InnerTextAsync())
            .Trim();
        Assert.Equal(referenceCode, actualReferenceCode);
    }

    private async Task<IResponse> SubmitPostFormAndWaitAsync(
        string expectedActionPath,
        string expectedButtonText,
        bool bypassNativeValidation = false)
    {
        var visiblePostForms = Page.Locator("form[method='post']:visible");
        var formCount = await visiblePostForms.CountAsync();
        if (formCount != 1)
        {
            throw new InvalidOperationException(
                $"Submit diagnostic: expected exactly one visible POST form at '{Page.Url}', found {formCount}.");
        }

        var action = await visiblePostForms.GetAttributeAsync("action");
        if (!Uri.TryCreate(new Uri($"{BaseUrl}/"), action, out var actionUri)
            || !actionUri.AbsolutePath.Equals(
                expectedActionPath,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Submit diagnostic: expected form action '{expectedActionPath}' at '{Page.Url}', found '{action ?? "<null>"}'.");
        }

        var submitButtons = visiblePostForms.Locator("button[type='submit']");
        var buttonCount = await submitButtons.CountAsync();
        if (buttonCount != 1)
        {
            throw new InvalidOperationException(
                $"Submit diagnostic: expected exactly one submit button in the business form at '{Page.Url}', found {buttonCount}.");
        }

        if (!await submitButtons.IsVisibleAsync())
        {
            throw new InvalidOperationException(
                $"Submit diagnostic: the business submit button at '{Page.Url}' is not visible.");
        }

        var actualButtonText = Regex.Replace(
                (await submitButtons.TextContentAsync()) ?? "",
                @"\s+",
                " ")
            .Trim();
        if (!string.Equals(
                actualButtonText,
                expectedButtonText,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Submit diagnostic: expected button text '{expectedButtonText}' but found '{actualButtonText}' at '{Page.Url}'.");
        }

        if (bypassNativeValidation)
        {
            await visiblePostForms.EvaluateAsync(
                "form => { form.noValidate = true; }");
        }

        return await Page.RunAndWaitForResponseAsync(
            () => submitButtons.ClickAsync(),
            response => response.Request.Method.Equals(
                    "POST",
                    StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(response.Url, UriKind.Absolute, out var uri)
                && uri.AbsolutePath.Equals(
                    expectedActionPath,
                    StringComparison.OrdinalIgnoreCase));
    }

    private async Task<decimal> ReadDisplayedWholeAmountAsync(string selector)
    {
        var locator = Page.Locator(selector);
        if (await locator.CountAsync() != 1)
        {
            throw new InvalidOperationException(
                $"Amount diagnostic: expected one visible amount at selector '{selector}'.");
        }

        var text = await locator.InnerTextAsync();
        return ParseDisplayedWholeAmount(text);
    }

    private static decimal ParseDisplayedWholeAmount(string text)
    {
        var digits = new string(text.Where(char.IsDigit).ToArray());
        if (digits.Length == 0)
        {
            throw new InvalidOperationException(
                $"Amount diagnostic: no numeric value was rendered in '{text}'.");
        }

        return decimal.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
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
            $"RetailFlow-Order-Inventory-{ReportRunId}.csv");
        const string header =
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

    private static string Csv(string value) =>
        $"\"{value.Replace("\"", "\"\"")}\"";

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

    private sealed record TestFixture(
        string CategoryCode,
        string ProductCode,
        string ProductName,
        int ProductId,
        string StoreCode,
        int StoreId,
        string WarehouseCode,
        int WarehouseId);

    private sealed record OrderFormValues(
        string OrderCode,
        decimal PreviewSubTotal,
        decimal PreviewDiscount,
        decimal PreviewTotal);

    private sealed class DatabasePreflightBlockedException(string message)
        : Exception(message);
}
