using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers;
using Void.EXStremio.Web.Providers.Catalog;
using Void.EXStremio.Web.Providers.Media;
using Void.EXStremio.Web.Providers.Media.Alloha;
using Void.EXStremio.Web.Providers.Media.Kinogo;
using Void.EXStremio.Web.Providers.Media.Lift;
using Void.EXStremio.Web.Providers.Media.Mikai;
using Void.EXStremio.Web.Providers.Media.VideoHub;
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

            AddAddonCors(builder.Services);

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

            // apply the default CORS policy (registered by AddAddonCors) before the endpoints so
            // preflight OPTIONS requests are handled before routing runs
            app.UseCors();

            app.MapControllers();

            app.MapGet("/routes", (IEnumerable<EndpointDataSource> endpointSources) => string.Join("\n", endpointSources.SelectMany(source => source.Endpoints)));

            await app.RunAsync(cancellationToken);
        }

        // default port 5000; overridable via appsettings ("ServerPort") or the ServerPort env var
        internal static int ResolvePort(IConfiguration configuration) {
            // parse manually: GetValue throws on an empty/invalid value instead of falling back
            return int.TryParse(configuration["ServerPort"], out var port) ? port : 5000;
        }

        static List<string> RegisterProviders(IServiceCollection serviceCollection) {
            // bounded cache: entries carry CacheTtl.EntrySize, so the limit evicts the oldest
            // entries instead of letting playlists/streams/meta pile up indefinitely
            serviceCollection.AddSingleton<IMemoryCache, MemoryCache>(x => new MemoryCache(new MemoryCacheOptions {
                SizeLimit = 5000,
                ExpirationScanFrequency = TimeSpan.FromMinutes(1)
            }));

            // discover provider implementations by scanning the assembly; providers whose config
            // env var is missing are skipped (and reported) by the registrar
            var initWarnings = ProviderRegistrar.Register(serviceCollection, Assembly.GetExecutingAssembly());

            ConfigureHttpClients(serviceCollection);

            return initWarnings;
        }

        // single CORS policy source: the addon is consumed by stremio (browser/extension) from any
        // origin, so allow any origin/method/header. Registered as the default policy and applied
        // with app.UseCors() - there is no second inline UseCors lambda to drift from it.
        internal static IServiceCollection AddAddonCors(IServiceCollection services) {
            services.AddCors(options => {
                options.AddDefaultPolicy(builder => {
                    builder.AllowAnyOrigin()
                           .AllowAnyMethod()
                           .AllowAnyHeader();
                });
            });
            return services;
        }

        // http client setup shared by every provider. ConfigureHttpClientDefaults registers the
        // baseline (browser User-Agent, Accept-Language, 15s timeout, tls-tolerant handler) and is
        // registered first so it runs before each named client's own configuration; named clients
        // then override only what they need. A named client that wants a different User-Agent must
        // Remove the baseline value first, otherwise the header is sent twice.
        internal static void ConfigureHttpClients(IServiceCollection serviceCollection) {
            const string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:142.0) Gecko/20100101 Firefox/142.0";
            const string acceptLang = "ru-RU,ru;q=0.5";

            // baseline applied to every client created by the factory
            serviceCollection.ConfigureHttpClientDefaults(clientBuilder => {
                clientBuilder.ConfigureHttpClient(httpClient => {
                    httpClient.DefaultRequestHeaders.Add(HeaderNames.UserAgent, userAgent);
                    httpClient.DefaultRequestHeaders.AcceptLanguage.ParseAdd(acceptLang);
                    httpClient.Timeout = TimeSpan.FromSeconds(15);
                });
                clientBuilder.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler {
                    AllowAutoRedirect = true,
                    ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
                });
            });

            // shared kinopoisk client (kinopoisk meta + catalog providers) - replaces the baseline
            // User-Agent so only Kinopoisk/1.0.0 is sent, not the browser default alongside it
            serviceCollection.AddHttpClient(KinopoiskCatalogProvider.HTTP_CLIENT_KEY, httpClient => {
                httpClient.DefaultRequestHeaders.Remove(HeaderNames.UserAgent);
                httpClient.DefaultRequestHeaders.Add(HeaderNames.UserAgent, "Kinopoisk/1.0.0");
                httpClient.DefaultRequestHeaders.Add("Service-Id", "76");
            }).ConfigurePrimaryHttpMessageHandler(config => new HttpClientHandler {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            });

            // veoveo needs a longer timeout than the 15s default
            serviceCollection.AddHttpClient(nameof(VeoveoCdnProvider)).ConfigureHttpClient(httpClient => {
                httpClient.Timeout = TimeSpan.FromSeconds(45);
            });

            // videohub's plapi 403s non-browser uas and its vk cdn edge 400s the firefox
            // baseline, so the provider gets a chrome client of its own
            const string chromeUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
            serviceCollection.AddHttpClient(nameof(VideoHubCdnProvider)).ConfigureHttpClient(httpClient => {
                httpClient.DefaultRequestHeaders.Remove(HeaderNames.UserAgent);
                httpClient.DefaultRequestHeaders.Add(HeaderNames.UserAgent, chromeUserAgent);
            });

            // lift's zenithjs embed and the interkh master serve chrome uas only (verified
            // 2026-12), so the provider gets a chrome client of its own
            serviceCollection.AddHttpClient(nameof(LiftCdnProvider)).ConfigureHttpClient(httpClient => {
                httpClient.DefaultRequestHeaders.Remove(HeaderNames.UserAgent);
                httpClient.DefaultRequestHeaders.Add(HeaderNames.UserAgent, chromeUserAgent);
            });

            // alloha's userplay cdn 403s non-browser uas (verified 2026-12)
            serviceCollection.AddHttpClient(nameof(AllohaCdnProvider)).ConfigureHttpClient(httpClient => {
                httpClient.DefaultRequestHeaders.Remove(HeaderNames.UserAgent);
                httpClient.DefaultRequestHeaders.Add(HeaderNames.UserAgent, chromeUserAgent);
                httpClient.Timeout = TimeSpan.FromSeconds(45);
            });

            // kinogo's dle search + cinemar embed serve chrome uas fine; the named client keeps
            // the baseline consistent with the other rus cdn providers. kinogo.luxury's cloudflare
            // 403s the .net http/2 fingerprint (http/1.1 passes), so pin the version
            serviceCollection.AddHttpClient(nameof(KinogoCdnProvider)).ConfigureHttpClient(httpClient => {
                httpClient.DefaultRequestHeaders.Remove(HeaderNames.UserAgent);
                httpClient.DefaultRequestHeaders.Add(HeaderNames.UserAgent, chromeUserAgent);
                httpClient.DefaultRequestVersion = new Version(1, 1);
                httpClient.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            });

            // mikai's api + the ashdi embed serve chrome uas
            serviceCollection.AddHttpClient(nameof(MikaiCdnProvider)).ConfigureHttpClient(httpClient => {
                httpClient.DefaultRequestHeaders.Remove(HeaderNames.UserAgent);
                httpClient.DefaultRequestHeaders.Add(HeaderNames.UserAgent, chromeUserAgent);
            });

            // proxy fetches cdn content (playlists/segments) - interkh rejects the firefox
            // baseline with 410 and only serves chrome uas, so it gets one of its own
            serviceCollection.AddHttpClient("proxy", httpClient => {
                httpClient.DefaultRequestHeaders.Remove(HeaderNames.UserAgent);
                httpClient.DefaultRequestHeaders.Add(HeaderNames.UserAgent, "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                httpClient.Timeout = TimeSpan.FromSeconds(60);
            }).ConfigurePrimaryHttpMessageHandler(config => new HttpClientHandler {
                AllowAutoRedirect = true,
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            });
        }
    }
}