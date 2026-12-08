using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Asp.Versioning;
using Authentication;
using Classes;
using Classes.ProcessQueue;
using Classes.RateLimiting;
using Classes.Supporters;
using hasheous.Classes;
using hasheous_server.Classes;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.OpenApi;
using StackExchange.Redis;
using static Classes.Common;

namespace Hasheous;

/// <summary>
/// Provides extension methods to modularize Hasheous application service registration and middleware pipeline configuration.
/// </summary>
public static class StartupExtensions
{
    // Service registrations
    /// <summary>
    /// Registers System.Text.Json and Newtonsoft.Json options (enums as strings, null suppression, indentation) and response caching.
    /// </summary>
    /// <param name="services">The DI service collection.</param>
    /// <returns>The updated service collection.</returns>
    public static IServiceCollection AddHasheousJsonAndNewtonsoft(this IServiceCollection services)
    {
        services.AddControllers().AddJsonOptions(x =>
        {
            x.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
            x.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            x.JsonSerializerOptions.MaxDepth = 64;
        });
        services.AddMvc().AddNewtonsoftJson(x =>
        {
            x.SerializerSettings.Converters.Add(new Newtonsoft.Json.Converters.StringEnumConverter());
            x.SerializerSettings.NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore;
            x.SerializerSettings.MaxDepth = 64;
            x.SerializerSettings.Formatting = Newtonsoft.Json.Formatting.Indented;
        });
        services.AddResponseCaching();
        return services;
    }

    /// <summary>
    /// Adds common cache profiles used by controllers (None, Default30, 5Minute, 7Days, MaxDays).
    /// </summary>
    public static IServiceCollection AddHasheousCacheProfiles(this IServiceCollection services)
    {
        services.AddControllers(options =>
        {
            options.CacheProfiles.Add("None", new CacheProfile { Duration = 1, Location = ResponseCacheLocation.Any, VaryByQueryKeys = new[] { "*" } });
            options.CacheProfiles.Add("Default30", new CacheProfile { Duration = 30, Location = ResponseCacheLocation.Any, VaryByQueryKeys = new[] { "*" } });
            options.CacheProfiles.Add("5Minute", new CacheProfile { Duration = 300, Location = ResponseCacheLocation.Any, VaryByQueryKeys = new[] { "*" } });
            options.CacheProfiles.Add("1Day", new CacheProfile { Duration = 86400, Location = ResponseCacheLocation.Any, VaryByQueryKeys = new[] { "*" } });
            options.CacheProfiles.Add("7Days", new CacheProfile { Duration = 604800, Location = ResponseCacheLocation.Any, VaryByQueryKeys = new[] { "*" } });
            options.CacheProfiles.Add("MaxDays", new CacheProfile { Duration = int.MaxValue, Location = ResponseCacheLocation.Any, VaryByQueryKeys = new[] { "*" } });
        });
        return services;
    }
    /// <summary>
    /// Configures SMTP email sender and registers <see cref="IEmailSender"/>.
    /// </summary>
    public static IServiceCollection AddHasheousEmail(this IServiceCollection services)
    {
        var smtpClient = new SmtpClient(Config.EmailSMTPConfiguration.Host)
        {
            Port = Config.EmailSMTPConfiguration.Port,
            Credentials = new NetworkCredential(Config.EmailSMTPConfiguration.UserName, Config.EmailSMTPConfiguration.Password),
            EnableSsl = Config.EmailSMTPConfiguration.EnableSSL,
        };
        services.AddSingleton(smtpClient);
        services.AddTransient<IEmailSender, SmtpEmailSender>();
        return services;
    }

    /// <summary>
    /// Adds API versioning and versioned API explorer configuration.
    /// </summary>
    public static IServiceCollection AddHasheousApiVersioning(this IServiceCollection services)
    {
        services.AddApiVersioning(config =>
        {
            config.DefaultApiVersion = new ApiVersion(1, 0);
            config.AssumeDefaultVersionWhenUnspecified = true;
            config.ReportApiVersions = true;
            config.ApiVersionReader = ApiVersionReader.Combine(
                new UrlSegmentApiVersionReader(),
                new HeaderApiVersionReader("x-api-version"),
                new MediaTypeApiVersionReader("x-api-version"));
        })
        .AddApiExplorer(setup =>
        {
            setup.GroupNameFormat = "'v'VVV";
            setup.SubstituteApiVersionInUrl = true;
        });
        return services;
    }

    /// <summary>
    /// Configures large request body limits and forwarded headers (X-Forwarded-*).
    /// 
    /// The forwarded headers middleware processes X-Forwarded-For, X-Forwarded-Proto, and X-Forwarded-Host headers
    /// only when the immediate connection peer is a trusted proxy (configured via Config.TrustedProxies).
    /// Without trusted proxies configured, these headers are ignored and HttpContext.Connection.RemoteIpAddress
    /// reflects the direct peer address only.
    /// 
    /// For multi-hop scenarios (e.g., CloudFlare -> Reverse Proxy -> Hasheous):
    /// - CloudFlare or other edge services send client IP via X-Forwarded-For
    /// - An intermediate reverse proxy receives and validates this header, then forwards it
    /// - That reverse proxy's IP must be added to TrustedProxies for the final hop to Hasheous
    /// - Hasheous trusts only the direct peer (reverse proxy) to read and populate forwarded headers
    /// 
    /// See docs/IP-Detection.md for detailed configuration and examples.
    /// </summary>
    public static IServiceCollection AddHasheousUploadAndForwardingLimits(this IServiceCollection services)
    {
        services.Configure<IISServerOptions>(options => { options.MaxRequestBodySize = int.MaxValue; });
        services.Configure<KestrelServerOptions>(options => { options.Limits.MaxRequestBodySize = int.MaxValue; });
        services.Configure<FormOptions>(options =>
        {
            options.ValueLengthLimit = int.MaxValue;
            options.MultipartBodyLengthLimit = int.MaxValue;
            options.MultipartHeadersLengthLimit = int.MaxValue;
        });
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            // Clear any default network/proxy entries to enforce explicit trust configuration only.
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();

            // Process client address and scheme headers, but do not accept forwarded hosts.
            // RequireHeaderSymmetry = false: allow headers to be present without expecting all forwarding headers.
            options.RequireHeaderSymmetry = false;
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

            // Add each configured trusted proxy to the allowed list.
            // These IPs must be the direct connection peer that forwards traffic to Hasheous.
            foreach (string proxyAddress in Config.TrustedProxies)
            {
                if (!IPAddress.TryParse(proxyAddress, out IPAddress? trustedProxy))
                {
                    throw new InvalidOperationException($"Configured trusted proxy '{proxyAddress}' is not a valid IP address.");
                }

                if (!options.KnownProxies.Contains(trustedProxy))
                {
                    options.KnownProxies.Add(trustedProxy);
                }
            }

            // Empty trust lists otherwise cause the middleware to trust every peer.
            if (options.KnownProxies.Count == 0)
            {
                options.ForwardedHeaders = ForwardedHeaders.None;
            }
        });
        return services;
    }

    /// <summary>
    /// Registers Swagger/OpenAPI generation with security definitions and custom schema ID handling.
    /// </summary>
    public static IServiceCollection AddHasheousSwagger(this IServiceCollection services)
    {
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(static options =>
        {
            // apply security definitions for API Key, Client API Key, and Task Worker API Key
            options.AddSecurityDefinition("API Key", new OpenApiSecurityScheme
            {
                Name = ApiKey.ApiKeyHeaderName,
                In = ParameterLocation.Header,
                Type = SecuritySchemeType.ApiKey,
                Description = "API Key Authentication",
                Scheme = "ApiKeyScheme"
            });
            options.AddSecurityDefinition("Client API Key", new OpenApiSecurityScheme
            {
                Name = ClientApiKey.APIKeyHeaderName,
                In = ParameterLocation.Header,
                Type = SecuritySchemeType.ApiKey,
                Description = "Client API Key",
                Scheme = "ClientApiKeyScheme"
            });
            options.AddSecurityDefinition("Task Worker API Key", new OpenApiSecurityScheme
            {
                Name = TaskWorkerAPIKey.APIKeyHeaderName,
                In = ParameterLocation.Header,
                Type = SecuritySchemeType.ApiKey,
                Description = "Task Worker API Key",
                Scheme = "TaskWorkerApiKeyScheme"
            });

            options.OperationFilter<AuthorizationOperationFilter>();
            options.OperationFilter<LookupRequestBodyOperationFilter>();
            options.DocumentFilter<IGDBMetadataDocumentFilter>();
            options.SwaggerDoc("v1", new OpenApiInfo
            {
                Version = "v1.0",
                Title = "Hasheous API",
                Description = "An API for querying game metadata",
                TermsOfService = new Uri("https://github.com/gaseous-project/hasheous"),
                Contact = new OpenApiContact
                {
                    Name = "GitHub Repository",
                    Url = new Uri("https://github.com/gaseous-project/hasheous")
                },
                License = new OpenApiLicense
                {
                    Name = "Hasheous License",
                    Url = new Uri("https://github.com/gaseous-project/hasheous/blob/main/LICENSE")
                }
            });
            options.CustomSchemaIds(type =>
            {
                if (type.IsGenericType)
                {
                    var genericTypeName = type.GetGenericTypeDefinition().Name;
                    genericTypeName = genericTypeName.Substring(0, genericTypeName.IndexOf('`'));
                    var genericArgs = string.Join("_", type.GetGenericArguments().Select(t => t.Name));
                    return genericTypeName + "_" + genericArgs;
                }
                return type.FullName?.Replace("+", "_") ?? type.Name;
            });
            var xmlFilename = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
            options.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, xmlFilename));
            options.OrderActionsBy((apiDesc) => $"{apiDesc.RelativePath}_{apiDesc.HttpMethod}");
        });
        return services;
    }

    /// <summary>
    /// Registers Redis connection (if enabled in configuration) and HttpClient.
    /// </summary>
    public static IServiceCollection AddHasheousRedis(this IServiceCollection services)
    {
        if (Config.RedisConfiguration.Enabled)
        {
            services.AddSingleton<IConnectionMultiplexer>(ConnectionMultiplexer.Connect(Config.RedisConfiguration.HostName + ":" + Config.RedisConfiguration.Port));
            services.AddHttpClient();
        }
        return services;
    }

    /// <summary>
    /// Registers the dynamic request rate limiter and applies it to MVC requests.
    /// </summary>
    public static IServiceCollection AddHasheousRateLimiting(this IServiceCollection services)
    {
        services.AddSingleton<DynamicRateLimitManager>();
        services.AddSingleton<IHostedService>(serviceProvider => serviceProvider.GetRequiredService<DynamicRateLimitManager>());
        services.AddScoped<DynamicRateLimitFilter>();
        services.Configure<MvcOptions>(options =>
        {
            options.Filters.AddService<DynamicRateLimitFilter>();
        });
        return services;
    }

    /// <summary>
    /// Configures antiforgery token header and auto validation filter.
    /// </summary>
    public static IServiceCollection AddHasheousCsrf(this IServiceCollection services)
    {
        services.AddAntiforgery(options => { options.HeaderName = "X-XSRF-TOKEN"; });
        services.AddControllers(options => { options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()); });
        return services;
    }

    /// <summary>
    /// Configures ASP.NET Identity, cookies, roles, authorization policies, and optional social authentication providers.
    /// </summary>
    public static IServiceCollection AddHasheousIdentityAndAuth(this IServiceCollection services)
    {
        services.AddIdentity<ApplicationUser, ApplicationRole>(options =>
            {
                options.Password.RequireDigit = true;
                options.Password.RequireLowercase = true;
                options.Password.RequireNonAlphanumeric = true;
                options.Password.RequireUppercase = true;
                options.Password.RequiredLength = 10;
                // Use framework default AllowedUserNameCharacters
                options.User.RequireUniqueEmail = true;
                options.SignIn.RequireConfirmedPhoneNumber = false;
                options.SignIn.RequireConfirmedEmail = false;
                options.SignIn.RequireConfirmedAccount = false;
            })
            .AddUserStore<UserStore>()
            .AddRoleStore<RoleStore>()
            .AddDefaultTokenProviders()
            .AddDefaultUI();

        services.ConfigureApplicationCookie(options =>
        {
            options.Cookie.Name = "Hasheous.Identity";
            options.ExpireTimeSpan = TimeSpan.FromDays(90);
            options.SlidingExpiration = true;
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.Cookie.SameSite = SameSiteMode.None;
        });
        services.AddScoped<UserStore>();
        services.AddScoped<RoleStore>();
        services.AddTransient<IUserStore<ApplicationUser>, UserStore>();
        services.AddTransient<IRoleStore<ApplicationRole>, RoleStore>();
        services.AddAuthorization(options =>
        {
            options.AddPolicy("Admin", policy => policy.RequireRole("Admin"));
            options.AddPolicy("Moderator", policy => policy.RequireRole("Moderator"));
            options.AddPolicy("Member", policy => policy.RequireRole("Member"));
            options.AddPolicy("VerifiedEmail", policy => policy.RequireRole("Verified Email"));
            options.AddPolicy("Supporter", policy => policy.RequireRole(SupporterConstants.SupporterRoleName));
            options.AddPolicy("TaskRunner", policy => policy.RequireRole("Task Runner"));
        });
        services.AddAuthentication(o => { o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme; });
        services.AddAuthentication().AddCookie();
        if (Config.SocialAuthConfiguration.GoogleAuthEnabled)
        {
            services.AddAuthentication().AddGoogle(options =>
            {
                options.ClientId = Config.SocialAuthConfiguration.GoogleClientId;
                options.ClientSecret = Config.SocialAuthConfiguration.GoogleClientSecret;
            });
        }
        if (Config.SocialAuthConfiguration.MicrosoftAuthEnabled)
        {
            services.AddAuthentication().AddMicrosoftAccount(options =>
            {
                options.ClientId = Config.SocialAuthConfiguration.MicrosoftClientId;
                options.ClientSecret = Config.SocialAuthConfiguration.MicrosoftClientSecret;
                options.SaveTokens = true;
                options.AuthorizationEndpoint = "https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize";
                options.TokenEndpoint = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";
            });
        }
        if (Config.SupporterRecognitionConfiguration.OpenCollectiveLinkEnabled)
        {
            services.AddAuthentication().AddOAuth(SupporterConstants.OpenCollectiveProviderName, ConfigureOpenCollectiveOAuth);
        }
        return services;
    }

    /// <summary>
    /// Registers API key and client API key authorization filters and validators.
    /// </summary>
    public static IServiceCollection AddHasheousApiKeySupport(this IServiceCollection services)
    {
        services.AddSingleton<Authentication.ApiKey.ApiKeyAuthorizationFilter>();
        services.AddSingleton<Authentication.ApiKey.IApiKeyValidator, Authentication.ApiKey.ApiKeyValidator>();
        services.AddTransient<Authentication.ApiKey>();
        services.AddSingleton<Authentication.ClientApiKey.ClientApiKeyAuthorizationFilter>();
        services.AddSingleton<Authentication.ClientApiKey.IClientApiKeyValidator, Authentication.ClientApiKey.ClientApiKeyValidator>
        ();
        services.AddTransient<Authentication.ClientApiKey>();
        services.AddSingleton<Authentication.TaskWorkerAPIKey.TaskWorkerAPIKeyAuthorizationFilter>();
        services.AddSingleton<Authentication.TaskWorkerAPIKey.ITaskWorkerAPIKeyValidator, Authentication.TaskWorkerAPIKey.TaskWorkerAPIKeyValidator>
        ();
        return services;
    }

    // App pipeline configuration
    /// <summary>
    /// Applies development-only middleware (HTTPS redirection, developer exception page) and sets config flags.
    /// </summary>
    public static async Task ConfigureDevelopmentModeAsync(this WebApplication app)
    {
        if (app.Environment.IsDevelopment())
        {
            Config.RequireClientAPIKey = false;
            app.UseHttpsRedirection();
            app.UseDeveloperExceptionPage();
        }
        else
        {
            // app.UseHsts(); (intentionally omitted as in original code)
        }
        await Task.CompletedTask;
    }

    /// <summary>
    /// Adds Swagger and Swagger UI with Hasheous configuration.
    /// </summary>
    public static void UseHasheousSwaggerUI(this WebApplication app)
    {
        app.UseSwagger();
        app.UseSwaggerUI(options => { options.SwaggerEndpoint($"/swagger/v1/swagger.json", "v1.0"); });
    }

    /// <summary>
    /// Issues a server-signed cookie to browser UI requests so subsequent same-site API calls can be identified.
    /// </summary>
    public static void UseHasheousWebRequestMarker(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
                && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)))
            {
                // Modern browsers set Sec-Fetch-Site on all fetches.
                // "same-origin" = in-page navigation; "none" = top-level direct navigation
                // (address bar, bookmark, external link). Both represent a legitimate browser
                // request to serve a built-in page.
                string secFetchSite = context.Request.Headers["Sec-Fetch-Site"].ToString();
                bool issueMarker = secFetchSite == "same-origin" || secFetchSite == "none";

                // If Sec-Fetch-Site is absent (older browsers), fall back to the Referer header.
                if (!issueMarker && string.IsNullOrEmpty(secFetchSite))
                {
                    if (context.Request.Headers.TryGetValue("Referer", out var referer)
                        && Uri.TryCreate(referer, UriKind.Absolute, out var refererUri))
                    {
                        issueMarker = Config.TrustedHosts.Contains(refererUri.Host, StringComparer.OrdinalIgnoreCase);
                    }
                    else
                    {
                        // No Sec-Fetch-Site and no Referer — could be a direct navigation on an
                        // older browser. Issue the marker so built-in pages are not rate-limited.
                        issueMarker = true;
                    }
                }

                if (issueMarker)
                {
                    DynamicRateLimitManager dynamicRateLimitManager = context.RequestServices.GetRequiredService<DynamicRateLimitManager>();
                    dynamicRateLimitManager.IssueWebRequestCookie(context);
                }
            }

            await next();
        });
    }

    /// <summary>
    /// Ensures system roles exist with proper dependencies and settings, and assigns Verified Email role to users with confirmed emails.
    /// </summary>
    public static async Task SeedRolesAndVerifiedEmailAsync(this WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleStore>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = new[] { "Admin", "Moderator", "Member", "Verified Email", SupporterConstants.SupporterRoleName, "Task Runner" };

        // Create roles if they don't exist
        foreach (var role in roles)
        {
            if (await roleManager.FindByNameAsync(role, CancellationToken.None) == null)
            {
                ApplicationRole applicationRole = new ApplicationRole { Name = role, NormalizedName = role.ToUpper() };
                await roleManager.CreateAsync(applicationRole, CancellationToken.None);
            }
        }

        // Configure role dependencies and permissions
        var memberRole = await roleManager.FindByNameAsync("Member", CancellationToken.None);
        var moderatorRole = await roleManager.FindByNameAsync("Moderator", CancellationToken.None);
        var adminRole = await roleManager.FindByNameAsync("Admin", CancellationToken.None);
        var verifiedEmailRole = await roleManager.FindByNameAsync("Verified Email", CancellationToken.None);
        var supporterRole = await roleManager.FindByNameAsync(SupporterConstants.SupporterRoleName, CancellationToken.None);
        var taskRunnerRole = await roleManager.FindByNameAsync("Task Runner", CancellationToken.None);

        // Set up role hierarchy: Admin depends on Moderator depends on Member
        if (memberRole != null)
        {
            memberRole.AllowManualAssignment = false;
            memberRole.RoleDependsOn = Guid.Empty;
            await roleManager.UpdateAsync(memberRole, CancellationToken.None);
        }

        if (moderatorRole != null && memberRole != null)
        {
            moderatorRole.AllowManualAssignment = true;
            moderatorRole.RoleDependsOn = Guid.Parse(memberRole.Id);
            await roleManager.UpdateAsync(moderatorRole, CancellationToken.None);
        }

        if (adminRole != null && moderatorRole != null)
        {
            adminRole.AllowManualAssignment = true;
            adminRole.RoleDependsOn = Guid.Parse(moderatorRole.Id);
            await roleManager.UpdateAsync(adminRole, CancellationToken.None);
        }

        if (verifiedEmailRole != null)
        {
            verifiedEmailRole.AllowManualAssignment = false;
            verifiedEmailRole.RoleDependsOn = Guid.Empty;
            await roleManager.UpdateAsync(verifiedEmailRole, CancellationToken.None);
        }

        if (supporterRole != null && memberRole != null)
        {
            supporterRole.AllowManualAssignment = false;
            supporterRole.RoleDependsOn = Guid.Parse(memberRole.Id);
            await roleManager.UpdateAsync(supporterRole, CancellationToken.None);
        }

        if (taskRunnerRole != null)
        {
            taskRunnerRole.AllowManualAssignment = true;
            taskRunnerRole.RoleDependsOn = Guid.Empty;
            await roleManager.UpdateAsync(taskRunnerRole, CancellationToken.None);
        }

        // Assign Verified Email role to users with confirmed emails
        var usersWithConfirmedEmails = userManager.Users.Where(u => u.EmailConfirmed).ToList();
        foreach (var user in usersWithConfirmedEmails)
        {
            if (!await userManager.IsInRoleAsync(user, "Verified Email"))
            {
                await userManager.AddToRoleAsync(user, "Verified Email");
            }
        }
    }

    /// <summary>
    /// Configures the OpenCollective OAuth handler used to link supporter accounts.
    /// </summary>
    /// <param name="options">The OAuth options to configure.</param>
    private static void ConfigureOpenCollectiveOAuth(OAuthOptions options)
    {
        options.ClientId = Config.SupporterRecognitionConfiguration.OpenCollectiveClientId;
        options.ClientSecret = Config.SupporterRecognitionConfiguration.OpenCollectiveClientSecret;
        options.CallbackPath = "/signin-opencollective";
        options.AuthorizationEndpoint = "https://opencollective.com/oauth/authorize";
        options.TokenEndpoint = "https://opencollective.com/oauth/token";
        options.SaveTokens = true;
        options.SignInScheme = IdentityConstants.ExternalScheme;
        options.Scope.Add("account");
        options.Events = new OAuthEvents
        {
            OnCreatingTicket = PopulateOpenCollectiveClaimsAsync
        };
    }

    /// <summary>
    /// Populates the claims used for OpenCollective external login linking.
    /// </summary>
    /// <param name="context">The OAuth ticket context.</param>
    /// <returns>A task that completes when the claims have been populated.</returns>
    private static async Task PopulateOpenCollectiveClaimsAsync(OAuthCreatingTicketContext context)
    {
        string query = """
            query {
              me {
                id
                slug
                name
                email
              }
            }
            """;

        string payload = JsonSerializer.Serialize(new { query });
        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, "https://api.opencollective.com/graphql/v2");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await context.Backchannel.SendAsync(request, context.HttpContext.RequestAborted);
        string responseContent = await response.Content.ReadAsStringAsync(context.HttpContext.RequestAborted);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"OpenCollective profile lookup failed with status code {(int)response.StatusCode}: {responseContent}");
        }

        using JsonDocument document = JsonDocument.Parse(responseContent);
        JsonElement me = document.RootElement.GetProperty("data").GetProperty("me");
        string? accountId = me.TryGetProperty("id", out JsonElement id) ? id.GetString() : null;
        string? accountSlug = me.TryGetProperty("slug", out JsonElement slug) ? slug.GetString() : null;
        string? displayName = me.TryGetProperty("name", out JsonElement name) ? name.GetString() : null;
        string? emailAddress = me.TryGetProperty("email", out JsonElement email) ? email.GetString() : null;

        if (string.IsNullOrWhiteSpace(accountId))
        {
            throw new InvalidOperationException("OpenCollective did not return an account identifier.");
        }

        context.Identity?.AddClaim(new Claim(ClaimTypes.NameIdentifier, accountId));
        if (!string.IsNullOrWhiteSpace(accountSlug))
        {
            context.Identity?.AddClaim(new Claim(SupporterConstants.OpenCollectiveSlugClaimType, accountSlug));
        }

        if (!string.IsNullOrWhiteSpace(displayName))
        {
            context.Identity?.AddClaim(new Claim(ClaimTypes.Name, displayName));
        }

        if (!string.IsNullOrWhiteSpace(emailAddress))
        {
            context.Identity?.AddClaim(new Claim(ClaimTypes.Email, emailAddress));
        }
    }

    /// <summary>
    /// Middleware that injects dynamic OpenGraph/Twitter meta tags for dataobjectdetail pages, with Redis caching support.
    /// </summary>
    public static void UseDataObjectDetailMetaInjection(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            try
            {
                if (!context.Request.Path.Equals("/index.html", StringComparison.OrdinalIgnoreCase) || !context.Request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
                {
                    await next();
                    return;
                }

                if (context.Request.Query.TryGetValue("page", out var pageVals)
                    && string.Equals(pageVals.FirstOrDefault(), "dataobjectdetail", StringComparison.OrdinalIgnoreCase)
                    && context.Request.Query.TryGetValue("id", out var idVals)
                    && long.TryParse(idVals.FirstOrDefault(), out var id)
                    && context.Request.Query.TryGetValue("type", out var typeVals))
                {
                    var templatePath = Path.Combine(app.Environment.WebRootPath, "index.html");
                    var html = await File.ReadAllTextAsync(templatePath);
                    string cacheKey = $"PageCache:{id}";
                    if (Config.RedisConfiguration.Enabled)
                    {
                        string? cachedData = await hasheous.Classes.RedisConnection.GetCacheItem<string>(cacheKey);
                        if (!string.IsNullOrEmpty(cachedData))
                        {
                            html = html.Replace("<!--OG_INJECT-->", cachedData);
                            context.Response.ContentType = "text/html; charset=utf-8";
                            await context.Response.WriteAsync(html);
                            return;
                        }
                    }

                    // get the data object details from the database
                    string sql = "SELECT * FROM `DataObject` WHERE `DataObject`.`Id` = @id AND `DataObject`.`ObjectType` IN (0, 1, 2)";
                    Dictionary<string, object> dbDict = new Dictionary<string, object>
                    {
                        { "@id", id }
                    };
                    var dbResult = await Config.database.ExecuteCMDAsync(sql, dbDict);

                    if (dbResult.Rows.Count > 0)
                    {
                        // get the data object attributes
                        sql = "SELECT * FROM `DataObject_Attributes` WHERE `DataObject_Attributes`.`DataObjectId` = @id AND `DataObject_Attributes`.`AttributeName` IN (0, 3, 22)";
                        var item = await Config.database.ExecuteCMDDictAsync(sql, dbDict);

                        var title = WebUtility.HtmlEncode($"Hasheous - {dbResult.Rows[0]["Name"]}" ?? $"Item {id}");
                        string desc = "";
                        string aiDesc = "";
                        string dataobjectImage = "";

                        // find the entries in the dictionary we need
                        foreach (var kvp in item)
                        {
                            if (kvp.ContainsKey("AttributeName") && kvp.ContainsKey("AttributeValue") && kvp["AttributeValue"] != null && !String.IsNullOrWhiteSpace(kvp["AttributeValue"].ToString()))
                            {
                                switch (int.Parse(kvp["AttributeName"].ToString()))
                                {
                                    case 0:
                                        desc = kvp["AttributeValue"].ToString();
                                        break;
                                    case 22:
                                        aiDesc = kvp["AttributeValue"].ToString();
                                        break;
                                    case 3:
                                        dataobjectImage = kvp["AttributeValue"].ToString();
                                        if (dataobjectImage != null && dataobjectImage.Contains(":"))
                                            dataobjectImage = dataobjectImage.Split(':')[0];
                                        break;
                                }
                            }
                        }

                        if (String.IsNullOrWhiteSpace(desc) && !String.IsNullOrWhiteSpace(aiDesc))
                        {
                            desc = aiDesc;
                        }
                        desc = WebUtility.HtmlEncode(desc);
                        string image = "/images/logo.svg";
                        if (!string.IsNullOrEmpty(dataobjectImage))
                        {
                            if (Directory.Exists(Config.LibraryConfiguration.LibraryMetadataDirectory_HasheousImages))
                            {
                                var files = Directory.GetFiles(Config.LibraryConfiguration.LibraryMetadataDirectory_HasheousImages, $"{dataobjectImage}.*");
                                if (files.Length > 0)
                                {
                                    var file = files[0];
                                    var ext = Path.GetExtension(file).ToLower();
                                    if (ext == ".svg" || ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".webp" || ext == ".avif" || ext == ".gif" || ext == ".svg" || ext == ".bmp" || ext == ".tiff" || ext == ".tif" || ext == ".ico" || ext == ".jfif" || ext == ".pjpeg" || ext == ".pjp")
                                    {
                                        image = $"{context.Request.Scheme}://{context.Request.Host}/api/v1/images/og_{dataobjectImage}.png";
                                    }
                                }
                            }
                        }
                        string encodedType = WebUtility.HtmlEncode(typeVals);
                        var canonical = $"{context.Request.Scheme}://{context.Request.Host}{context.Request.Path}?page=dataobjectdetail&type={encodedType}&id={id}";
                        var og = $@"
<meta property=""og:type"" content=""website"">
<meta property=""og:title"" content=""{title}"">
<meta property=""og:description"" content=""{desc}"">
<meta property=""og:url"" content=""{canonical}"">
<meta property=""og:image"" content=""{image}"">
<meta name=""twitter:card"" content=""summary_large_image"">
<meta name=""twitter:title"" content=""{title}"">
<meta name=""twitter:description"" content=""{desc}"">
<meta name=""twitter:image"" content=""{image}"">
<link rel=""canonical"" href=""{canonical}"">";
                        if (Config.RedisConfiguration.Enabled)
                        {
                            await hasheous.Classes.RedisConnection.SetCacheItem(cacheKey, og, TimeSpan.FromHours(1));
                        }
                        html = html.Replace("<!--OG_INJECT-->", og);
                        context.Response.ContentType = "text/html; charset=utf-8";
                        await context.Response.WriteAsync(html);
                        return;
                    }
                }
                await next();
            }
            catch (Exception exc)
            {
                Logging.Log(Logging.LogType.Warning, "MetaInjectionMiddleware", "Error injecting meta tags: " + exc.ToString());
                await next();
            }
        });
    }

    /// <summary>
    /// Middleware that sets a correlation id and calling user/process context for each request.
    /// </summary>
    public static void UseCorrelationId(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            string correlationId = Guid.NewGuid().ToString();
            CallContext.SetData("CorrelationId", correlationId);
            CallContext.SetData("CallingProcess", context.Request.Method + ": " + context.Request.Path);
            string userIdentity;
            try
            {
                var nameIdentifierClaim = context.User.Claims.FirstOrDefault(x => x.Type == System.Security.Claims.ClaimTypes.NameIdentifier);
                userIdentity = nameIdentifierClaim != null ? nameIdentifierClaim.Value : "";
            }
            catch { userIdentity = ""; }
            CallContext.SetData("CallingUser", userIdentity);
            context.Response.Headers.Append("x-correlation-id", correlationId);
            await next();
        });
    }

    /// <summary>
    /// Initializes and executes the in-process cache warmer queue item.
    /// </summary>
    public static void ConfigureCacheWarmer(this WebApplication app)
    {
        QueueProcessor.QueueItem cacheWarmerQueueItem = new QueueProcessor.QueueItem(QueueItemType.CacheWarmer, 30, true)
        {
            Task = new Classes.ProcessQueue.CacheWarmer()
        };
        cacheWarmerQueueItem.ForceExecute();
        QueueProcessor.QueueItems.Add(cacheWarmerQueueItem);
    }

    public static void ConfigureHourlyMaintenance(this WebApplication app)
    {
        QueueProcessor.QueueItem maintenanceQueueItem = new QueueProcessor.QueueItem(QueueItemType.HourlyMaintenance_Frontend, 60, true)
        {
            Task = new Classes.ProcessQueue.HourlyMaintenance_Frontend()
        };
        maintenanceQueueItem.ForceExecute();
        QueueProcessor.QueueItems.Add(maintenanceQueueItem);
    }

    public static void ConfigureLanguageImporter(this WebApplication app)
    {
        // re-import the embedded localisation languages and translations into the system
        var embeddedLocalisationLanguages = Localisation.LoadLocalisationItemFromEmbeddedResourceAsync("en").Result;
        if (embeddedLocalisationLanguages != null)
        {
            Localisation.ImportLocalisationFileAsync(embeddedLocalisationLanguages).Wait();

            Localisation.SetLanguageAvailablity(true, embeddedLocalisationLanguages.FullCode).Wait();
        }

        QueueProcessor.QueueItem languageImporterQueueItem = new QueueProcessor.QueueItem(QueueItemType.LanguageImporter, 60, true)
        {
            Task = new Classes.ProcessQueue.LanguageImporter()
        };
        languageImporterQueueItem.ForceExecute();
        QueueProcessor.QueueItems.Add(languageImporterQueueItem);
    }
}