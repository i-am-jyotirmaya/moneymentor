using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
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
                if (!ValidAmount(data.Amount) || !TranscriptAmounts.Find(command.Text).Any(a => a.Amount == data.Amount)
                    || string.IsNullOrWhiteSpace(data.Name) || data.Name.Length > 100 || data.DurationMonths is <= 0 or > 1200
                    || !TryDate(data.Date, out var target) || (target is not null && target < user.CurrentDate) || !ValidCurrency(data.Currency, household.CurrencyCode))
                    return Reply(AssistantMessageStatus.NeedsClarification, FinanceInputIntent.AskGoalAdvice, "Please repeat the goal with its name, amount in your household currency, and optional deadline.");
                await access.ResolveAsync(user, household.HouseholdId, true, ct);
                var goal = await goals.CreateAsync(new(user, household.HouseholdId, data.Name, FinancialGoalType.Saving,
                    data.Amount!.Value, target ?? (data.DurationMonths is int months ? user.CurrentDate.AddMonths(months) : null), null, FinancialGoalPriority.Medium, false), ct);
                return Reply(AssistantMessageStatus.Responded, FinanceInputIntent.AskGoalAdvice, $"Created {goal.Name} with a target of {goal.TargetAmount:0.##}.") with { Goal = goal };
            case "CLARIFY":
                if (IncomeInputKeywordSets.IsSettlementIncome(ExpenseInputTextNormalizer.CreateTermSet(command.Text)))
                    return await ClarifyIncomeAsync(command, data, household.CurrencyCode, user.CurrentDate, ct);
                return Reply(AssistantMessageStatus.NeedsClarification, FinanceInputIntent.ClarificationResponse, "Please repeat your complete request with the missing details.");
            case "UNKNOWN":
                return Reply(AssistantMessageStatus.Unsupported, FinanceInputIntent.Unknown, "I can log transactions, answer finance questions and create savings goals.");
        }

        // Consume each mention once. Validate the complete batch before resolving accounts or saving.
        var amounts = TranscriptAmounts.Find(command.Text).Select(a => a.Amount).ToList();
        foreach (var action in parsed.Actions)
        {
            if (action.Data.Amount is decimal amount && amounts.Remove(amount)) continue;
            if (parsed.Actions.Count == 1 && string.Equals(data.Type, "income", StringComparison.OrdinalIgnoreCase))
                return await ClarifyIncomeAsync(command, data, household.CurrencyCode, user.CurrentDate, ct);
            return Reply(AssistantMessageStatus.NeedsClarification, FinanceInputIntent.ClarificationResponse,
                "Please repeat each transaction with its amount. Nothing was saved.");
        }

        var intents = new List<(TransactionIntent Intent, string? PaymentMethod)>();
        foreach (var action in parsed.Actions)
        {
            var d = action.Data;
            if (!TryKind(d.Type, out var kind) || !ValidAmount(d.Amount) || string.IsNullOrWhiteSpace(d.Description)
                || d.Description.Length > 1024 || d.Merchant?.Length > 256
                || !TryDate(d.Date, out var date) || date > user.CurrentDate || !ValidCurrency(d.Currency, household.CurrencyCode))
                return Reply(AssistantMessageStatus.NeedsClarification, FinanceInputIntent.ClarificationResponse, "Please repeat the complete transaction with its type, description, amount and optional account.");
            if (kind == TransactionKind.Purchase && user.RequireMerchantForExpenses && string.IsNullOrWhiteSpace(d.Merchant))
                return Reply(AssistantMessageStatus.NeedsClarification, FinanceInputIntent.ClarificationResponse, "Please repeat the complete purchase and include the merchant, as required by your settings.");
            if (!TryGetTranscriptPhrase(command.Text, d.Account, out var account)
                || !TryGetTranscriptPhrase(command.Text, d.CounterpartyAccount, out var counterparty)
                || !TryGetTranscriptPhrase(command.Text, d.PaymentMethod, out var paymentMethod))
                return Reply(AssistantMessageStatus.NeedsClarification, FinanceInputIntent.ClarificationResponse,
                    "Please repeat the transaction and say the account and payment method separately, if applicable.");
            intents.Add((new(kind, d.Amount!.Value, date ?? command.TransactionDate ?? user.CurrentDate)
            {
                HouseholdId = household.HouseholdId, SourceText = command.Text, InputMode = InputMode.Voice,
                Description = d.Description, Merchant = d.Merchant, AccountAlias = account, CounterpartyAccountAlias = counterparty
            }, paymentMethod));
        }
        await access.ResolveAsync(user, household.HouseholdId, true, ct);
        var visible = intents.Any(i => i.Intent.AccountAlias is not null || i.Intent.CounterpartyAccountAlias is not null)
            ? (await accounts.ListAsync(user, household.HouseholdId, ct)).Where(a => a.IsActive).ToArray()
            : [];
        for (var i = 0; i < intents.Count; i++)
        {
            var (intent, paymentMethod) = intents[i];
            var from = await ResolveAccountAsync(intent.AccountAlias, paymentMethod, visible, true, ct);
            var to = await ResolveAccountAsync(intent.CounterpartyAccountAlias, null, visible, false, ct);
            intents[i] = (intent with { AccountId = from.Id, AccountAlias = null, CounterpartyAccountId = to.Id,
                CounterpartyAccountAlias = null, PaymentChannel = from.Channel }, paymentMethod);
        }
        var saved = new List<TransactionModel>();
        foreach (var (intent, _) in intents)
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
        return Reply(AssistantMessageStatus.Responded, intents.All(i => i.Intent.EventKind == TransactionKind.Income) ? FinanceInputIntent.CreateIncome : FinanceInputIntent.CreateExpense, message)
            with { Transaction = saved.LastOrDefault(), Transactions = saved };
    }

    private static async Task<AssistantMessageResult> ClarifyIncomeAsync(AssistantMessageCommand command,
        VoiceActionData data, string currency, DateOnly today, CancellationToken ct)
    {
        // Reconstruct a missing-amount draft locally. Never retain a guessed value or
        // silently discard account information when the user replies with just a number.
        if (data.Account is null && data.PaymentMethod is null && data.CounterpartyAccount is null
            && ValidCurrency(data.Currency, currency) && TryDate(data.Date, out var date) && !(date > today))
        {
            var request = new IncomeInputParseRequest(command.Text, command.AuthProvider, command.AuthSubject,
                command.HouseholdId, command.InputMode, date ?? command.TransactionDate ?? today, currency, command.Locale);
            var income = await new HeuristicIncomeInputParser().ParseAsync(request, ct);
            if (income.Draft is { Amount: null } draft && (draft.SenderName is not null || draft.Reason is not null))
                return Reply(AssistantMessageStatus.NeedsClarification, FinanceInputIntent.ClarificationResponse,
                    $"{income.AssistantMessage} Reply with the amount or say cancel. Nothing was saved.")
                    with { ParsedIncomeDebug = draft };
        }
        return Reply(AssistantMessageStatus.NeedsClarification, FinanceInputIntent.ClarificationResponse,
            "How much did you receive? Please repeat the income with the amount. Nothing was saved.");
    }

    private async Task<(Guid? Id, PaymentChannel? Channel)> ResolveAccountAsync(string? alias, string? paymentMethod,
        FinancialAccountModel[] visible, bool resolvePaymentChannel, CancellationToken ct)
    {
        if (alias is null && paymentMethod is null) return (null, null);
        if (!jev.IsConfigured) throw new VoiceProviderException("Account resolution is not configured.", true);
        var questions = new Dictionary<string, JevQuestion>();
        var candidateIds = new Dictionary<string, Guid>();
        if (alias is not null)
        {
            var choices = new Dictionary<string, string> { ["none"] = "No matching or unambiguous configured account" };
            for (var i = 0; i < visible.Length; i++)
            {
                var account = visible[i];
                var key = $"account_{i}";
                choices[key] = $"{account.Name}; {account.AccountType}; aliases: {string.Join(", ", account.Aliases)}";
                candidateIds[key] = account.Id;
            }
            questions["account"] = JevQuestion.Choice(
                "Match the raw account phrase to a configured name or alias. Preserve distinctions such as savings, UPI card and credit card. A bank name with multiple plausible accounts is ambiguous. Choose none if no account clearly matches. Use the payment method only to disambiguate the named account.", choices);
        }
        var channels = Enum.GetValues<PaymentChannel>().ToDictionary(c => c.ToString(), c => c.ToString());
        if (resolvePaymentChannel)
            questions["payment_channel"] = JevQuestion.Choice(
                "Prefer the explicit payment_method phrase. If absent, use the account phrase only when it explicitly names an instrument used for this payment. NEFT, IMPS and RTGS are BankTransfer. An app alone can be ambiguous. Choose Unknown if the payment channel is unstated or unclear.", channels);
        try
        {
            var decision = await jev.DecideAsync(new { account = alias, payment_method = paymentMethod }, questions, ct, "account_resolution");
            Guid? id = null;
            if (alias is not null)
            {
                if (!decision.TryGetChoice("account", out var key, out _)) throw new JsonException();
                if (key != "none")
                {
                    if (!candidateIds.TryGetValue(key, out var accountId)) throw new JsonException();
                    id = accountId;
                }
            }
            if (!resolvePaymentChannel) return (id, null);
            if (!decision.TryGetChoice("payment_channel", out var channel, out _) || !channels.ContainsKey(channel))
                throw new JsonException();
            var payment = Enum.Parse<PaymentChannel>(channel);
            return (id, payment == PaymentChannel.Unknown ? null : payment);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        { throw new VoiceProviderException("Could not resolve the payment account. No transactions were saved."); }
    }

    private static bool TryGetTranscriptPhrase(string transcript, string? extracted, out string? phrase)
    {
        phrase = null;
        if (string.IsNullOrWhiteSpace(extracted)) return true;

        var hint = extracted.Trim();
        if (hint.Length > 128) return false;
        const string wordCharacter = @"[\p{L}\p{M}\p{N}]";
        var match = Regex.Match(transcript, $"(?<!{wordCharacter}){Regex.Escape(hint)}(?!{wordCharacter})",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success) return false;
        phrase = match.Value;
        return true;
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
