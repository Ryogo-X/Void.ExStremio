using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers;
using Void.EXStremio.Web.Providers.Catalog;
using Void.EXStremio.Web.Providers.Media;
using Void.EXStremio.Web.Services;

namespace Void.EXStremio.Web {
    public class WebServer {
        // set while building the server; the WPF shell uses it to surface the addon url
        public static int Port { get; internal set; } = 5000;

        // builds and runs the addon server. completes when the server stops, faults on startup
        // failures (e.g. port already in use); cancelling the token shuts kestrel down gracefully
        public static async Task RunAsync(string[] args, CancellationToken cancellationToken = default) {
            AppContext.SetSwitch("Switch.Microsoft.AspNetCore.Mvc.EnableRangeProcessing", true);

            var builder = WebApplication.CreateBuilder(args);

            builder.Services.AddHttpClient();

            builder.Logging.ClearProviders();
            builder.Logging.AddConsole();

            // Add services to the container.
            var mvcBuilder = builder.Services.AddControllers();
            mvcBuilder.AddJsonOptions(options => {
                options.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
            });
            mvcBuilder.PartManager.ApplicationParts.Add(new AssemblyPart(Assembly.GetExecutingAssembly()));

            builder.Services.AddCors(options => {
                options.AddDefaultPolicy(
                    builder => {
                        builder.AllowAnyOrigin()
                               .AllowAnyMethod()
                               .AllowAnyHeader();
                    });
            });

            // the port is configurable via appsettings ("ServerPort") or the ServerPort env var
            var port = ResolvePort(builder.Configuration);
            // the WPF shell reads this to surface the addon url
            Port = port;

            builder.WebHost.ConfigureKestrel((context, serverOptions) => {
                serverOptions.Listen(IPAddress.Any, port);
                //serverOptions.Listen(IPAddress.Loopback, port: 5001, opts => opts.UseHttps());
            });

            builder.Services.AddSingleton<IdResolver>();
            builder.Services.AddSingleton<MetaEnricher>();
            builder.Services.AddSingleton<StreamAggregator>();
            builder.Services.AddSingleton<PlaylistRewriter>();
            builder.Services.AddSingleton<ProviderCircuitBreaker>();

            var initWarnings = RegisterProviders(builder.Services);

            var app = builder.Build();

            foreach (var warning in initWarnings) {
                app.Logger.LogWarning(warning);
            }

            app.UseExceptionHandler(exceptionHandlerApp => {
                exceptionHandlerApp.Run(async context => {
                    var exceptionHandlerPathFeature = context.Features.Get<IExceptionHandlerPathFeature>();

                    var error = exceptionHandlerPathFeature?.Error;
                    if (error != null) {
                        app.Logger.LogError(error, "Unhandled exception.");
                    }

                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    await context.Response.WriteAsJsonAsync(new { error = error?.Message ?? "Internal server error." });
                });
            });

            // Configure the HTTP request pipeline.

            //app.UseHttpsRedirection();

            //app.UseAuthorization();

            app.MapControllers();

            app.MapGet("/routes", (IEnumerable<EndpointDataSource> endpointSources) => string.Join("\n", endpointSources.SelectMany(source => source.Endpoints)));

            app.UseCors(config => {
                config.AllowAnyOrigin();
                config.AllowAnyMethod();
            });

            await app.RunAsync(cancellationToken);
        }

        // default port 5000; overridable via appsettings ("ServerPort") or the ServerPort env var
        internal static int ResolvePort(IConfiguration configuration) {
            // parse manually: GetValue throws on an empty/invalid value instead of falling back
            return int.TryParse(configuration["ServerPort"], out var port) ? port : 5000;
        }

        static List<string> RegisterProviders(IServiceCollection serviceCollection) {
            const string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:142.0) Gecko/20100101 Firefox/142.0";
            const string acceptLang = "ru-RU,ru;q=0.5";

            // bounded cache: entries carry CacheTtl.EntrySize, so the limit evicts the oldest
            // entries instead of letting playlists/streams/meta pile up indefinitely
            serviceCollection.AddSingleton<IMemoryCache, MemoryCache>(x => new MemoryCache(new MemoryCacheOptions {
                SizeLimit = 5000,
                ExpirationScanFrequency = TimeSpan.FromMinutes(1)
            }));

            // discover provider implementations by scanning the assembly; providers whose config
            // env var is missing are skipped (and reported) by the registrar
            var initWarnings = ProviderRegistrar.Register(serviceCollection, Assembly.GetExecutingAssembly());

            // shared kinopoisk client (kinopoisk meta + catalog providers)
            serviceCollection.AddHttpClient(KinopoiskCatalogProvider.HTTP_CLIENT_KEY, httpClient => {
                httpClient.DefaultRequestHeaders.Add(HeaderNames.UserAgent, "Kinopoisk/1.0.0");
                httpClient.DefaultRequestHeaders.Add("Service-Id", "76");
            }).ConfigurePrimaryHttpMessageHandler(config => new HttpClientHandler {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            });

            // veoveo needs a longer timeout than the 15s default
            serviceCollection.AddHttpClient(nameof(VeoveoCdnProvider)).ConfigureHttpClient(httpClient => {
                httpClient.Timeout = TimeSpan.FromSeconds(45);
            });

            serviceCollection.AddHttpClient("proxy", httpClient => {
                httpClient.DefaultRequestHeaders.Add("User-Agent", userAgent);
                httpClient.DefaultRequestHeaders.AcceptLanguage.ParseAdd(acceptLang);
                httpClient.Timeout = TimeSpan.FromSeconds(60);
            }).ConfigurePrimaryHttpMessageHandler(config => new HttpClientHandler {
                AllowAutoRedirect = true,
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            });

            serviceCollection.ConfigureHttpClientDefaults(clientBuilder => {
                clientBuilder.ConfigureHttpClient(httpClient => {
                    httpClient.DefaultRequestHeaders.Add("User-Agent", userAgent);
                    httpClient.DefaultRequestHeaders.AcceptLanguage.ParseAdd(acceptLang);
                    httpClient.Timeout = TimeSpan.FromSeconds(15);
                });
                clientBuilder.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler {
                    AllowAutoRedirect = true,
                    ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
                });
            });

            return initWarnings;
        }
    }
}