using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using web.Models.Entities;
using web.Services;

namespace web.PlaywrightTests;

public class ForecastExceptionHandlingTests
{
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "{\"detail\":\"invalid input\"}", "400", "invalid input")]
    [InlineData(HttpStatusCode.InternalServerError, "{\"detail\":\"inference failed\"}", "500", "inference failed")]
    public async Task Forecast_api_errors_include_status_and_detail(
        HttpStatusCode statusCode,
        string body,
        string expectedStatus,
        string expectedDetail)
    {
        using var httpClient = CreateHttpClient(
            new CallbackHandler((_, _) => Task.FromResult(
                CreateResponse(statusCode, body))));
        var client = CreateApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.ForecastAsync(CreateRequest()));

        Assert.Contains(expectedStatus, exception.Message);
        Assert.Contains(expectedDetail, exception.Message);
    }

    [Fact]
    public async Task Forecast_api_malformed_json_is_not_treated_as_success()
    {
        using var httpClient = CreateHttpClient(
            new CallbackHandler((_, _) => Task.FromResult(
                CreateResponse(HttpStatusCode.OK, "{"))));
        var client = CreateApiClient(httpClient);

        await Assert.ThrowsAsync<JsonException>(
            () => client.ForecastAsync(CreateRequest()));
    }

    [Fact]
    public async Task Forecast_api_empty_forecast_is_rejected()
    {
        using var httpClient = CreateHttpClient(
            new CallbackHandler((_, _) => Task.FromResult(
                CreateResponse(
                    HttpStatusCode.OK,
                    "{\"success\":true,\"forecast\":[]}"))));
        var client = CreateApiClient(httpClient);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.ForecastAsync(CreateRequest()));
    }

    [Fact]
    public async Task Health_endpoint_http_error_includes_status()
    {
        using var httpClient = CreateHttpClient(
            new CallbackHandler((_, _) => Task.FromResult(
                CreateResponse(HttpStatusCode.ServiceUnavailable, "unavailable"))));
        var client = CreateApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetHealthAsync());

        Assert.Contains("503", exception.Message);
    }

    [Fact]
    public async Task Forecast_api_timeout_is_propagated()
    {
        using var httpClient = CreateHttpClient(
            new CallbackHandler(async (_, cancellationToken) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }));
        var client = CreateApiClient(httpClient, timeoutSeconds: 1);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.ForecastAsync(CreateRequest()));
    }

    [Theory]
    [InlineData(0, 1, 7)]
    [InlineData(1, 0, 7)]
    [InlineData(1, 1, 6)]
    [InlineData(1, 1, 30)]
    public async Task Invalid_forecast_inputs_are_rejected_before_api_or_database(
        int productId,
        int storeId,
        int days)
    {
        await using var db = new RetailFlowDBContext(
            new DbContextOptionsBuilder<RetailFlowDBContext>().Options);
        var service = new ForecastService(
            db,
            new UnexpectedForecastApiClient(),
            NullLogger<ForecastService>.Instance);

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.RunForecastAsync(
                productId,
                storeId,
                days,
                userId: null));
    }

    private static HttpClient CreateHttpClient(HttpMessageHandler handler)
    {
        return new HttpClient(handler);
    }

    private static ForecastApiClient CreateApiClient(
        HttpClient httpClient,
        int timeoutSeconds = 120)
    {
        return new ForecastApiClient(
            httpClient,
            Options.Create(new ForecastApiOptions
            {
                BaseUrl = "http://localhost",
                TimeoutSeconds = timeoutSeconds
            }),
            NullLogger<ForecastApiClient>.Instance);
    }

    private static ForecastApiRequest CreateRequest()
    {
        return new ForecastApiRequest
        {
            ProductId = "1",
            Days = 7
        };
    }

    private static HttpResponseMessage CreateResponse(
        HttpStatusCode statusCode,
        string body)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(
                body,
                Encoding.UTF8,
                "application/json")
        };
    }

    private sealed class CallbackHandler : HttpMessageHandler
    {
        private readonly Func<
            HttpRequestMessage,
            CancellationToken,
            Task<HttpResponseMessage>> _callback;

        public CallbackHandler(
            Func<
                HttpRequestMessage,
                CancellationToken,
                Task<HttpResponseMessage>> callback)
        {
            _callback = callback;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return _callback(request, cancellationToken);
        }
    }

    private sealed class UnexpectedForecastApiClient : IForecastApiClient
    {
        public Task<ForecastApiHealthResponse> GetHealthAsync(
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException(
                "The API client should not be called for invalid input.");
        }

        public Task<ForecastApiResponse> ForecastAsync(
            ForecastApiRequest request,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException(
                "The API client should not be called for invalid input.");
        }
    }
}
