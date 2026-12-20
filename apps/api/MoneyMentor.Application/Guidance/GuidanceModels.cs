using MoneyMentor.Application.AppUsers;

namespace MoneyMentor.Application.Guidance;

public record DeviceRegistration(Guid Installation, string Zone, string Platform, string? Token = null);
public record GuidanceRequest(string Action, Guid? HouseholdId = null, int? Revision = null,
    ReminderOptions? Reminder = null, DeviceRegistration? Device = null, InsightOptions? Insights = null,
    Guid? CategoryId = null, Guid? QuestionId = null, string? Version = null, string? CardId = null,
    Guid? InvitationId = null, Guid? TransactionId = null, int? Minute = null);
public record ReminderView(ReminderOptions Options, int Revision, string? Device, string? Zone,
    DateTimeOffset? PausedUntil, string? Blocked, CheckIn? Next, bool Available, bool Selected);
public record GuidanceView(ReminderView Reminder, InsightOptions Insights, int Revision, bool Available,
    Comparison? Following = null, Suggestion? Card = null, string? Message = null, Guid? FollowingId = null);
public interface IGuidanceService
{
    Task<GuidanceView> HandleAsync(AppUserContext user, GuidanceRequest request, CancellationToken ct);
}
public sealed class GuidanceException(string message) : Exception(message);
