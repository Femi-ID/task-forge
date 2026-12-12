using System.Text;
using System.Text.Json.Serialization;
using Amazon.S3;
using api;
using api.Data;
using api.Helpers;
using api.Interfaces;
using api.Jobs;
using api.Models;
using api.Services;
using Hangfire;
using Hangfire.SqlServer;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Scalar.AspNetCore;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, config) =>
{
    config.MinimumLevel.Information()
        .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}");

    // Add Seq only if you're hosting one; otherwise console logs are captured by Railway anyway.
    var seqUrl = context.Configuration["Seq:Url"];
    if (!string.IsNullOrEmpty(seqUrl))
        config.WriteTo.Seq(seqUrl);
});




// Add services to the container.
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer((document, context, cancellationToken) =>
    {
        document.Components ??= new Microsoft.OpenApi.OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes["Bearer"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            In = ParameterLocation.Header,
            Description = "Enter your JWT token"
        };

        document.Security ??= new List<OpenApiSecurityRequirement>();
        document.Security.Add(new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference("Bearer", document)] = new List<string>()
        });

        return Task.CompletedTask;
    });
});
builder.Services.AddControllers()
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
    // enums serialize as raw integers by default (0, 1, 2) unless told otherwise

// Database connection
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection")));

// Identity with Guid keys. The role type must match the one used in AppDbContext.
builder.Services.AddIdentity<AppUser, IdentityRole<Guid>>(options =>
{
    options.Password.RequireDigit = true;
    options.Password.RequireLowercase = true;
    options.Password.RequireUppercase = true;
    options.Password.RequireNonAlphanumeric = true;
    options.Password.RequiredLength = 8;

    // Optional, but standard — pairs with AccessFailedCount/LockoutEnd above
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);

    options.User.RequireUniqueEmail = true;   // Identity does NOT enforce unique emails by default
})
.AddEntityFrameworkStores<AppDbContext>()
.AddDefaultTokenProviders(); // needed for password-reset / email-confirmation tokens later

// AddIdentity registers COOKIE auth as the default scheme. For a JWT API we must
// override the defaults, otherwise [Authorize] redirects to /Account/Login instead of returning 401.
builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme =
    options.DefaultChallengeScheme =
    options.DefaultForbidScheme =
    options.DefaultScheme =
    options.DefaultSignInScheme =
    options.DefaultSignOutScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidIssuer = builder.Configuration["JWT:Issuer"],
        ValidateAudience = true,
        ValidAudience = builder.Configuration["JWT:Audience"],
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(builder.Configuration["JWT:SigningKey"]
                ?? throw new InvalidOperationException("JWT:SigningKey is not configured.")))
    };
});

// Configure the S3 client for MinIO. ForcePathStyle is required: real AWS S3 uses
// virtual-hosted URLs (bucket.s3.amazonaws.com), but MinIO uses path-style (localhost:9000/bucket/key).
// Keep this on in production too if you use R2 or any other S3-compatible provider that isn't AWS itself.
builder.Services.AddSingleton<IAmazonS3>(sp =>
{
    var cfg = sp.GetRequiredService<IConfiguration>();
    var s3Config = new AmazonS3Config
    {
        ServiceURL = cfg["Storage:Endpoint"],
        ForcePathStyle = true,
        AuthenticationRegion = cfg["Storage:Region"]
    };
    return new AmazonS3Client(cfg["Storage:AccessKey"], cfg["Storage:SecretKey"], s3Config);
});
// builder.Services.AddHangfire(config => config
//     .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
//     .UseSimpleAssemblyNameTypeSerializer()
//     .UseRecommendedSerializerSettings()
//     .UseSqlServerStorage(builder.Configuration.GetConnectionString("DefaultConnection"), new SqlServerStorageOptions
//     {
//         // Poll interval: how often each worker checks the DB for new jobs. Lower = faster job pickup,
//         // higher = less database load. 15 seconds is a sensible default for non-urgent background work.
//         QueuePollInterval = TimeSpan.FromSeconds(15),
//         // Use the newer Hangfire schema format — keeps the tables cleaner and smaller.
//         PrepareSchemaIfNecessary = true,
//         UseRecommendedIsolationLevel = true
//     }));

// // This is the actual background worker. Without this line, jobs would be enqueued but never run.
// builder.Services.AddHangfireServer(options =>
// {
//     // Number of worker threads. Equal to processor count is the default
//     options.WorkerCount = Environment.ProcessorCount;
// });


// register the services
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<ITokenService, TokenService>();
// WorkspaceService now serves two interfaces off one instance
builder.Services.AddScoped<WorkspaceService>();
builder.Services.AddScoped<IWorkspace>(sp => sp.GetRequiredService<WorkspaceService>());
builder.Services.AddScoped<IWorkspaceAuthorization>(sp => sp.GetRequiredService<WorkspaceService>());
builder.Services.AddScoped<IWorkspaceMemberService, WorkspaceMemberService>();
builder.Services.AddScoped<IWorkspaceInvite, WorkspaceInviteService>();
builder.Services.AddScoped<IProjectService, ProjectService>();
builder.Services.AddScoped<ITaskService, TaskService>();
builder.Services.AddScoped<ICommentService, CommentService>();
builder.Services.AddScoped<ILabelService, LabelService>();
builder.Services.AddScoped<ITaskLabelService, TaskLabelService>();
builder.Services.AddScoped<IActivityLogService, ActivityLogService>();
builder.Services.AddScoped<IFileStorage, S3FileStorage>();
builder.Services.AddScoped<IAttachmentService, AttachmentService>();
builder.Services.AddScoped<IOrphanedBlobSweepJob, OrphanedBlobSweepJob>();

builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o =>
{
    o.MultipartBodyLengthLimit = GlobalConstants.StorageLimits.MaxFileSizeBytes;
});

builder.Services.AddHangfire(config => config
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UseSqlServerStorage(builder.Configuration.GetConnectionString("DefaultConnection"), new SqlServerStorageOptions
    {
        // Poll interval: how often each worker checks the DB for new jobs. Lower = faster job pickup,
        // higher = less database load. 15 seconds is a sensible default for non-urgent background work.
        QueuePollInterval = TimeSpan.FromSeconds(15),
        // Use the newer Hangfire schema format — keeps the tables cleaner and smaller.
        PrepareSchemaIfNecessary = true,
        UseRecommendedIsolationLevel = true
    }));

// This is the actual background worker. Without this line, jobs would be enqueued but never run.
builder.Services.AddHangfireServer(options =>
{
    // Number of worker threads. Equal to processor count is the default, override only if you
    // specifically know your jobs are IO-bound and could use more parallelism.
    options.WorkerCount = Environment.ProcessorCount;
});

builder.Services.AddHealthChecks().AddDbContextCheck<AppDbContext>("database");



var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

app.UseHttpsRedirection();
app.UseSerilogRequestLogging(); // before app.UseAuthentication()

app.UseAuthentication();   // must come BEFORE UseAuthorization
app.UseAuthorization();
app.UseHangfireDashboard("/hangfire", new DashboardOptions
{
    // Restrict dashboard access to admins only in production. In dev you can leave this off,
    // but you absolutely do not want this exposed publicly in prod — it shows every job's data,
    // including parameters that might contain user info.
    // Authorization = [new HangFireDashboardAuthFilter()]
    Authorization = []
});
app.MapHealthChecks("/health").AllowAnonymous();

using (var scope = app.Services.CreateScope())
{
    // Create the database and apply any pending migrations before anything (Hangfire included)
    // touches it. Makes the containerized app self-sufficient — no out-of-band `dotnet ef` step.
    scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.Migrate();

    var recurring = scope.ServiceProvider.GetRequiredService<IRecurringJobManager>();

    // Hangfire uses standard cron expressions. "0 */1 * * *" = top of every hour.
    recurring.AddOrUpdate<IOrphanedBlobSweepJob>(
        "orphaned-blob-sweep",
        job => job.RunAsync(CancellationToken.None),
        "0 */1 * * *");

    // Daily at 2am for overdue notifications and invite cleanup
    // recurring.AddOrUpdate<IOverdueTaskNotificationJob>(
    //     "overdue-task-notifications",
    //     job => job.RunAsync(CancellationToken.None),
    //     Cron.Daily(2));

    // recurring.AddOrUpdate<IInviteExpiryCleanupJob>(
    //     "invite-expiry-cleanup",
    //     job => job.RunAsync(CancellationToken.None),
    //     Cron.Daily(3));
}


app.MapControllers();
app.Run();

// Exposed to the test assembly so WebApplicationFactory<Program> can bootstrap the host.
public partial class Program { }
