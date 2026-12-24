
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
using Void.EXStremio.Web.Services;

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

            app.Run();
        }

        static List<string> RegisterProviders(IServiceCollection serviceCollection) {
            const string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:142.0) Gecko/20100101 Firefox/142.0";
            const string acceptLang = "ru-RU,ru;q=0.5";

            serviceCollection.AddSingleton<IMemoryCache, MemoryCache>(x => new MemoryCache(new MemoryCacheOptions()));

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
