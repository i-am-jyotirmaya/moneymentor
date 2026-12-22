namespace MoneyMentor.Api.Endpoints.Public;

public sealed class LandingWaitlistOptions
{
    public const string SectionName = "LandingWaitlist";
    public const string CorsPolicy = "LandingWaitlist";
    public bool Enabled { get; init; }
    public string[] AllowedOrigins { get; init; } = [];

    public void Validate(bool allowLoopback)
    {
        if (!Enabled) return;
        if (AllowedOrigins.Length == 0 || AllowedOrigins.Any(origin =>
                !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                || !string.Equals(origin, uri.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal)
                || !string.IsNullOrEmpty(uri.UserInfo)
                || origin.Contains('*')
                || (uri.IsLoopback
                    ? !allowLoopback || uri.Scheme is not ("http" or "https")
                    : uri.Scheme != "https")))
        {
            throw new InvalidOperationException(
                "LandingWaitlist requires explicit HTTPS origins (loopback HTTP only in development/testing).");
        }
    }
}
