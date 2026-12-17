using System.IdentityModel.Tokens.Jwt;
using System.Reflection;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Kyc.API.Configuration;
using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.Data.Seed;
using Kyc.API.Entities;
using Kyc.API.HealthChecks;
using Kyc.API.Interfaces;
using Kyc.API.Repositories;
using Kyc.API.Services;
using Kyc.API.Services.Auth;
using Kyc.API.Services.Processing;
using Kyc.API.Services.Ocr;
using Kyc.API.Services.Storage;
using Kyc.API.Services.Tasks;
using Kyc.API.Services.Workflow;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;

namespace Kyc.API.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddKycPlatform(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<StorageOptions>(config.GetSection(StorageOptions.Section));
        services.Configure<ProcessingOptions>(config.GetSection(ProcessingOptions.Section));
        // Rule R1: an unknown document time zone stops start-up instead of failing the first licence approval.
        services.AddOptions<ProcessingOptions>()
            .Validate(o => TimeZoneInfo.TryFindSystemTimeZoneById(o.DocumentTimeZone, out _),
                "Processing:DocumentTimeZone is not a known time zone (use an IANA id such as Asia/Kolkata).")
            .ValidateOnStart();
        services.Configure<JwtOptions>(config.GetSection(JwtOptions.Section));
        services.Configure<SeedOptions>(config.GetSection(SeedOptions.Section));
        services.Configure<DatabaseOptions>(config.GetSection(DatabaseOptions.Section));
        services.Configure<RetentionOptions>(config.GetSection(RetentionOptions.Section));
        services.AddSingleton(sp => new EvidencePreservation(
            sp.GetRequiredService<IConfiguration>().GetConnectionString("KycDatabase"),
            PathResolver.Resolve(sp.GetRequiredService<IWebHostEnvironment>().ContentRootPath,
                sp.GetRequiredService<IOptions<StorageOptions>>().Value.RootPath)));
        services.AddSingleton<IPostConfigureOptions<RetentionOptions>, EvidencePreservation.RetentionOverride>();
        services.AddSingleton(ApprovedVerificationModels.None);
        services.AddSingleton(ApprovedDocumentRoutes.None);
        services.AddSingleton<Services.Identification.IRoutingFuse, Services.Identification.RoutingFuse>();
        services.AddScoped<IAutomatedApprovalGate, AutomatedApprovalGate>();
        services.AddScoped<Services.Assessments.IAssessmentProducer, Services.Assessments.DocumentAssessmentProducer>();
        services.AddScoped<Services.Assessments.IAssessmentProducer, Services.Assessments.CrossDocumentAssessmentProducer>();
        services.AddScoped<Services.Assessments.IAssessmentProducer, Services.Assessments.BiometricAssessmentProducer>();
        services.AddScoped<Services.Assessments.AssessmentOrchestrator>();
        services.AddScoped<Services.Assessments.AssessmentViewService>();
        services.AddSingleton(Services.Assurance.AssuranceMatrix.Current);
        services.AddSingleton<Services.Assurance.IExceptionEligibility, Services.Assurance.ExceptionEligibility>();
        services.Configure<SessionExpiryOptions>(config.GetSection(SessionExpiryOptions.Section));

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<Services.Validation.DocumentCalendar>();

        services.AddDbContext<KycDbContext>(o => o.UseSqlServer(
            config.GetConnectionString("KycDatabase") ?? throw new InvalidOperationException("Connection string 'KycDatabase' is missing."),
            sql => sql.EnableRetryOnFailure(3)));

        services.AddScoped<IKycSessionRepository, KycSessionRepository>();
        services.AddScoped<IWorkflowRepository, WorkflowRepository>();
        services.AddScoped<IAuditLogRepository, AuditLogRepository>();
        services.AddScoped<IUserRepository, UserRepository>();

        services.AddScoped<IReviewRepository, ReviewRepository>();

        services.AddSingleton<EvidenceKeyProvider>();
        services.AddSingleton<IEvidenceStorage, FileEvidenceStorage>();
        services.AddScoped<IReviewService, ReviewService>();
        services.AddScoped<EvidenceRetentionJob>();
        services.AddScoped<CasePurgeService>();
        services.AddScoped<ExpiredEvidenceService>();
        services.AddScoped<PendingOriginalsService>();
        services.Configure<ReviewOptions>(config.GetSection(ReviewOptions.Section));
        services.AddScoped<SessionExpiryJob>();
        services.AddScoped<EvidenceEncryptionMigrator>();
        services.AddHostedService<MaintenanceService>();
        services.AddSingleton<IMaskingPolicyService, MaskingPolicyService>();
        services.AddSingleton<IdentifierVault>();
        services.AddScoped<IDocumentOcrService, DocumentOcrService>();
        services.AddScoped<RequirementDocumentVerifier>();
        services.AddScoped<IStationProcessor, DocumentVerificationProcessor>();
        services.AddScoped<IStationProcessor, BiometricVerificationProcessor>();
        services.AddScoped<IKycSessionService, KycSessionService>();
        services.AddScoped<IWorkflowAdminService, WorkflowAdminService>();
        services.AddScoped<IAuditService, AuditService>();
        services.AddScoped<IAdminService, AdminService>();
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<DatabaseSeeder>();
        services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();
        services.AddSingleton<JwtSigningKeyProvider>();

        AddKycTasks(services, config);

        services.Configure<LivenessOptions>(config.GetSection(LivenessOptions.Section));
        services.AddSingleton<IValidateOptions<LivenessOptions>, LivenessOptionsValidator>();
        services.AddOptions<LivenessOptions>().ValidateOnStart();
        services.Configure<BiometricsOptions>(config.GetSection(BiometricsOptions.Section));
        services.Configure<FaceMatchOptions>(config.GetSection(FaceMatchOptions.Section));
        services.AddSingleton<IValidateOptions<FaceMatchOptions>, FaceMatchOptionsValidator>();
        services.AddOptions<FaceMatchOptions>().ValidateOnStart();
        services.AddScoped<Services.FaceMatch.FaceMatchService>();
        services.AddScoped<Services.Liveness.LivenessService>();
        services.AddScoped<Services.Liveness.LivenessRunContext>();

        services.AddHttpContextAccessor();
        services.AddHttpClient<IProcessingClient, HttpProcessingClient>((sp, http) =>
        {
            var o = sp.GetRequiredService<IOptions<ProcessingOptions>>().Value;
            http.BaseAddress = new Uri(o.BaseUrl.EndsWith('/') ? o.BaseUrl : o.BaseUrl + "/");
            http.Timeout = TimeSpan.FromSeconds(o.TimeoutSeconds);
        })
            // Processing:ServiceKey, or the variable the processing service itself reads so that one setting serves both.
            .AddHttpMessageHandler(sp => new ProcessingServiceHandler(
                sp.GetRequiredService<IOptions<ProcessingOptions>>().Value.ServiceKey is { Length: > 0 } key
                    ? key : sp.GetRequiredService<IConfiguration>()[ContractInfo.ServiceKeyEnvironment],
                sp.GetRequiredService<IHttpContextAccessor>()))
            .RedactLoggedHeaders([ContractInfo.ServiceKeyHeader]);

        services.AddScoped<Kyc.API.Services.Identification.RouteLifecycleService>(sp => new Kyc.API.Services.Identification.RouteLifecycleService(
            sp.GetRequiredService<KycDbContext>(), sp.GetRequiredService<Kyc.API.Services.Identification.IIdentificationClient>(),
            sp.GetRequiredService<IEvidenceStorage>(), sp.GetRequiredService<TimeProvider>()));
        // identify/1: signed, additive, not an approved verification method. Same service key and base address as above.
        services.AddHttpClient<Kyc.API.Services.Identification.IIdentificationClient>((sp, http) =>
        {
            var o = sp.GetRequiredService<IOptions<ProcessingOptions>>().Value;
            http.BaseAddress = new Uri(o.BaseUrl.EndsWith('/') ? o.BaseUrl : o.BaseUrl + "/");
            http.Timeout = TimeSpan.FromSeconds(o.TimeoutSeconds);
        })
            .AddTypedClient<Kyc.API.Services.Identification.IIdentificationClient>((http, sp) =>
                new Kyc.API.Services.Identification.IdentificationClient(http,
                    sp.GetRequiredService<IOptions<ProcessingOptions>>().Value.ServiceKey is { Length: > 0 } key
                        ? key : sp.GetRequiredService<IConfiguration>()[ContractInfo.ServiceKeyEnvironment],
                    TimeProvider.System, sp.GetRequiredService<ILogger<Kyc.API.Services.Identification.IdentificationClient>>()))
            .AddHttpMessageHandler(sp => new ProcessingServiceHandler(
                sp.GetRequiredService<IOptions<ProcessingOptions>>().Value.ServiceKey is { Length: > 0 } key
                    ? key : sp.GetRequiredService<IConfiguration>()[ContractInfo.ServiceKeyEnvironment],
                sp.GetRequiredService<IHttpContextAccessor>()))
            .RedactLoggedHeaders([ContractInfo.ServiceKeyHeader, Kyc.API.Services.Identification.IdentifyContract.SignatureHeader]);

        services.AddHealthChecks()
            .AddCheck<DatabaseHealthCheck>("database", tags: ["ready"])
            .AddCheck<ProcessingServiceHealthCheck>("processing-service", tags: ["ready"])
            .AddCheck<EvidenceRetentionHealthCheck>("evidence-retention", tags: ["ready"]);

        return services;
    }

    /// <summary>Durable task orchestration (Phase 2.5). The hosted coordinator does nothing unless Tasks:Enabled is true (read from options at run time, so test and launcher overrides apply).</summary>
    public static IServiceCollection AddKycTasks(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<TaskOptions>(config.GetSection(TaskOptions.Section));
        services.AddSingleton<IValidateOptions<TaskOptions>, TaskOptionsValidator>();
        services.AddOptions<TaskOptions>().ValidateOnStart();

        services.AddScoped<ITaskStore, SqlTaskStore>();
        services.AddScoped<ITaskMonitoringService, TaskMonitoringService>();
        services.AddScoped<TaskOutboxDispatcher>();
        services.AddSingleton<ITaskProgressPublisher, LoggingTaskProgressPublisher>();
        services.AddSingleton<TaskWorkerCore>();

        AddTaskHandler<EvidenceIntegrityHandler>(services, TaskTypes.EvidenceIntegrityCheck);
        services.Configure<ShadowImageQualityOptions>(config.GetSection(ShadowImageQualityOptions.Section));
        services.AddSingleton<IValidateOptions<ShadowImageQualityOptions>, ShadowImageQualityOptionsValidator>();
        services.AddOptions<ShadowImageQualityOptions>().ValidateOnStart();
        services.AddSingleton<Services.Shadow.ShadowQualityMetrics>();
        services.AddSingleton<Services.Shadow.ProcessingVersionCache>();
        services.AddSingleton<Services.Shadow.ShadowQualitySubmitter>();
        services.AddScoped<Services.Shadow.ShadowQualityCapture>();
        services.AddScoped<Services.Shadow.ImageQualityComparisonService>();
        services.AddScoped<Services.Shadow.IShadowQualityMonitoring, Services.Shadow.ShadowQualityMonitoring>();
        AddTaskHandler<Services.Shadow.ImageQualityShadowHandler>(services, TaskTypes.DocumentImageQualityShadow);
        AddTaskHandler<DiagnosticTaskHandler>(services, TaskTypes.Diagnostic, diagnosticOnly: true); // claimed only when Tasks:EnableDiagnosticTasks is true
        services.AddHostedService<TaskHostedService>(); // does nothing unless Tasks:Enabled is true
        return services;
    }

    public static void AddTaskHandler<T>(IServiceCollection services, string taskType, bool diagnosticOnly = false) where T : class, ITaskHandler
    {
        services.AddScoped<T>();
        services.AddSingleton(new TaskHandlerDescriptor(taskType, typeof(T), diagnosticOnly));
    }

    public static IServiceCollection AddKycSecurity(this IServiceCollection services, IConfiguration config)
    {
        JwtSecurityTokenHandler.DefaultMapInboundClaims = false;
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<JwtSigningKeyProvider, IOptions<JwtOptions>>((o, keys, jwt) =>
            {
                o.MapInboundClaims = false;
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwt.Value.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwt.Value.Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = keys.Key,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(30),
                    RoleClaimType = ClaimTypes.Role,
                    NameClaimType = JwtRegisteredClaimNames.UniqueName,
                };
                o.Events = new JwtBearerEvents
                {
                    // Reject tokens issued before the user's last logout (security stamp rotation).
                    OnTokenValidated = async ctx =>
                    {
                        var auth = ctx.HttpContext.RequestServices.GetRequiredService<IAuthService>();
                        var sub = ctx.Principal?.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
                        var stamp = ctx.Principal?.FindFirst(AuthService.StampClaim)?.Value;
                        if (!Guid.TryParse(sub, out var userId) || stamp is null ||
                            !await auth.IsSecurityStampValidAsync(userId, stamp, ctx.HttpContext.RequestAborted))
                            ctx.Fail("Token has been revoked.");
                    },
                };
            });
        services.AddAuthorization();

        // Read at request time (not at registration) so configuration supplied by the final host - including
        // test hosts - is honoured.
        static bool RateLimitingEnabled(HttpContext ctx) =>
            ctx.RequestServices.GetRequiredService<IConfiguration>().GetValue("RateLimiting:Enabled", true);
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy("login", ctx => RateLimitingEnabled(ctx)
                ? RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) })
                : RateLimitPartition.GetNoLimiter("none"));
            // Unmasking full identifiers: a handful per reviewer per minute is plenty; bulk extraction is not a use case.
            o.AddPolicy("unmask", ctx => RateLimitingEnabled(ctx)
                ? RateLimitPartition.GetFixedWindowLimiter(ctx.User.Identity?.Name ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) })
                : RateLimitPartition.GetNoLimiter("none"));
            // Automatic capture asks about a frame every second or two while a camera is open; per session, not per address.
            o.AddPolicy("capture-check", ctx => RateLimitingEnabled(ctx)
                ? RateLimitPartition.GetFixedWindowLimiter(ctx.Request.RouteValues["id"]?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = 90, Window = TimeSpan.FromMinutes(1) })
                : RateLimitPartition.GetNoLimiter("none"));
            o.AddPolicy("session-create", ctx => RateLimitingEnabled(ctx)
                ? RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1) })
                : RateLimitPartition.GetNoLimiter("none"));
        });

        var origins = config.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? ["http://localhost:4200"];
        services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod()));
        return services;
    }

    public static IServiceCollection AddKycApi(this IServiceCollection services)
    {
        services.AddControllers().ConfigureApiBehaviorOptions(o =>
        {
            // Model-validation failures use the same problem shape (with "code") as other errors.
            o.InvalidModelStateResponseFactory = ctx =>
            {
                var problem = new ValidationProblemDetails(ctx.ModelState)
                {
                    Status = 400, Title = "One or more validation errors occurred.", Instance = ctx.HttpContext.Request.Path,
                };
                problem.Extensions["code"] = "VALIDATION_FAILED";
                return new BadRequestObjectResult(problem) { ContentTypes = { "application/problem+json" } };
            };
        });

        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(o =>
        {
            o.SwaggerDoc("v1", new OpenApiInfo
            {
                Title = "E-KYC Platform API",
                Version = "v1",
                Description = "No verification method is approved. No result of this API is an identity verification.",
            });
            o.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT",
                Description = "Administrator / operator token from POST /api/auth/login",
            });
            o.AddSecurityDefinition("SessionToken", new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Header, Name = "X-KYC-Session-Token",
                Description = "Applicant session token returned by POST /api/kyc/sessions",
            });
            o.AddSecurityRequirement(doc => new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference("Bearer", doc)] = [],
                [new OpenApiSecuritySchemeReference("SessionToken", doc)] = [],
            });
            var xml = Path.Combine(AppContext.BaseDirectory, $"{Assembly.GetExecutingAssembly().GetName().Name}.xml");
            if (File.Exists(xml)) o.IncludeXmlComments(xml);
        });
        return services;
    }
}
