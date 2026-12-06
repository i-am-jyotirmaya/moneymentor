using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Dashboard;

namespace MoneyMentor.Application.Finance;

public enum FinanceQuestionKind
{
    TopSpendingCategory,
    CategorySpendTotal,
    Unknown,
    SpendingTotal,
    SpendingBreakdown,
    IncomeTotal,
    SemanticSearch
}

// Bounded provider output: never accepts SQL, identity, scope or monetary results.
public sealed record FinanceQueryPlan(
    string? Operation = null,
    string? PeriodStart = null,
    string? PeriodEnd = null,
    string? Category = null,
    string? Merchant = null,
    string? Account = null,
    string? Topic = null);

public sealed record FinanceQuestionRequest(
    string Text,
    Guid? HouseholdId,
    DateOnly? ReferenceDate,
    string? Locale,
    FinanceQueryPlan? Query = null);

public sealed record FinanceQuestionAnswerModel(
    FinanceQuestionKind Kind,
    string Question,
    string Answer,
    string Month,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string CurrencyCode,
    decimal? Amount,
    string? CategoryName,
    IReadOnlyCollection<CategorySpendSummaryModel> Categories);

public interface IFinanceQuestionService
{
    Task<FinanceQuestionAnswerModel> AnswerAsync(
        AppUserContext userContext,
        FinanceQuestionRequest request,
        CancellationToken cancellationToken);
}
