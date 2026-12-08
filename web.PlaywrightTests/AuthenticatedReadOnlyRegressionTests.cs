using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Playwright;
using web.Models.Entities;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace web.PlaywrightTests;

public sealed class AuthenticatedReadOnlyRegressionTests(
    ITestOutputHelper output) : RetailFlowPageTest(output)
{
    private const string ExpectedDatabase = "RetailFlowDB_Test";
    private const string ExpectedDataSource = "localhost";
    private const string AuthCookieName = "RetailFlow.Auth";
    private const string IntegratedPostApprovalVariable =
        "RETAILFLOW_AUTH_REGRESSION_POSTS_APPROVED";
    private const string RehashApprovalVariable =
        "RETAILFLOW_PASSWORDHASH_REHASH_APPROVED";
    private static readonly string RunId =
        $"{DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)}-{Guid.NewGuid():N}";

    [Fact]
    [Trait("Category", "RequiresSeparateIntegratedAuthPostApproval")]
    [Trait("TestCaseId", "TC-AUTH-REG-INT-001")]
    public async Task Admin_session_matches_independent_SQL_for_dashboard_rfm_analytics_inventory_and_logout()
    {
        var rows = new List<EvidenceRow>();
        var runState = new IntegratedRegressionRunState();
        var observedPostPaths = new List<string>();
        var blockedPostPaths = new List<string>();
        var blockedReason = string.Empty;
        Exception? failure = null;
        Exception? primaryFailure = null;
        RetailFlowDBContext? db = null;
        string? allowedPostPath = null;
        var routeInstalled = false;
        var loginEstablished = false;
        var cleanupStatus = "NOT_REQUIRED";

        Func<IRoute, Task> postGate = async route =>
        {
            if (!route.Request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            {
                await route.ContinueAsync();
                return;
            }

            var requestUri = new Uri(route.Request.Url);
            var expectedOrigin = new Uri(BaseUrl);
            var path = requestUri.AbsolutePath;
            var isApprovedPath =
                requestUri.Scheme.Equals(expectedOrigin.Scheme, StringComparison.OrdinalIgnoreCase)
                && requestUri.Authority.Equals(expectedOrigin.Authority, StringComparison.OrdinalIgnoreCase)
                && string.Equals(path, allowedPostPath, StringComparison.OrdinalIgnoreCase)
                && (path.Equals("/Account/Login", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/Account/Logout", StringComparison.OrdinalIgnoreCase))
                && !observedPostPaths.Contains(path, StringComparer.OrdinalIgnoreCase);

            if (isApprovedPath)
            {
                observedPostPaths.Add(path);
                if (path.Equals("/Account/Login", StringComparison.OrdinalIgnoreCase))
                {
                    runState.MarkLoginPostObserved();
                }
                else if (path.Equals("/Account/Logout", StringComparison.OrdinalIgnoreCase))
                {
                    runState.MarkLogoutPostObserved();
                }

                await route.ContinueAsync();
                return;
            }

            blockedPostPaths.Add(path);
            await route.AbortAsync();
        };

        try
        {
            var baseUri = ValidateBaseUrl();
            db = await OpenConfirmedTestDatabaseAsync();
            rows.Add(new EvidenceRow(
                "TC-AUTH-REG-001",
                "EF preflight",
                "DB_NAME()=RetailFlowDB_Test; DataSource=localhost; HTTPS localhost:7202",
                $"DB_NAME()={ExpectedDatabase}; DataSource={ExpectedDataSource}; {baseUri.Scheme}://{baseUri.Authority}",
                "PASS",
                "",
                ""));

            await Page.RouteAsync("**/*", postGate);
            routeInstalled = true;

            var loginGet = await Page.GotoAsync($"{BaseUrl}/Account/Login");
            Assert.NotNull(loginGet);
            Assert.Equal("GET", loginGet!.Request.Method, ignoreCase: true);
            Assert.Equal(200, loginGet.Status);
            var loginForm = Page.Locator("form");
            Assert.Equal(1, await loginForm.CountAsync());
            Assert.Equal(
                1,
                await loginForm.Locator("input[name='__RequestVerificationToken']").CountAsync());
            var loginScreenshot = await CaptureScreenshotAsync("login-form");
            var usernameInput = loginForm.Locator("input[name='Username']");
            var passwordInput = loginForm.Locator("input[name='Password']");
            Assert.Equal(1, await usernameInput.CountAsync());
            Assert.Equal(1, await passwordInput.CountAsync());
            Assert.True(await usernameInput.IsVisibleAsync());
            Assert.True(await usernameInput.IsEditableAsync());
            Assert.True(await passwordInput.IsVisibleAsync());
            Assert.True(await passwordInput.IsEditableAsync());

            var username = Environment.GetEnvironmentVariable("RETAILFLOW_ADMIN_USERNAME");
            var password = Environment.GetEnvironmentVariable("RETAILFLOW_ADMIN_PASSWORD");
            var dbConfirmed = HasExactEnvironmentValue(
                "RETAILFLOW_DB_CONFIRMED",
                ExpectedDatabase);
            var postsApproved = HasExactEnvironmentValue(
                IntegratedPostApprovalVariable,
                ExpectedDatabase);
            var rehashApproved = HasExactEnvironmentValue(
                RehashApprovalVariable,
                ExpectedDatabase);

            if (!dbConfirmed
                || !postsApproved
                || !rehashApproved
                || string.IsNullOrWhiteSpace(username)
                || string.IsNullOrWhiteSpace(password))
            {
                blockedReason =
                    "BLOCKED: required database confirmation, separate POST approval, PasswordHash rehash approval, or Admin credentials are absent.";
                rows.Add(new EvidenceRow(
                    "TC-AUTH-LOGIN-REG-001",
                    "Login GET and approval gates",
                    "GET Login=200 with antiforgery token; all approval gates and credentials must be present before POST",
                    $"GET Login=200; antiforgery token present; DB gate={dbConfirmed}; POST gate={postsApproved}; rehash gate={rehashApproved}; Admin credentials present={!string.IsNullOrWhiteSpace(username) && !string.IsNullOrWhiteSpace(password)}",
                    "BLOCKED",
                    "No POST was sent.",
                    loginScreenshot));
                runState.MarkNotRunGroupsBlocked(
                    "Login POST was not approved or required configuration was absent.");
            }
            else
            {
                var activeAdmin = await IsActiveAdminAsync(db, username!);
                if (!activeAdmin)
                {
                    blockedReason =
                        "BLOCKED: configured Admin identity did not match one active Admin account in the confirmed test database.";
                    rows.Add(new EvidenceRow(
                        "TC-AUTH-LOGIN-REG-001",
                        "Active Admin precheck",
                        "One active Admin account matched by parameterized SELECT",
                        "No matching active Admin identity; identity value omitted.",
                        "BLOCKED",
                        "No POST was sent.",
                        loginScreenshot));
                    runState.MarkNotRunGroupsBlocked("Active Admin precheck did not pass.");
                }
                else
                {
                    var passwordHashBefore = await ReadAdminPasswordHashAsync(db, username!);
                    if (string.IsNullOrWhiteSpace(passwordHashBefore))
                    {
                        blockedReason =
                            "BLOCKED: the active Admin account has no usable password hash.";
                        rows.Add(new EvidenceRow(
                            "TC-AUTH-LOGIN-REG-001",
                            "Password hash precheck",
                            "Non-empty PasswordHash exists",
                            "No usable hash; hash value omitted.",
                            "BLOCKED",
                            "No POST was sent.",
                            loginScreenshot));
                        runState.MarkNotRunGroupsBlocked("Password hash precheck did not pass.");
                    }
                    else
                    {
                        var loginResult = await PostLoginAsync(
                            username!,
                            password!,
                            path => allowedPostPath = path);
                        loginEstablished = loginResult.AuthCookie != null;

                        if (!loginEstablished)
                        {
                            rows.Add(new EvidenceRow(
                                "TC-AUTH-LOGIN-REG-001",
                                "Admin login and cookie",
                                "POST /Account/Login returns 302 and sets RetailFlow.Auth",
                                $"POST response HTTP {loginResult.Status}; authenticated cookie absent; cookie value omitted.",
                                "FAIL",
                                "Authentication did not establish a session.",
                                loginScreenshot));
                            failure = new InvalidOperationException(
                                "Admin login did not establish the approved authenticated session.");
                            primaryFailure = failure;
                            runState.MarkNotRunGroupsBlocked(
                                "Authenticated session was not established.");
                        }
                        else
                        {
                            Assert.Equal(302, loginResult.Status);
                            var finalPath = new Uri(Page.Url).AbsolutePath;
                            Assert.True(
                                finalPath.Equals("/", StringComparison.OrdinalIgnoreCase)
                                || finalPath.Equals("/Home/Index", StringComparison.OrdinalIgnoreCase),
                                "Successful Admin login did not redirect to Dashboard.");
                            Assert.True(loginResult.AuthCookie!.HttpOnly);
                            Assert.True(loginResult.AuthCookie.Secure);
                            Assert.Equal(
                                "Admin",
                                NormalizeText(await Page.Locator(".user-details span").InnerTextAsync()));

                            var passwordHashAfter = await ReadAdminPasswordHashAsync(db, username!);
                            var rehashObserved = !string.Equals(
                                passwordHashBefore,
                                passwordHashAfter,
                                StringComparison.Ordinal);
                            rows.Add(new EvidenceRow(
                                "TC-AUTH-LOGIN-REG-001",
                                "Admin login, antiforgery, cookie and rehash observation",
                                "HTTP 302 to Dashboard; Secure/HttpOnly cookie; hash comparison only in memory",
                                $"HTTP 302; Admin role verified; Secure/HttpOnly cookie present; PasswordHash changed={rehashObserved}; hash and cookie values omitted.",
                                "PASS",
                                "",
                                loginScreenshot));

                            var dashboardFailure = await RunFeatureGroupAsync(
                                "TC-DASH-REG-001",
                                "Dashboard",
                                "Independent SQL KPIs, 7-day chart, top 5 products and low-stock rows",
                                async () =>
                                {
                                    var snapshot = await ReadDashboardSnapshotAsync(db, DateTime.Today);
                                    return await AssertDashboardAsync(snapshot);
                                },
                                runState);
                            primaryFailure ??= dashboardFailure;
                            failure ??= dashboardFailure;

                            var rfmFailure = await RunFeatureGroupAsync(
                                "TC-RFM-REG-001",
                                "RFM",
                                "Independent Completed-order R/F/M scores, segments, no-order customer and segment filter",
                                async () =>
                                {
                                    var snapshot = await ReadRfmSnapshotAsync(db, DateTime.Today);
                                    return await AssertRfmAsync(snapshot);
                                },
                                runState);
                            primaryFailure ??= rfmFailure;
                            failure ??= rfmFailure;

                            var analyticsFailure = await RunFeatureGroupAsync(
                                "TC-ANA-REG-001",
                                "Analytics",
                                "Independent Completed revenue, daily totals, top products and store totals; cancelled and SalesDaily separated",
                                async () =>
                                {
                                    var fromDate = DateTime.Today.AddDays(-29);
                                    var toDate = DateTime.Today;
                                    var snapshot = await ReadAnalyticsSnapshotAsync(db, fromDate, toDate);
                                    return await AssertAnalyticsAsync(snapshot, fromDate, toDate);
                                },
                                runState);
                            primaryFailure ??= analyticsFailure;
                            failure ??= analyticsFailure;

                            var inventoryFailure = await RunFeatureGroupAsync(
                                "TC-INV-REG-001",
                                "Inventory",
                                "Independent product/quantity/low-stock totals and exact low-stock product-code set",
                                async () =>
                                {
                                    var snapshot = await ReadInventorySnapshotAsync(db);
                                    return await AssertInventoryAsync(snapshot);
                                },
                                runState);
                            primaryFailure ??= inventoryFailure;
                            failure ??= inventoryFailure;
                        }
                    }
                }
            }
        }
        catch (Exception exception)
        {
            if (exception.Message.StartsWith("BLOCKED:", StringComparison.OrdinalIgnoreCase))
            {
                blockedReason = exception.Message;
                if (!rows.Any(row => row.TestCaseId == "TC-AUTH-LOGIN-REG-001"))
                {
                    rows.Add(new EvidenceRow(
                        "TC-AUTH-LOGIN-REG-001",
                        "Login approval and session",
                        "Preflight, approval gates, credentials and active Admin identity must all pass",
                        "BLOCKED: prerequisite did not pass; no secret values recorded.",
                        "BLOCKED",
                        "No Login POST was sent.",
                        ""));
                }
                rows.Add(new EvidenceRow(
                    "TC-AUTH-REG-001",
                    "Preflight",
                    "Confirmed test target and complete safe prerequisites",
                    $"BLOCKED: {exception.GetType().Name}; details withheld.",
                    "BLOCKED",
                    "No POST was sent before preflight completed.",
                    ""));
                runState.MarkNotRunGroupsBlocked("Safe preflight did not pass.");
            }
            else
            {
                primaryFailure ??= exception;
                failure ??= exception;
                if (!rows.Any(row => row.TestCaseId == "TC-AUTH-LOGIN-REG-001"))
                {
                    rows.Add(new EvidenceRow(
                        "TC-AUTH-LOGIN-REG-001",
                        "Admin login",
                        "Approved Login POST establishes an Admin session",
                        $"FAIL: {exception.GetType().Name}; credential and cookie values omitted.",
                        "FAIL",
                        exception.GetType().Name,
                        ""));
                }
                rows.Add(new EvidenceRow(
                    "TC-AUTH-REG-001",
                    "Integrated execution",
                    "All approved steps complete without unexpected error",
                    $"FAIL: {exception.GetType().Name}; details withheld.",
                    "FAIL",
                    exception.GetType().Name,
                    ""));
                runState.MarkNotRunGroupsBlocked(
                    loginEstablished
                        ? "Execution stopped before this group ran."
                        : "An authenticated session was not established.");
            }
        }
        finally
        {
            if (runState.ShouldVerifyCleanup)
            {
                cleanupStatus = "VERIFYING";
                try
                {
                    var verification = await VerifyAuthenticatedSessionForCleanupAsync();
                    runState.SetCleanupVerification(
                        verification.Authenticated,
                        verification.LogoutForm != null);

                    if (!runState.CanSendLogout)
                    {
                        cleanupStatus = "CLEANUP_UNCONFIRMED";
                        AddCleanupUnconfirmedRow(
                            rows,
                            verification.Reason,
                            "");
                        if (failure == null)
                        {
                            blockedReason =
                                "BLOCKED: CLEANUP_UNCONFIRMED; no Logout POST was sent because the authenticated session and fresh antiforgery form could not both be verified.";
                        }
                    }
                    else
                    {
                        cleanupStatus = "VERIFIED_READY";
                        try
                        {
                            allowedPostPath = "/Account/Logout";
                            IResponse logoutResponse;
                            try
                            {
                                logoutResponse = await Page.RunAndWaitForResponseAsync(
                                    async () => await verification.LogoutForm!
                                        .GetByRole(
                                            AriaRole.Button,
                                            new LocatorGetByRoleOptions { Name = "Đăng xuất" })
                                        .ClickAsync(),
                                    response => IsPostTo(response, "/Account/Logout"));
                            }
                            finally
                            {
                                allowedPostPath = null;
                            }

                            Assert.Equal(302, logoutResponse.Status);
                            var remainingCookie = (await Context.CookiesAsync(BaseUrl))
                                .SingleOrDefault(cookie => cookie.Name == AuthCookieName);
                            Assert.Null(remainingCookie);

                            var protectedResponse = await Page.GotoAsync($"{BaseUrl}/Home/Index");
                            Assert.NotNull(protectedResponse);
                            Assert.Equal(200, protectedResponse!.Status);
                            Assert.Equal("/Account/Login", new Uri(Page.Url).AbsolutePath);
                            Assert.Equal(
                                "/Home/Index",
                                ReadQueryParameter(new Uri(Page.Url).Query, "ReturnUrl"));
                            runState.MarkLogoutCompleted();
                            cleanupStatus = runState.CleanupStatus;
                            rows.Add(new EvidenceRow(
                                "TC-AUTH-LOGOUT-REG-001",
                                "Antiforgery logout, cookie removal and protected-route redirect",
                                "POST /Account/Logout returns 302; auth cookie removed; Home GET redirects to Login",
                                "HTTP 302; RetailFlow.Auth absent; GET /Home/Index redirected to Login with ReturnUrl.",
                                "PASS",
                                "",
                                await CaptureScreenshotAsync("logout-login-redirect")));
                        }
                        catch (Exception cleanupException)
                        {
                            runState.MarkLogoutFailed();
                            cleanupStatus = runState.CleanupStatus;
                            failure = IntegratedRegressionRunState.PreservePrimaryFailure(
                                failure,
                                cleanupException);
                            rows.Add(new EvidenceRow(
                                "TC-AUTH-LOGOUT-REG-001",
                                "Antiforgery logout and session invalidation",
                                "One approved Logout POST; cookie absent after response",
                                $"FAIL: {cleanupException.GetType().Name}; cookie value and response body omitted.",
                                "FAIL",
                                cleanupException.GetType().Name,
                                ""));
                        }
                    }
                }
                catch (Exception verificationException)
                {
                    allowedPostPath = null;
                    runState.SetCleanupVerification(false, false);
                    cleanupStatus = runState.CleanupStatus;
                    AddCleanupUnconfirmedRow(
                        rows,
                        $"Session or antiforgery verification threw {verificationException.GetType().Name}.",
                        "");
                    if (failure == null)
                    {
                        blockedReason =
                            "BLOCKED: CLEANUP_UNCONFIRMED; session verification failed, so no Logout POST was sent.";
                    }
                }
            }
            else if (!rows.Any(row => row.TestCaseId == "TC-AUTH-LOGOUT-REG-001"))
            {
                cleanupStatus = runState.CleanupStatus;
                rows.Add(new EvidenceRow(
                    "TC-AUTH-LOGOUT-REG-001",
                    "Logout",
                    "Logout only after an authenticated session exists",
                    "BLOCKED: no authenticated session; no Logout POST attempted.",
                    "BLOCKED",
                    "",
                    ""));
            }

            if (routeInstalled)
            {
                try
                {
                    await Page.UnrouteAsync("**/*", postGate);
                }
                catch (Exception teardownException)
                {
                    failure = IntegratedRegressionRunState.PreservePrimaryFailure(
                        failure,
                        teardownException);
                    rows.Add(new EvidenceRow(
                        "TC-AUTH-REG-001",
                        "Route-gate teardown",
                        "Remove request interceptor after scenario",
                        $"FAIL: {teardownException.GetType().Name}.",
                        "FAIL",
                        teardownException.GetType().Name,
                        ""));
                }
            }

            if (db != null)
            {
                try
                {
                    await db.DisposeAsync();
                }
                catch (Exception disposeException)
                {
                    failure = IntegratedRegressionRunState.PreservePrimaryFailure(
                        failure,
                        disposeException);
                    rows.Add(new EvidenceRow(
                        "TC-AUTH-REG-001",
                        "EF context disposal",
                        "Dispose the preflight context",
                        $"FAIL: {disposeException.GetType().Name}.",
                        "FAIL",
                        disposeException.GetType().Name,
                        ""));
                }
            }

            var validPostSequence = IntegratedRegressionRunState.IsAllowedPostSequence(
                observedPostPaths);
            if (blockedPostPaths.Count > 0 || !validPostSequence)
            {
                failure = IntegratedRegressionRunState.PreservePrimaryFailure(
                    failure,
                    new InvalidOperationException(
                        "Unexpected POST requests were intercepted by the route gate."));
                rows.Add(new EvidenceRow(
                    "TC-AUTH-REG-001",
                    "POST allowlist",
                    "At most one POST /Account/Login followed by at most one POST /Account/Logout",
                    $"Blocked unexpected POST count={blockedPostPaths.Count}; paths={string.Join("|", blockedPostPaths)}.",
                    "FAIL",
                    "",
                    ""));
            }
            else
            {
                rows.Add(new EvidenceRow(
                    "TC-AUTH-REG-001",
                    "POST allowlist",
                    "At most one POST /Account/Login followed by at most one POST /Account/Logout",
                    observedPostPaths.Count == 0
                        ? "No POST was sent."
                        : $"Only approved auth POST paths observed; count={observedPostPaths.Count}.",
                    "PASS",
                    "",
                    ""));
            }

            var evidenceRows = rows.Concat(runState.FeatureGroups.Select(group =>
                new EvidenceRow(
                    group.TestCaseId,
                    group.Group,
                    group.Expected,
                    group.Actual,
                    group.Status,
                    group.Error,
                    group.Screenshot))).ToArray();
            var overallStatus = evidenceRows.Any(row => row.Status == "FAIL")
                ? "FAIL"
                : evidenceRows.Any(row => row.Status == "BLOCKED")
                    ? "BLOCKED"
                    : "PASS";
            var attemptedPostPaths = observedPostPaths.Concat(blockedPostPaths).ToArray();
            var loginPostCount = attemptedPostPaths.Count(
                path => path.Equals("/Account/Login", StringComparison.OrdinalIgnoreCase));
            var logoutPostCount = attemptedPostPaths.Count(
                path => path.Equals("/Account/Logout", StringComparison.OrdinalIgnoreCase));
            rows.Add(new EvidenceRow(
                "TC-AUTH-REG-INT-001",
                "Overall",
                "All four authenticated data groups and login/logout checks PASS; no unexpected POST",
                $"Status={overallStatus}; Login POST count={loginPostCount}; Logout POST count={logoutPostCount}; blocked POST count={blockedPostPaths.Count}; secrets omitted.",
                overallStatus,
                "",
                ""));

            try
            {
                await SaveEvidenceAsync(
                    rows,
                    runState,
                    overallStatus,
                    observedPostPaths.Count,
                    blockedPostPaths,
                    primaryFailure,
                    cleanupStatus,
                    loginPostCount,
                    logoutPostCount);
            }
            catch (Exception evidenceException)
            {
                failure ??= evidenceException;
            }
        }

        if (blockedReason.Length > 0 && failure == null)
        {
            throw SkipException.ForSkip(blockedReason);
        }

        if (failure != null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private async Task<Exception?> RunFeatureGroupAsync(
        string testCaseId,
        string group,
        string expected,
        Func<Task<string>> assertion,
        IntegratedRegressionRunState runState)
    {
        try
        {
            var actual = await assertion();
            var screenshot = await CaptureScreenshotAsync(group.ToLowerInvariant());
            runState.SetFeatureResult(testCaseId, expected, actual, "PASS", "", screenshot);
            return null;
        }
        catch (Exception exception)
        {
            runState.SetFeatureResult(
                testCaseId,
                expected,
                $"FAIL: {exception.GetType().Name}; assertion details withheld from CSV.",
                "FAIL",
                exception.GetType().Name,
                "");
            var screenshot = await TryCaptureScreenshotAsync($"{group.ToLowerInvariant()}-failure");
            runState.SetFeatureResult(
                testCaseId,
                expected,
                $"FAIL: {exception.GetType().Name}; assertion details withheld from CSV.",
                "FAIL",
                exception.GetType().Name,
                screenshot);
            return exception;
        }
    }

    private async Task<string> AssertDashboardAsync(DashboardSnapshot expected)
    {
        await NavigateGetAsync("/Home/Index");
        await Expect(Page.GetByRole(
                AriaRole.Heading,
                new PageGetByRoleOptions { Name = "Dashboard", Exact = true }))
            .ToBeVisibleAsync();

        await AssertDashboardCardAsync(
            "Doanh thu hôm nay",
            expected.TodayRevenue,
            expected.TodayOrders);
        await AssertDashboardCardAsync(
            "Doanh thu tháng này",
            expected.MonthRevenue,
            expected.MonthOrders);
        await AssertDashboardCardAsync("Tổng sản phẩm", expected.TotalProducts);
        await AssertDashboardCardAsync("Tổng khách hàng", expected.TotalCustomers);

        var lowStockHeading = Page.GetByRole(
            AriaRole.Heading,
            new PageGetByRoleOptions { Name = "Tình trạng tồn kho", Exact = true });
        var lowStockCard = lowStockHeading.Locator(
            "xpath=ancestor::div[contains(concat(' ', normalize-space(@class), ' '), ' card ')][1]");
        Assert.Equal(1, await lowStockCard.CountAsync());
        Assert.Equal(
            expected.LowStockProductCount,
            ParseDisplayedInteger(await lowStockCard.Locator("h1").InnerTextAsync()));

        var chart = await Page.EvaluateAsync<JsonElement>(
            """
            () => {
                const instance = Chart.getChart('revenueChart');
                if (!instance) throw new Error('Dashboard revenue chart is unavailable.');
                return { labels: instance.data.labels, values: instance.data.datasets[0].data };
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
        Assert.Equal(
            expected.DailyRevenue.Select(item => item.Date.ToString("dd/MM", CultureInfo.InvariantCulture)),
            actualLabels);
        Assert.Equal(expected.DailyRevenue.Select(item => item.Revenue), actualValues);

        var topProductsCard = await FindUniqueCardByHeadingAsync("Top 5 sản phẩm bán chạy");
        var actualTopProducts = await ReadDashboardProductRowsAsync(topProductsCard);
        var expectedTopProducts = expected.TopProducts
            .Select(item => new ProductDisplay(
                item.Code,
                RoundForUi(item.Quantity),
                RoundForUi(item.Revenue)))
            .OrderBy(item => item.Code, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            expectedTopProducts,
            actualTopProducts.OrderBy(item => item.Code, StringComparer.Ordinal).ToArray());

        var actualLowStock = await ReadDashboardLowStockRowsAsync(lowStockCard);
        var expectedLowStock = expected.LowStockProducts
            .Select(item => new LowStockDisplay(
                item.Code,
                RoundForUi(item.Quantity),
                RoundForUi(item.Minimum)))
            .OrderBy(item => item.Code, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            expectedLowStock,
            actualLowStock.OrderBy(item => item.Code, StringComparer.Ordinal).ToArray());

        return $"SQL/UI match: today revenue/orders={expected.TodayRevenue:F2}/{expected.TodayOrders}; month={expected.MonthRevenue:F2}/{expected.MonthOrders}; products/customers={expected.TotalProducts}/{expected.TotalCustomers}; low-stock products={expected.LowStockProductCount}; chart days={actualLabels.Length}; top products={actualTopProducts.Count}; low-stock rows={actualLowStock.Count}.";
    }

    private async Task AssertDashboardCardAsync(
        string label,
        decimal expectedValue,
        int? expectedCount = null)
    {
        var card = await FindExactLabelCardAsync(
            ".row.g-3.mb-4 .card",
            ".card-body p.text-muted.mb-1",
            label);
        var actual = ParseDisplayedInteger(await card.Locator("h4").InnerTextAsync());
        Assert.Equal(RoundForUi(expectedValue), actual);
        if (expectedCount.HasValue)
        {
            Assert.Equal(
                expectedCount.Value,
                ParseDisplayedInteger(await card.Locator("small").InnerTextAsync()));
        }
    }

    private async Task<string> AssertRfmAsync(IReadOnlyList<RfmCustomer> expected)
    {
        Assert.NotEmpty(expected);
        var byCode = expected.ToDictionary(item => item.Code, StringComparer.Ordinal);
        foreach (var sampleCode in new[]
                 {
                     "TST26_K001",
                     "TST26_K003",
                     "TST26_K005",
                     "TST26_K066"
                 })
        {
            Assert.True(byCode.ContainsKey(sampleCode), "Required RFM fixture is unavailable.");
        }

        Assert.Null(byCode["TST26_K066"].LastOrderDate);
        Assert.Equal(0, byCode["TST26_K066"].Frequency);

        await NavigateGetAsync("/Rfm");
        await AssertRfmSummaryCardAsync("Tổng khách hàng", expected.Count);
        await AssertRfmSummaryCardAsync(
            "Đã từng mua hàng",
            expected.Count(item => item.LastOrderDate.HasValue));
        await AssertRfmSummaryCardAsync(
            "Chưa từng mua hàng",
            expected.Count(item => !item.LastOrderDate.HasValue));
        await AssertRfmSummaryCardAsync(
            "Champions",
            expected.Count(item => item.Segment == "Champions"));

        var table = await FindUniqueTableByHeaderAsync("Mã KH");
        foreach (var sampleCode in new[]
                 {
                     "TST26_K001",
                     "TST26_K003",
                     "TST26_K005",
                     "TST26_K066"
                 })
        {
            await AssertRfmCustomerRowAsync(table, byCode[sampleCode]);
        }

        var filterSegment = byCode["TST26_K001"].Segment;
        await NavigateGetAsync($"/Rfm?segment={Uri.EscapeDataString(filterSegment)}");
        Assert.Equal(filterSegment, await Page.Locator("select[name='segment']").InputValueAsync());
        table = await FindUniqueTableByHeaderAsync("Mã KH");
        var actualCodes = await ReadTableColumnAsync(table, "Mã KH");
        var expectedCodes = expected
            .Where(item => item.Segment == filterSegment)
            .Select(item => item.Code)
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            expectedCodes,
            actualCodes.OrderBy(item => item, StringComparer.Ordinal).ToArray());

        return $"Independent SQL/C# RFM matched 4 TST26_ rows (including K066 with no Completed order); reference date={DateTime.Today:yyyy-MM-dd}; segment={filterSegment}; filtered customers={actualCodes.Count}.";
    }

    private async Task AssertRfmSummaryCardAsync(string label, int expected)
    {
        var card = await FindExactLabelCardAsync(
            ".row.g-3.mb-4 .col-xl-3 .card",
            ".card-body > div.text-muted",
            label);
        Assert.Equal(
            expected.ToString(CultureInfo.InvariantCulture),
            DigitsOnly(await card.Locator("h3").InnerTextAsync()));
    }

    private async Task AssertRfmCustomerRowAsync(
        ILocator table,
        RfmCustomer expected)
    {
        var code = await ReadTableCellByKeyAsync(table, "Mã KH", expected.Code, "Mã KH");
        var dateText = await ReadTableCellByKeyAsync(table, "Mã KH", expected.Code, "Ngày mua gần nhất");
        var rScore = await ReadTableCellByKeyAsync(table, "Mã KH", expected.Code, "R");
        var fScore = await ReadTableCellByKeyAsync(table, "Mã KH", expected.Code, "F");
        var mScore = await ReadTableCellByKeyAsync(table, "Mã KH", expected.Code, "M");
        var rfmCode = await ReadTableCellByKeyAsync(table, "Mã KH", expected.Code, "RFM");
        var segment = await ReadTableCellByKeyAsync(table, "Mã KH", expected.Code, "Nhóm");
        var monetary = await ReadTableCellByKeyAsync(table, "Mã KH", expected.Code, "Tổng chi tiêu");
        var expectedDate = expected.LastOrderDate.HasValue
            ? $"{expected.LastOrderDate.Value:dd/MM/yyyy} {expected.Recency} ngày trước"
            : "Chưa mua";

        Assert.Equal(expected.Code, code);
        Assert.Equal(NormalizeText(expectedDate), NormalizeText(dateText));
        Assert.Equal(expected.RScore.ToString(CultureInfo.InvariantCulture), rScore);
        Assert.Equal(expected.FScore.ToString(CultureInfo.InvariantCulture), fScore);
        Assert.Equal(expected.MScore.ToString(CultureInfo.InvariantCulture), mScore);
        Assert.Equal(expected.RfmCode, rfmCode);
        Assert.Equal(expected.Segment, segment);
        Assert.Equal(
            DigitsOnly(expected.Monetary.ToString("N0", CultureInfo.InvariantCulture)),
            DigitsOnly(monetary));
    }

    private async Task<string> AssertAnalyticsAsync(
        AnalyticsSnapshot expected,
        DateTime fromDate,
        DateTime toDate)
    {
        await NavigateGetAsync(
            $"/Analytics?fromDate={fromDate:yyyy-MM-dd}&toDate={toDate:yyyy-MM-dd}");
        Assert.Equal(
            fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            await Page.Locator("input[name='fromDate']").InputValueAsync());
        Assert.Equal(
            toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            await Page.Locator("input[name='toDate']").InputValueAsync());

        await AssertAnalyticsCardAsync("Tổng doanh thu", expected.CompletedRevenue);
        await AssertAnalyticsCardAsync("Đơn hàng hoàn thành", expected.CompletedOrderCount);
        await AssertAnalyticsCardAsync("Khách hàng đã mua", expected.CompletedCustomerCount);
        await AssertAnalyticsCardAsync("Giá trị đơn trung bình", expected.AverageOrderValue);

        var dailyCard = await FindUniqueCardByHeadingAsync("Doanh thu theo ngày");
        var dailyRows = dailyCard.Locator(".card-body > .mb-3");
        Assert.Equal(expected.DailyRevenue.Count, await dailyRows.CountAsync());
        for (var index = 0; index < expected.DailyRevenue.Count; index++)
        {
            var spans = await dailyRows.Nth(index).Locator(".d-flex > span").AllInnerTextsAsync();
            Assert.Equal(2, spans.Count);
            var expectedDay = expected.DailyRevenue[index];
            Assert.Equal(
                expectedDay.Date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
                NormalizeText(spans[0]));
            var countMatch = Regex.Match(spans[1], @"\((?<count>\d+)\s+đơn\)");
            Assert.True(countMatch.Success, "Analytics daily row omitted its order count.");
            Assert.Equal(
                expectedDay.OrderCount,
                int.Parse(countMatch.Groups["count"].Value, CultureInfo.InvariantCulture));
            Assert.Equal(
                DigitsOnly(expectedDay.Revenue.ToString("F0", CultureInfo.InvariantCulture)),
                DigitsOnly(Regex.Replace(spans[1], @"\s*\(\d+\s+đơn\)", "")));
        }

        await AssertAnalyticsTopProductsAsync(expected.TopProducts);
        await AssertAnalyticsStoresAsync(expected.StoreRevenue);
        Assert.True(
            expected.CancelledOrderCount > 0,
            "The 30-day fixture must include cancelled orders to exercise revenue exclusion.");
        Assert.Equal(
            expected.CompletedRevenue + expected.CancelledRevenue,
            expected.CompletedAndCancelledRevenue);
        Assert.NotEqual(expected.CompletedRevenue, expected.CompletedAndCancelledRevenue);

        return $"SQL/UI match: Completed revenue={expected.CompletedRevenue:F2}; orders={expected.CompletedOrderCount}; customers={expected.CompletedCustomerCount}; average={expected.AverageOrderValue:F2}; daily rows={expected.DailyRevenue.Count}; top products={Math.Min(10, expected.TopProducts.Count)}; stores={expected.StoreRevenue.Count}; cancelled revenue excluded={expected.CancelledRevenue:F2}; SalesDaily remains separate (rows={expected.SalesDailyRows}, revenue={expected.SalesDailyRevenue:F2}).";
    }

    private async Task AssertAnalyticsCardAsync(string label, decimal expected)
    {
        var card = await FindExactLabelCardAsync(
            ".row.g-3.mb-4 .card",
            ".card-body > div.text-muted",
            label);
        Assert.Equal(
            DigitsOnly(expected.ToString("N0", CultureInfo.InvariantCulture)),
            DigitsOnly(await card.Locator("h3").InnerTextAsync()));
    }

    private async Task AssertAnalyticsTopProductsAsync(
        IReadOnlyList<AnalyticsProduct> expected)
    {
        var table = await FindTableInCardAsync("Top 10 sản phẩm bán chạy", "Sản phẩm");
        var productIndex = await FindHeaderIndexAsync(table, "Sản phẩm");
        var quantityIndex = await FindHeaderIndexAsync(table, "Số lượng");
        var revenueIndex = await FindHeaderIndexAsync(table, "Doanh thu");
        var rows = table.Locator("tbody tr");
        var actualCount = await rows.CountAsync();
        Assert.Equal(Math.Min(10, expected.Count), actualCount);
        if (actualCount == 0)
        {
            return;
        }

        var cutoff = expected
            .OrderByDescending(item => item.Quantity)
            .ThenBy(item => item.Code, StringComparer.Ordinal)
            .ElementAt(actualCount - 1)
            .Quantity;
        var expectedByCode = expected
            .Where(item => item.Quantity >= cutoff)
            .ToDictionary(item => item.Code, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < actualCount; index++)
        {
            var cells = rows.Nth(index).Locator("td");
            var code = NormalizeText(await cells.Nth(productIndex).Locator("small").InnerTextAsync());
            Assert.True(seen.Add(code), "Analytics top-products table contains duplicate product codes.");
            Assert.True(expectedByCode.TryGetValue(code, out var item));
            Assert.Equal(
                DigitsOnly(item!.Quantity.ToString("F2", CultureInfo.InvariantCulture)),
                DigitsOnly(await cells.Nth(quantityIndex).InnerTextAsync()));
            Assert.Equal(
                DigitsOnly(item.Revenue.ToString("F0", CultureInfo.InvariantCulture)),
                DigitsOnly(await cells.Nth(revenueIndex).InnerTextAsync()));
        }
    }

    private async Task AssertAnalyticsStoresAsync(IReadOnlyList<AnalyticsStore> expected)
    {
        var table = await FindTableInCardAsync("Doanh thu theo cửa hàng", "Cửa hàng");
        var storeIndex = await FindHeaderIndexAsync(table, "Cửa hàng");
        var orderIndex = await FindHeaderIndexAsync(table, "Đơn");
        var revenueIndex = await FindHeaderIndexAsync(table, "Doanh thu");
        var rows = table.Locator("tbody tr");
        Assert.Equal(expected.Count, await rows.CountAsync());
        var expectedByCode = expected.ToDictionary(item => item.Code, StringComparer.Ordinal);
        var actualCodes = new List<string>();
        var count = await rows.CountAsync();
        for (var index = 0; index < count; index++)
        {
            var cells = rows.Nth(index).Locator("td");
            var code = NormalizeText(await cells.Nth(storeIndex).Locator("small").InnerTextAsync());
            Assert.True(expectedByCode.TryGetValue(code, out var item));
            Assert.Equal(
                item!.OrderCount.ToString(CultureInfo.InvariantCulture),
                DigitsOnly(await cells.Nth(orderIndex).InnerTextAsync()));
            Assert.Equal(
                DigitsOnly(item.Revenue.ToString("F0", CultureInfo.InvariantCulture)),
                DigitsOnly(await cells.Nth(revenueIndex).InnerTextAsync()));
            actualCodes.Add(code);
        }

        Assert.Equal(
            expectedByCode.Keys.OrderBy(item => item, StringComparer.Ordinal),
            actualCodes.OrderBy(item => item, StringComparer.Ordinal));
    }

    private async Task<string> AssertInventoryAsync(InventorySnapshot expected)
    {
        await NavigateGetAsync("/Inventory");
        await AssertInventoryCardAsync("Số sản phẩm", expected.ProductCount.ToString(CultureInfo.InvariantCulture));
        await AssertInventoryCardAsync(
            "Tổng số lượng tồn",
            DigitsOnly(expected.TotalQuantity.ToString("N3", CultureInfo.InvariantCulture)));
        await AssertInventoryCardAsync(
            "Sản phẩm cần chú ý",
            expected.LowStockBalanceCount.ToString(CultureInfo.InvariantCulture));

        await NavigateGetAsync("/Inventory?stockStatus=low");
        Assert.Equal("low", await Page.Locator("select[name='stockStatus']").InputValueAsync());
        var table = await FindUniqueTableByHeaderAsync("Mã sản phẩm");
        var actualCodes = await ReadTableColumnAsync(table, "Mã sản phẩm");
        Assert.Equal(
            expected.LowStockProductCodes.OrderBy(item => item, StringComparer.Ordinal),
            actualCodes.OrderBy(item => item, StringComparer.Ordinal));
        return $"SQL/UI match: products={expected.ProductCount}; total quantity={expected.TotalQuantity:F3}; low-stock balance rows={expected.LowStockBalanceCount}; low-stock product rows={actualCodes.Count}.";
    }

    private async Task AssertInventoryCardAsync(string label, string expected)
    {
        var card = await FindExactLabelCardAsync(
            ".row.g-3.mb-4 .col-md-4 .card",
            ".card-body > div.text-muted",
            label);
        Assert.Equal(expected, DigitsOnly(await card.Locator("h3").InnerTextAsync()));
    }

    private async Task<DashboardSnapshot> ReadDashboardSnapshotAsync(
        RetailFlowDBContext context,
        DateTime today)
    {
        var tomorrow = today.AddDays(1);
        var monthStart = new DateTime(today.Year, today.Month, 1);
        var nextMonth = monthStart.AddMonths(1);
        var chartStart = today.AddDays(-6);
        const string summarySql = """
            SELECT
                COALESCE((SELECT SUM(TotalAmount) FROM dbo.Orders
                    WHERE Status=N'Completed' AND OrderDate>=@Today AND OrderDate<@Tomorrow),0),
                (SELECT COUNT_BIG(*) FROM dbo.Orders
                    WHERE Status=N'Completed' AND OrderDate>=@Today AND OrderDate<@Tomorrow),
                COALESCE((SELECT SUM(TotalAmount) FROM dbo.Orders
                    WHERE Status=N'Completed' AND OrderDate>=@MonthStart AND OrderDate<@NextMonth),0),
                (SELECT COUNT_BIG(*) FROM dbo.Orders
                    WHERE Status=N'Completed' AND OrderDate>=@MonthStart AND OrderDate<@NextMonth),
                (SELECT COUNT_BIG(*) FROM dbo.Products WHERE IsActive=1),
                (SELECT COUNT_BIG(*) FROM dbo.Customers),
                (SELECT COUNT_BIG(*) FROM dbo.Products p
                    WHERE p.IsActive=1 AND p.MinStock>0
                      AND COALESCE((SELECT SUM(ib.Quantity) FROM dbo.InventoryBalances ib
                          WHERE ib.ProductId=p.ProductId),0)<=p.MinStock);
            """;
        decimal todayRevenue;
        int todayOrders;
        decimal monthRevenue;
        int monthOrders;
        int productCount;
        int customerCount;
        int lowStockCount;
        await using (var command = CreateCommand(
                         context,
                         summarySql,
                         ("@Today", DbType.Date, today),
                         ("@Tomorrow", DbType.Date, tomorrow),
                         ("@MonthStart", DbType.Date, monthStart),
                         ("@NextMonth", DbType.Date, nextMonth)))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            todayRevenue = reader.GetDecimal(0);
            todayOrders = checked((int)reader.GetInt64(1));
            monthRevenue = reader.GetDecimal(2);
            monthOrders = checked((int)reader.GetInt64(3));
            productCount = checked((int)reader.GetInt64(4));
            customerCount = checked((int)reader.GetInt64(5));
            lowStockCount = checked((int)reader.GetInt64(6));
        }

        var daily = new Dictionary<DateTime, decimal>();
        const string dailySql = """
            SELECT CONVERT(date,OrderDate), SUM(TotalAmount)
            FROM dbo.Orders
            WHERE Status=N'Completed' AND OrderDate>=@ChartStart AND OrderDate<@Tomorrow
            GROUP BY CONVERT(date,OrderDate)
            ORDER BY CONVERT(date,OrderDate);
            """;
        await using (var command = CreateCommand(
                         context,
                         dailySql,
                         ("@ChartStart", DbType.Date, chartStart),
                         ("@Tomorrow", DbType.Date, tomorrow)))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                daily.Add(reader.GetDateTime(0).Date, reader.GetDecimal(1));
            }
        }

        var dailyRevenue = Enumerable.Range(0, 7)
            .Select(offset =>
            {
                var date = chartStart.AddDays(offset);
                return new DailyRevenue(date, daily.GetValueOrDefault(date));
            })
            .ToArray();

        var topProducts = new List<ProductDisplay>();
        const string topProductsSql = """
            SELECT TOP (5) p.ProductCode, SUM(od.Quantity), SUM(od.LineTotal)
            FROM dbo.OrderDetails od
            JOIN dbo.Orders o ON o.OrderId=od.OrderId
            JOIN dbo.Products p ON p.ProductId=od.ProductId
            WHERE o.Status=N'Completed'
            GROUP BY p.ProductCode
            ORDER BY SUM(od.Quantity) DESC;
            """;
        await using (var command = context.Database.GetDbConnection().CreateCommand())
        {
            command.CommandText = topProductsSql;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                topProducts.Add(new ProductDisplay(
                    reader.GetString(0),
                    RoundForUi(reader.GetDecimal(1)),
                    RoundForUi(reader.GetDecimal(2))));
            }
        }

        var lowStock = new List<LowStockDisplay>();
        const string lowStockSql = """
            SELECT TOP (8) p.ProductCode,
                   COALESCE((SELECT SUM(ib.Quantity) FROM dbo.InventoryBalances ib
                       WHERE ib.ProductId=p.ProductId),0),
                   p.MinStock
            FROM dbo.Products p
            WHERE p.IsActive=1 AND p.MinStock>0
              AND COALESCE((SELECT SUM(ib.Quantity) FROM dbo.InventoryBalances ib
                  WHERE ib.ProductId=p.ProductId),0)<=p.MinStock
            ORDER BY COALESCE((SELECT SUM(ib.Quantity) FROM dbo.InventoryBalances ib
                WHERE ib.ProductId=p.ProductId),0);
            """;
        await using (var command = context.Database.GetDbConnection().CreateCommand())
        {
            command.CommandText = lowStockSql;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                lowStock.Add(new LowStockDisplay(
                    reader.GetString(0),
                    RoundForUi(reader.GetDecimal(1)),
                    RoundForUi(reader.GetDecimal(2))));
            }
        }

        return new DashboardSnapshot(
            todayRevenue,
            todayOrders,
            monthRevenue,
            monthOrders,
            productCount,
            customerCount,
            lowStockCount,
            dailyRevenue,
            topProducts,
            lowStock);
    }

    private async Task<IReadOnlyList<RfmCustomer>> ReadRfmSnapshotAsync(
        RetailFlowDBContext context,
        DateTime referenceDate)
    {
        const string sql = """
            SELECT c.CustomerId, c.CustomerCode, stats.LastOrderDate,
                   COALESCE(stats.Frequency,CONVERT(bigint,0)),
                   COALESCE(stats.Monetary,CONVERT(decimal(18,2),0))
            FROM dbo.Customers c
            LEFT JOIN (
                SELECT CustomerId, MAX(OrderDate) AS LastOrderDate,
                       COUNT_BIG(*) AS Frequency, SUM(TotalAmount) AS Monetary
                FROM dbo.Orders
                WHERE CustomerId IS NOT NULL AND Status=N'Completed'
                GROUP BY CustomerId
            ) stats ON stats.CustomerId=c.CustomerId
            ORDER BY c.CustomerCode;
            """;
        var raw = new List<RfmCustomer>();
        await using (var command = context.Database.GetDbConnection().CreateCommand())
        {
            command.CommandText = sql;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                DateTime? lastOrder = reader.IsDBNull(2)
                    ? null
                    : reader.GetDateTime(2).Date;
                raw.Add(new RfmCustomer(
                    reader.GetInt32(0),
                    reader.GetString(1),
                    lastOrder,
                    lastOrder.HasValue
                        ? Math.Max(0, (referenceDate.Date - lastOrder.Value).Days)
                        : null,
                    checked((int)reader.GetInt64(3)),
                    reader.GetDecimal(4),
                    lastOrder.HasValue ? 0 : 1,
                    lastOrder.HasValue ? 0 : 1,
                    lastOrder.HasValue ? 0 : 1,
                    lastOrder.HasValue ? "" : "111",
                    lastOrder.HasValue ? "" : "Chưa mua hàng"));
            }
        }

        var purchased = raw.Where(item => item.LastOrderDate.HasValue).ToArray();
        var recencies = purchased.Select(item => item.Recency!.Value).ToArray();
        var frequencies = purchased.Select(item => (decimal)item.Frequency).ToArray();
        var monetaryValues = purchased.Select(item => item.Monetary).ToArray();
        var scored = purchased.ToDictionary(
            item => item.CustomerId,
            item =>
            {
                var r = ScoreLowerMetric(item.Recency!.Value, recencies);
                var f = ScoreHigherMetric(item.Frequency, frequencies);
                var m = ScoreHigherMetric(item.Monetary, monetaryValues);
                return item with
                {
                    RScore = r,
                    FScore = f,
                    MScore = m,
                    RfmCode = $"{r}{f}{m}",
                    Segment = SegmentFor(r, f)
                };
            });

        return raw.Select(item => item.LastOrderDate.HasValue
            ? scored[item.CustomerId]
            : item).ToArray();
    }

    private async Task<AnalyticsSnapshot> ReadAnalyticsSnapshotAsync(
        RetailFlowDBContext context,
        DateTime fromDate,
        DateTime toDate)
    {
        var toExclusive = toDate.Date.AddDays(1);
        const string summarySql = """
            SELECT
                COUNT_BIG(CASE WHEN Status=N'Completed' THEN 1 END),
                COALESCE(SUM(CASE WHEN Status=N'Completed' THEN TotalAmount ELSE CONVERT(decimal(18,2),0) END),0),
                COUNT(DISTINCT CASE WHEN Status=N'Completed' THEN CustomerId END),
                COUNT_BIG(CASE WHEN Status=N'Cancelled' THEN 1 END),
                COALESCE(SUM(CASE WHEN Status=N'Cancelled' THEN TotalAmount ELSE CONVERT(decimal(18,2),0) END),0)
            FROM dbo.Orders WHERE OrderDate>=@FromDate AND OrderDate<@ToExclusive;
            """;
        int completedCount;
        decimal completedRevenue;
        int customerCount;
        int cancelledCount;
        decimal cancelledRevenue;
        await using (var command = CreateCommand(
                         context,
                         summarySql,
                         ("@FromDate", DbType.Date, fromDate.Date),
                         ("@ToExclusive", DbType.Date, toExclusive)))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            completedCount = checked((int)reader.GetInt64(0));
            completedRevenue = reader.GetDecimal(1);
            customerCount = reader.GetInt32(2);
            cancelledCount = checked((int)reader.GetInt64(3));
            cancelledRevenue = reader.GetDecimal(4);
        }

        var daily = new List<DailyAnalytics>();
        const string dailySql = """
            SELECT CONVERT(date,OrderDate), SUM(TotalAmount), COUNT_BIG(*)
            FROM dbo.Orders
            WHERE Status=N'Completed' AND OrderDate>=@FromDate AND OrderDate<@ToExclusive
            GROUP BY CONVERT(date,OrderDate)
            ORDER BY CONVERT(date,OrderDate);
            """;
        await using (var command = CreateCommand(
                         context,
                         dailySql,
                         ("@FromDate", DbType.Date, fromDate.Date),
                         ("@ToExclusive", DbType.Date, toExclusive)))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                daily.Add(new DailyAnalytics(
                    reader.GetDateTime(0).Date,
                    reader.GetDecimal(1),
                    checked((int)reader.GetInt64(2))));
            }
        }

        var products = new List<AnalyticsProduct>();
        const string productsSql = """
            SELECT p.ProductCode, SUM(od.Quantity), SUM(od.LineTotal)
            FROM dbo.OrderDetails od
            JOIN dbo.Orders o ON o.OrderId=od.OrderId
            JOIN dbo.Products p ON p.ProductId=od.ProductId
            WHERE o.Status=N'Completed' AND o.OrderDate>=@FromDate AND o.OrderDate<@ToExclusive
            GROUP BY p.ProductCode
            ORDER BY SUM(od.Quantity) DESC;
            """;
        await using (var command = CreateCommand(
                         context,
                         productsSql,
                         ("@FromDate", DbType.Date, fromDate.Date),
                         ("@ToExclusive", DbType.Date, toExclusive)))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                products.Add(new AnalyticsProduct(
                    reader.GetString(0),
                    reader.GetDecimal(1),
                    reader.GetDecimal(2)));
            }
        }

        var stores = new List<AnalyticsStore>();
        const string storesSql = """
            SELECT s.StoreCode, SUM(o.TotalAmount), COUNT_BIG(*)
            FROM dbo.Orders o
            JOIN dbo.Stores s ON s.StoreId=o.StoreId
            WHERE o.Status=N'Completed' AND o.OrderDate>=@FromDate AND o.OrderDate<@ToExclusive
            GROUP BY s.StoreCode
            ORDER BY SUM(o.TotalAmount) DESC;
            """;
        await using (var command = CreateCommand(
                         context,
                         storesSql,
                         ("@FromDate", DbType.Date, fromDate.Date),
                         ("@ToExclusive", DbType.Date, toExclusive)))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                stores.Add(new AnalyticsStore(
                    reader.GetString(0),
                    reader.GetDecimal(1),
                    checked((int)reader.GetInt64(2))));
            }
        }

        long salesDailyRows;
        decimal salesDailyRevenue;
        const string salesDailySql = """
            SELECT COUNT_BIG(*), COALESCE(SUM(Revenue),0)
            FROM dbo.SalesDaily
            WHERE SalesDate>=@FromDate AND SalesDate<@ToExclusive;
            """;
        await using (var command = CreateCommand(
                         context,
                         salesDailySql,
                         ("@FromDate", DbType.Date, fromDate.Date),
                         ("@ToExclusive", DbType.Date, toExclusive)))
        await using (var reader = await command.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            salesDailyRows = reader.GetInt64(0);
            salesDailyRevenue = reader.GetDecimal(1);
        }

        var average = completedCount == 0 ? 0m : completedRevenue / completedCount;
        return new AnalyticsSnapshot(
            completedCount,
            completedRevenue,
            customerCount,
            average,
            cancelledCount,
            cancelledRevenue,
            completedRevenue + cancelledRevenue,
            daily,
            products,
            stores,
            salesDailyRows,
            salesDailyRevenue);
    }

    private static async Task<InventorySnapshot> ReadInventorySnapshotAsync(
        RetailFlowDBContext context)
    {
        const string summarySql = """
            SELECT COUNT_BIG(DISTINCT b.ProductId),
                   COALESCE(SUM(b.Quantity),CONVERT(decimal(18,3),0)),
                   COUNT_BIG(CASE WHEN b.Quantity<=p.MinStock THEN 1 END)
            FROM dbo.InventoryBalances b
            JOIN dbo.Products p ON p.ProductId=b.ProductId;
            """;
        long products;
        decimal quantity;
        long lowStockRows;
        await using (var command = context.Database.GetDbConnection().CreateCommand())
        {
            command.CommandText = summarySql;
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            products = reader.GetInt64(0);
            quantity = reader.GetDecimal(1);
            lowStockRows = reader.GetInt64(2);
        }

        var lowStockCodes = new List<string>();
        const string lowStockSql = """
            SELECT p.ProductCode
            FROM dbo.InventoryBalances b
            JOIN dbo.Products p ON p.ProductId=b.ProductId
            JOIN dbo.Warehouses w ON w.WarehouseId=b.WarehouseId
            WHERE b.Quantity<=p.MinStock
            ORDER BY p.ProductName,w.WarehouseName;
            """;
        await using (var command = context.Database.GetDbConnection().CreateCommand())
        {
            command.CommandText = lowStockSql;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                lowStockCodes.Add(reader.GetString(0));
            }
        }

        return new InventorySnapshot(
            checked((int)products),
            quantity,
            checked((int)lowStockRows),
            lowStockCodes);
    }

    private async Task<RetailFlowDBContext> OpenConfirmedTestDatabaseAsync()
    {
        var repositoryRoot = FindRepositoryRoot();
        var environmentName = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
            ?? "Development";
        var hostBuilder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings
            {
                ContentRootPath = Path.Combine(repositoryRoot, "web"),
                EnvironmentName = environmentName,
                Args = Array.Empty<string>()
            });
        var connectionString = hostBuilder.Configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("BLOCKED: DefaultConnection could not be resolved.");
        }

        var context = new RetailFlowDBContext(
            new DbContextOptionsBuilder<RetailFlowDBContext>()
                .UseSqlServer(connectionString)
                .Options);
        try
        {
            await context.Database.OpenConnectionAsync();
            var connection = context.Database.GetDbConnection();
            await using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT DB_NAME(), CONVERT(nvarchar(128), SERVERPROPERTY('MachineName'));";
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            var databaseName = reader.GetString(0);
            await reader.CloseAsync();

            if (!databaseName.Equals(ExpectedDatabase, StringComparison.OrdinalIgnoreCase)
                || !connection.DataSource.Equals(ExpectedDataSource, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "BLOCKED: EF preflight did not resolve RetailFlowDB_Test on localhost.");
            }

            return context;
        }
        catch
        {
            await context.DisposeAsync();
            throw;
        }
    }

    private async Task<bool> IsActiveAdminAsync(RetailFlowDBContext context, string username)
    {
        await using var command = CreateCommand(
            context,
            """
            SELECT COUNT_BIG(*)
            FROM dbo.Users u
            JOIN dbo.Roles r ON r.RoleId=u.RoleId
            WHERE u.Username=@Username AND u.IsActive=1 AND r.RoleName=N'Admin';
            """,
            ("@Username", DbType.String, username));
        var result = await command.ExecuteScalarAsync();
        return result != null
            && result != DBNull.Value
            && Convert.ToInt64(result, CultureInfo.InvariantCulture) == 1;
    }

    private async Task<string?> ReadAdminPasswordHashAsync(
        RetailFlowDBContext context,
        string username)
    {
        await using var command = CreateCommand(
            context,
            """
            SELECT u.PasswordHash
            FROM dbo.Users u
            JOIN dbo.Roles r ON r.RoleId=u.RoleId
            WHERE u.Username=@Username AND u.IsActive=1 AND r.RoleName=N'Admin';
            """,
            ("@Username", DbType.String, username));
        var result = await command.ExecuteScalarAsync();
        return result == null || result == DBNull.Value ? null : Convert.ToString(result, CultureInfo.InvariantCulture);
    }

    private async Task<(int Status, BrowserContextCookies? AuthCookie)> PostLoginAsync(
        string username,
        string password,
        Action<string?> setAllowedPostPath)
    {
        await Page.GetByLabel("Tên đăng nhập").FillAsync(username);
        await Page.GetByLabel("Mật khẩu").FillAsync(password);

        IResponse response;
        setAllowedPostPath("/Account/Login");
        try
        {
            response = await Page.RunAndWaitForResponseAsync(
                async () => await Page.GetByRole(
                        AriaRole.Button,
                        new PageGetByRoleOptions { Name = "Đăng nhập" })
                    .ClickAsync(),
                candidate => IsPostTo(candidate, "/Account/Login"));
        }
        finally
        {
            setAllowedPostPath(null);
        }

        var cookie = (await Context.CookiesAsync(BaseUrl))
            .Where(item => item.Name == AuthCookieName)
            .Select(item => new BrowserContextCookies(item.HttpOnly, item.Secure))
            .SingleOrDefault();
        return (response.Status, cookie);
    }

    private async Task<ILocator> OpenLogoutFormAsync()
    {
        await Page.Locator("button[title='Tài khoản']").ClickAsync();
        var forms = Page.Locator("form[action*='/Account/Logout']");
        Assert.Equal(1, await forms.CountAsync());
        var form = forms;
        var tokenField = form.Locator("input[name='__RequestVerificationToken']");
        Assert.Equal(1, await tokenField.CountAsync());
        var tokenValue = await tokenField.GetAttributeAsync("value");
        Assert.False(string.IsNullOrWhiteSpace(tokenValue));
        return form;
    }

    private async Task<CleanupSessionVerification> VerifyAuthenticatedSessionForCleanupAsync()
    {
        var authCookie = (await Context.CookiesAsync(BaseUrl))
            .SingleOrDefault(cookie => cookie.Name == AuthCookieName);
        if (authCookie == null || !authCookie.HttpOnly || !authCookie.Secure)
        {
            return new CleanupSessionVerification(
                false,
                null,
                "The expected secure, HttpOnly authentication cookie was not confirmed.");
        }

        var response = await Page.GotoAsync($"{BaseUrl}/Home/Index");
        if (response == null
            || !response.Request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase)
            || response.Status != 200
            || !new Uri(Page.Url).AbsolutePath.Equals("/Home/Index", StringComparison.OrdinalIgnoreCase))
        {
            return new CleanupSessionVerification(
                false,
                null,
                "A fresh protected Dashboard GET did not confirm the authenticated session.");
        }

        var roleLabels = Page.Locator(".user-details span");
        if (await roleLabels.CountAsync() != 1
            || NormalizeText(await roleLabels.InnerTextAsync()) != "Admin")
        {
            return new CleanupSessionVerification(
                false,
                null,
                "The fresh protected page did not confirm the Admin session.");
        }

        var logoutForm = await OpenLogoutFormAsync();
        var antiforgeryCookies = (await Context.CookiesAsync(BaseUrl))
            .Where(cookie => cookie.Name.StartsWith(
                ".AspNetCore.Antiforgery.",
                StringComparison.Ordinal))
            .ToArray();
        if (antiforgeryCookies.Length != 1)
        {
            return new CleanupSessionVerification(
                true,
                null,
                $"Expected one antiforgery cookie for the Logout form; observed count={antiforgeryCookies.Length}.");
        }

        if (!antiforgeryCookies[0].Secure)
        {
            return new CleanupSessionVerification(
                true,
                null,
                "The antiforgery cookie was present but did not have Secure=true.");
        }

        return new CleanupSessionVerification(
            true,
            logoutForm,
            "Authenticated Dashboard GET and fresh Logout antiforgery form were confirmed.");
    }

    private static void AddCleanupUnconfirmedRow(
        ICollection<EvidenceRow> rows,
        string reason,
        string screenshot)
    {
        if (rows.Any(row => row.TestCaseId == "TC-AUTH-LOGOUT-REG-001"))
        {
            return;
        }

        rows.Add(new EvidenceRow(
            "TC-AUTH-LOGOUT-REG-001",
            "Logout cleanup verification",
            "Only send Logout POST after verifying an authenticated session and fresh antiforgery form",
            $"CLEANUP_UNCONFIRMED: {reason}",
            "BLOCKED",
            "",
            screenshot));
    }

    private async Task<string> CaptureScreenshotAsync(string label)
    {
        var directory = GetEvidenceDirectory();
        Directory.CreateDirectory(directory);
        var name = $"TC-AUTH-REG-INT-001-{label}-{RunId}.png";
        var privacyStyle = await Page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = ".user-details, .user-name, [data-private] { visibility: hidden !important; } input[type='password'] { visibility: hidden !important; }"
        });
        try
        {
            await Page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = Path.Combine(directory, name),
                FullPage = true
            });
        }
        finally
        {
            await privacyStyle.EvaluateAsync("style => style.remove()");
        }

        return name;
    }

    private async Task<string> TryCaptureScreenshotAsync(string label)
    {
        try
        {
            return await CaptureScreenshotAsync(label);
        }
        catch (PlaywrightException exception)
        {
            return $"SCREENSHOT_CAPTURE_FAILED:{exception.GetType().Name}";
        }
        catch (IOException exception)
        {
            return $"SCREENSHOT_CAPTURE_FAILED:{exception.GetType().Name}";
        }
    }

    private async Task SaveEvidenceAsync(
        IReadOnlyCollection<EvidenceRow> rows,
        IntegratedRegressionRunState runState,
        string status,
        int observedPostCount,
        IReadOnlyCollection<string> blockedPostPaths,
        Exception? primaryFailure,
        string cleanupStatus,
        int loginPostCount,
        int logoutPostCount)
    {
        var directory = GetEvidenceDirectory();
        Directory.CreateDirectory(directory);
        var baseName = $"TC-AUTH-REG-INT-001-{RunId}";
        var evidenceRows = rows.Concat(runState.FeatureGroups.Select(group =>
            new EvidenceRow(
                group.TestCaseId,
                group.Group,
                group.Expected,
                group.Actual,
                group.Status,
                group.Error,
                group.Screenshot))).ToArray();
        var csv = new List<string>
        {
            "TestCaseId,Group,Expected,Actual,Status,Error,Screenshot"
                + ",PrimaryFailure,CleanupStatus,LoginPostCount,LogoutPostCount"
        };
        csv.AddRange(evidenceRows.Select(row => string.Join(
            ",",
            Csv(row.TestCaseId),
            Csv(row.Group),
            Csv(row.Expected),
            Csv(row.Actual),
            Csv(row.Status),
            Csv(row.Error),
            Csv(row.Screenshot),
            Csv(primaryFailure?.GetType().Name ?? "None"),
            Csv(cleanupStatus),
            Csv(loginPostCount.ToString(CultureInfo.InvariantCulture)),
            Csv(logoutPostCount.ToString(CultureInfo.InvariantCulture)))));

        var log = new List<string>
        {
            "TestCaseId: TC-AUTH-REG-INT-001",
            $"RunId: {RunId}",
            $"Status: {status}",
            $"Evidence directory: {directory}",
            $"PrimaryFailure: {primaryFailure?.GetType().Name ?? "None"}",
            $"CleanupStatus: {cleanupStatus}",
            $"Login POST count: {loginPostCount}",
            $"Logout POST count: {logoutPostCount}",
            "Target: EF preflight only; RetailFlowDB_Test on localhost; HTTPS localhost:7202.",
            "Browser: one context/session; GET only except explicitly gated Login and Logout POSTs.",
            $"Observed approved POST count: {observedPostCount}",
            $"Blocked unexpected POST count: {blockedPostPaths.Count}",
            $"Blocked POST paths: {string.Join("; ", blockedPostPaths)}",
            "Credentials, username, antiforgery values, cookies and PasswordHash values are never written."
        };
        log.AddRange(evidenceRows.Select(row =>
            $"{row.Status}: {row.TestCaseId} {row.Group}; expected={row.Expected}; actual={row.Actual}; screenshot={row.Screenshot}"));

        var csvPath = Path.GetFullPath(Path.Combine(directory, $"{baseName}.csv"));
        var logPath = Path.GetFullPath(Path.Combine(directory, $"{baseName}.txt"));
        log.Insert(4, $"CSV path: {csvPath}");
        log.Insert(5, $"Log path: {logPath}");

        await File.WriteAllTextAsync(csvPath, string.Join(Environment.NewLine, csv));
        await File.WriteAllTextAsync(logPath, string.Join(Environment.NewLine, log));
    }

    private static string GetEvidenceDirectory()
    {
        var repositoryRoot = Path.GetFullPath(FindRepositoryRoot());
        var configuredDirectory =
            Environment.GetEnvironmentVariable("RETAILFLOW_EVIDENCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(configuredDirectory))
        {
            return Path.GetFullPath(
                Path.Combine(repositoryRoot, "TestResults", "Playwright"));
        }

        var evidenceRoot = Path.GetFullPath(Path.Combine(repositoryRoot, "TestEvidence"))
            + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(configuredDirectory);
        if (!fullPath.StartsWith(evidenceRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "RETAILFLOW_EVIDENCE_DIRECTORY must be inside the repository TestEvidence directory.");
        }

        return fullPath;
    }

    private async Task NavigateGetAsync(string pathAndQuery)
    {
        var response = await Page.GotoAsync($"{BaseUrl}{pathAndQuery}");
        Assert.NotNull(response);
        Assert.Equal("GET", response!.Request.Method, ignoreCase: true);
        Assert.Equal(200, response.Status);
    }

    private async Task<ILocator> FindExactLabelCardAsync(
        string cardSelector,
        string labelSelector,
        string label)
    {
        var cards = Page.Locator(cardSelector);
        var matches = new List<ILocator>();
        var count = await cards.CountAsync();
        for (var index = 0; index < count; index++)
        {
            var card = cards.Nth(index);
            var labels = await card.Locator(labelSelector).AllTextContentsAsync();
            if (labels.Any(value => NormalizeText(value) == label))
            {
                matches.Add(card);
            }
        }

        return Assert.Single(matches);
    }

    private async Task<ILocator> FindUniqueCardByHeadingAsync(string heading)
    {
        var cards = Page.Locator(".card")
            .Filter(new LocatorFilterOptions { HasText = heading });
        Assert.Equal(1, await cards.CountAsync());
        return cards;
    }

    private async Task<ILocator> FindUniqueTableByHeaderAsync(string header)
    {
        var tables = Page.Locator("table");
        var matches = new List<ILocator>();
        var count = await tables.CountAsync();
        for (var index = 0; index < count; index++)
        {
            var table = tables.Nth(index);
            var headers = await table.GetByRole(AriaRole.Columnheader).AllTextContentsAsync();
            if (headers.Any(item => NormalizeText(item) == header))
            {
                matches.Add(table);
            }
        }

        return Assert.Single(matches);
    }

    private async Task<ILocator> FindTableInCardAsync(string heading, string identifyingColumn)
    {
        var card = await FindUniqueCardByHeadingAsync(heading);
        var tables = card.Locator("table");
        Assert.Equal(1, await tables.CountAsync());
        await FindHeaderIndexAsync(tables, identifyingColumn);
        return tables;
    }

    private async Task<int> FindHeaderIndexAsync(ILocator table, string header)
    {
        var headers = await table.GetByRole(AriaRole.Columnheader).AllTextContentsAsync();
        var index = headers.ToList().FindIndex(item => NormalizeText(item) == header);
        Assert.True(index >= 0, $"Expected column '{header}' was not found.");
        return index;
    }

    private async Task<string> ReadTableCellByKeyAsync(
        ILocator table,
        string keyColumn,
        string keyValue,
        string resultColumn)
    {
        var keyIndex = await FindHeaderIndexAsync(table, keyColumn);
        var resultIndex = await FindHeaderIndexAsync(table, resultColumn);
        var rows = table.Locator("tbody tr");
        var matches = new List<ILocator>();
        var count = await rows.CountAsync();
        for (var index = 0; index < count; index++)
        {
            var row = rows.Nth(index);
            var cells = row.Locator("td");
            if (NormalizeText(await cells.Nth(keyIndex).InnerTextAsync()) == keyValue)
            {
                matches.Add(cells.Nth(resultIndex));
            }
        }

        var cell = Assert.Single(matches);
        return NormalizeText(await cell.InnerTextAsync());
    }

    private async Task<IReadOnlyList<string>> ReadTableColumnAsync(ILocator table, string header)
    {
        var columnIndex = await FindHeaderIndexAsync(table, header);
        var cells = await table.Locator($"tbody tr td:nth-of-type({columnIndex + 1})").AllTextContentsAsync();
        return cells.Select(NormalizeText).Where(value => value.Length > 0).ToArray();
    }

    private async Task<List<ProductDisplay>> ReadDashboardProductRowsAsync(ILocator card)
    {
        var rows = card.Locator("table tbody tr");
        var result = new List<ProductDisplay>();
        var count = await rows.CountAsync();
        for (var index = 0; index < count; index++)
        {
            var row = rows.Nth(index);
            var code = NormalizeText(await row.Locator("small.text-muted").InnerTextAsync());
            if (code.Length == 0)
            {
                continue;
            }

            var cells = row.Locator("td");
            result.Add(new ProductDisplay(
                code,
                ParseDisplayedInteger(await cells.Nth(1).InnerTextAsync()),
                ParseDisplayedInteger(await cells.Nth(2).InnerTextAsync())));
        }

        return result;
    }

    private async Task<List<LowStockDisplay>> ReadDashboardLowStockRowsAsync(ILocator card)
    {
        var rows = card.Locator("table tbody tr");
        var result = new List<LowStockDisplay>();
        var count = await rows.CountAsync();
        for (var index = 0; index < count; index++)
        {
            var row = rows.Nth(index);
            var code = NormalizeText(await row.Locator("small.text-muted").InnerTextAsync());
            if (code.Length == 0)
            {
                continue;
            }

            var cells = row.Locator("td");
            result.Add(new LowStockDisplay(
                code,
                ParseDisplayedInteger(await cells.Nth(1).InnerTextAsync()),
                ParseDisplayedInteger(await cells.Nth(2).InnerTextAsync())));
        }

        return result;
    }

    private static DbCommand CreateCommand(
        RetailFlowDBContext context,
        string sql,
        params (string Name, DbType Type, object Value)[] parameters)
    {
        var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        foreach (var (name, type, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.DbType = type;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        return command;
    }

    private static bool HasExactEnvironmentValue(string name, string expected) =>
        string.Equals(
            Environment.GetEnvironmentVariable(name),
            expected,
            StringComparison.OrdinalIgnoreCase);

    private Uri ValidateBaseUrl()
    {
        var uri = new Uri(BaseUrl);
        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || uri.Port != 7202
            || uri.AbsolutePath != "/"
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new InvalidOperationException(
                "BLOCKED: RETAILFLOW_BASE_URL must be https://localhost:7202.");
        }

        return uri;
    }

    private static int ScoreHigherMetric(decimal value, IReadOnlyCollection<decimal> population)
    {
        var ranked = population.Distinct().OrderBy(item => item).ToArray();
        if (ranked.Length <= 1)
        {
            return 3;
        }

        var rank = Array.BinarySearch(ranked, value);
        if (rank < 0)
        {
            throw new InvalidOperationException("RFM rank calculation could not locate a SQL value.");
        }

        return Math.Clamp((int)Math.Ceiling((double)rank / (ranked.Length - 1) * 4) + 1, 1, 5);
    }

    private static int ScoreLowerMetric(int value, IReadOnlyCollection<int> population)
    {
        var ranked = population.Distinct().OrderBy(item => item).ToArray();
        if (ranked.Length <= 1)
        {
            return 3;
        }

        var rank = Array.BinarySearch(ranked, value);
        if (rank < 0)
        {
            throw new InvalidOperationException("RFM rank calculation could not locate a SQL value.");
        }

        return Math.Clamp(5 - (int)Math.Ceiling((double)rank / (ranked.Length - 1) * 4), 1, 5);
    }

    private static string SegmentFor(int r, int f)
    {
        if (r >= 4 && f >= 4) return "Champions";
        if (r >= 3 && f >= 4) return "Loyal";
        if (r >= 4 && f <= 2) return "New Customers";
        if (r >= 3 && f >= 3) return "Potential";
        if (r <= 2 && f >= 3) return "At Risk";
        if (r <= 2 && f <= 2) return "Hibernating";
        return "Needs Attention";
    }

    private static bool IsPostTo(IResponse response, string path) =>
        response.Request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase)
        && new Uri(response.Url).AbsolutePath.Equals(path, StringComparison.OrdinalIgnoreCase);

    private static string ReadQueryParameter(string query, string name)
    {
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (Uri.UnescapeDataString(parts[0]) == name)
            {
                return parts.Length == 1
                    ? ""
                    : Uri.UnescapeDataString(parts[1].Replace("+", " ", StringComparison.Ordinal));
            }
        }

        return "";
    }

    private static long ParseDisplayedInteger(string value)
    {
        var digits = new string(value.Where(character => char.IsDigit(character) || character == '-').ToArray());
        if (!long.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            throw new InvalidOperationException("A UI numeric value could not be parsed.");
        }

        return parsed;
    }

    private static long RoundForUi(decimal value) =>
        checked((long)decimal.Round(value, 0, MidpointRounding.ToEven));

    private static string DigitsOnly(string value) =>
        new(value.Where(char.IsDigit).ToArray());

    private static string NormalizeText(string value) =>
        string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Csv(string value) =>
        $"\"{value.Replace("\"", "\"\"")}\"";

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "web.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new DirectoryNotFoundException("Could not locate web.slnx for Playwright evidence.");
    }

    private sealed record EvidenceRow(
        string TestCaseId,
        string Group,
        string Expected,
        string Actual,
        string Status,
        string Error,
        string Screenshot);

    private sealed record BrowserContextCookies(bool HttpOnly, bool Secure);

    private sealed record DashboardSnapshot(
        decimal TodayRevenue,
        int TodayOrders,
        decimal MonthRevenue,
        int MonthOrders,
        int TotalProducts,
        int TotalCustomers,
        int LowStockProductCount,
        IReadOnlyList<DailyRevenue> DailyRevenue,
        IReadOnlyList<ProductDisplay> TopProducts,
        IReadOnlyList<LowStockDisplay> LowStockProducts);

    private sealed record DailyRevenue(DateTime Date, decimal Revenue);
    private sealed record ProductDisplay(string Code, long Quantity, long Revenue);
    private sealed record LowStockDisplay(string Code, long Quantity, long Minimum);

    private sealed record RfmCustomer(
        int CustomerId,
        string Code,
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
        IReadOnlyList<DailyAnalytics> DailyRevenue,
        IReadOnlyList<AnalyticsProduct> TopProducts,
        IReadOnlyList<AnalyticsStore> StoreRevenue,
        long SalesDailyRows,
        decimal SalesDailyRevenue);

    private sealed record DailyAnalytics(DateTime Date, decimal Revenue, int OrderCount);
    private sealed record AnalyticsProduct(string Code, decimal Quantity, decimal Revenue);
    private sealed record AnalyticsStore(string Code, decimal Revenue, int OrderCount);
    private sealed record InventorySnapshot(
        int ProductCount,
        decimal TotalQuantity,
        int LowStockBalanceCount,
        IReadOnlyList<string> LowStockProductCodes);

    private sealed record CleanupSessionVerification(
        bool Authenticated,
        ILocator? LogoutForm,
        string Reason);
}
