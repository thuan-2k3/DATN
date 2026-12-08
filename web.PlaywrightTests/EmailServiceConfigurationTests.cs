using Microsoft.Extensions.Options;
using web.Services;

namespace web.PlaywrightTests;

public class EmailServiceConfigurationTests
{
    [Theory]
    [InlineData("", "configured-test-value")]
    [InlineData("sender@example.test", "")]
    public async Task Missing_smtp_credentials_fail_before_network_use(
        string senderEmail,
        string appPassword)
    {
        var service = new EmailService(
            Options.Create(new EmailSettings
            {
                SenderEmail = senderEmail,
                AppPassword = appPassword
            }));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SendAsync(
                "recipient@example.test",
                "test",
                "test"));
    }
}
