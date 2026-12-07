using System.Globalization;
using System.Text.Json;
using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Finance;
using MoneyMentor.Application.FinancialAccounts;
using MoneyMentor.Application.Goals;
using MoneyMentor.Application.Households;
using MoneyMentor.Application.InputParsing;
using MoneyMentor.Application.Jev;
using MoneyMentor.Application.Transactions;
using MoneyMentor.Domain.Enums;

namespace MoneyMentor.Application.Assistant;

public sealed class VoiceAssistantService(IVoiceActionParser parser, IAppUserProfileService profiles,
    IHouseholdAccessService access, IFinancialAccountService accounts, IJevClient jev,
    IFinancialEventService events, IFinanceQuestionService questions, IGoalService goals)
{
    public async Task<AssistantMessageResult> ProcessAsync(AssistantMessageCommand command, CancellationToken ct)
    {
        var user = await profiles.ResolveAsync(new(command.AuthProvider, command.AuthSubject, command.Email, command.DisplayName), ct);
        if (!user.HasCurrentPrivacyConsent) throw new InvalidOperationException("Privacy consent is required for voice processing.");
        var household = await access.ResolveAsync(user, command.HouseholdId, false, ct);
        // Follow-ups are resolved locally from an opaque, scoped context; never ask the LLM to invent missing history.
        if (FinanceQuestionParser.IsFollowUp(command.Text))
        {
            var followUp = await questions.AnswerAsync(user, new(command.Text, household.HouseholdId,
                command.TransactionDate ?? user.CurrentDate, command.Locale, ContextId: command.FinanceContextId), ct);
            return Reply(followUp.Kind == FinanceQuestionKind.Unknown ? AssistantMessageStatus.NeedsClarification : AssistantMessageStatus.Responded,
                FinanceInputIntent.AskFinanceQuestion, followUp.Answer) with { FinanceAnswer = followUp };
        }
        var parsed = await parser.ParseAsync(command.Text, command.TransactionDate ?? user.CurrentDate, household.CurrencyCode, ct);
        // Validate the whole response before performing any write. Mixed action batches are
        // deliberately not supported in the POC; they can otherwise partially execute.
        if (parsed.Actions.Any(a => a.Action is not ("LOG_TRANSACTION" or "ASK_QUESTION" or "QUERY_TRANSACTIONS" or "CREATE_GOAL" or "ASK_GOAL_ADVICE" or "CLARIFY" or "UNKNOWN")))
            return Reply(AssistantMessageStatus.Unsupported, FinanceInputIntent.Unknown, "That action is not supported yet.");
        if (parsed.Actions.Count > 1 && parsed.Actions.Any(a => a.Action != "LOG_TRANSACTION"))
            return Reply(AssistantMessageStatus.NeedsClarification, FinanceInputIntent.Unknown, "Please ask one question or goal at a time.");
        var first = parsed.Actions[0];
        var data = first.Data;
        switch (first.Action)
        {
            case "ASK_QUESTION":
            case "QUERY_TRANSACTIONS":
                var question = data.Question ?? command.Text;
                var answer = await questions.AnswerAsync(user, new(question, household.HouseholdId,
                    command.TransactionDate ?? user.CurrentDate, command.Locale, data.Query, command.FinanceContextId), ct);
                return Reply(answer.Kind == FinanceQuestionKind.Unknown ? AssistantMessageStatus.NeedsClarification : AssistantMessageStatus.Responded,
                    FinanceInputIntent.AskFinanceQuestion, answer.Answer) with { FinanceAnswer = answer };
            case "ASK_GOAL_ADVICE":
                var active = (await goals.ListAsync(user, household.HouseholdId, ct)).Where(g => g.Status == FinancialGoalStatus.Active).Take(3).ToArray();
                return Reply(AssistantMessageStatus.Responded, FinanceInputIntent.AskGoalAdvice,
                    active.Length == 0 ? "You have no active goals yet." : string.Join(" ", active.Select(g => $"{g.Name}: {g.RemainingAmount:0.##} remaining; " + (g.RequiredMonthlyContribution is decimal monthly ? $"{monthly:0.##} per month." : "set a target date to calculate the monthly contribution."))));
            case "CREATE_GOAL":
                if (!ValidAmount(data.Amount) || string.IsNullOrWhiteSpace(data.Name) || data.Name.Length > 100 || data.DurationMonths is <= 0 or > 1200
                    || !TryDate(data.Date, out var target) || (target is not null && target < user.CurrentDate) || !ValidCurrency(data.Currency, household.CurrencyCode))
                    return Reply(AssistantMessageStatus.NeedsClarification, FinanceInputIntent.AskGoalAdvice, "Please repeat the goal with its name, amount in your household currency, and optional deadline.");
                await access.ResolveAsync(user, household.HouseholdId, true, ct);
                var goal = await goals.CreateAsync(new(user, household.HouseholdId, data.Name, FinancialGoalType.Saving,
                    data.Amount!.Value, target ?? (data.DurationMonths is int months ? user.CurrentDate.AddMonths(months) : null), null, FinancialGoalPriority.Medium, false), ct);
                return Reply(AssistantMessageStatus.Responded, FinanceInputIntent.AskGoalAdvice, $"Created {goal.Name} with a target of {goal.TargetAmount:0.##}.") with { Goal = goal };
            case "CLARIFY":
                return Reply(AssistantMessageStatus.NeedsClarification, FinanceInputIntent.ClarificationResponse, "Please repeat your complete request with the missing details.");
            case "UNKNOWN":
                return Reply(AssistantMessageStatus.Unsupported, FinanceInputIntent.Unknown, "I can log transactions, answer finance questions and create savings goals.");
        }

        var intents = new List<TransactionIntent>();
        foreach (var action in parsed.Actions)
        {
            var d = action.Data;
            if (!TryKind(d.Type, out var kind) || !ValidAmount(d.Amount) || string.IsNullOrWhiteSpace(d.Description)
                || d.Description.Length > 1024 || d.Account?.Length > 128 || d.CounterpartyAccount?.Length > 128 || d.Merchant?.Length > 256
                || !TryDate(d.Date, out var date) || date > user.CurrentDate || !ValidCurrency(d.Currency, household.CurrencyCode))
                return Reply(AssistantMessageStatus.NeedsClarification, FinanceInputIntent.ClarificationResponse, "Please repeat the complete transaction with its type, description, amount and optional account.");
            if (kind == TransactionKind.Purchase && user.RequireMerchantForExpenses && string.IsNullOrWhiteSpace(d.Merchant))
                return Reply(AssistantMessageStatus.NeedsClarification, FinanceInputIntent.ClarificationResponse, "Please repeat the complete purchase and include the merchant, as required by your settings.");
            intents.Add(new(kind, d.Amount!.Value, date ?? command.TransactionDate ?? user.CurrentDate)
            {
                HouseholdId = household.HouseholdId, SourceText = command.Text, InputMode = InputMode.Voice,
                Description = d.Description, Merchant = d.Merchant, AccountAlias = d.Account, CounterpartyAccountAlias = d.CounterpartyAccount
            });
        }
        await access.ResolveAsync(user, household.HouseholdId, true, ct);
        if (intents.Any(i => !string.IsNullOrWhiteSpace(i.AccountAlias) || !string.IsNullOrWhiteSpace(i.CounterpartyAccountAlias)))
        {
            var visible = (await accounts.ListAsync(user, household.HouseholdId, ct)).Where(a => a.IsActive).ToArray();
            for (var i = 0; i < intents.Count; i++)
            {
                var intent = intents[i];
                var from = await ResolveAccountAsync(intent.AccountAlias, visible, ct);
                var to = await ResolveAccountAsync(intent.CounterpartyAccountAlias, visible, ct);
                intents[i] = intent with { AccountId = from.Id, AccountAlias = null, CounterpartyAccountId = to.Id,
                    CounterpartyAccountAlias = null, PaymentChannel = from.Channel ?? to.Channel };
            }
        }
        var saved = new List<TransactionModel>();
        foreach (var intent in intents)
        {
            try { saved.Add(await events.SaveAsync(user, intent, ct)); }
            catch (FinancialTransactionValidationException)
            {
                return Reply(AssistantMessageStatus.NeedsClarification, FinanceInputIntent.ClarificationResponse,
                    saved.Count == 0 ? "I could not verify that transaction. Please repeat it with more details." : $"Saved {saved.Count} of {intents.Count} transactions. Check your history and resubmit only the unsaved items.")
                    with { Transaction = saved.LastOrDefault(), Transactions = saved };
            }
        }
        var message = string.Join(" ", saved.Select(t => $"Tracked {t.CurrencyCode} {t.Amount:0.##} for {t.Description}."));
        return Reply(AssistantMessageStatus.Responded, intents.All(i => i.EventKind == TransactionKind.Income) ? FinanceInputIntent.CreateIncome : FinanceInputIntent.CreateExpense, message)
            with { Transaction = saved.LastOrDefault(), Transactions = saved };
    }

    private async Task<(Guid? Id, PaymentChannel? Channel)> ResolveAccountAsync(string? alias, FinancialAccountModel[] visible, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(alias)) return (null, null);
        if (!jev.IsConfigured) throw new VoiceProviderException("Account resolution is not configured.", true);
        var choices = visible.Select((a, i) => (a, key: $"account_{i}")).ToDictionary(x => x.key, x => $"{x.a.Name}; {x.a.AccountType}; aliases: {string.Join(", ", x.a.Aliases)}");
        choices["none"] = "No matching or unambiguous configured account";
        var channels = Enum.GetValues<PaymentChannel>().ToDictionary(c => c.ToString(), c => c.ToString());
        try
        {
            var decision = await jev.DecideAsync(new { account = alias }, new Dictionary<string, JevQuestion>
            {
                ["account"] = JevQuestion.Choice("Select the matching configured account. Prefer the full name or alias, including UPI/card words. Never guess if ambiguous.", choices),
                ["payment_channel"] = JevQuestion.Choice("Identify the payment method explicitly indicated by the account phrase; Unknown if not stated.", channels)
            }, ct, "account_resolution");
            if (!decision.TryGetChoice("account", out var key, out _) || !choices.ContainsKey(key)
                || !decision.TryGetChoice("payment_channel", out var channel, out _) || !channels.ContainsKey(channel))
                throw new JsonException();
            var id = key == "none" ? (Guid?)null : visible[int.Parse(key.AsSpan("account_".Length), CultureInfo.InvariantCulture)].Id;
            var payment = Enum.Parse<PaymentChannel>(channel);
            return (id, payment == PaymentChannel.Unknown ? null : payment);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        { throw new VoiceProviderException("Could not resolve the payment account. No transactions were saved."); }
    }

    private static bool ValidAmount(decimal? amount) => amount is > 0 and <= 999999999999m && decimal.Round(amount.Value, 2) == amount;
    private static bool ValidCurrency(string? currency, string expected) => currency is null || currency.Equals(expected, StringComparison.OrdinalIgnoreCase);
    private static bool TryDate(string? value, out DateOnly? date)
    {
        date = null;
        if (value is null) return true;
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) return false;
        date = parsed; return true;
    }
    private static bool TryKind(string? type, out TransactionKind kind)
    {
        if (string.Equals(type, "expense", StringComparison.OrdinalIgnoreCase)) { kind = TransactionKind.Purchase; return true; }
        return Enum.TryParse(type, true, out kind) && Enum.IsDefined(kind) && !int.TryParse(type, out _);
    }
    private static AssistantMessageResult Reply(AssistantMessageStatus status, FinanceInputIntent intent, string message) => new(status, intent, message, null, null, null, []);
}
