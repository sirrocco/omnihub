namespace OmniHub.Connectors.FanCourier;

internal sealed class FanCourierOptions
{
    public const string SectionName = "Connectors:FanCourier";

    public string DefaultBaseUrl { get; set; } = "https://api.fancourier.ro";
    public bool AllowLocalEndpoints { get; set; }
    public int TokenBucketLimit { get; set; } = 30;
    public int TokensPerPeriod { get; set; } = 15;
    public int ReplenishmentPeriodSeconds { get; set; } = 1;
}
