using System.Text.Json.Serialization;
using Kalati.Api.Infrastructure;
using Kalati.Infrastructure.Audit;
using Kalati.Infrastructure.Persistence;
using Kalati.Infrastructure.Rag;
using Kalati.Infrastructure.Security;
using Kalati.Infrastructure.Voice;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

/* ---------------------------------------------------------------- options */

builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.SectionName));
builder.Services.Configure<RagOptions>(builder.Configuration.GetSection(RagOptions.SectionName));
builder.Services.Configure<VoiceOptions>(builder.Configuration.GetSection(VoiceOptions.SectionName));

var authOptions = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();
var ragOptions = builder.Configuration.GetSection(RagOptions.SectionName).Get<RagOptions>() ?? new RagOptions();
var voiceOptions = builder.Configuration.GetSection(VoiceOptions.SectionName).Get<VoiceOptions>() ?? new VoiceOptions();

/* ---------------------------------------------------------------- persistance */

// PostgreSQL exclusivement : pas de repli fichier, la cible d'exploitation est
// la même en développement et en production.
var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException(
        "ConnectionStrings:Default est requis. Renseignez la chaîne de connexion PostgreSQL.");

builder.Services.AddDbContext<KalatiDbContext>(options =>
{
    options.UseNpgsql(connectionString, npgsql =>
    {
        npgsql.EnableRetryOnFailure(maxRetryCount: 3, maxRetryDelay: TimeSpan.FromSeconds(2),
            errorCodesToAdd: null);
    });

    // Les timestamps sont traités en UTC de bout en bout.
    options.UseQueryTrackingBehavior(QueryTrackingBehavior.TrackAll);
});

/* ---------------------------------------------------------------- sécurité */

builder.Services.AddSingleton<IPasswordHasher, Argon2PasswordHasher>();
builder.Services.AddSingleton<IJwtTokenService, JwtTokenService>();
builder.Services.AddSingleton<IRbacFilterBuilder, RbacFilterBuilder>();

// Redis porte la révocation des jetons. Absent, un repli mémoire permet de
// travailler en local — les révocations sont alors perdues au redémarrage.
var redisConnection = builder.Configuration["Redis:ConnectionString"];
if (!string.IsNullOrWhiteSpace(redisConnection))
{
    builder.Services.AddSingleton<IConnectionMultiplexer>(
        ConnectionMultiplexer.Connect(redisConnection));
}
builder.Services.AddSingleton<ITokenRevocationStore>(sp => new TokenRevocationStore(
    sp.GetRequiredService<ILogger<TokenRevocationStore>>(),
    sp.GetService<IConnectionMultiplexer>()));

builder.Services.AddScoped<IAuditChainService, AuditChainService>();
builder.Services.AddScoped<DbSeeder>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentAgent, CurrentAgent>();

/* ---------------------------------------------------------------- services externes */

if (ragOptions.UseStub)
{
    builder.Services.AddScoped<IRagClient, StubRagClient>();
}
else
{
    builder.Services.AddHttpClient<IRagClient, HttpRagClient>(client =>
    {
        client.BaseAddress = new Uri(ragOptions.BaseUrl);
        client.Timeout = TimeSpan.FromSeconds(ragOptions.TimeoutSeconds);
        if (!string.IsNullOrWhiteSpace(ragOptions.ServiceToken))
        {
            client.DefaultRequestHeaders.Add("X-Service-Token", ragOptions.ServiceToken);
        }
    });
}

if (voiceOptions.Enabled)
{
    builder.Services.AddHttpClient<IVoiceClient, HttpVoiceClient>(client =>
    {
        client.BaseAddress = new Uri(voiceOptions.BaseUrl);
        client.Timeout = TimeSpan.FromSeconds(voiceOptions.TimeoutSeconds);
    });
}
else
{
    builder.Services.AddSingleton<IVoiceClient, DisabledVoiceClient>();
}

/* ---------------------------------------------------------------- authentification */

// La clé de vérification est résolue une fois, avant la construction du
// pipeline : le résolveur de jeton ne doit pas créer de conteneur par requête.
var keyProvider = new EcKeyProvider(
    Microsoft.Extensions.Options.Options.Create(authOptions),
    LoggerFactory.Create(b => b.AddConsole()).CreateLogger<EcKeyProvider>());
builder.Services.AddSingleton<IEcKeyProvider>(keyProvider);

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;

        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = authOptions.Issuer,
            ValidateAudience = true,
            ValidAudience = authOptions.Audience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30),
            ValidateIssuerSigningKey = true,
            ValidAlgorithms = new[] { SecurityAlgorithms.EcdsaSha256 },
            RoleClaimType = System.Security.Claims.ClaimTypes.Role,
            NameClaimType = "sub",
            IssuerSigningKey = keyProvider.VerificationKey
        };

        options.Events = new JwtBearerEvents
        {
            // Transport cookie : le jeton n'est pas exposé au JavaScript de la page.
            OnMessageReceived = context =>
            {
                if (authOptions.Transport.Equals("cookie", StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrEmpty(context.Token) &&
                    context.Request.Cookies.TryGetValue(authOptions.CookieName, out var cookie))
                {
                    context.Token = cookie;
                }
                return Task.CompletedTask;
            },

            // Un jeton révoqué reste valide cryptographiquement : la liste de
            // révocation est donc consultée à chaque requête.
            OnTokenValidated = async context =>
            {
                var jti = context.Principal?.FindFirst("jti")?.Value;
                if (string.IsNullOrEmpty(jti)) return;

                var store = context.HttpContext.RequestServices.GetRequiredService<ITokenRevocationStore>();
                if (await store.IsRevokedAsync(jti, context.HttpContext.RequestAborted))
                {
                    context.Fail("Jeton révoqué.");
                }
            }
        };
    });

builder.Services.AddAuthorization();

/* ---------------------------------------------------------------- MVC, CORS, Swagger */

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    });

builder.Services.AddCors(options =>
{
    options.AddPolicy("kalati-frontend", policy => policy
        .WithOrigins(authOptions.AllowedOrigins)
        .AllowAnyHeader()
        .AllowAnyMethod()
        .AllowCredentials());
});

builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddProblemDetails();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "KALATI Chat — API",
        Version = "v1",
        Description = "Assistant documentaire intranet CAMRAIL. Réponses sourcées sur le corpus KALATI."
    });

    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Jeton d'accès obtenu via POST /api/auth/login."
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        [new OpenApiSecurityScheme
        {
            Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
        }] = Array.Empty<string>()
    });
});

var app = builder.Build();

/* ---------------------------------------------------------------- base de données */

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<KalatiDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    try
    {
        // Les migrations sont la source de vérité du schéma. Si aucune migration
        // n'a encore été générée, le schéma est créé directement — pratique au
        // premier lancement, à remplacer par 'dotnet ef migrations add' ensuite.
        if ((await db.Database.GetPendingMigrationsAsync()).Any() ||
            (await db.Database.GetAppliedMigrationsAsync()).Any())
        {
            await db.Database.MigrateAsync();
        }
        else
        {
            await db.Database.EnsureCreatedAsync();
        }
    }
    catch (Npgsql.NpgsqlException ex)
    {
        logger.LogCritical(ex,
            "Connexion à PostgreSQL impossible. Vérifiez que le serveur tourne et que " +
            "ConnectionStrings:Default est correct (base, utilisateur, mot de passe).");
        throw;
    }

    if (app.Configuration.GetValue("Database:Seed", true))
    {
        await scope.ServiceProvider.GetRequiredService<DbSeeder>().SeedAsync();
    }
}

/* ---------------------------------------------------------------- pipeline */

app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "KALATI Chat v1");
        options.DocumentTitle = "KALATI Chat — API";
    });
}
else
{
    // Terminaison TLS assurée par le reverse-proxy interne.
    app.UseHsts();
}

app.UseCors("kalati-frontend");
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

using (var scope = app.Services.CreateScope())
{
    app.Logger.LogInformation("Service de recherche : {Rag}.",
        scope.ServiceProvider.GetRequiredService<IRagClient>().Describe());
}

app.Run();
