namespace ouRoute.Shared.Models;

public static class PricingCalculator
{
    public const int MinDays = 6;
    public const int MaxSliderDays = 180;
    public const int YearDays = 365;

    public static (int FinalPrice, int SavingsPercent) CalculatePrice(int days)
    {
        const decimal baseRate = 1.70m;
        decimal floorRate = (days >= 365) ? 0.90m : 1.20m;
        decimal total = 0m;

        for (int d = 1; d <= days; d++)
        {
            decimal dayRate = Math.Max(floorRate, baseRate - (d / 5) * 0.02m);
            total += dayRate;
        }

        int finalPrice = Math.Max(10, (int)Math.Round(total, MidpointRounding.AwayFromZero));
        decimal baseTotal = days * baseRate;
        int savingsPercent = baseTotal > 0m
            ? Math.Max(0, (int)Math.Round((1m - (finalPrice / baseTotal)) * 100m, MidpointRounding.AwayFromZero))
            : 0;

        return (finalPrice, savingsPercent);
    }
}
