using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace MoneyMentor.Api.Endpoints.AccessReview;

public sealed class AccessReviewOptions
{
    public const string Section = "AccessReview";
    public const string OwnerPolicy = "AccessReviewOwner";
    public bool Enabled { get; init; }
    public string OwnerUserId { get; init; } = "";
    public string BookmarkKey { get; init; } = "";

    public bool IsOwner(ClaimsPrincipal principal) =>
        principal.Identity?.IsAuthenticated == true
        && Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var subject)
        && IsOwner(subject);

    public bool IsOwner(Guid subject) =>
        Enabled && Guid.TryParse(OwnerUserId, out var owner) && owner != Guid.Empty && subject == owner;

    public bool MatchesBookmark(string candidate) =>
        Enabled && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(BookmarkKey), Encoding.UTF8.GetBytes(candidate));

    public void Validate()
    {
        if (Enabled && (!Guid.TryParse(OwnerUserId, out var owner) || owner == Guid.Empty))
            throw new InvalidOperationException("AccessReview requires an explicit existing Identity user ID.");
        if (Enabled && (BookmarkKey.Length is < 24 or > 128
            || !BookmarkKey.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')))
            throw new InvalidOperationException("AccessReview requires a private random URL-safe bookmark key of 24–128 characters.");
    }
}
