namespace web.PlaywrightTests;

internal sealed record RegressionFeatureResult(
    string TestCaseId,
    string Group,
    string Expected,
    string Actual,
    string Status,
    string Error,
    string Screenshot);

internal sealed class IntegratedRegressionRunState
{
    private readonly List<RegressionFeatureResult> _featureGroups =
    [
        new(
            "TC-DASH-REG-001",
            "Dashboard",
            "Independent SQL KPIs, 7-day chart, top 5 products and low-stock rows",
            "NOT_RUN",
            "BLOCKED",
            "",
            ""),
        new(
            "TC-RFM-REG-001",
            "RFM",
            "Independent Completed-order R/F/M scores, segments, no-order customer and segment filter",
            "NOT_RUN",
            "BLOCKED",
            "",
            ""),
        new(
            "TC-ANA-REG-001",
            "Analytics",
            "Independent Completed revenue, daily totals, top products and store totals; cancelled and SalesDaily separated",
            "NOT_RUN",
            "BLOCKED",
            "",
            ""),
        new(
            "TC-INV-REG-001",
            "Inventory",
            "Independent product/quantity/low-stock totals and exact low-stock product-code set",
            "NOT_RUN",
            "BLOCKED",
            "",
            "")
    ];

    public IReadOnlyList<RegressionFeatureResult> FeatureGroups => _featureGroups;

    public bool LoginPostObserved { get; private set; }

    public bool ShouldVerifyCleanup => LoginPostObserved;

    public bool CanSendLogout { get; private set; }

    public string CleanupStatus { get; private set; } = "NOT_REQUIRED";

    public void MarkLoginPostObserved()
    {
        LoginPostObserved = true;
        CleanupStatus = "PENDING";
    }

    public void MarkLogoutPostObserved()
    {
        if (!CanSendLogout)
        {
            throw new InvalidOperationException(
                "Logout POST cannot be observed before cleanup verification passes.");
        }

        CleanupStatus = "LOGOUT_POST_SENT";
    }

    public void MarkLogoutCompleted()
    {
        if (CleanupStatus != "LOGOUT_POST_SENT")
        {
            throw new InvalidOperationException(
                "Logout cleanup cannot complete before its POST is observed.");
        }

        CleanupStatus = "PASS";
    }

    public void MarkLogoutFailed() => CleanupStatus = "FAIL";

    public void SetCleanupVerification(bool authenticated, bool freshAntiforgeryForm)
    {
        CanSendLogout = LoginPostObserved && authenticated && freshAntiforgeryForm;
        CleanupStatus = CanSendLogout ? "VERIFIED_READY" : "CLEANUP_UNCONFIRMED";
    }

    public void MarkNotRunGroupsBlocked(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        for (var index = 0; index < _featureGroups.Count; index++)
        {
            var group = _featureGroups[index];
            if (group.Status == "BLOCKED" && group.Actual == "NOT_RUN")
            {
                _featureGroups[index] = group with { Error = reason };
            }
        }
    }

    public void SetFeatureResult(
        string testCaseId,
        string expected,
        string actual,
        string status,
        string error,
        string screenshot)
    {
        if (status is not ("PASS" or "FAIL"))
        {
            throw new ArgumentOutOfRangeException(nameof(status), "A run group must finish as PASS or FAIL.");
        }

        var index = _featureGroups.FindIndex(
            group => group.TestCaseId.Equals(testCaseId, StringComparison.Ordinal));
        if (index < 0)
        {
            throw new ArgumentException("Unknown feature group.", nameof(testCaseId));
        }

        var existing = _featureGroups[index];
        if (!existing.Expected.Equals(expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The feature group's expected criteria changed during execution.");
        }

        _featureGroups[index] = existing with
        {
            Actual = actual,
            Status = status,
            Error = error,
            Screenshot = screenshot
        };
    }

    public static bool IsAllowedPostSequence(IReadOnlyList<string> paths)
    {
        var loginCount = 0;
        var logoutCount = 0;
        var loginIndex = -1;
        var logoutIndex = -1;

        for (var index = 0; index < paths.Count; index++)
        {
            if (paths[index].Equals("/Account/Login", StringComparison.OrdinalIgnoreCase))
            {
                loginCount++;
                loginIndex = index;
            }
            else if (paths[index].Equals("/Account/Logout", StringComparison.OrdinalIgnoreCase))
            {
                logoutCount++;
                logoutIndex = index;
            }
            else
            {
                return false;
            }
        }

        return loginCount <= 1
            && logoutCount <= 1
            && (logoutCount == 0 || (loginCount == 1 && loginIndex < logoutIndex));
    }

    public static Exception PreservePrimaryFailure(Exception? primary, Exception cleanupFailure) =>
        primary ?? cleanupFailure;
}
