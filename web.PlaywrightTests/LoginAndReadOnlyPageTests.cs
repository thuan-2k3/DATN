using Microsoft.Playwright;
using Microsoft.Playwright.Xunit;
using Xunit.Abstractions;

namespace web.PlaywrightTests;

public sealed class LoginPageSmokeTests(ITestOutputHelper output)
    : RetailFlowPageTest(output)
{
    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-LOGIN-001")]
    public async Task LoginPage_displays_login_form()
    {
        await RunWithEvidenceAsync(
            nameof(LoginPage_displays_login_form),
            async () =>
            {
                await Page.GotoAsync($"{BaseUrl}/Account/Login");

                await Expect(Page.GetByLabel("Tên đăng nhập"))
                    .ToBeVisibleAsync();
                await Expect(Page.GetByLabel("Mật khẩu"))
                    .ToBeVisibleAsync();
                await Expect(Page.GetByRole(
                        AriaRole.Button,
                        new PageGetByRoleOptions { Name = "Đăng nhập" }))
                    .ToBeVisibleAsync();
            });
    }
}

public sealed class AccountAndReadOnlyPageTests(ITestOutputHelper output)
    : RetailFlowPageTest(output)
{
    [RequiresConfirmedRetailFlowDatabaseFact]
    [Trait("Category", "RequiresConfirmedTestDatabase")]
    [Trait("TestCaseId", "TC-LOGIN-002")]
    public async Task Admin_login_redirects_and_creates_authenticated_session()
    {
        await RunWithEvidenceAsync(
            nameof(Admin_login_redirects_and_creates_authenticated_session),
            async () =>
            {
                await LoginAsAdminAsync();

                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions { Name = "Dashboard" }))
                    .ToBeVisibleAsync();

                var identityName = Page.Locator(".user-details strong");
                await Expect(identityName).ToBeVisibleAsync();
                Assert.False(string.IsNullOrWhiteSpace(
                    await identityName.InnerTextAsync()));

                var accountMenuToggle = Page.Locator(
                    "button[data-bs-toggle='dropdown'][title='Tài khoản']");
                await Expect(accountMenuToggle).ToBeVisibleAsync();
                await accountMenuToggle.ClickAsync();

                await Expect(Page.GetByRole(
                        AriaRole.Button,
                        new PageGetByRoleOptions { Name = "Đăng xuất" }))
                    .ToBeVisibleAsync();
            });
    }

    [RequiresRetailFlowBaseUrlFact]
    [Trait("Category", "ReadOnly")]
    [Trait("TestCaseId", "TC-PROD-001")]
    public async Task Products_page_displays_read_only_list()
    {
        await RunWithEvidenceAsync(
            nameof(Products_page_displays_read_only_list),
            async () =>
            {
                await Page.GotoAsync($"{BaseUrl}/Products");

                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions { Name = "Quản lý sản phẩm" }))
                    .ToBeVisibleAsync();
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
    [Trait("TestCaseId", "TC-CUST-001")]
    public async Task Customers_page_displays_read_only_list()
    {
        await RunWithEvidenceAsync(
            nameof(Customers_page_displays_read_only_list),
            async () =>
            {
                await Page.GotoAsync($"{BaseUrl}/Customers");

                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions { Name = "Quản lý khách hàng" }))
                    .ToBeVisibleAsync();
                await Expect(Page.GetByText("Tổng khách hàng"))
                    .ToBeVisibleAsync();
                await Expect(Page.Locator("table thead"))
                    .ToBeVisibleAsync();
            });
    }

    [RequiresConfirmedRetailFlowDatabaseFact]
    [Trait("Category", "RequiresConfirmedTestDatabase")]
    [Trait("TestCaseId", "TC-DASH-001")]
    public async Task Dashboard_displays_read_only_summary_for_admin()
    {
        await RunWithEvidenceAsync(
            nameof(Dashboard_displays_read_only_summary_for_admin),
            async () =>
            {
                await LoginAsAdminAsync();
                await Page.GotoAsync($"{BaseUrl}/Home/Index");

                await Expect(Page.GetByRole(
                        AriaRole.Heading,
                        new PageGetByRoleOptions { Name = "Dashboard" }))
                    .ToBeVisibleAsync();
                await Expect(Page.GetByText("Doanh thu hôm nay"))
                    .ToBeVisibleAsync();
                await Expect(Page.GetByText("Tổng khách hàng"))
                    .ToBeVisibleAsync();
            });
    }
}

public abstract class RetailFlowPageTest(ITestOutputHelper output)
    : PageTest
{
    private readonly ITestOutputHelper _output = output;

    protected string BaseUrl
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("RETAILFLOW_BASE_URL");

            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp
                    && uri.Scheme != Uri.UriSchemeHttps)
                || (uri.Host != "localhost" && uri.Host != "127.0.0.1"))
            {
                throw new InvalidOperationException(
                    "BLOCKED: Set RETAILFLOW_BASE_URL to an HTTP(S) localhost URL.");
            }

            return uri.ToString().TrimEnd('/');
        }
    }

    public override BrowserNewContextOptions ContextOptions() => new()
    {
        IgnoreHTTPSErrors = true
    };

    protected async Task LoginAsAdminAsync()
    {
        var username = Environment.GetEnvironmentVariable("RETAILFLOW_USERNAME");
        var password = Environment.GetEnvironmentVariable("RETAILFLOW_PASSWORD");

        if (string.IsNullOrWhiteSpace(username)
            || string.IsNullOrWhiteSpace(password))
        {
            throw new InvalidOperationException(
                "BLOCKED: Set RETAILFLOW_USERNAME and RETAILFLOW_PASSWORD in the test shell.");
        }

        await Page.GotoAsync($"{BaseUrl}/Account/Login");
        await Page.GetByLabel("Tên đăng nhập").FillAsync(username);
        await Page.GetByLabel("Mật khẩu").FillAsync(password);
        var loginResponse = await Page.RunAndWaitForResponseAsync(
            async () => await Page.GetByRole(
                    AriaRole.Button,
                    new PageGetByRoleOptions { Name = "Đăng nhập" })
                .ClickAsync(),
            response => response.Request.Method.Equals(
                    "POST",
                    StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(response.Url, UriKind.Absolute, out var uri)
                && uri.AbsolutePath.Equals(
                    "/Account/Login",
                    StringComparison.OrdinalIgnoreCase));

        if (loginResponse.Status == 400)
        {
            throw new InvalidOperationException(
                "Login POST returned HTTP 400; the request may have been rejected by antiforgery validation.");
        }

        var invalidCredentialsMessage = Page.GetByText(
            "Tên đăng nhập hoặc mật khẩu không chính xác.",
            new PageGetByTextOptions { Exact = true });

        if (await invalidCredentialsMessage.IsVisibleAsync())
        {
            throw new InvalidOperationException(
                "Login was rejected by the application. Check the configured credentials and the database used by this app.");
        }

        if (loginResponse.Status == 200)
        {
            throw new InvalidOperationException(
                "Login POST returned HTTP 200 without the authentication-rejection message; the login form may have been re-rendered because of validation.");
        }

        if (loginResponse.Status < 300 || loginResponse.Status >= 400)
        {
            throw new InvalidOperationException(
                $"Login POST returned unexpected HTTP {loginResponse.Status}.");
        }

        var authCookie = (await Context.CookiesAsync(BaseUrl))
            .SingleOrDefault(cookie => cookie.Name == "RetailFlow.Auth");

        if (authCookie == null)
        {
            throw new InvalidOperationException(
                "Login POST redirected, but the RetailFlow.Auth cookie was not created.");
        }

        if (!authCookie.HttpOnly || !authCookie.Secure)
        {
            throw new InvalidOperationException(
                "The authentication cookie did not have the expected HttpOnly and Secure flags.");
        }

        var finalPath = new Uri(Page.Url).AbsolutePath.TrimEnd('/');
        if (finalPath.Length == 0)
        {
            finalPath = "/";
        }

        if (!finalPath.Equals("/", StringComparison.OrdinalIgnoreCase)
            && !finalPath.Equals(
                "/Home/Index",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Login redirected to unexpected path '{finalPath}'; expected the Home/Index route.");
        }
    }

    protected async Task RunWithEvidenceAsync(
        string testName,
        Func<Task> test)
    {
        try
        {
            await test();
            await SaveEvidenceAsync(testName, "PASS", null);
            _output.WriteLine($"PASS: {testName}");
        }
        catch (Exception exception)
        {
            var message =
                $"{exception.GetType().Name}: {exception.Message}";
            _output.WriteLine($"FAIL: {testName} — {message}");

            try
            {
                await SaveEvidenceAsync(testName, "FAIL", message);
            }
            catch (Exception evidenceException)
            {
                _output.WriteLine(
                    $"BLOCKED: Could not save failure evidence ({evidenceException.GetType().Name}).");
            }

            throw;
        }
    }

    protected void LogSafeObservation(string observation)
    {
        _output.WriteLine(observation);
    }

    private async Task SaveEvidenceAsync(
        string testName,
        string status,
        string? error)
    {
        var root = FindRepositoryRoot();
        var directory = Path.Combine(root, "TestResults", "Playwright");
        Directory.CreateDirectory(directory);

        var safeName = string.Concat(testName.Select(character =>
            char.IsLetterOrDigit(character) ? character : '-'));
        var timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
        var fileBase = $"{safeName}-{status}-{timestamp}";

        await Page.ScreenshotAsync(new PageScreenshotOptions
        {
            Path = Path.Combine(directory, $"{fileBase}.png"),
            FullPage = true
        });

        var result = error == null
            ? $"Status: {status}{Environment.NewLine}Test: {testName}{Environment.NewLine}"
            : $"Status: {status}{Environment.NewLine}Test: {testName}{Environment.NewLine}Error: {error}{Environment.NewLine}";

        await File.WriteAllTextAsync(
            Path.Combine(directory, $"{fileBase}.txt"),
            result);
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
                "Could not locate web.slnx to write Playwright evidence.");
    }
}

public sealed class RequiresRetailFlowBaseUrlFactAttribute : FactAttribute
{
    public RequiresRetailFlowBaseUrlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("RETAILFLOW_BASE_URL")))
        {
            Skip = "BLOCKED: Set RETAILFLOW_BASE_URL before running this browser test.";
        }
    }
}

public sealed class RequiresConfirmedRetailFlowDatabaseFactAttribute
    : FactAttribute
{
    public RequiresConfirmedRetailFlowDatabaseFactAttribute()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("RETAILFLOW_DB_CONFIRMED"),
                "RetailFlowDB_Test",
                StringComparison.OrdinalIgnoreCase))
        {
            Skip = "BLOCKED: Confirm the running app uses RetailFlowDB_Test, then set RETAILFLOW_DB_CONFIRMED=RetailFlowDB_Test.";
            return;
        }

        if (string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("RETAILFLOW_BASE_URL"))
            || string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("RETAILFLOW_USERNAME"))
            || string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("RETAILFLOW_PASSWORD")))
        {
            Skip = "BLOCKED: Set RETAILFLOW_BASE_URL, RETAILFLOW_USERNAME, and RETAILFLOW_PASSWORD.";
        }
    }
}
