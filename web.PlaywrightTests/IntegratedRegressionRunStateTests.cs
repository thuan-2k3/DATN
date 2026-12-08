namespace web.PlaywrightTests;

public sealed class IntegratedRegressionRunStateTests
{
    [Fact]
    public void Starts_with_all_feature_groups_blocked_and_not_run()
    {
        var state = new IntegratedRegressionRunState();

        Assert.Collection(
            state.FeatureGroups,
            group => AssertFeatureNotRun(group, "TC-DASH-REG-001"),
            group => AssertFeatureNotRun(group, "TC-RFM-REG-001"),
            group => AssertFeatureNotRun(group, "TC-ANA-REG-001"),
            group => AssertFeatureNotRun(group, "TC-INV-REG-001"));
        Assert.Equal("NOT_REQUIRED", state.CleanupStatus);
        Assert.False(state.ShouldVerifyCleanup);
        state.SetCleanupVerification(authenticated: true, freshAntiforgeryForm: true);
        Assert.False(state.CanSendLogout);
        Assert.Equal("CLEANUP_UNCONFIRMED", state.CleanupStatus);
    }

    [Fact]
    public void Login_post_observation_allows_cleanup_verification_even_if_login_helper_failed()
    {
        var state = new IntegratedRegressionRunState();

        state.MarkLoginPostObserved();
        Assert.True(state.ShouldVerifyCleanup);
        Assert.False(state.CanSendLogout);
        Assert.Equal("PENDING", state.CleanupStatus);

        state.SetCleanupVerification(authenticated: true, freshAntiforgeryForm: true);

        Assert.True(state.CanSendLogout);
        Assert.Equal("VERIFIED_READY", state.CleanupStatus);
        state.MarkLogoutPostObserved();
        Assert.Equal("LOGOUT_POST_SENT", state.CleanupStatus);
        state.MarkLogoutCompleted();
        Assert.Equal("PASS", state.CleanupStatus);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Cleanup_requires_verified_session_and_fresh_antiforgery_form(
        bool authenticated,
        bool hasFreshAntiforgeryForm)
    {
        var state = new IntegratedRegressionRunState();
        state.MarkLoginPostObserved();

        state.SetCleanupVerification(authenticated, hasFreshAntiforgeryForm);

        Assert.False(state.CanSendLogout);
        Assert.Equal("CLEANUP_UNCONFIRMED", state.CleanupStatus);
    }

    [Fact]
    public void Logout_post_cannot_be_observed_before_cleanup_verification()
    {
        var state = new IntegratedRegressionRunState();
        state.MarkLoginPostObserved();

        Assert.Throws<InvalidOperationException>(state.MarkLogoutPostObserved);
        Assert.Equal("PENDING", state.CleanupStatus);
    }

    [Fact]
    public void Login_failure_keeps_groups_blocked_and_does_not_authorize_logout()
    {
        var state = new IntegratedRegressionRunState();
        state.MarkLoginPostObserved();
        state.SetCleanupVerification(authenticated: false, freshAntiforgeryForm: false);
        state.MarkNotRunGroupsBlocked("Login did not establish a session.");

        Assert.False(state.CanSendLogout);
        Assert.All(state.FeatureGroups, group =>
        {
            Assert.Equal("BLOCKED", group.Status);
            Assert.Equal("NOT_RUN", group.Actual);
            Assert.Equal("Login did not establish a session.", group.Error);
        });
    }

    [Fact]
    public void Failure_between_groups_preserves_finished_group_and_marks_remaining_not_run()
    {
        var state = new IntegratedRegressionRunState();
        state.SetFeatureResult(
            "TC-DASH-REG-001",
            "Independent SQL KPIs, 7-day chart, top 5 products and low-stock rows",
            "SQL and UI matched.",
            "PASS",
            "",
            "dash.png");

        state.MarkNotRunGroupsBlocked("Execution stopped between groups.");

        Assert.Equal("PASS", state.FeatureGroups[0].Status);
        Assert.Equal("SQL and UI matched.", state.FeatureGroups[0].Actual);
        Assert.All(state.FeatureGroups.Skip(1), group =>
        {
            Assert.Equal("BLOCKED", group.Status);
            Assert.Equal("NOT_RUN", group.Actual);
            Assert.Equal("Execution stopped between groups.", group.Error);
        });
    }

    [Fact]
    public void Cleanup_failure_does_not_replace_primary_failure()
    {
        var primary = new InvalidOperationException("feature assertion");
        var cleanup = new TimeoutException("logout");

        var result = IntegratedRegressionRunState.PreservePrimaryFailure(primary, cleanup);

        Assert.Same(primary, result);
    }

    [Fact]
    public void Post_allowlist_accepts_only_login_then_optional_logout_once()
    {
        Assert.True(IntegratedRegressionRunState.IsAllowedPostSequence([]));
        Assert.True(IntegratedRegressionRunState.IsAllowedPostSequence(["/Account/Login"]));
        Assert.True(IntegratedRegressionRunState.IsAllowedPostSequence(
            ["/Account/Login", "/Account/Logout"]));
        Assert.False(IntegratedRegressionRunState.IsAllowedPostSequence(["/Account/Logout"]));
        Assert.False(IntegratedRegressionRunState.IsAllowedPostSequence(
            ["/Account/Login", "/Account/Login"]));
        Assert.False(IntegratedRegressionRunState.IsAllowedPostSequence(
            ["/Account/Login", "/Account/Logout", "/Account/Logout"]));
        Assert.False(IntegratedRegressionRunState.IsAllowedPostSequence(["/Products/Create"]));
    }

    private static void AssertFeatureNotRun(RegressionFeatureResult group, string expectedId)
    {
        Assert.Equal(expectedId, group.TestCaseId);
        Assert.Equal("BLOCKED", group.Status);
        Assert.Equal("NOT_RUN", group.Actual);
    }
}
