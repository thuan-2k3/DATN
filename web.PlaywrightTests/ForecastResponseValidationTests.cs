using System.Globalization;
using web.Services;

namespace web.PlaywrightTests;

public class ForecastResponseValidationTests
{
    private static readonly DateOnly LastHistoryDate =
        new(2026, 12, 1);

    [Fact]
    public void Valid_response_preserves_order_and_nonnegative_quantities()
    {
        var response = CreateResponse();

        var result = ForecastResponseValidator.Validate(
            response,
            7,
            LastHistoryDate);

        Assert.Equal(7, result.Count);
        Assert.Equal(LastHistoryDate.AddDays(1), result[0].Date);
        Assert.Equal(LastHistoryDate.AddDays(7), result[^1].Date);
        Assert.All(result, item => Assert.True(item.Quantity >= 0));
    }

    [Fact]
    public void Response_metadata_must_match_requested_horizon()
    {
        var response = CreateResponse();
        response.ForecastDays = 14;

        Assert.Throws<InvalidOperationException>(
            () => ForecastResponseValidator.Validate(
                response,
                7,
                LastHistoryDate));
    }

    [Fact]
    public void Forecast_list_count_must_match_requested_horizon()
    {
        var response = CreateResponse();
        response.Forecast.RemoveAt(response.Forecast.Count - 1);

        Assert.Throws<InvalidOperationException>(
            () => ForecastResponseValidator.Validate(
                response,
                7,
                LastHistoryDate));
    }

    [Fact]
    public void First_forecast_date_must_follow_history_date()
    {
        var response = CreateResponse();
        response.Forecast[0].Date = LastHistoryDate
            .AddDays(2)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        Assert.Throws<InvalidOperationException>(
            () => ForecastResponseValidator.Validate(
                response,
                7,
                LastHistoryDate));
    }

    [Fact]
    public void Forecast_dates_must_be_in_order_and_consecutive()
    {
        var response = CreateResponse();
        (response.Forecast[0], response.Forecast[1]) =
            (response.Forecast[1], response.Forecast[0]);

        Assert.Throws<InvalidOperationException>(
            () => ForecastResponseValidator.Validate(
                response,
                7,
                LastHistoryDate));
    }

    [Fact]
    public void Duplicate_forecast_date_is_rejected()
    {
        var response = CreateResponse();
        response.Forecast[1].Date = response.Forecast[0].Date;

        Assert.Throws<InvalidOperationException>(
            () => ForecastResponseValidator.Validate(
                response,
                7,
                LastHistoryDate));
    }

    [Fact]
    public void Api_history_date_must_match_the_local_history_date()
    {
        var response = CreateResponse();
        response.LastHistoryDate = LastHistoryDate
            .AddDays(-1)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        Assert.Throws<InvalidOperationException>(
            () => ForecastResponseValidator.Validate(
                response,
                7,
                LastHistoryDate));
    }

    [Theory]
    [MemberData(nameof(InvalidPredictions))]
    public void Nonfinite_or_negative_prediction_is_rejected(double prediction)
    {
        var response = CreateResponse();
        response.Forecast[0].Prediction = prediction;

        Assert.Throws<InvalidOperationException>(
            () => ForecastResponseValidator.Validate(
                response,
                7,
                LastHistoryDate));
    }

    [Fact]
    public void Prediction_outside_decimal_range_is_rejected()
    {
        var response = CreateResponse();
        response.Forecast[0].Prediction = double.MaxValue;

        Assert.Throws<InvalidOperationException>(
            () => ForecastResponseValidator.Validate(
                response,
                7,
                LastHistoryDate));
    }

    public static IEnumerable<object[]> InvalidPredictions()
    {
        yield return new object[] { double.NaN };
        yield return new object[] { double.PositiveInfinity };
        yield return new object[] { -0.01d };
    }

    private static ForecastApiResponse CreateResponse()
    {
        return new ForecastApiResponse
        {
            Success = true,
            ForecastDays = 7,
            LastHistoryDate = LastHistoryDate.ToString(
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture),
            Forecast = Enumerable.Range(1, 7)
                .Select(day => new ForecastApiItem
                {
                    ProductId = "1",
                    Date = LastHistoryDate
                        .AddDays(day)
                        .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    Prediction = day
                })
                .ToList()
        };
    }
}
