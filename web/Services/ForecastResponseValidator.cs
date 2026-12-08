using System.Globalization;

namespace web.Services;

internal sealed record ValidatedForecastItem(
    ForecastApiItem Item,
    DateOnly Date,
    decimal Quantity);

internal static class ForecastResponseValidator
{
    public static IReadOnlyList<ValidatedForecastItem> Validate(
        ForecastApiResponse? response,
        int expectedDays,
        DateOnly lastHistoryDate)
    {
        if (expectedDays is not (7 or 14 or 28))
        {
            throw new ArgumentOutOfRangeException(nameof(expectedDays));
        }

        if (response == null || !response.Success)
        {
            throw new InvalidOperationException(
                "Python API không trả về kết quả dự báo hợp lệ.");
        }

        if (response.ForecastDays != expectedDays)
        {
            throw new InvalidOperationException(
                "Số ngày trong metadata của API không khớp horizon yêu cầu.");
        }

        if (response.Forecast == null ||
            response.Forecast.Count != expectedDays)
        {
            throw new InvalidOperationException(
                "Số ngày dự báo API trả về không khớp horizon yêu cầu.");
        }

        if (!string.IsNullOrWhiteSpace(response.LastHistoryDate) &&
            (!DateOnly.TryParseExact(
                 response.LastHistoryDate,
                 "yyyy-MM-dd",
                 CultureInfo.InvariantCulture,
                 DateTimeStyles.None,
                 out var responseLastHistoryDate) ||
             responseLastHistoryDate != lastHistoryDate))
        {
            throw new InvalidOperationException(
                "Ngày lịch sử cuối cùng trong response không khớp dữ liệu SQL.");
        }

        var parsedForecast = new List<ValidatedForecastItem>(expectedDays);
        var seenDates = new HashSet<DateOnly>();

        for (var index = 0; index < response.Forecast.Count; index++)
        {
            var item = response.Forecast[index];

            if (item == null ||
                !DateOnly.TryParseExact(
                    item.Date,
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var forecastDate))
            {
                throw new InvalidOperationException(
                    "API trả về ngày dự báo không hợp lệ.");
            }

            if (!seenDates.Add(forecastDate))
            {
                throw new InvalidOperationException(
                    "API trả về ngày dự báo bị trùng.");
            }

            if (forecastDate != lastHistoryDate.AddDays(index + 1))
            {
                throw new InvalidOperationException(
                    "Ngày dự báo phải liên tiếp, đúng thứ tự và bắt đầu sau ngày lịch sử cuối.");
            }

            if (!double.IsFinite(item.Prediction) ||
                item.Prediction < 0 ||
                !decimal.TryParse(
                    item.Prediction.ToString("R", CultureInfo.InvariantCulture),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var quantity))
            {
                throw new InvalidOperationException(
                    "Quantity dự báo phải hữu hạn, không âm và nằm trong giới hạn SQL.");
            }

            parsedForecast.Add(new ValidatedForecastItem(
                item,
                forecastDate,
                quantity));
        }

        return parsedForecast;
    }
}
