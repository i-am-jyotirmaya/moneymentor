using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MoneyMentor.Application.Guidance;

namespace MoneyMentor.Infrastructure.Guidance;

internal record PushResult(string Status, string? Receipt = null);
internal interface IReminderPush
{
    Task<PushResult> Send(string token, Guid id, DateTimeOffset expires, CancellationToken ct);
    Task<PushResult> Receipt(string reference, CancellationToken ct);
}

internal sealed class ExpoPush(HttpClient http) : IReminderPush
{
    public async Task<PushResult> Send(string token, Guid id, DateTimeOffset expires, CancellationToken ct)
    {
        var message = new { to = token, title = "Anything to log?", body = "Take a moment to catch up in Spndrr.",
            categoryId = "spndrr_log", channelId = "reminders", expiration = expires.ToUnixTimeSeconds(),
            data = new { invitationId = id } };
        using var response = await http.PostAsJsonAsync("send", new[] { message }, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests) return new("retry");
        if (!response.IsSuccessStatusCode) return new("unknown");
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return Parse(json.GetProperty("data")[0]);
    }

    public async Task<PushResult> Receipt(string reference, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync("getReceipts", new { ids = new[] { reference } }, ct);
        if (!response.IsSuccessStatusCode) return new("unknown");
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return json.GetProperty("data").TryGetProperty(reference, out var entry) ? Parse(entry) : new("unknown");
    }

    internal static PushResult Parse(JsonElement entry)
    {
        if (entry.GetProperty("status").GetString() == "ok")
            return new("accepted", entry.TryGetProperty("id", out var id) ? id.GetString() : null);
        if (entry.TryGetProperty("details", out var details) && details.TryGetProperty("error", out var error))
            return new(error.GetString() switch
            {
                "DeviceNotRegistered" => "invalid",
                "MessageRateExceeded" => "retry",
                _ => "rejected"
            });
        return new("rejected");
    }
}

internal sealed partial class PersonalGuidanceService
{
    // Commit the attempt before the network boundary. A crash or ambiguous
    // response consumes this slot. Only an explicit rejection can release it.
    public async Task<bool> ProcessOne(IReminderPush provider, ILogger logger, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var due = await db.Database.SqlQuery<Guid>($"""
            SELECT profile AS "Value" FROM app.personal_guidance WHERE due <= {now}
            ORDER BY due LIMIT 1 FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);
        if (due.Count == 0) return false;
        var id = due[0];
        var row = (await store.Lock(id, ct))!;
        var r = JsonSerializer.Deserialize<ReminderState>(row.Reminders)!;
        var f = JsonSerializer.Deserialize<FollowingState>(row.Following)!;
        if (r.Options.Mode != "Off") await PlanAsync(id, r, now, ct);
        var receipt = r.History.FirstOrDefault(h => h.Receipt != null && h.Sent <= now.AddMinutes(-15));
        var invitation = r.Pending;
        string? token = null;
        var reference = receipt?.Receipt;
        if (receipt != null) receipt.Receipt = null;
        else if (PushEnabled && invitation != null && invitation.Plan.At <= now
            && !(invitation.RetryAt > now) && row.ProtectedToken != null && invitation.Revision == r.Revision)
        {
            try { token = tokens.CreateProtector(id.ToString()).Unprotect(row.ProtectedToken); }
            catch (CryptographicException)
            {
                row.ClearDevice();
                r.Blocked = "Select a device with notifications enabled.";
            }
            r.Pending = null;
            if (token != null)
            {
                invitation.Sent = now;
                r.Counters.Add(new(now, invitation.Plan.Requested));
                r.History.Add(invitation);
                await PlanAsync(id, r, now, ct);
            }
        }
        await store.Save(row, r, f, now, PushEnabled, ct);
        await tx.CommitAsync(ct);
        if ((token == null && reference == null) || !PushEnabled) return true;

        var sent = receipt ?? invitation!;
        if (reference == null)
        {
            // The reservation consumed the slot. A concurrent logout, opt-out,
            // foreground hit or fresh transaction makes handoff unsafe.
            var unchanged = await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT 1 FROM app.personal_guidance
                 WHERE profile={id} AND token_hash={row.TokenHash}
                   AND (reminders->>'Revision')::int={sent.Revision}
                   AND (reminders->>'Active' IS NULL OR (reminders->>'Active')::timestamptz <= {clock.GetUtcNow().AddMinutes(-5)})
                   AND due > {clock.GetUtcNow()}) AS "Value"
                """).SingleAsync(ct);
            var handoff = clock.GetUtcNow();
            var local = TimeZoneInfo.FindSystemTimeZoneById(r.Zone!);
            if (!unchanged || !PushEnabled || handoff >= sent.Plan.At.AddMinutes(15)
                || ReminderPolicy.Day(handoff, local) != sent.Day
                || !r.Options.Allows(sent.Day, ReminderPolicy.Minute(handoff, local))
                || await Purchases(id).AnyAsync(t => t.CreatedAt >= handoff.AddMinutes(-90), ct)) return true;
        }
        PushResult result;
        try
        {
            result = reference != null ? await provider.Receipt(reference, ct)
                : await provider.Send(token!, sent.Id, sent.Plan.At.AddMinutes(15), ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { result = new("unknown"); }
        logger.LogInformation("Reminder provider {Mode} {Reason} {Outcome} policy {Policy}",
            r.Options.Mode, sent.Plan.Choice.Reason, result.Status, sent.Policy);
        await using var finish = await db.Database.BeginTransactionAsync(ct);
        var current = await store.Lock(id, ct);
        if (current == null || current.TokenHash != row.TokenHash) return true;
        var state = JsonSerializer.Deserialize<ReminderState>(current.Reminders)!;
        var attempt = state.History.SingleOrDefault(h => h.Id == sent.Id);
        if (attempt == null || attempt.Revision != state.Revision) return true;
        if (result.Status == "invalid")
        {
            state.Blocked = "Select a device with notifications enabled.";
            current.ClearDevice();
            state.Pending = null;
        }
        else if (reference == null && result.Status == "retry" && attempt.Retries < 2
            && clock.GetUtcNow().AddMinutes(5) < sent.Plan.At.AddMinutes(15))
        {
            state.Counters.Remove(new(attempt.Sent!.Value, attempt.Plan.Requested));
            state.History.Remove(attempt);
            attempt.Sent = null;
            attempt.RetryAt = clock.GetUtcNow().AddMinutes(2 << attempt.Retries++);
            state.Pending = attempt;
        }
        else attempt.Receipt = result.Receipt;
        await store.Save(current, state, JsonSerializer.Deserialize<FollowingState>(current.Following)!, clock.GetUtcNow(), PushEnabled, ct);
        await finish.CommitAsync(ct);
        return true;
    }
}

internal sealed class ReminderWorker(IServiceScopeFactory scopes, TimeProvider clock,
    ILogger<ReminderWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5), clock);
        do
        {
            try
            {
                for (var i = 0; i < 50; i++)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var service = scope.ServiceProvider.GetRequiredService<PersonalGuidanceService>();
                    if (!await service.ProcessOne(scope.ServiceProvider.GetRequiredService<IReminderPush>(), logger, stoppingToken)) break;
                }
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Reminder evaluation unavailable. Outstanding work will be checked on the next tick.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
