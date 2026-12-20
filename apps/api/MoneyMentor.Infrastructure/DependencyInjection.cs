using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Categories;
using MoneyMentor.Application.Commitments;
using MoneyMentor.Application.Dashboard;
using MoneyMentor.Application.Finance;
using MoneyMentor.Application.Goals;
using MoneyMentor.Application.Households;
using MoneyMentor.Application.Judgements;
using MoneyMentor.Application.JudgementReports;
using MoneyMentor.Application.Jev;
using MoneyMentor.Application.Transactions;
using MoneyMentor.Infrastructure.AppUsers;
using MoneyMentor.Infrastructure.Auth;
using MoneyMentor.Infrastructure.Categories;
using MoneyMentor.Infrastructure.Commitments;
using MoneyMentor.Infrastructure.Dashboard;
using MoneyMentor.Infrastructure.Goals;
using MoneyMentor.Infrastructure.Households;
using MoneyMentor.Infrastructure.Identity;
using MoneyMentor.Infrastructure.Judgements;
using MoneyMentor.Infrastructure.JudgementReports;
using MoneyMentor.Infrastructure.Jev;
using MoneyMentor.Infrastructure.Persistence;
using MoneyMentor.Application.Privacy;
using MoneyMentor.Infrastructure.Privacy;
using MoneyMentor.Infrastructure.Transactions;
using MoneyMentor.Infrastructure.Email;
using MoneyMentor.Application.Registration;
using MoneyMentor.Infrastructure.Aws;
using MoneyMentor.Application.Assistant;
using MoneyMentor.Infrastructure.Assistant;

namespace MoneyMentor.Infrastructure;

public static class DependencyInjection
{
    public const string ConnectionStringName = "MoneyMentorDb";

    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddAwsIntegration(configuration);
        services.Configure<VoiceProviderOptions>(options =>
        {
            configuration.GetSection("VoiceProviders").Bind(options);
            options.CartesiaApiKey = configuration["CARTESIA_API_KEY"] ?? options.CartesiaApiKey;
            options.OpenRouterApiKey = configuration["OPENROUTER_API_KEY"] ?? options.OpenRouterApiKey;
            options.OpenRouterPreset = configuration["OPENROUTER_PRESET"] ?? options.OpenRouterPreset;
            options.CartesiaLanguage = configuration["CARTESIA_LANGUAGE"] ?? options.CartesiaLanguage;
            options.CartesiaModel = configuration["CARTESIA_MODEL"] ?? options.CartesiaModel;
        });
        services.AddHttpClient<IVoiceTranscriber, CartesiaVoiceTranscriber>(client =>
        {
            client.BaseAddress = new Uri("https://api.cartesia.ai/");
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddHttpClient<IVoiceTranscriptionSessionIssuer, CartesiaTranscriptionSessionIssuer>(client =>
        {
            client.BaseAddress = new Uri("https://api.cartesia.ai/");
            client.Timeout = TimeSpan.FromSeconds(10);
        });
        services.AddHttpClient<IVoiceActionParser, OpenRouterVoiceActionParser>(client =>
        {
            client.BaseAddress = new Uri("https://openrouter.ai/api/v1/");
            client.Timeout = TimeSpan.FromSeconds(25);
        });
        services.AddScoped<VoiceAssistantService>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddOptions<RegistrationOptions>()
            .Bind(configuration.GetSection(RegistrationOptions.SectionName))
            .Validate(options => options.Mode is "RequestOnly" or "Open", "Registration:Mode must be RequestOnly or Open.")
            .ValidateOnStart();
        services.AddScoped<IMvpAccessService, PostgresMvpAccessService>();

        var connectionString = configuration.GetConnectionString(ConnectionStringName);

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"Connection string '{ConnectionStringName}' is not configured.");
        }

        services.AddSingleton<DatabaseCommandMetricsInterceptor>();
        services.AddSingleton<DatabaseConnectionMetricsInterceptor>();

        services.AddDbContext<MoneyMentorAuthDbContext>((provider, options) =>
        {
            options.UseNpgsql(
                connectionString,
                npgsqlOptions => npgsqlOptions.MigrationsAssembly(typeof(MoneyMentorAuthDbContext).Assembly.FullName));
            options.AddInterceptors(provider.GetRequiredService<DatabaseCommandMetricsInterceptor>(),
                provider.GetRequiredService<DatabaseConnectionMetricsInterceptor>());
        });

        services.AddDbContext<MoneyMentorDbContext>((provider, options) =>
        {
            options.UseNpgsql(
                connectionString,
                npgsqlOptions => npgsqlOptions.MigrationsAssembly(typeof(MoneyMentorDbContext).Assembly.FullName));
            options.AddInterceptors(provider.GetRequiredService<DatabaseCommandMetricsInterceptor>(),
                provider.GetRequiredService<DatabaseConnectionMetricsInterceptor>());
        });

        services
            .AddIdentityCore<ApplicationUser>(ConfigureIdentityOptions)
            .AddRoles<ApplicationRole>()
            .AddEntityFrameworkStores<MoneyMentorAuthDbContext>();

        services.AddScoped<IAuthRepository, PostgresAuthRepository>();
        services.AddScoped<IAppUserProfileService, PostgresAppUserProfileService>();
        services.AddScoped<ITransactionService, PostgresTransactionService>();
        services.AddScoped<IChatHistoryService, PostgresChatHistoryService>();
        services.AddScoped<TransactionModelMapper>();
        services.AddScoped<PostgresFinancialAccountService>();
        services.AddScoped<MoneyMentor.Application.FinancialAccounts.IFinancialAccountService>(sp => sp.GetRequiredService<PostgresFinancialAccountService>());
        services.AddScoped<IFinancialEventService, PostgresFinancialEventService>();
        services.AddScoped<MerchantResolver>();
        services.AddScoped<JevTransactionCategorizer>();
        services.Configure<JevOptions>(options =>
        {
            configuration.GetSection(JevOptions.SectionName).Bind(options);
            var environmentKey = configuration["JEV_API_KEY"];
            if (!string.IsNullOrWhiteSpace(environmentKey)) options.ApiKey = environmentKey;
        });
        services.AddHttpClient<IJevClient, JevClient>(client =>
        {
            client.BaseAddress = new Uri("https://api.typesafe.ai/");
            client.Timeout = TimeSpan.FromSeconds(35);
        });
        services.AddScoped<IHouseholdService, PostgresHouseholdService>();
        services.AddScoped<IHouseholdAccessService, PostgresHouseholdAccessService>();
        services.AddScoped<ICategoryService, PostgresCategoryService>();
        services.AddScoped<IGoalService, PostgresGoalService>();
        services.AddScoped<IGoalFinancialSnapshotBuilder, PostgresGoalFinancialSnapshotBuilder>();
        services.AddScoped<IGoalJudgmentSignalReader, PostgresGoalJudgmentSignalReader>();
        services.AddScoped<IGoalPlanningService, PostgresGoalPlanningService>();
        services.AddScoped<ICommitmentService, PostgresCommitmentService>();
        services.AddScoped<IJudgementService, PostgresJudgementService>();
        services.AddScoped<IJudgmentFeedbackService, PostgresJudgmentFeedbackService>();
        services.AddScoped<IJudgementReportService, PostgresJudgementReportService>();
        services.AddScoped<DailyFinancialFactStore>();
        services.AddScoped<JudgmentCandidateAnalysisService>();
        services.AddScoped<JudgmentContextBuilder>();
        services.AddScoped<FinancialMemoryStore>();
        services.AddScoped<MemoryAdmissionService>();
        services.AddSingleton<MemoryAdmissionWakeup>();
        services.AddScoped<JevMemoryAdmissionClient>();
        services.AddOptions<MemoryEmbeddingOptions>()
            .Bind(configuration.GetSection(MemoryEmbeddingOptions.SectionName))
            .Configure<IOptions<OpenAiGoalPlanningOptions>, IOptions<VoiceProviderOptions>>((options, openAi, voice) =>
            {
                options.ApiKey = options.IsOpenRouterTrial ? voice.Value.OpenRouterApiKey : openAi.Value.ApiKey;
            })
            .Validate(options => Enum.IsDefined(options.Provider)
                && (!options.IsOpenRouterTrial || options.SyntheticDataOnly),
                "Embeddings:OpenRouterTrial requires Embeddings:SyntheticDataOnly for an isolated synthetic test environment.")
            .ValidateOnStart();
        services.AddHttpClient<MemoryEmbeddingClient>((provider, client) =>
        {
            var useOpenRouter = provider.GetRequiredService<IOptions<MemoryEmbeddingOptions>>().Value.IsOpenRouterTrial;
            var llm = provider.GetRequiredService<IOptions<OpenAiGoalPlanningOptions>>().Value;
            client.BaseAddress = new Uri(useOpenRouter ? "https://openrouter.ai/api/v1/" : "https://api.openai.com/v1/");
            client.Timeout = TimeSpan.FromSeconds(useOpenRouter ? 25 : Math.Clamp(llm.TimeoutSeconds, 5, 120));
        });
        services.AddScoped<JudgmentDecisionService>();
        services.AddSingleton<JudgmentDecisionWakeup>();
        services.AddScoped<JevJudgmentGate>();
        services.AddHttpClient<OpenAiCandidateExplanationClient>((provider, client) =>
        {
            var llm = provider.GetRequiredService<IOptions<OpenAiGoalPlanningOptions>>().Value;
            client.BaseAddress = new Uri("https://api.openai.com/v1/");
            client.Timeout = TimeSpan.FromSeconds(Math.Clamp(llm.TimeoutSeconds, 5, 120));
        });
        services.AddOptions<CandidateDetectionOptions>()
            .Bind(configuration.GetSection(CandidateDetectionOptions.SectionName))
            .Validate(x => x.AnalysisIntervalHours is >= 1 and <= 168 &&
                x.MinInterestingness is >= 0m and <= 1m && x.RepeatedSpendCount >= 2 &&
                x.DeviationWeight + x.FrequencyWeight + x.GoalImpactWeight + x.SpendShareWeight + x.RecencyWeight == 1m)
            .ValidateOnStart();
        services.AddHostedService<JudgmentCandidateAnalysisWorker>();
        services.AddHostedService<JudgmentDecisionWorker>();
        services.AddHostedService<MemoryAdmissionWorker>();
        services.AddScoped<IFinanceTransactionReader, PostgresFinanceTransactionReader>();
        services.AddScoped<TransactionSemanticSearch>();
        services.AddScoped<ITransactionSemanticSearch>(provider => provider.GetRequiredService<TransactionSemanticSearch>());
        services.AddHostedService<TransactionSemanticIndexWorker>();
        services.AddDataProtection();
        services.AddHttpClient<Guidance.IReminderPush, Guidance.ExpoPush>(client =>
        {
            client.BaseAddress = new Uri("https://exp.host/--/api/v2/push/");
            client.Timeout = TimeSpan.FromSeconds(8);
            if (configuration["Guidance:ExpoAccessToken"] is { Length: > 0 } credential)
                client.DefaultRequestHeaders.Authorization = new("Bearer", credential);
        });
        services.AddHostedService<Guidance.ReminderWorker>();
        services.AddScoped<Guidance.GuidanceStore>();
        services.AddScoped<Guidance.PersonalGuidanceService>();
        services.AddScoped<MoneyMentor.Application.Guidance.IGuidanceService>(p => p.GetRequiredService<Guidance.PersonalGuidanceService>());
        services.AddScoped<IPrivacyService, PostgresPrivacyService>();
        services.AddHostedService<DeletedTransactionPurgeService>();
        services.AddHostedService<CommitmentDueWorker>();
        services.Configure<OpenAiGoalPlanningOptions>(options =>
        {
            configuration.GetSection(OpenAiGoalPlanningOptions.SectionName).Bind(options);
            options.ApiKey = configuration["OPENAI_API_KEY"] ?? options.ApiKey;
            options.SafetyIdentifierKey =
                configuration["OPENAI_SAFETY_IDENTIFIER_KEY"] ?? options.SafetyIdentifierKey;
        });
        services.AddSingleton<IGoalPlanningSafetyIdentifier, HmacGoalPlanningSafetyIdentifier>();
        services.AddHttpClient<IGoalPlanningModelClient, OpenAiGoalPlanningClient>((provider, client) =>
        {
            var options = provider.GetRequiredService<
                Microsoft.Extensions.Options.IOptions<OpenAiGoalPlanningOptions>>().Value;
            client.BaseAddress = new Uri("https://api.openai.com/v1/");
            client.Timeout = TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 5, 120));
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MoneyMentor/1.0");
        });
        //services.AddHostedService<GoalPlanningWorker>();
        services.AddOptions<ResendOptions>()
            .Bind(configuration.GetSection(ResendOptions.SectionName))
            .Validate(options => !options.DispatcherEnabled || !string.IsNullOrWhiteSpace(options.ApiKey),
                "Resend:ApiKey is required when Resend:DispatcherEnabled is true.")
            .Validate(options => !options.DispatcherEnabled || !string.IsNullOrWhiteSpace(options.FromAddress),
                "Resend:FromAddress is required when Resend:DispatcherEnabled is true.")
            .Validate(options => !options.DispatcherEnabled
                    || options.RecoveryInterval >= TimeSpan.FromMinutes(5)
                    && options.RecoveryInterval <= TimeSpan.FromDays(1),
                "Resend:RecoveryInterval must be between 5 minutes and 1 day when the dispatcher is enabled.")
            .ValidateOnStart();
        services.AddHttpClient<ITransactionalEmailSender, ResendTransactionalEmailSender>(client =>
        {
            client.BaseAddress = new Uri("https://api.resend.com/");
            client.Timeout = TimeSpan.FromSeconds(15);
        });
        services.AddSingleton<IInvitationDispatchSignal, InvitationDispatchSignal>();
        if (configuration.GetValue<bool>($"{ResendOptions.SectionName}:DispatcherEnabled"))
        {
            services.AddHostedService<InvitationEmailDispatcher>();
        }
        services.AddHealthChecks()
            .AddCheck<PostgresReadinessHealthCheck>("postgres", tags: ["ready"]);

        return services;
    }

    private static void ConfigureIdentityOptions(IdentityOptions options)
    {
        options.User.RequireUniqueEmail = true;

        options.Password.RequiredLength = 8;
        options.Password.RequireDigit = true;
        options.Password.RequireLowercase = true;
        options.Password.RequireUppercase = true;
        options.Password.RequireNonAlphanumeric = false;

        options.Lockout.AllowedForNewUsers = true;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    }
}
