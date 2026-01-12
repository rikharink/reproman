using Application;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.MultiTenancy;
using Marten;
using Marten.Exceptions;
using Marten.Storage;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Net.Http.Headers;
using System.Net.Mime;
using System.Text.Json.Serialization;
using Weasel.Core;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Http;
using Wolverine.Marten;


// Add plugins
var builder = WebApplication.CreateBuilder(args);
builder.AddCritterPlugin();
builder.Services.AddCors(options =>
{
    var origins = builder.Configuration
        .GetRequiredSection("CORS")
        .GetRequiredSection("AllowedOrigins")
        .Value!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    options.AddPolicy("AllowSpecificOrigin",
        builder => builder
            .WithOrigins(origins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials()
            .WithExposedHeaders(HeaderNames.ContentDisposition)
            .SetIsOriginAllowedToAllowWildcardSubdomains());
});


var webApplication = builder.Build();

webApplication.UseExceptionHandler(appBuilder =>
    {
        appBuilder.Run(async context =>
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = MediaTypeNames.Text.Plain;
            var responseBody = string.Empty;

            if (webApplication.Environment.IsDevelopment())
            {
                var exceptionHandler = context.Features.Get<IExceptionHandlerFeature>();
                responseBody = $"{exceptionHandler!.Error.Message} at {exceptionHandler.Error.StackTrace}";
            }

            await context.Response.WriteAsync(responseBody);
        });
    })
    .UseRouting()
    .UseCors("AllowSpecificOrigin");
    webApplication.MapWolverineEndpoints();
    webApplication.MapDeadLettersEndpoints();

return await webApplication.RunJasperFxCommands(args, null);

public static class CritterPlugin
{
    public const string DefaultTenantId = "*DEFAULT*";

    extension(WebApplicationBuilder webApplication)
    {
        private WebApplicationBuilder AddMartenPlugin()
        {
            var services = webApplication.Services;
            var configuration = webApplication.Configuration;

            webApplication.Host.ApplyJasperFxExtensions();
            webApplication.WebHost.UseShutdownTimeout(10.Seconds());

            services.Configure<HostOptions>(options =>
            {
                options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost;
            });
            var connectionString = configuration.GetConnectionString("reproman")!;
            services
                .AddNpgsqlDataSource(connectionString)
                .AddMarten(_ => MartenStoreOptions.CreateStoreOptions())
                .UseNpgsqlDataSource()
                .UseLightweightSessions()
                .IntegrateWithWolverine(opts =>
                {
                    opts.UseWolverineManagedEventSubscriptionDistribution = true;
                });

            return webApplication;
        }

        private WebApplicationBuilder AddWolverinePlugin()
        {
            webApplication.Host.UseWolverine(opts =>
            {
                opts.ApplicationAssembly = typeof(Program).Assembly;
                opts.Durability.EnableInboxPartitioning = true;
                opts.Policies.LogMessageStarting(LogLevel.Information);
                opts.Policies.MessageExecutionLogLevel(LogLevel.Information);
                opts.Policies.MessageSuccessLogLevel(LogLevel.Information);

                opts.Policies.UseDurableLocalQueues();
                opts.Policies.AutoApplyTransactions();

                opts.OnException<ExistingStreamIdCollisionException>().Discard();
                opts.OnException<MartenCommandException>()
                    .Or<EventStreamUnexpectedMaxEventIdException>()
                    .Or<ConcurrencyException>()
                    .RetryWithCooldown(1.Seconds(), 2.Seconds(), 5.Seconds());

                // use a local partitioned queue for the ReproduceBug message type
                opts.MessagePartitioning.UseInferredMessageGrouping()
                    .ByMessage<ReproduceBug>(x => x.Name)
                    .PublishToPartitionedLocalMessaging("repro", 8, topology =>
                    {
                        topology.Message<ReproduceBug>();
                    });
            });
            webApplication.Services.ConfigureSystemTextJsonForWolverineOrMinimalApi(o =>
            {
                o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
                o.SerializerOptions.PropertyNameCaseInsensitive = true;
            });

            webApplication.Services.AddWolverineHttp();
            webApplication.Services.AddHttpContextAccessor();
            return webApplication;
        }

        public WebApplicationBuilder AddCritterPlugin()
        {
            webApplication
                .AddMartenPlugin()
                .AddWolverinePlugin()
                .Services.CritterStackDefaults(x =>
                {
                    x.ApplicationAssembly = typeof(Program).Assembly;

                    // Simulate production, except for database shizzle
                    x.Development.ResourceAutoCreate = AutoCreate.All;
                    x.Development.GeneratedCodeMode = TypeLoadMode.Static;
                    x.Development.AssertAllPreGeneratedTypesExist = true;

                    x.Production.GeneratedCodeMode = TypeLoadMode.Static;
                    x.Production.ResourceAutoCreate = AutoCreate.None;
                    x.Production.AssertAllPreGeneratedTypesExist = true;
                });
            return webApplication;
        }
    }
}

public static class MartenStoreOptions
{
    public static StoreOptions CreateStoreOptions()
    {
        var opts = new StoreOptions
        {
            TenantIdStyle = TenantIdStyle.ForceLowerCase,
            Events =
            {
                StreamIdentity = StreamIdentity.AsString,
                TenancyStyle = TenancyStyle.Conjoined,
                UseIdentityMapForAggregates = true,
                AppendMode = EventAppendMode.Quick,
                UseArchivedStreamPartitioning = true,
                UseMandatoryStreamTypeDeclaration = true
            },
            Projections =
            {
                Errors = { SkipApplyErrors = false, SkipSerializationErrors = false, SkipUnknownEvents = false },
                RebuildErrors = { SkipApplyErrors = false, SkipSerializationErrors = false, SkipUnknownEvents = false }
            },
            DisableNpgsqlLogging = true,
            Advanced =
            {
                UseNGramSearchWithUnaccent = true
            }
        };
        opts.UseSystemTextJsonForSerialization(enumStorage: EnumStorage.AsString);

        opts.Policies.ForAllDocuments(x =>
        {
            x.Metadata.CausationId.Enabled = true;
            x.Metadata.CorrelationId.Enabled = true;
            x.Metadata.Headers.Enabled = true;
            x.Metadata.Version.Enabled = true;
        });
        opts.Events.MetadataConfig.EnableAll();
        return opts;
    }
}