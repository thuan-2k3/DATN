using System.Globalization;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Playwright;
using web.Models.Entities;
using Xunit.Abstractions;

namespace web.PlaywrightTests;

public sealed class AnonymousBusinessRouteSecurityTests(
    ITestOutputHelper output) : RetailFlowPageTest(output)
{
    private const string ExpectedDatabase = "RetailFlowDB_Test";
    private const string ExpectedDataSource = "localhost";
    private static readonly string RunId =
        DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);

    private static readonly AnonymousRoute[] Routes =
    [
        new("/Products", "Quản lý sản phẩm", "Require authentication; controller-level [Authorize]"),
        new("/Categories", "Quản lý danh mục", "Require authentication; controller-level [Authorize]"),
        new("/Customers", "Quản lý khách hàng", "Require authentication; controller-level [Authorize]"),
        new("/Stores", "Quản lý cửa hàng", "Require authentication; controller-level [Authorize]"),
        new("/Orders", "Quản lý đơn hàng", "Require authentication; controller-level [Authorize]"),
        new("/Inventory", "Quản lý tồn kho", "Require authentication; controller-level [Authorize]"),
        new("/Analytics", "Phân tích kinh doanh", "Require authentication; controller-level [Authorize]"),
        new("/Rfm", "Phân tích khách hàng RFM", "Require authentication; controller-level [Authorize]"),
        new("/Forecast", "Dự báo nhu cầu sản phẩm", "Require authentication; controller-level [Authorize]"),
        new("/Home", "Dashboard", "Require authentication; existing [Authorize]"),
        new("/ModelTraining", "Huấn luyện mô hình", "Require authentication; existing [Authorize]")
    ];

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-SEC-001")]
    public async Task Anonymous_gets_to_business_routes_require_authentication()
    {
        var rows = new List<SecurityEvidenceRow>();
        var screenshots = new List<string>();
        var findings = new List<string>();
        var failedRoutes = new List<string>();
        var blockedRoutes = new List<string>();
        var blockedPostPaths = new List<string>();
        var status = "BLOCKED";
        Exception? failure = null;

        try
        {
            var database = await ConfirmTestDatabaseAsync();
            rows.Add(new SecurityEvidenceRow(
                "Preflight",
                "EF Core DB_NAME()=RetailFlowDB_Test; DataSource=localhost",
                database,
                "PASS",
                ""));

            var baseUrl = BaseUrl;
            await using (var loginContext = await Browser.NewContextAsync(
                             new BrowserNewContextOptions
                             {
                                 IgnoreHTTPSErrors = true
                             }))
            {
                Assert.Empty(await loginContext.CookiesAsync(baseUrl));
                var loginPage = await loginContext.NewPageAsync();
                var loginResponse = await loginPage.GotoAsync(
                    $"{baseUrl}/Account/Login");
                Assert.NotNull(loginResponse);
                Assert.Equal(200, loginResponse!.Status);
                rows.Add(new SecurityEvidenceRow(
                    "HTTPS GET preflight",
                    "GET /Account/Login returns HTTP 200 over localhost HTTPS",
                    $"HTTP {loginResponse.Status}; HTTPS localhost responded.",
                    "PASS",
                    ""));
            }

            foreach (var route in Routes)
            {
                await using var browserContext = await Browser.NewContextAsync(
                    new BrowserNewContextOptions
                    {
                        IgnoreHTTPSErrors = true
                    });
                Assert.Empty(await browserContext.CookiesAsync(baseUrl));

                await using var page = await browserContext.NewPageAsync();
                var responseEvents = new List<ResponseObservation>();
                EventHandler<IResponse> responseHandler = (_, response) =>
                {
                    if (Uri.TryCreate(response.Url, UriKind.Absolute, out var uri)
                        && string.Equals(
                            uri.Host,
                            new Uri(baseUrl).Host,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        responseEvents.Add(new ResponseObservation(
                            uri.AbsolutePath,
                            response.Request.Method,
                            response.Status));
                    }
                };
                page.Response += responseHandler;

                Func<IRoute, Task> postBlocker = async browserRoute =>
                {
                    if (browserRoute.Request.Method.Equals(
                            "POST",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        blockedPostPaths.Add(
                            $"{route.Path}:{new Uri(browserRoute.Request.Url).AbsolutePath}");
                        await browserRoute.AbortAsync();
                        return;
                    }

                    await browserRoute.ContinueAsync();
                };

                await page.RouteAsync("**/*", postBlocker);
                try
                {
                    var navigationResponse = await page.GotoAsync(
                        $"{baseUrl}{route.Path}",
                        new PageGotoOptions
                        {
                            WaitUntil = WaitUntilState.DOMContentLoaded,
                            Timeout = 30000
                        });
                    var finalUri = new Uri(page.Url);
                    var initialResponse = responseEvents
                        .Where(item =>
                            item.Method.Equals("GET", StringComparison.OrdinalIgnoreCase)
                            && item.Path.Equals(
                                route.Path,
                                StringComparison.OrdinalIgnoreCase))
                        .Select(item => (int?)item.Status)
                        .FirstOrDefault();
                    var finalStatus = navigationResponse?.Status;
                    var redirected = !finalUri.AbsolutePath.Equals(
                        route.Path,
                        StringComparison.OrdinalIgnoreCase);
                    var loginRedirect = finalUri.AbsolutePath.Equals(
                        "/Account/Login",
                        StringComparison.OrdinalIgnoreCase);
                    var returnUrl = QueryHelpers.ParseQuery(finalUri.Query)
                        .TryGetValue("ReturnUrl", out var returnUrlValue)
                            ? returnUrlValue.ToString()
                            : "";
                    var markerVisible = await page.GetByText(
                            route.ContentMarker,
                            new PageGetByTextOptions { Exact = true })
                        .CountAsync() > 0;
                    var businessContainerVisible =
                        await page.Locator("main .container-fluid").CountAsync() > 0;
                    var businessDataDisplayed =
                        !loginRedirect
                        && markerVisible
                        && businessContainerVisible;
                    var tableRows = await page.Locator(
                            "main .container-fluid table tbody tr")
                        .CountAsync();
                    var summaryCards = await page.Locator(
                            "main .container-fluid .card")
                        .CountAsync();
                    var hasAuthCookie = (await browserContext.CookiesAsync(baseUrl))
                        .Any(cookie => cookie.Name == "RetailFlow.Auth");
                    var redirectedAsExpected =
                        initialResponse == 302
                        && finalStatus == 200
                        && loginRedirect
                        && string.Equals(returnUrl, route.Path, StringComparison.Ordinal)
                        && !hasAuthCookie
                        && !businessDataDisplayed;

                    var routeStatus = redirectedAsExpected
                            ? "PASS"
                            : businessDataDisplayed
                                ? "SECURITY FINDING"
                                : finalStatus is null or >= 500 or 404
                                    ? "BLOCKED"
                                    : "FAIL";

                    var screenshotName = await CaptureScreenshotAsync(
                        page,
                        route.Path);
                    screenshots.Add(screenshotName);
                    rows.Add(new SecurityEvidenceRow(
                        route.Path,
                        route.ExpectedPolicy,
                        $"initial HTTP {initialResponse?.ToString(CultureInfo.InvariantCulture) ?? "unobserved"}; "
                        + $"final HTTP {finalStatus?.ToString(CultureInfo.InvariantCulture) ?? "unobserved"}; "
                        + $"final path={finalUri.AbsolutePath}; redirect={redirected}; ReturnUrl={returnUrl}; "
                        + $"business page marker={markerVisible}; data rows={tableRows}; "
                        + $"summary cards={summaryCards}; auth cookie={hasAuthCookie}",
                        routeStatus,
                        screenshotName));

                    if (routeStatus == "SECURITY FINDING")
                    {
                        findings.Add(route.Path);
                    }
                    else if (routeStatus == "BLOCKED")
                    {
                        blockedRoutes.Add(route.Path);
                    }
                    else if (routeStatus == "FAIL")
                    {
                        failedRoutes.Add(route.Path);
                    }
                }
                catch (Exception exception)
                {
                    blockedRoutes.Add(route.Path);
                    rows.Add(new SecurityEvidenceRow(
                        route.Path,
                        route.ExpectedPolicy,
                        $"BLOCKED: navigation failed ({exception.GetType().Name}); no request body or credentials recorded.",
                        "BLOCKED",
                        ""));
                }
                finally
                {
                    await page.UnrouteAsync("**/*", postBlocker);
                    page.Response -= responseHandler;
                }
            }

            if (blockedPostPaths.Count > 0)
            {
                rows.Add(new SecurityEvidenceRow(
                    "POST guard",
                    "GET-only route inspection; no POST requests",
                    $"Blocked {blockedPostPaths.Count} unexpected POST request(s).",
                    "FAIL",
                    ""));
            }

            status = findings.Count > 0
                || failedRoutes.Count > 0
                || blockedPostPaths.Count > 0
                ? "FAIL"
                : blockedRoutes.Count > 0
                    ? "BLOCKED"
                    : "PASS";
        }
        catch (Exception exception)
        {
            failure = exception;
            status = exception.Message.StartsWith(
                    "BLOCKED:",
                    StringComparison.OrdinalIgnoreCase)
                ? "BLOCKED"
                : "FAIL";
            rows.Add(new SecurityEvidenceRow(
                "Preflight/execution",
                "Read-only preflight and anonymous GET scan",
                $"{status}: {exception.GetType().Name}; details withheld from evidence.",
                status,
                ""));
        }
        finally
        {
            rows.Add(new SecurityEvidenceRow(
                "Overall",
                "All business GET routes redirect to Login with the original ReturnUrl; no anonymous data rendered",
                $"status={status}; security findings={findings.Count}; failed routes={failedRoutes.Count}; blocked routes={blockedRoutes.Count}; blocked POST attempts={blockedPostPaths.Count}",
                status,
                string.Join("; ", screenshots)));
            await SaveEvidenceAsync(status, rows, screenshots, blockedPostPaths);
        }

        if (failure != null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        Assert.True(
            status == "PASS",
            status == "FAIL"
                ? $"SECURITY FINDING or redirect mismatch: accessible={string.Join(", ", findings)}; failed={string.Join(", ", failedRoutes)}."
                : $"BLOCKED: could not complete all anonymous route checks: {string.Join(", ", blockedRoutes)}.");
    }

    private async Task<string> ConfirmTestDatabaseAsync()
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
            throw new InvalidOperationException(
                "BLOCKED: DefaultConnection could not be resolved.");
        }

        var options = new DbContextOptionsBuilder<RetailFlowDBContext>()
            .UseSqlServer(connectionString)
            .Options;
        await using var db = new RetailFlowDBContext(options);
        await db.Database.OpenConnectionAsync();

        var connection = db.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DB_NAME();";
        var databaseName = Convert.ToString(
            await command.ExecuteScalarAsync(),
            CultureInfo.InvariantCulture);

        if (!string.Equals(
                databaseName,
                ExpectedDatabase,
                StringComparison.OrdinalIgnoreCase)
            || !string.Equals(
                connection.DataSource,
                ExpectedDataSource,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"BLOCKED: EF Core preflight resolved database '{databaseName}' on data source '{connection.DataSource}', not the required test target.");
        }

        return $"DB_NAME()={databaseName}; DataSource={connection.DataSource}";
    }

    private async Task<string> CaptureScreenshotAsync(
        IPage page,
        string routePath)
    {
        var directory = Path.Combine(
            FindRepositoryRoot(),
            "TestResults",
            "Playwright");
        Directory.CreateDirectory(directory);
        var safeRoute = string.Concat(routePath.Select(character =>
            char.IsLetterOrDigit(character) ? character : '-'));
        var fileName = $"TC-SEC-001-{safeRoute}-{RunId}.png";

        if (!page.Url.Contains("/Account/Login", StringComparison.OrdinalIgnoreCase))
        {
            await page.AddStyleTagAsync(new PageAddStyleTagOptions
            {
                Content = ".table tbody, .user-details, .user-name { visibility: hidden !important; }"
            });
        }

        await page.ScreenshotAsync(new PageScreenshotOptions
        {
            Path = Path.Combine(directory, fileName),
            FullPage = true
        });

        return fileName;
    }

    private async Task SaveEvidenceAsync(
        string status,
        IReadOnlyCollection<SecurityEvidenceRow> rows,
        IReadOnlyCollection<string> screenshots,
        IReadOnlyCollection<string> blockedPostPaths)
    {
        var directory = Path.Combine(
            FindRepositoryRoot(),
            "TestResults",
            "Playwright");
        Directory.CreateDirectory(directory);
        var baseName = $"TC-SEC-001-{RunId}";
        var csv = new List<string>
        {
            "TestCaseId,Route,ExpectedPolicy,Actual,Status,Screenshot"
        };
        csv.AddRange(rows.Select(row => string.Join(
            ",",
            Csv("TC-SEC-001"),
            Csv(row.Route),
            Csv(row.ExpectedPolicy),
            Csv(row.Actual),
            Csv(row.Status),
            Csv(row.Screenshot))));

        var log = new List<string>
        {
            "TestCaseId: TC-SEC-001",
            $"Status: {status}",
            $"Database preflight target: {ExpectedDatabase} on {ExpectedDataSource}; SELECT only.",
            "Browser actions: GET only; per-route fresh context; POST requests intercepted and aborted.",
            $"Blocked POST attempts: {blockedPostPaths.Count}",
            $"Screenshots: {string.Join("; ", screenshots)}"
        };
        log.AddRange(rows.Select(row =>
            $"{row.Status}: {row.Route}; expected={row.ExpectedPolicy}; actual={row.Actual}; screenshot={row.Screenshot}"));

        await File.WriteAllTextAsync(
            Path.Combine(directory, $"{baseName}.csv"),
            string.Join(Environment.NewLine, csv));
        await File.WriteAllTextAsync(
            Path.Combine(directory, $"{baseName}.txt"),
            string.Join(Environment.NewLine, log));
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

    private sealed record AnonymousRoute(
        string Path,
        string ContentMarker,
        string ExpectedPolicy);

    private sealed record ResponseObservation(
        string Path,
        string Method,
        int Status);

    private sealed record SecurityEvidenceRow(
        string Route,
        string ExpectedPolicy,
        string Actual,
        string Status,
        string Screenshot);
}
