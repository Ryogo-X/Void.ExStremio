using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Void.EXStremio.Web.Tests.Unit {
    // Regression: CORS was configured twice - AddDefaultPolicy (with AllowAnyHeader) plus an
    // inline UseCors lambda (no AllowAnyHeader) that ran after the endpoints. Now there is a
    // single default policy applied via app.UseCors() before the endpoints, so a preflight
    // OPTIONS gets Access-Control-Allow-Headers echoing the requested header.
    public class WebServerCorsTests {
        static int GetFreePort() {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        [Fact]
        public async Task Preflight_UsesDefaultPolicy_EchoesRequestedHeader() {
            var port = GetFreePort();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
            WebServer.AddAddonCors(builder.Services);
            var app = builder.Build();

            // mirrors RunAsync: the default policy is applied before the endpoints
            app.UseCors();
            app.MapGet("/", () => "ok");

            await app.StartAsync();
            try {
                using var http = new HttpClient();
                var request = new HttpRequestMessage(HttpMethod.Options, $"http://127.0.0.1:{port}/");
                request.Headers.Add("Origin", "https://stremio.example");
                request.Headers.Add("Access-Control-Request-Method", "GET");
                request.Headers.Add("Access-Control-Request-Headers", "X-Custom");

                var response = await http.SendAsync(request);

                Assert.Equal("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
                // AllowAnyHeader echoes the requested header; the old inline lambda (no
                // AllowAnyHeader) would have omitted Access-Control-Allow-Headers entirely
                Assert.Contains("X-Custom", response.Headers.GetValues("Access-Control-Allow-Headers").Single());
            } finally {
                await app.StopAsync();
            }
        }
    }
}