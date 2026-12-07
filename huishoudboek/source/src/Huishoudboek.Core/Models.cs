namespace Huishoudboek.Core;

public enum AccountKind { Current, Savings, Investment }
public enum TransactionKind { Normal, Transfer, Mortgage }
public enum MortgageRateConvention { NominalAnnual, EffectiveAnnual, Monthly }
public enum PaymentFrequency { Monthly, Quarterly, Yearly, Once }
public enum PaymentAmountMode { Fixed, Variable }
public enum AllocationTreatment { Ordinary, Refund, Reimbursement }
public enum CategoryPurpose { Normal, Savings, OwnAccountMovement }

public sealed record Owner
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
}

public sealed record Account
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public AccountKind Kind { get; set; }
    public string BankReference { get; set; } = "";
    public List<Guid> OwnerIds { get; set; } = [];
    public decimal OpeningBalance { get; set; }
    public DateOnly OpeningDate { get; set; } = DateOnly.FromDateTime(DateTime.Today);
    public decimal? SavingsGoal { get; set; }
    public decimal MinimumCashBuffer { get; set; }
    public bool IncludeInFreedom { get; set; } = true;
    public decimal EarmarkedAmount { get; set; }
}

public sealed record Category
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public Guid? ParentId { get; set; }
    public decimal MonthlyBudget { get; set; }
    public CategoryPurpose Purpose { get; set; }
    public bool IsEssential { get; set; }
    public bool IsExceptional { get; set; }
    public string? Icon { get; set; }
}

public sealed record InsightSettings
{
    public int BufferTargetMonths { get; set; } = 6;
    // Null is a legacy setting; an empty selection deliberately disables automatic spending estimates.
    public List<Guid>? SpendingForecastCategoryIds { get; set; }
}

public sealed record BudgetOverride
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CategoryId { get; set; }
    public int Year { get; set; }
    public int Month { get; set; }
    public decimal Amount { get; set; }
}

public sealed record Transaction
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AccountId { get; set; }
    public DateOnly Date { get; set; } = DateOnly.FromDateTime(DateTime.Today);
    public string Description { get; set; } = "";
    public string UserDescription { get; set; } = "";
    public string RecognizedName { get; set; } = "";
    public Guid? RecognitionRuleId { get; set; }
    public decimal Amount { get; set; }
    public Guid? CategoryId { get; set; }
    public TransactionKind Kind { get; set; }
    public Guid? CounterAccountId { get; set; }
    public decimal PrincipalComponent { get; set; }
    public Guid? RecurringPaymentId { get; set; }
    public DateOnly? RecurringOccurrenceDate { get; set; }
    public Guid? ImportBatchId { get; set; }
    public decimal? StatementBalance { get; set; }
}

/// <summary>Reporting allocations only; the parent bank entry retains its original cash effect.</summary>
public sealed record TransactionAllocation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TransactionId { get; set; }
    public decimal Amount { get; set; }
    public Guid? CategoryId { get; set; }
    public string Note { get; set; } = "";
    public AllocationTreatment Treatment { get; set; }
    public Guid? OriginalTransactionId { get; set; }
    public Guid? OriginalAllocationId { get; set; }
    public Guid? ReimbursementClaimId { get; set; }
}

/// <summary>An expectation, not a bank entry or spendable cash. Expenses remain until paid.</summary>
public sealed record ReimbursementClaim
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ExpenseTransactionId { get; set; }
    public Guid? ExpenseAllocationId { get; set; }
    public string Counterparty { get; set; } = "";
    public decimal ExpectedAmount { get; set; }
    public DateOnly? DueDate { get; set; }
    public string Note { get; set; } = "";
    public bool IsClosed { get; set; }
}

public sealed record RecurringPayment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public Guid AccountId { get; set; }
    public Guid? CategoryId { get; set; }
    public decimal Amount { get; set; }
    public int DayOfMonth { get; set; } = 1;
    public PaymentFrequency Frequency { get; set; }
    public decimal MatchTolerance { get; set; } = 0.01m;
    public PaymentAmountMode AmountMode { get; set; }
    public int MatchWindowDays { get; set; } = 5;
    public DateOnly StartDate { get; set; } = DateOnly.FromDateTime(DateTime.Today);
    public DateOnly? EndDate { get; set; }
    public string MatchText { get; set; } = "";
    public bool IsMortgage { get; set; }
}

/// <summary>A reporting-only decision about two existing entries; never changes their account effects.</summary>
public sealed record TransferMatch
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DebitTransactionId { get; set; }
    public Guid CreditTransactionId { get; set; }
    public bool IsConfirmed { get; set; } = true;
}

public sealed record CategorizationRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Contains { get; set; } = "";
    public Guid? CategoryId { get; set; }
    public string Name { get; set; } = "";
    public Guid? AccountId { get; set; }
    public PaymentDirection Direction { get; set; }
    public Guid? RecurringPaymentId { get; set; }
    // Retains legacy planning normalization; ordinary category rules use literal substrings.
    public bool NormalizeText { get; set; }
}

public enum PaymentDirection { Any = 0, Outgoing = -1, Incoming = 1 }

public sealed record InvestmentValuation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AccountId { get; set; }
    public DateOnly Date { get; set; } = DateOnly.FromDateTime(DateTime.Today);
    // Securities only. The account's cash balance is calculated separately.
    public decimal SecuritiesValue { get; set; }
}

public sealed record Mortgage
{
    public string Name { get; set; } = "Hypotheek";
    public List<Guid> OwnerIds { get; set; } = [];
    public decimal ReferencePrincipal { get; set; }
    public DateOnly ReferenceDate { get; set; } = DateOnly.FromDateTime(DateTime.Today);
    public decimal AnnualInterestPercent { get; set; }
    // Missing fields in older administrations preserve the nominal annual calculation.
    public MortgageRateConvention RateConvention { get; set; }
    public decimal? MonthlyInterestPercent { get; set; }
    public decimal MonthlyPayment { get; set; }
    public int RemainingMonths { get; set; } = 360;
    public DateOnly? FixedRateUntil { get; set; }
}

public sealed record ImportBatch
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string FileName { get; set; } = "";
    public Guid AccountId { get; set; }
    public DateTime ImportedAt { get; set; } = DateTime.Now;
    public int RowCount { get; set; }
    public bool Undone { get; set; }
    public DateOnly? CoverageFrom { get; set; }
    public DateOnly? CoverageThrough { get; set; }
}

/// <summary>Explicit account-history confirmation, independent of any file import or balance check.</summary>
public sealed record AccountStatementPeriod
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AccountId { get; set; }
    public DateOnly From { get; set; }
    public DateOnly Through { get; set; }
    public string BankDataFingerprint { get; set; } = "";
}

public sealed record ImportProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string DateColumn { get; set; } = "";
    public string DescriptionColumn { get; set; } = "";
    public string ExtraDescriptionColumn { get; set; } = "";
    public string AmountColumn { get; set; } = "";
    public string DebitColumn { get; set; } = "";
    public string CreditColumn { get; set; } = "";
    public string DirectionColumn { get; set; } = "";
    public string CurrencyColumn { get; set; } = "";
    public string AccountReferenceColumn { get; set; } = "";
    // Retained for database compatibility; statement imports do not link counterparties to accounts.
    public string CounterAccountReferenceColumn { get; set; } = "";
    public string BalanceColumn { get; set; } = "";
    public string FallbackDescriptionColumn { get; set; } = "";
    public string CultureName { get; set; } = "nl-NL";
    public string DateFormat { get; set; } = "";
}

public sealed class HouseholdData
{
    public List<Owner> Owners { get; set; } = [];
    public List<Account> Accounts { get; set; } = [];
    public List<Category> Categories { get; set; } = [];
    public List<SpendingHabit> SpendingHabits { get; set; } = [];
    public List<PurchaseDateDecision> PurchaseDateDecisions { get; set; } = [];
    public List<SpendingAdjustment> SpendingAdjustments { get; set; } = [];
    public List<BudgetOverride> BudgetOverrides { get; set; } = [];
    public List<Transaction> Transactions { get; set; } = [];
    public List<TransactionAllocation> TransactionAllocations { get; set; } = [];
    public List<ReimbursementClaim> ReimbursementClaims { get; set; } = [];
    public List<TransferMatch> TransferMatches { get; set; } = [];
    public List<RecurringPayment> RecurringPayments { get; set; } = [];
    public List<SubscriptionContract> Contracts { get; set; } = [];
    public List<CategorizationRule> Rules { get; set; } = [];
    public List<InvestmentValuation> Valuations { get; set; } = [];
    public List<InvestmentInstrument> Instruments { get; set; } = [];
    public List<InvestmentTrade> InvestmentTrades { get; set; } = [];
    public List<ImportBatch> ImportBatches { get; set; } = [];
    public List<AccountStatementPeriod> AccountStatementPeriods { get; set; } = [];
    public List<PurchaseReceipt> PurchaseReceipts { get; set; } = [];
    public List<PurchaseReceiptItem> PurchaseReceiptItems { get; set; } = [];
    public List<MealVoucherCredit> MealVoucherCredits { get; set; } = [];
    public List<ImportProfile> ImportProfiles { get; set; } = [];
    public List<AccountReview> AccountReviews { get; set; } = [];
    public Mortgage? Mortgage { get; set; }
    public InsightSettings InsightSettings { get; set; } = new();

    public static HouseholdData CreateEmpty()
    {
        var data = new HouseholdData
        {
            Categories = new[] { "Huishouden", "Wonen & hypotheek", "Voeding", "Verjaardagen & cadeaus",
                "Vrije tijd", "Verzekeringen", "Auto & vervoer", "Medische kosten", "Energie & water",
                "Abonnementen", "Kleding", "Overig", "Salaris", "Dividend & rente" }
                .Select(name => new Category { Name = name }).Concat(new[] {
                    new Category { Name = "Sparen & beleggen", Purpose = CategoryPurpose.Savings },
                    new Category { Name = "Tussen eigen rekeningen", Purpose = CategoryPurpose.OwnAccountMovement }
                }).ToList()
        };
        SpendingForecast.InitializeDefaults(data);
        return data;
    }
}

public interface IHouseholdStore
{
    HouseholdData Load();
    void Save(HouseholdData data);
    void Backup(string destination);
    void Restore(string source);
}
