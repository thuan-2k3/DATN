using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Playwright;
using Microsoft.Playwright.Xunit;
using web.Models.Entities;
using Xunit.Abstractions;

namespace web.PlaywrightTests;

public sealed class DashboardAuthenticationAuthorizationReadOnlyTests(
    ITestOutputHelper output)
    : RetailFlowPageTest(output)
{
    private const string ExpectedDatabase = "RetailFlowDB_Test";
    private const string ExpectedServer = "localhost";
    private static readonly SemaphoreSlim AggregateReportLock = new(1, 1);
    private static readonly string RunId =
        DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);

    [Fact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-DASH-001")]
    public Task Dashboard_SQL_snapshot_is_ready_but_UI_comparison_requires_login()
    {
        return RunCaseAsync(
            "TC-DASH-001",
            async rows =>
            {
                await using var db = await OpenReadOnlyTestDatabaseAsync();
                rows.Add(new EvidenceRow(
                    "EF Core preflight",
                    $"{ExpectedDatabase} on {ExpectedServer}",
                    $"DB_NAME()={ExpectedDatabase}; DataSource={ExpectedServer}",
                    "PASS"));

                var today = DateTime.Today;
                var snapshot = await ReadDashboardSnapshotAsync(db, today);
                Assert.Equal(7, snapshot.DailyRevenue.Count);
                Assert.True(snapshot.TopProducts.Count <= 5);
                Assert.True(snapshot.LowStockProducts.Count <= 8);

                rows.Add(new EvidenceRow(
                    "Dashboard KPI SQL snapshot",
                    "Independent SELECT aggregates for completed orders and entity counts",
                    string.Join(
                        "; ",
                        $"date={today:yyyy-MM-dd}",
                        $"today revenue={FormatMoney(snapshot.TodayRevenue)}",
                        $"today orders={snapshot.TodayOrders}",
                        $"month revenue={FormatMoney(snapshot.MonthRevenue)}",
                        $"month orders={snapshot.MonthOrders}",
                        $"active products={snapshot.TotalProducts}",
                        $"customers={snapshot.TotalCustomers}",
                        $"low-stock products={snapshot.LowStockProductCount}"),
                    "PASS"));

                rows.Add(new EvidenceRow(
                    "Seven-day chart SQL snapshot",
                    "Seven calendar dates including zero-revenue dates",
                    string.Join(
                        " | ",
                        snapshot.DailyRevenue.Select(item =>
                            $"{item.Date:yyyy-MM-dd}={FormatMoney(item.Revenue)}")),
                    "PASS"));

                rows.Add(new EvidenceRow(
                    "Top products SQL snapshot",
                    "Up to 5 completed-order products, ranked by quantity sold",
                    snapshot.TopProducts.Count == 0
                        ? "No completed-order product rows"
                        : string.Join(
                            " | ",
                            snapshot.TopProducts.Select(item =>
                                $"{item.ProductCode}: qty={FormatNumber(item.QuantitySold)}, revenue={FormatMoney(item.Revenue)}")),
                    "PASS"));

                rows.Add(new EvidenceRow(
                    "Low-stock SQL snapshot",
                    "Active products with MinStock > 0 and summed stock <= MinStock; first 8 by stock",
                    $"{snapshot.LowStockProductCount} total; "
                    + (snapshot.LowStockProducts.Count == 0
                        ? "no detail rows"
                        : string.Join(
                            " | ",
                            snapshot.LowStockProducts.Select(item =>
                                $"{item.ProductCode}: stock={FormatNumber(item.CurrentStock)}, min={FormatNumber(item.MinStock)}"))),
                    "PASS"));

                await NavigateProtectedRouteAsync("/Home/Index");
                rows.Add(new EvidenceRow(
                    "Dashboard UI comparison",
                    "Authenticated Dashboard HTML and widgets match the independent SELECT snapshot",
                    "BLOCKED: anonymous GET redirected to Login; login POST is prohibited in this run.",
                    "BLOCKED"));

                return "BLOCKED";
            });
    }

    [Fact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-AUTH-001")]
    public Task Login_page_GET_is_public_without_submitting_credentials()
    {
        return RunCaseAsync(
            "TC-AUTH-001",
            async rows =>
            {
                var response = await Page.GotoAsync($"{BaseUrl}/Account/Login");
                Assert.NotNull(response);
                Assert.Equal("GET", response!.Request.Method, ignoreCase: true);
                Assert.Equal(200, response.Status);

                await Expect(Page.GetByLabel("Tên đăng nhập")).ToBeVisibleAsync();
                await Expect(Page.GetByLabel("Mật khẩu")).ToBeVisibleAsync();
                await Expect(Page.GetByRole(
                        AriaRole.Button,
                        new PageGetByRoleOptions { Name = "Đăng nhập" }))
                    .ToBeVisibleAsync();
                Assert.Equal("post", await Page.Locator("form").GetAttributeAsync("method"));

                var authCookie = (await Context.CookiesAsync(BaseUrl))
                    .SingleOrDefault(cookie => cookie.Name == "RetailFlow.Auth");
                Assert.Null(authCookie);

                rows.Add(new EvidenceRow(
                    "Login page GET",
                    "HTTP 200; username/password fields and login button visible",
                    "HTTP 200; login form rendered; no authentication cookie in fresh browser context.",
                    "PASS"));
                rows.Add(new EvidenceRow(
                    "Login POST and authenticated-session creation",
                    "Credentials submitted only with explicit approval",
                    "BLOCKED: no form submission or credentials were used.",
                    "BLOCKED"));

                return "PASS";
            });
    }

    [Fact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-AUTH-002")]
    public Task Anonymous_GET_to_protected_pages_redirects_to_login()
    {
        return RunCaseAsync(
            "TC-AUTH-002",
            async rows =>
            {
                foreach (var path in new[] { "/Home/Index", "/Account/Profile" })
                {
                    await NavigateProtectedRouteAsync(path);
                    rows.Add(new EvidenceRow(
                        $"Anonymous GET {path}",
                        $"Redirect to /Account/Login with ReturnUrl={path}",
                        $"HTTP 200 login page after redirect; final URL={new Uri(Page.Url).PathAndQuery}",
                        "PASS"));
                }

                rows.Add(new EvidenceRow(
                    "Session persistence after successful login",
                    "Authenticated cookie/session behavior after valid credentials",
                    "BLOCKED: requires login POST, which is outside the read-only scope.",
                    "BLOCKED"));

                return "PASS";
            });
    }

    [Fact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-AUTH-003")]
    public Task Logout_GET_does_not_invoke_POST_logout_action()
    {
        return RunCaseAsync(
            "TC-AUTH-003",
            async rows =>
            {
                var response = await Page.GotoAsync($"{BaseUrl}/Account/Logout");
                Assert.NotNull(response);
                Assert.Equal("GET", response!.Request.Method, ignoreCase: true);
                Assert.Equal(404, response.Status);

                rows.Add(new EvidenceRow(
                    "Logout GET",
                    "GET must not invoke the logout action, which is POST-only",
                    $"HTTP {response.Status}; no request method other than GET was sent.",
                    "PASS"));
                rows.Add(new EvidenceRow(
                    "Logout session invalidation",
                    "Authenticated cookie removed after a valid logout request",
                    "BLOCKED: controller requires authorized POST with antiforgery token; no POST was sent.",
                    "BLOCKED"));

                return "PASS";
            });
    }

    [Fact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-ROLE-001")]
    public Task Role_inventory_is_read_only_and_role_specific_login_is_blocked()
    {
        return RunCaseAsync(
            "TC-ROLE-001",
            async rows =>
            {
                await using var db = await OpenReadOnlyTestDatabaseAsync();
                var roles = await ReadRolePopulationAsync(db);
                Assert.NotEmpty(roles);

                rows.Add(new EvidenceRow(
                    "EF Core preflight",
                    $"{ExpectedDatabase} on {ExpectedServer}",
                    $"DB_NAME()={ExpectedDatabase}; DataSource={ExpectedServer}",
                    "PASS"));

                rows.Add(new EvidenceRow(
                    "Database role population",
                    "Read role names and account counts only; never read usernames or password hashes",
                    string.Join(
                        " | ",
                        roles.Select(role =>
                            $"{role.RoleName}: total={role.TotalUsers}, active={role.ActiveUsers}")),
                    "PASS"));

                var staff = roles.SingleOrDefault(role =>
                    string.Equals(role.RoleName, "Staff", StringComparison.OrdinalIgnoreCase));
                rows.Add(new EvidenceRow(
                    "Staff test identity",
                    "Use a known valid test identity before testing authenticated role behavior",
                    staff == null
                        ? "BLOCKED: no Staff role row was found."
                        : $"BLOCKED: Staff role has {staff.ActiveUsers} active account(s), but no test credential was verified; no login attempted.",
                    "BLOCKED"));

                rows.Add(new EvidenceRow(
                    "Admin-versus-Staff authorization",
                    "Verify role-specific access only where a role policy is implemented and valid test identities are approved",
                    "BLOCKED: no role login was attempted. Source scan found no [Authorize(Roles=...)], role policy, or fallback policy.",
                    "BLOCKED"));

                return "BLOCKED";
            });
    }

    [Fact]
    [Trait("Category", "RequiresExplicitAuthPostApproval")]
    [Trait("TestCaseId", "TC-DASH-AUTH-INT-001")]
    public Task Admin_login_dashboard_comparison_and_logout_requires_explicit_approval()
    {
        return RunAuthIntegrationCaseAsync(
            "TC-DASH-AUTH-INT-001",
            async (rows, setAllowedPostPath, captureDashboardScreenshot) =>
            {
                var baseUri = new Uri(BaseUrl);
                Assert.Equal(Uri.UriSchemeHttps, baseUri.Scheme);
                Assert.True(
                    baseUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                    || baseUri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase));

                await using var db = await OpenReadOnlyTestDatabaseAsync();
                var snapshot = await ReadDashboardSnapshotAsync(db, DateTime.Today);
                rows.Add(new EvidenceRow(
                    "Target preflight",
                    "HTTPS localhost and EF Core RetailFlowDB_Test",
                    $"{baseUri.Scheme}://{baseUri.Authority}; DB_NAME()={ExpectedDatabase}; DataSource={ExpectedServer}",
                    "PASS"));

                var loginGet = await Page.GotoAsync($"{BaseUrl}/Account/Login");
                Assert.NotNull(loginGet);
                Assert.Equal("GET", loginGet!.Request.Method, ignoreCase: true);
                Assert.Equal(200, loginGet.Status);
                var loginForm = Page.Locator("form");
                Assert.Equal(1, await loginForm.CountAsync());
                Assert.Equal(1, await loginForm.Locator(
                    "input[name='__RequestVerificationToken']").CountAsync());
                rows.Add(new EvidenceRow(
                    "Login GET and antiforgery token",
                    "Login form and token rendered before the POST",
                    "HTTP 200; exactly one login form and antiforgery token present.",
                    "PASS"));

                var databaseConfirmed = HasExactEnvironmentValue(
                    "RETAILFLOW_DB_CONFIRMED",
                    ExpectedDatabase);
                var authPostsApproved = HasExactEnvironmentValue(
                    "RETAILFLOW_AUTH_POSTS_APPROVED",
                    ExpectedDatabase);
                var username = Environment.GetEnvironmentVariable(
                    "RETAILFLOW_ADMIN_USERNAME");
                var password = Environment.GetEnvironmentVariable(
                    "RETAILFLOW_ADMIN_PASSWORD");
                var activeAdminIdentity = string.IsNullOrWhiteSpace(username)
                    ? false
                    : await IsActiveAdminIdentityAsync(db, username);
                rows.Add(new EvidenceRow(
                    "Admin account precheck",
                    "Configured username resolves to an active Admin role without reading credentials or hashes",
                    activeAdminIdentity
                        ? "Confirmed by parameterized SELECT."
                        : "BLOCKED: username is absent or does not resolve to an active Admin account.",
                    activeAdminIdentity ? "PASS" : "BLOCKED"));

                if (!databaseConfirmed || !authPostsApproved
                    || string.IsNullOrWhiteSpace(username)
                    || string.IsNullOrWhiteSpace(password)
                    || !activeAdminIdentity)
                {
                    rows.Add(new EvidenceRow(
                        "Admin login and logout POSTs",
                        "Database confirmation and auth-POST approval; active Admin account and credentials supplied through environment",
                        $"BLOCKED: DB confirmation={databaseConfirmed}; auth-POST approval={authPostsApproved}; active Admin identity={activeAdminIdentity}; username present={!string.IsNullOrWhiteSpace(username)}; password present={!string.IsNullOrWhiteSpace(password)}.",
                        "BLOCKED"));
                    rows.Add(new EvidenceRow(
                        "PasswordHash write risk",
                        "Determine only by approved login execution; never emit the hash",
                        "BLOCKED: source allows a conditional PasswordHash update when PasswordHasher returns SuccessRehashNeeded.",
                        "BLOCKED"));
                    return "BLOCKED";
                }

                await Page.GetByLabel("Tên đăng nhập").FillAsync(username);
                await Page.GetByLabel("Mật khẩu").FillAsync(password);

                IResponse loginResponse;
                setAllowedPostPath("/Account/Login");
                try
                {
                    loginResponse = await Page.RunAndWaitForResponseAsync(
                        async () => await Page.GetByRole(
                                AriaRole.Button,
                                new PageGetByRoleOptions { Name = "Đăng nhập" })
                            .ClickAsync(),
                        response => IsPostTo(response, "/Account/Login"));
                }
                finally
                {
                    setAllowedPostPath(null);
                }

                var authCookie = (await Context.CookiesAsync(BaseUrl))
                    .SingleOrDefault(cookie => cookie.Name == "RetailFlow.Auth");
                var loginEstablishedSession =
                    loginResponse.Status is >= 300 and < 400
                    && authCookie != null;
                try
                {
                    Assert.Equal(302, loginResponse.Status);
                    var loginRedirectPath = new Uri(Page.Url).AbsolutePath;
                    Assert.True(
                        loginRedirectPath.Equals("/", StringComparison.OrdinalIgnoreCase)
                        || loginRedirectPath.Equals(
                            "/Home/Index",
                            StringComparison.OrdinalIgnoreCase),
                        $"Successful login ended at unexpected path '{loginRedirectPath}'.");
                    Assert.NotNull(authCookie);
                    Assert.True(authCookie!.HttpOnly);
                    Assert.True(authCookie.Secure);
                    Assert.Equal(
                        "Admin",
                        (await Page.Locator(".user-details span").InnerTextAsync()).Trim());
                    rows.Add(new EvidenceRow(
                        "Admin login",
                        "Valid Admin redirects to Dashboard and receives Secure/HttpOnly auth cookie",
                        "HTTP 302 to Home/Index; Admin role claim shown; cookie flags verified without recording cookie value.",
                        "PASS"));

                    await AssertDashboardMatchesSnapshotAsync(snapshot, rows);
                    var dashboardScreenshot = await captureDashboardScreenshot("dashboard");
                    rows.Add(new EvidenceRow(
                        "Dashboard screenshot",
                        "Redacted authenticated Dashboard evidence",
                        dashboardScreenshot,
                        "PASS"));
                }
                finally
                {
                    if (loginEstablishedSession)
                    {
                        await Page.Locator("button[title='Tài khoản']").ClickAsync();
                        var logoutForm = Page.Locator("form[action*='/Account/Logout']");
                        Assert.Equal(1, await logoutForm.CountAsync());
                        Assert.Equal(1, await logoutForm.Locator(
                            "input[name='__RequestVerificationToken']").CountAsync());
                        setAllowedPostPath("/Account/Logout");
                        try
                        {
                            var logoutResponse = await Page.RunAndWaitForResponseAsync(
                                async () => await logoutForm.GetByRole(
                                        AriaRole.Button,
                                        new LocatorGetByRoleOptions { Name = "Đăng xuất" })
                                    .ClickAsync(),
                                response => IsPostTo(response, "/Account/Logout"));
                            Assert.Equal(302, logoutResponse.Status);
                        }
                        finally
                        {
                            setAllowedPostPath(null);
                        }

                        var remainingAuthCookie = (await Context.CookiesAsync(BaseUrl))
                            .SingleOrDefault(cookie => cookie.Name == "RetailFlow.Auth");
                        Assert.Null(remainingAuthCookie);
                        await NavigateProtectedRouteAsync("/Home/Index");
                        rows.Add(new EvidenceRow(
                            "Logout POST and session invalidation",
                            "Antiforgery-protected logout redirects to Login and clears the auth cookie",
                            "HTTP 302; RetailFlow.Auth absent; subsequent Dashboard GET redirected to Login.",
                            "PASS"));
                    }
                    else
                    {
                        rows.Add(new EvidenceRow(
                            "Logout POST and session invalidation",
                            "Logout only after successful login",
                            "BLOCKED: login did not establish an authenticated cookie; no logout POST attempted.",
                            "BLOCKED"));
                    }
                }

                if (!loginEstablishedSession)
                {
                    return "FAIL";
                }

                rows.Add(new EvidenceRow(
                    "Expected authentication POSTs",
                    "Exactly one login POST and one logout POST",
                    "Both endpoints were explicitly allow-listed only for their corresponding form submission.",
                    "PASS"));
                return "PASS";
            });
    }

    private async Task RunAuthIntegrationCaseAsync(
        string testCaseId,
        Func<List<EvidenceRow>, Action<string?>, Func<string, Task<string>>, Task<string>> scenario)
    {
        var rows = new List<EvidenceRow>();
        var observedPostPaths = new List<string>();
        var blockedPostPaths = new List<string>();
        var status = "FAIL";
        Exception? failure = null;
        string? allowedPostPath = null;
        Func<string, Task<string>> captureScreenshot = async label =>
            await CaptureScreenshotAsync(
                testCaseId,
                label,
                redactUserName: true);
        Func<IRoute, Task> authPostGate = async route =>
        {
            if (!route.Request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                await route.ContinueAsync();
                return;
            }

            var path = new Uri(route.Request.Url).AbsolutePath;
            var requestUri = new Uri(route.Request.Url);
            var expectedOrigin = new Uri(BaseUrl);
            if (requestUri.Authority.Equals(
                    expectedOrigin.Authority,
                    StringComparison.OrdinalIgnoreCase)
                && string.Equals(path, allowedPostPath, StringComparison.OrdinalIgnoreCase)
                && (path.Equals("/Account/Login", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/Account/Logout", StringComparison.OrdinalIgnoreCase)))
            {
                observedPostPaths.Add(path);
                await route.ContinueAsync();
                return;
            }

            blockedPostPaths.Add(path);
            await route.AbortAsync();
        };

        var routeInstalled = false;
        try
        {
            await Page.RouteAsync("**/*", authPostGate);
            routeInstalled = true;
            status = await scenario(rows, path => allowedPostPath = path, captureScreenshot);
            if (status == "FAIL")
            {
                throw new InvalidOperationException(
                    "The integrated authentication scenario reported FAIL.");
            }

            Assert.Empty(blockedPostPaths);
            if (status == "PASS")
            {
                Assert.Equal(
                    new[] { "/Account/Login", "/Account/Logout" },
                    observedPostPaths);
            }
        }
        catch (Exception exception)
        {
            status = "FAIL";
            failure = exception;
            rows.Add(new EvidenceRow(
                "Test execution",
                "Approved auth flow completes without unexpected requests",
                $"{exception.GetType().Name}: {exception.Message}",
                "FAIL"));
        }
        finally
        {
            if (routeInstalled)
            {
                await Page.UnrouteAsync("**/*", authPostGate);
            }

            rows.Add(new EvidenceRow(
                "Overall",
                "PASS only after approved login/dashboard/logout assertions; missing approval remains BLOCKED",
                status,
                status));
            try
            {
                await SaveEvidenceAsync(
                    testCaseId,
                    status,
                    rows,
                    blockedPostPaths,
                    failure,
                    observedPostPaths,
                    authPostFlow: true);
            }
            catch (Exception evidenceException)
            {
                failure ??= evidenceException;
                status = "FAIL";
                LogSafeObservation(
                    $"FAIL: evidence could not be saved ({evidenceException.GetType().Name}).");
            }
        }

        LogSafeObservation(
            $"{status}: {testCaseId}; approved POST requests={observedPostPaths.Count}; blocked POST requests={blockedPostPaths.Count}.");
        if (failure != null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private async Task RunCaseAsync(
        string testCaseId,
        Func<List<EvidenceRow>, Task<string>> scenario)
    {
        var rows = new List<EvidenceRow>();
        var blockedPostPaths = new List<string>();
        var status = "FAIL";
        Exception? failure = null;
        Func<IRoute, Task> postBlocker = async route =>
        {
            if (route.Request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                blockedPostPaths.Add(new Uri(route.Request.Url).AbsolutePath);
                await route.AbortAsync();
                return;
            }

            await route.ContinueAsync();
        };

        var routeInstalled = false;
        try
        {
            await Page.RouteAsync("**/*", postBlocker);
            routeInstalled = true;
            status = await scenario(rows);
            Assert.Empty(blockedPostPaths);
        }
        catch (Exception exception)
        {
            status = "FAIL";
            failure = exception;
            rows.Add(new EvidenceRow(
                "Test execution",
                "All applicable GET/SELECT assertions complete without an unexpected error",
                $"{exception.GetType().Name}: {exception.Message}",
                "FAIL"));
        }
        finally
        {
            if (routeInstalled)
            {
                await Page.UnrouteAsync("**/*", postBlocker);
            }

            rows.Add(new EvidenceRow(
                "Overall",
                "PASS only for verified checks; unsupported POST/authenticated behavior remains BLOCKED",
                status,
                status));

            try
            {
                await SaveEvidenceAsync(
                    testCaseId,
                    status,
                    rows,
                    blockedPostPaths,
                    failure);
            }
            catch (Exception evidenceException)
            {
                failure ??= evidenceException;
                status = "FAIL";
                LogSafeObservation(
                    $"FAIL: evidence could not be saved ({evidenceException.GetType().Name}).");
            }
        }

        LogSafeObservation(
            $"{status}: {testCaseId}; intercepted POST requests={blockedPostPaths.Count}.");
        if (failure != null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private async Task NavigateProtectedRouteAsync(string path)
    {
        var response = await Page.GotoAsync($"{BaseUrl}{path}");
        Assert.NotNull(response);
        Assert.Equal("GET", response!.Request.Method, ignoreCase: true);
        Assert.Equal(200, response.Status);

        var finalUri = new Uri(Page.Url);
        Assert.Equal("/Account/Login", finalUri.AbsolutePath);
        Assert.Equal(path, ReadQueryParameter(finalUri.Query, "ReturnUrl"));
        await Expect(Page.GetByLabel("Tên đăng nhập")).ToBeVisibleAsync();
        await Expect(Page.GetByLabel("Mật khẩu")).ToBeVisibleAsync();
    }

    private async Task<RetailFlowDBContext> OpenReadOnlyTestDatabaseAsync()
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
        var db = new RetailFlowDBContext(options);
        try
        {
            await db.Database.OpenConnectionAsync();
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText =
                "SELECT DB_NAME(), CONVERT(nvarchar(128), SERVERPROPERTY('MachineName'));";
            await using var reader = await command.ExecuteReaderAsync();
            await reader.ReadAsync();
            var actualDatabase = reader.GetString(0);
            var actualMachine = reader.IsDBNull(1) ? "" : reader.GetString(1);
            await reader.CloseAsync();

            var connection = db.Database.GetDbConnection();
            if (!string.Equals(
                    actualDatabase,
                    ExpectedDatabase,
                    StringComparison.OrdinalIgnoreCase)
                || !string.Equals(
                    connection.DataSource,
                    ExpectedServer,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"BLOCKED: EF Core preflight resolved database '{actualDatabase}' on data source '{connection.DataSource}', not the required test target.");
            }

            LogSafeObservation(
                $"EF Core preflight: DB_NAME()={actualDatabase}; DataSource={connection.DataSource}; server machine={actualMachine}.");
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private static async Task<DashboardSnapshot> ReadDashboardSnapshotAsync(
        RetailFlowDBContext db,
        DateTime today)
    {
        var tomorrow = today.AddDays(1);
        var monthStart = new DateTime(today.Year, today.Month, 1);
        var nextMonth = monthStart.AddMonths(1);
        var chartStart = today.AddDays(-6);

        const string summarySql = """
            SELECT
                COALESCE((SELECT SUM(TotalAmount) FROM dbo.Orders
                    WHERE Status = N'Completed' AND OrderDate >= @Today AND OrderDate < @Tomorrow), 0) AS TodayRevenue,
                (SELECT COUNT_BIG(*) FROM dbo.Orders
                    WHERE Status = N'Completed' AND OrderDate >= @Today AND OrderDate < @Tomorrow) AS TodayOrders,
                COALESCE((SELECT SUM(TotalAmount) FROM dbo.Orders
                    WHERE Status = N'Completed' AND OrderDate >= @MonthStart AND OrderDate < @NextMonth), 0) AS MonthRevenue,
                (SELECT COUNT_BIG(*) FROM dbo.Orders
                    WHERE Status = N'Completed' AND OrderDate >= @MonthStart AND OrderDate < @NextMonth) AS MonthOrders,
                (SELECT COUNT_BIG(*) FROM dbo.Products WHERE IsActive = 1) AS TotalProducts,
                (SELECT COUNT_BIG(*) FROM dbo.Customers) AS TotalCustomers,
                (SELECT COUNT_BIG(*) FROM dbo.Products p
                    WHERE p.IsActive = 1 AND p.MinStock > 0
                      AND COALESCE((SELECT SUM(ib.Quantity) FROM dbo.InventoryBalances ib
                          WHERE ib.ProductId = p.ProductId), 0) <= p.MinStock) AS LowStockProductCount;
            """;

        await using var summaryCommand = CreateCommand(
            db,
            summarySql,
            ("@Today", DbType.Date, today),
            ("@Tomorrow", DbType.Date, tomorrow),
            ("@MonthStart", DbType.Date, monthStart),
            ("@NextMonth", DbType.Date, nextMonth));
        await using var summaryReader = await summaryCommand.ExecuteReaderAsync();
        await summaryReader.ReadAsync();
        var todayRevenue = summaryReader.GetDecimal(0);
        var todayOrders = checked((int)summaryReader.GetInt64(1));
        var monthRevenue = summaryReader.GetDecimal(2);
        var monthOrders = checked((int)summaryReader.GetInt64(3));
        var totalProducts = checked((int)summaryReader.GetInt64(4));
        var totalCustomers = checked((int)summaryReader.GetInt64(5));
        var lowStockCount = checked((int)summaryReader.GetInt64(6));
        await summaryReader.CloseAsync();

        const string dailySql = """
            SELECT CONVERT(date, OrderDate) AS SalesDay, SUM(TotalAmount) AS Revenue
            FROM dbo.Orders
            WHERE Status = N'Completed' AND OrderDate >= @ChartStart AND OrderDate < @Tomorrow
            GROUP BY CONVERT(date, OrderDate)
            ORDER BY CONVERT(date, OrderDate);
            """;
        await using var dailyCommand = CreateCommand(
            db,
            dailySql,
            ("@ChartStart", DbType.Date, chartStart),
            ("@Tomorrow", DbType.Date, tomorrow));
        var dailyValues = new Dictionary<DateTime, decimal>();
        await using (var dailyReader = await dailyCommand.ExecuteReaderAsync())
        {
            while (await dailyReader.ReadAsync())
            {
                dailyValues.Add(
                    dailyReader.GetDateTime(0).Date,
                    dailyReader.GetDecimal(1));
            }
        }

        var dailyRevenue = Enumerable.Range(0, 7)
            .Select(offset =>
            {
                var date = chartStart.AddDays(offset);
                return new DailyRevenue(date, dailyValues.GetValueOrDefault(date));
            })
            .ToArray();

        const string topProductsSql = """
            SELECT TOP (5) p.ProductCode,
                   SUM(od.Quantity) AS QuantitySold,
                   SUM(od.LineTotal) AS Revenue
            FROM dbo.OrderDetails od
            JOIN dbo.Orders o ON o.OrderId = od.OrderId
            JOIN dbo.Products p ON p.ProductId = od.ProductId
            WHERE o.Status = N'Completed'
            GROUP BY p.ProductCode
            ORDER BY SUM(od.Quantity) DESC;
            """;
        var topProducts = new List<TopProduct>();
        await using (var topCommand = db.Database.GetDbConnection().CreateCommand())
        {
            topCommand.CommandText = topProductsSql;
            await using var topReader = await topCommand.ExecuteReaderAsync();
            while (await topReader.ReadAsync())
            {
                topProducts.Add(new TopProduct(
                    topReader.GetString(0),
                    topReader.GetDecimal(1),
                    topReader.GetDecimal(2)));
            }
        }

        const string lowStockSql = """
            SELECT TOP (8) p.ProductCode,
                   COALESCE((SELECT SUM(ib.Quantity) FROM dbo.InventoryBalances ib
                       WHERE ib.ProductId = p.ProductId), 0) AS CurrentStock,
                   p.MinStock
            FROM dbo.Products p
            WHERE p.IsActive = 1 AND p.MinStock > 0
              AND COALESCE((SELECT SUM(ib.Quantity) FROM dbo.InventoryBalances ib
                  WHERE ib.ProductId = p.ProductId), 0) <= p.MinStock
            ORDER BY COALESCE((SELECT SUM(ib.Quantity) FROM dbo.InventoryBalances ib
                WHERE ib.ProductId = p.ProductId), 0);
            """;
        var lowStockProducts = new List<LowStockProduct>();
        await using (var stockCommand = db.Database.GetDbConnection().CreateCommand())
        {
            stockCommand.CommandText = lowStockSql;
            await using var stockReader = await stockCommand.ExecuteReaderAsync();
            while (await stockReader.ReadAsync())
            {
                lowStockProducts.Add(new LowStockProduct(
                    stockReader.GetString(0),
                    stockReader.GetDecimal(1),
                    stockReader.GetDecimal(2)));
            }
        }

        return new DashboardSnapshot(
            todayRevenue,
            todayOrders,
            monthRevenue,
            monthOrders,
            totalProducts,
            totalCustomers,
            lowStockCount,
            dailyRevenue,
            topProducts,
            lowStockProducts);
    }

    private static async Task<IReadOnlyList<RolePopulation>> ReadRolePopulationAsync(
        RetailFlowDBContext db)
    {
        const string sql = """
            SELECT r.RoleName,
                   COUNT_BIG(u.UserId) AS TotalUsers,
                   COALESCE(SUM(CASE WHEN u.IsActive = 1 THEN CONVERT(bigint, 1) ELSE CONVERT(bigint, 0) END), 0) AS ActiveUsers
            FROM dbo.Roles r
            LEFT JOIN dbo.Users u ON u.RoleId = r.RoleId
            GROUP BY r.RoleName
            ORDER BY r.RoleName;
            """;
        var roles = new List<RolePopulation>();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            roles.Add(new RolePopulation(
                reader.GetString(0),
                checked((int)reader.GetInt64(1)),
                checked((int)reader.GetInt64(2))));
        }

        return roles;
    }

    private static async Task<bool> IsActiveAdminIdentityAsync(
        RetailFlowDBContext db,
        string username)
    {
        const string sql = """
            SELECT COUNT_BIG(*)
            FROM dbo.Users u
            JOIN dbo.Roles r ON r.RoleId = u.RoleId
            WHERE u.Username = @Username
              AND u.IsActive = 1
              AND r.RoleName = N'Admin';
            """;
        await using var command = CreateCommand(
            db,
            sql,
            ("@Username", DbType.String, username));
        var result = await command.ExecuteScalarAsync();
        return result != null
            && result != DBNull.Value
            && Convert.ToInt64(result, CultureInfo.InvariantCulture) == 1;
    }

    private static DbCommand CreateCommand(
        RetailFlowDBContext db,
        string sql,
        params (string Name, DbType Type, object Value)[] parameters)
    {
        var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        foreach (var parameter in parameters)
        {
            var dbParameter = command.CreateParameter();
            dbParameter.ParameterName = parameter.Name;
            dbParameter.DbType = parameter.Type;
            dbParameter.Value = parameter.Value;
            command.Parameters.Add(dbParameter);
        }

        return command;
    }

    private async Task AssertDashboardMatchesSnapshotAsync(
        DashboardSnapshot expected,
        List<EvidenceRow> rows)
    {
        await Expect(Page.GetByRole(
                AriaRole.Heading,
                new PageGetByRoleOptions { Name = "Dashboard", Exact = true }))
            .ToBeVisibleAsync();

        await AssertDashboardKpiAsync(
            "Doanh thu hôm nay",
            expected.TodayRevenue,
            rows);
        await AssertDashboardKpiAsync(
            "Doanh thu tháng này",
            expected.MonthRevenue,
            rows);
        await AssertDashboardKpiAsync(
            "Tổng sản phẩm",
            expected.TotalProducts,
            rows);
        await AssertDashboardKpiAsync(
            "Tổng khách hàng",
            expected.TotalCustomers,
            rows);
        await AssertDashboardOrderCountAsync(
            "Doanh thu hôm nay",
            expected.TodayOrders,
            rows);
        await AssertDashboardOrderCountAsync(
            "Doanh thu tháng này",
            expected.MonthOrders,
            rows);

        var lowStockHeading = Page.GetByRole(
            AriaRole.Heading,
            new PageGetByRoleOptions { Name = "Tình trạng tồn kho", Exact = true });
        var lowStockCard = lowStockHeading.Locator(
            "xpath=ancestor::div[contains(concat(' ', normalize-space(@class), ' '), ' card ')][1]");
        Assert.Equal(1, await lowStockCard.CountAsync());
        var lowStockKpi = lowStockCard.Locator("h1");
        Assert.Equal(1, await lowStockKpi.CountAsync());
        var lowStockCount = ParseDisplayedInteger(
            await lowStockKpi.InnerTextAsync());
        Assert.Equal(expected.LowStockProductCount, lowStockCount);
        rows.Add(new EvidenceRow(
            "Low-stock KPI",
            expected.LowStockProductCount.ToString(CultureInfo.InvariantCulture),
            lowStockCount.ToString(CultureInfo.InvariantCulture),
            "PASS"));

        await AssertDashboardChartAsync(expected, rows);
        await AssertDashboardTopProductsAsync(expected.TopProducts, rows);
        await AssertDashboardLowStockRowsAsync(expected, lowStockCard, rows);
    }

    private async Task AssertDashboardKpiAsync(
        string label,
        decimal expected,
        List<EvidenceRow> rows)
    {
        var card = await FindDashboardKpiCardAsync(label);
        var actualText = await card.Locator("h4").InnerTextAsync();
        var actual = ParseDisplayedInteger(actualText);
        var expectedRounded = RoundForDashboard(expected);
        Assert.Equal(expectedRounded, actual);
        rows.Add(new EvidenceRow(
            $"Dashboard KPI {label}",
            expectedRounded.ToString(CultureInfo.InvariantCulture),
            actual.ToString(CultureInfo.InvariantCulture),
            "PASS"));
    }

    private async Task AssertDashboardOrderCountAsync(
        string revenueLabel,
        int expected,
        List<EvidenceRow> rows)
    {
        var card = await FindDashboardKpiCardAsync(revenueLabel);
        var actualText = await card.Locator("small").InnerTextAsync();
        var actual = ParseDisplayedInteger(actualText);
        Assert.Equal(expected, actual);
        rows.Add(new EvidenceRow(
            $"Completed order count for {revenueLabel}",
            expected.ToString(CultureInfo.InvariantCulture),
            actual.ToString(CultureInfo.InvariantCulture),
            "PASS"));
    }

    private async Task<ILocator> FindDashboardKpiCardAsync(string label)
    {
        var cards = Page.Locator(".row.g-3.mb-4 .card");
        var matchingCards = new List<ILocator>();
        var count = await cards.CountAsync();
        for (var index = 0; index < count; index++)
        {
            var card = cards.Nth(index);
            var labels = await card
                .Locator(".card-body p.text-muted.mb-1")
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
                $"Dashboard KPI locator diagnostic: expected one card labeled '{label}', found {matchingCards.Count}.");
        }

        return matchingCards[0];
    }

    private async Task AssertDashboardChartAsync(
        DashboardSnapshot expected,
        List<EvidenceRow> rows)
    {
        var chart = await Page.EvaluateAsync<JsonElement>(
            """
            () => {
                const instance = Chart.getChart('revenueChart');
                if (!instance) {
                    throw new Error('Chart.js has no instance for #revenueChart');
                }
                return {
                    labels: instance.data.labels,
                    values: instance.data.datasets[0].data
                };
            }
            """);
        var actualLabels = chart.GetProperty("labels")
            .EnumerateArray()
            .Select(item => item.GetString() ?? "")
            .ToArray();
        var actualValues = chart.GetProperty("values")
            .EnumerateArray()
            .Select(item => item.GetDecimal())
            .ToArray();
        var expectedLabels = expected.DailyRevenue
            .Select(item => item.Date.ToString("dd/MM", CultureInfo.InvariantCulture))
            .ToArray();
        var expectedValues = expected.DailyRevenue
            .Select(item => item.Revenue)
            .ToArray();
        Assert.Equal(expectedLabels, actualLabels);
        Assert.Equal(expectedValues, actualValues);
        rows.Add(new EvidenceRow(
            "Seven-day chart",
            string.Join(
                " | ",
                expectedLabels.Zip(expectedValues, (label, value) =>
                    $"{label}={FormatMoney(value)}")),
            string.Join(
                " | ",
                actualLabels.Zip(actualValues, (label, value) =>
                    $"{label}={FormatMoney(value)}")),
            "PASS"));
    }

    private async Task AssertDashboardTopProductsAsync(
        IReadOnlyList<TopProduct> expected,
        List<EvidenceRow> rows)
    {
        var heading = Page.GetByRole(
            AriaRole.Heading,
            new PageGetByRoleOptions { Name = "Top 5 sản phẩm bán chạy", Exact = true });
        var card = heading.Locator(
            "xpath=ancestor::div[contains(concat(' ', normalize-space(@class), ' '), ' card ')][1]");
        Assert.Equal(1, await card.CountAsync());
        var tableRows = card.Locator("table tbody tr");
        var actual = new List<DashboardProductDisplay>();
        var count = await tableRows.CountAsync();
        for (var index = 0; index < count; index++)
        {
            var row = tableRows.Nth(index);
            var code = NormalizeText(await row.Locator("small.text-muted").InnerTextAsync());
            if (code.Length == 0)
            {
                continue;
            }

            var cells = row.Locator("td");
            actual.Add(new DashboardProductDisplay(
                code,
                ParseDisplayedInteger(await cells.Nth(1).InnerTextAsync()),
                ParseDisplayedInteger(await cells.Nth(2).InnerTextAsync())));
        }

        var expectedDisplay = expected
            .Select(item => new DashboardProductDisplay(
                item.ProductCode,
                RoundForDashboard(item.QuantitySold),
                RoundForDashboard(item.Revenue)))
            .OrderBy(item => item.ProductCode, StringComparer.Ordinal)
            .ToArray();
        var actualDisplay = actual
            .OrderBy(item => item.ProductCode, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expectedDisplay, actualDisplay);
        rows.Add(new EvidenceRow(
            "Top 5 products",
            string.Join(" | ", expectedDisplay.Select(FormatProductDisplay)),
            string.Join(" | ", actualDisplay.Select(FormatProductDisplay)),
            "PASS"));
    }

    private async Task AssertDashboardLowStockRowsAsync(
        DashboardSnapshot expected,
        ILocator lowStockCard,
        List<EvidenceRow> rows)
    {
        var tableRows = lowStockCard.Locator("table tbody tr");
        var actual = new List<LowStockDisplay>();
        var count = await tableRows.CountAsync();
        for (var index = 0; index < count; index++)
        {
            var row = tableRows.Nth(index);
            var code = NormalizeText(await row.Locator("small.text-muted").InnerTextAsync());
            if (code.Length == 0)
            {
                continue;
            }

            var cells = row.Locator("td");
            actual.Add(new LowStockDisplay(
                code,
                ParseDisplayedInteger(await cells.Nth(1).InnerTextAsync()),
                ParseDisplayedInteger(await cells.Nth(2).InnerTextAsync())));
        }

        var expectedDisplay = expected.LowStockProducts
            .Select(item => new LowStockDisplay(
                item.ProductCode,
                RoundForDashboard(item.CurrentStock),
                RoundForDashboard(item.MinStock)))
            .OrderBy(item => item.ProductCode, StringComparer.Ordinal)
            .ToArray();
        var actualDisplay = actual
            .OrderBy(item => item.ProductCode, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expectedDisplay, actualDisplay);
        rows.Add(new EvidenceRow(
            "Low-stock product rows",
            string.Join(" | ", expectedDisplay.Select(FormatLowStockDisplay)),
            string.Join(" | ", actualDisplay.Select(FormatLowStockDisplay)),
            "PASS"));
    }

    private async Task<string> CaptureScreenshotAsync(
        string testCaseId,
        string label,
        bool redactUserName)
    {
        var directory = Path.Combine(FindRepositoryRoot(), "TestResults", "Playwright");
        Directory.CreateDirectory(directory);
        var fileName = $"{testCaseId}-{label}-{RunId}.png";
        IElementHandle? redactionStyle = null;
        try
        {
            if (redactUserName)
            {
                redactionStyle = await Page.AddStyleTagAsync(
                    new PageAddStyleTagOptions
                    {
                        Content = ".user-details strong { visibility: hidden !important; }"
                    });
            }

            await Page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = Path.Combine(directory, fileName),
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

    private async Task SaveEvidenceAsync(
        string testCaseId,
        string status,
        IReadOnlyCollection<EvidenceRow> rows,
        IReadOnlyCollection<string> blockedPostPaths,
        Exception? failure,
        IReadOnlyCollection<string>? sentPostPaths = null,
        bool authPostFlow = false)
    {
        var directory = Path.Combine(FindRepositoryRoot(), "TestResults", "Playwright");
        Directory.CreateDirectory(directory);
        var screenshotName = $"{testCaseId}-{RunId}.png";
        var screenshotPath = Path.Combine(directory, screenshotName);
        await Page.ScreenshotAsync(new PageScreenshotOptions
        {
            Path = screenshotPath,
            FullPage = true
        });

        var error = failure == null
            ? ""
            : $"{failure.GetType().Name}: {failure.Message}";
        var logName = $"{testCaseId}-{RunId}.txt";
        var log = new List<string>
        {
            $"TestCaseId: {testCaseId}",
            $"Status: {status}",
            authPostFlow
                ? "Browser: only explicitly gated Account/Login and Account/Logout form POSTs may proceed; all other POSTs are intercepted."
                : "Browser: GET requests only; POST requests are intercepted and aborted.",
            authPostFlow
                ? "Database: EF Core preflight and SELECTs; a successful login may conditionally UPDATE only the existing user's PasswordHash if rehash is required."
                : "Database: EF Core preflight and SELECT statements only.",
            $"Approved auth POST paths observed: {string.Join(", ", sentPostPaths ?? Array.Empty<string>())}",
            $"Intercepted POST count: {blockedPostPaths.Count}",
            $"Error: {error}",
            $"Screenshot: {screenshotName}"
        };
        log.AddRange(rows.Select(row =>
            $"{row.Status}: {row.Check}; expected={row.Expected}; actual={row.Actual}"));
        await File.WriteAllTextAsync(
            Path.Combine(directory, logName),
            string.Join(Environment.NewLine, log),
            new UTF8Encoding(false));

        var csvName = $"{testCaseId}-{RunId}.csv";
        var csvLines = new List<string>
        {
            "TestCaseId,Check,Expected,Actual,Status,Error,Screenshot"
        };
        csvLines.AddRange(rows.Select(row => ToCsvLine(
            testCaseId,
            row,
            error,
            screenshotName)));
        await File.WriteAllTextAsync(
            Path.Combine(directory, csvName),
            string.Join(Environment.NewLine, csvLines),
            new UTF8Encoding(false));

        await AggregateReportLock.WaitAsync();
        try
        {
            var aggregatePath = Path.Combine(
                directory,
                $"RetailFlow-Dashboard-Auth-Role-{RunId}.csv");
            if (!File.Exists(aggregatePath))
            {
                await File.WriteAllTextAsync(
                    aggregatePath,
                    "TestCaseId,Check,Expected,Actual,Status,Error,Screenshot"
                    + Environment.NewLine,
                    new UTF8Encoding(false));
            }

            await File.AppendAllLinesAsync(
                aggregatePath,
                rows.Select(row => ToCsvLine(
                    testCaseId,
                    row,
                    error,
                    screenshotName)),
                new UTF8Encoding(false));
        }
        finally
        {
            AggregateReportLock.Release();
        }
    }

    private static string ToCsvLine(
        string testCaseId,
        EvidenceRow row,
        string error,
        string screenshotName)
    {
        return string.Join(
            ",",
            EscapeCsv(testCaseId),
            EscapeCsv(row.Check),
            EscapeCsv(row.Expected),
            EscapeCsv(row.Actual),
            EscapeCsv(row.Status),
            EscapeCsv(error),
            EscapeCsv(screenshotName));
    }

    private static string EscapeCsv(string value)
    {
        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static string ReadQueryParameter(string query, string name)
    {
        foreach (var segment in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = segment.Split('=', 2);
            var key = Uri.UnescapeDataString(pair[0].Replace("+", " ", StringComparison.Ordinal));
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Length == 1
                    ? ""
                    : Uri.UnescapeDataString(pair[1].Replace("+", " ", StringComparison.Ordinal));
            }
        }

        return "";
    }

    private static string FormatMoney(decimal value) =>
        value.ToString("F2", CultureInfo.InvariantCulture);

    private static string FormatNumber(decimal value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);

    private static bool HasExactEnvironmentValue(string name, string expected) =>
        string.Equals(
            Environment.GetEnvironmentVariable(name),
            expected,
            StringComparison.OrdinalIgnoreCase);

    private static bool IsPostTo(IResponse response, string path) =>
        response.Request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase)
        && new Uri(response.Url).AbsolutePath.Equals(
            path,
            StringComparison.OrdinalIgnoreCase);

    private static string NormalizeText(string value) =>
        string.Join(
            " ",
            value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static long ParseDisplayedInteger(string value)
    {
        var digits = new string(value
            .Where(character => char.IsDigit(character) || character == '-')
            .ToArray());
        if (!long.TryParse(
                digits,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var parsed))
        {
            throw new InvalidOperationException(
                $"Dashboard display diagnostic: could not parse an integer from '{value}'.");
        }

        return parsed;
    }

    private static long RoundForDashboard(decimal value) =>
        checked((long)decimal.Round(value, 0, MidpointRounding.ToEven));

    private static string FormatProductDisplay(DashboardProductDisplay item) =>
        $"{item.ProductCode}: qty={item.QuantitySold}; revenue={item.Revenue}";

    private static string FormatLowStockDisplay(LowStockDisplay item) =>
        $"{item.ProductCode}: stock={item.CurrentStock}; min={item.MinStock}";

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
                "Could not locate web.slnx for read-only evidence output.");
    }

    private sealed record EvidenceRow(
        string Check,
        string Expected,
        string Actual,
        string Status);

    private sealed record DashboardSnapshot(
        decimal TodayRevenue,
        int TodayOrders,
        decimal MonthRevenue,
        int MonthOrders,
        int TotalProducts,
        int TotalCustomers,
        int LowStockProductCount,
        IReadOnlyList<DailyRevenue> DailyRevenue,
        IReadOnlyList<TopProduct> TopProducts,
        IReadOnlyList<LowStockProduct> LowStockProducts);

    private sealed record DailyRevenue(DateTime Date, decimal Revenue);

    private sealed record TopProduct(
        string ProductCode,
        decimal QuantitySold,
        decimal Revenue);

    private sealed record LowStockProduct(
        string ProductCode,
        decimal CurrentStock,
        decimal MinStock);

    private sealed record RolePopulation(
        string RoleName,
        int TotalUsers,
        int ActiveUsers);

    private sealed record DashboardProductDisplay(
        string ProductCode,
        long QuantitySold,
        long Revenue);

    private sealed record LowStockDisplay(
        string ProductCode,
        long CurrentStock,
        long MinStock);
}
