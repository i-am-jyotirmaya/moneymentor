using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Guidance;
using MoneyMentor.Application.Households;
using MoneyMentor.Domain.Enums;
using MoneyMentor.Infrastructure.Persistence;
using Npgsql;

namespace MoneyMentor.Infrastructure.Guidance;

internal sealed partial class PersonalGuidanceService(MoneyMentorDbContext db, IHouseholdAccessService access,
    IDataProtectionProvider protection, TimeProvider clock, IConfiguration configuration, GuidanceStore store) : IGuidanceService
{
    private readonly IDataProtector tokens = protection.CreateProtector("Spndrr.ReminderInstallation.v1");
    private bool PushEnabled => configuration.GetValue<bool>("Guidance:Reminders");
    private bool CardsEnabled => configuration.GetValue<bool>("Guidance:Following");
    private static GuidanceException Stale() => new("This has changed. Refresh and try again.");

    public async Task<GuidanceView> HandleAsync(AppUserContext user, GuidanceRequest req, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var id = user.UserProfileId;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = await store.Lock(id, ct, req.Action is "reminders" or "insights");
        var r = JsonSerializer.Deserialize<ReminderState>(row?.Reminders ?? "{}")!;
        var f = JsonSerializer.Deserialize<FollowingState>(row?.Following ?? "{}")!;
        var device = req.Device;
        bool Selected() => device != null && row?.Installation == device.Installation;
        var normalized = UserTimeZone.TryNormalize(user.TimeZone, out var zone);
        var today = normalized ? ReminderPolicy.Day(now, TimeZoneInfo.FindSystemTimeZoneById(zone)) : user.CurrentDate;
        string? message = null;
        Comparison? comparison = null;
        Suggestion? card = null;
        if (req.Action is "reminders" or "resetReminder" or "pauseReminder" or "resumeReminder")
        {
            if (req.Revision != r.Revision || row == null) throw Stale();
            if (req.Action == "reminders")
            {
                if (req.Reminder is not { Valid: true } options) throw new GuidanceException("Check days, time, quiet hours and weekly limit.");
                if (options.Mode == "Off")
                {
                    r = new() { Counters = r.Counters, Revision = r.Revision + 1 };
                    row.ClearDevice();
                    await store.ClearObservations(id, ct);
                }
                else
                {
                    if (!PushEnabled || !normalized || device == null ||
                        !UserTimeZone.TryNormalize(device.Zone, out var deviceZone) || deviceZone != zone)
                        throw new GuidanceException("Confirm the device time zone in Settings before enabling reminders.");
                    await access.ResolveAsync(user, user.PersonalHouseholdId, true, ct);
                    if (r.Options.Mode != options.Mode)
                    {
                        r = new() { Counters = r.Counters, Revision = r.Revision, Enrolled = now, Finished = r.Finished };
                        await store.ClearObservations(id, ct);
                    }
                    r.Options = options;
                    r.Active = now;
                    if (r.Registered < now.AddDays(-30)) r.Blocked = null;
                    r.Zone = zone;
                    Register(row, r, device, now);
                    r.Revision++;
                    r.Pending = null;
                }
            }
            else
            {
                if (r.Options.Mode == "Off") throw Stale();
                r.Pending = null;
                if (req.Action == "resetReminder") { r.Reset(now); await store.ClearObservations(id, ct); }
                if (req.Action == "pauseReminder") r.PausedUntil = now.AddDays(7);
                if (req.Action == "resumeReminder")
                {
                    if (!Selected() || !PushEnabled || device?.Token == null) throw Stale();
                    Register(row, r, device, now);
                    if (r.Blocked != null) r.LastBreak = now;
                    r.Blocked = null;
                    r.PausedUntil = null;
                }
                r.Revision++;
            }
        }
        else if (req.Action is "active" or "unregister" or "rotate")
        {
            if (row != null && r.Options.Mode != "Off")
            {
                if (req.Action == "active") r.Active = now;
                if (Selected() && device != null)
                {
                    if (req.Action == "unregister" || device.Token == null)
                    {
                        row.ClearDevice();
                        r.Pending = null;
                        r.Blocked = "Select a device with notifications enabled.";
                        r.Revision++;
                    }
                    else if (PushEnabled) Register(row, r, device, now);
                }
            }
        }
        else if (req.Action is "insights" or "resetInsights")
        {
            if (row == null || req.Revision != f.Revision) throw Stale();
            if (req.Action == "resetInsights") f.ResetLearning();
            else if (req.Insights is { Valid: true } o && (CardsEnabled || !o.Enabled))
            {
                if (!o.Enabled) f = new() { Revision = f.Revision };
                else
                {
                    f.Since ??= now;
                    if (!o.Learn) f.ResetLearning();
                    if (f.Options.Paused && !o.Paused) f.Resumed = now;
                    f.Options = o;
                }
            }
            else throw new GuidanceException("Check your suggestion preferences.");
            f.Revision++;
        }
        else if (req.Action is "log" or "later" or "bad" or "nothing" or "saved" or "earlier" or "now")
        {
            if (!PushEnabled || !Selected() || !normalized || r.Zone != zone || r.DeviceZone != zone
                || !UserTimeZone.TryNormalize(device?.Zone, out var currentZone) || currentZone != zone
                || r.Options.Mode == "Off" || r.Blocked != null || r.PausedUntil > now) throw Stale();
            await access.ResolveAsync(user, user.PersonalHouseholdId, true, ct);
            message = await RespondAsync(id, r, req, now, ct);
        }
        else if (req.Action == "stop" && req.QuestionId is Guid questionId && f.Question?.Id == questionId
            && req.HouseholdId == null)
        {
            f.Question = null;
        }
        else if (req.Action != "settings")
        {
            if (req.HouseholdId != user.PersonalHouseholdId || !normalized) throw Stale();
            var workspace = await access.ResolveAsync(user, req.HouseholdId, true, ct);
            if (workspace.Kind != HouseholdKind.Personal || workspace.CurrencyCode != user.CurrencyCode) throw Stale();
            if (CardsEnabled && f.Options.Enabled)
                (comparison, card) = await FollowingAsync(user, f, req, now, today, zone, ct);
            else if (req.Action != "dashboard") throw Stale();
        }

        if (row != null)
        {
            if (r.Options.Mode != "Off" && (row.Due <= now || req.Action is not ("active" or "rotate" or "dashboard" or "shown") || r.Pending == null && Selected()))
                await PlanAsync(id, r, now, ct);
            if (!PushEnabled || r.Zone != zone || r.DeviceZone != zone) r.Pending = null;
            try { await store.Save(row, r, f, now, PushEnabled, ct); }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
            { throw new GuidanceException("This installation is registered to another profile. Sign out there first."); }
        }
        await tx.CommitAsync(ct);
        var blocked = r.Zone != null && (r.Zone != zone || r.DeviceZone != zone)
            ? "Time zone changed. Confirm your profile time zone and save reminders again." : r.Blocked;
        return new(new(r.Options, r.Revision, r.Device, r.Zone, r.PausedUntil, blocked,
            r.Pending?.Plan, PushEnabled, Selected()), f.Options, f.Revision, CardsEnabled, comparison, card, message,
            f.Question?.Id);
    }

    private void Register(GuidanceRow row, ReminderState r, DeviceRegistration device, DateTimeOffset now)
    {
        if (device.Installation == Guid.Empty || device.Platform is not ("ios" or "android")
            || device.Token is not { Length: <= 256 } token
            || !Regex.IsMatch(token, @"\AExpo(nent)?PushToken\[[a-zA-Z0-9_-]+\]\z"))
            throw new GuidanceException("Check notification permission on this device.");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        if (row.TokenHash != hash || row.Installation != device.Installation)
        {
            row.ProtectedToken = tokens.CreateProtector(row.Profile.ToString()).Protect(token);
            row.TokenHash = hash;
            row.Installation = device.Installation;
            r.Pending = null;
            r.Revision++;
        }
        r.Device = device.Platform;
        r.DeviceZone = UserTimeZone.TryNormalize(device.Zone, out var normalized) ? normalized : null;
        r.Registered = now;
        if (r.Blocked == "Select a device with notifications enabled.") r.Blocked = null;
    }
}
