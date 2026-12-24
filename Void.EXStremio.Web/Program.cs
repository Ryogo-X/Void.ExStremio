
using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Net.Http.Headers;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers;
using Void.EXStremio.Web.Providers.Catalog;
using Void.EXStremio.Web.Providers.Media;
using Void.EXStremio.Web.Providers.Media.AllohaTv;
using Void.EXStremio.Web.Services;


using Void.EXStremio.Web.Providers.Metadata;

namespace Void.EXStremio.Web {
    public class Program {
        public static void Main(string[] args) {
            AppContext.SetSwitch("Switch.Microsoft.AspNetCore.Mvc.EnableRangeProcessing", true);

            var builder = WebApplication.CreateBuilder();

            builder.Services.AddHttpClient();

            builder.Logging.ClearProviders();
            builder.Logging.AddConsole();

            // Add services to the container.r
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

            builder.WebHost.ConfigureKestrel((context, serverOptions) => {
                serverOptions.Listen(IPAddress.Any, port: 5000);
                //serverOptions.Listen(IPAddress.Loopback, port: 5001, opts => opts.UseHttps());
            });

            builder.Services.AddSingleton<IdResolver>();
            builder.Services.AddSingleton<MetaEnricher>();
            builder.Services.AddSingleton<StreamAggregator>();
            builder.Services.AddSingleton<PlaylistRewriter>();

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

            app.Run();
        }

        static List<string> RegisterProviders(IServiceCollection serviceCollection) {
            const string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:142.0) Gecko/20100101 Firefox/142.0";
            const string acceptLang = "ru-RU,ru;q=0.5";
            var initWarnings = new List<string>();

            // ---
            serviceCollection.AddSingleton<IMemoryCache, MemoryCache>(x => new MemoryCache(new MemoryCacheOptions()));

            // IMetadataProvider
            serviceCollection.AddSingleton<IMetadataProvider, CinemetaMetaProvider>();

            // IAdditionalMetadataProvider
            var tmdbApiKey = Environment.GetEnvironmentVariable(TmdbConfig.CONFIG_API_KEY);
            if (!string.IsNullOrEmpty(tmdbApiKey)) {
                serviceCollection.AddSingleton(_ => new TmdbConfig(tmdbApiKey));
                serviceCollection.AddSingleton<IAdditionalMetadataProvider, TmdbMetaProvider>();
            } else {
                initWarnings.Add("[INIT] TMDB provider not initialized - api key is missing.");
            }

            serviceCollection.AddSingleton<IAdditionalMetadataProvider, KinopoiskMetaProvider>();

            // ICatalogProvider
            serviceCollection.AddSingleton<ICatalogProvider, KinopoiskCatalogProvider>();
            serviceCollection.AddHttpClient(KinopoiskCatalogProvider.HTTP_CLIENT_KEY, httpClient => {
                httpClient.DefaultRequestHeaders.Add(HeaderNames.UserAgent, "Kinopoisk/1.0.0");
                httpClient.DefaultRequestHeaders.Add("Service-Id", "76");
            }).ConfigurePrimaryHttpMessageHandler(config => new HttpClientHandler {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            });

            var allohaTvApiKey = Environment.GetEnvironmentVariable(AllohaTvConfig.CONFIG_API_KEY);
            if (!string.IsNullOrEmpty(allohaTvApiKey)) {
                serviceCollection.AddSingleton(_ => new AllohaTvConfig(allohaTvApiKey));
                serviceCollection.AddSingleton<IKinopoiskIdProvider, AllohaTvCdnProvider>();
                serviceCollection.AddSingleton<IMediaProvider, AllohaTvCdnProvider>();
                serviceCollection.AddHttpClient(nameof(AllohaTvCdnProvider), httpClient => {
                    httpClient.DefaultRequestHeaders.Add("User-Agent", userAgent);
                    httpClient.DefaultRequestHeaders.AcceptLanguage.ParseAdd(acceptLang);
                }).ConfigurePrimaryHttpMessageHandler(config => new HttpClientHandler {
                    AllowAutoRedirect = true,
                    ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
                });
            } else {
                initWarnings.Add("[INIT] AllohaTv provider not initialized - api key is missing.");
            }


            // VeoVeo
            {
                serviceCollection.AddSingleton<IMediaProvider, VeoveoCdnProvider>();
                serviceCollection.AddHttpClient(nameof(VeoveoCdnProvider), httpClient => {
                    httpClient.DefaultRequestHeaders.Add("User-Agent", userAgent);
                    httpClient.DefaultRequestHeaders.AcceptLanguage.ParseAdd(acceptLang);
                    httpClient.Timeout = TimeSpan.FromSeconds(45);
                }).ConfigurePrimaryHttpMessageHandler(config => new HttpClientHandler {
                    AllowAutoRedirect = true,
                    ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
                });
            }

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
