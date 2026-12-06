using Microsoft.EntityFrameworkCore;
using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Dashboard;
using MoneyMentor.Application.Households;
using MoneyMentor.Application.Transactions;
using MoneyMentor.Domain.Entities;
using MoneyMentor.Domain.Enums;
using MoneyMentor.Infrastructure.Persistence;
using MoneyMentor.Infrastructure.Transactions;

namespace MoneyMentor.Infrastructure.Dashboard;

internal sealed class PostgresFinanceTransactionReader(
    MoneyMentorDbContext dbContext,
    IHouseholdAccessService householdAccessService, TransactionModelMapper mapper) : IFinanceTransactionReader
{
    public async Task<IReadOnlyCollection<TransactionModel>> ListMonthlyTransactionsAsync(
        AppUserContext userContext,
        Guid? householdId,
        DateOnly month,
        CancellationToken cancellationToken)
    {
        var periodStart = new DateOnly(month.Year, month.Month, 1);
        return (await ListPeriodTransactionsAsync(userContext, householdId, periodStart,
            periodStart.AddMonths(1).AddDays(-1), cancellationToken)).Transactions;
    }

    public async Task<FinanceTransactionPeriod> ListPeriodTransactionsAsync(
        AppUserContext userContext,
        Guid? householdId,
        DateOnly periodStart,
        DateOnly periodEnd,
        CancellationToken cancellationToken)
    {
        var householdAccess = await householdAccessService.ResolveAsync(
            userContext,
            householdId,
            requireWrite: false,
            cancellationToken);

        var transactions = await dbContext.Transactions
            .AsNoTracking()
            .Where(transaction => transaction.HouseholdId == householdAccess.HouseholdId
                && transaction.DeletedAt == null
                && transaction.TransactionDate >= periodStart
                && transaction.TransactionDate <= periodEnd
                && (transaction.UserProfileId == userContext.UserProfileId
                    || transaction.Visibility == TransactionVisibility.Household))
            .OrderByDescending(transaction => transaction.TransactionDate)
            .ThenByDescending(transaction => transaction.CreatedAt)
            .ToArrayAsync(cancellationToken);

        return new FinanceTransactionPeriod(householdAccess.CurrencyCode,
            await mapper.MapAsync(transactions, householdAccess.CurrencyCode, userContext.UserProfileId, cancellationToken));
    }

}
