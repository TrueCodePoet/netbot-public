using System.Net;
using System.Net.Sockets;
using System.Text;
using netbot.App;
using netbot.Core.Runtime;

namespace netbot.Integration.Tests;

public sealed class OpenAiCompatibleHostRuntimeTests
{
    [Fact]
    public async Task RunTurnAsync_PostsToRuntimeServiceRootRunEndpoint()
    {
        var previousBaseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
        var port = GetFreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        string? requestBody = null;
        var handler = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            Assert.Equal("/run", context.Request.Url?.AbsolutePath);

            using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding ?? Encoding.UTF8);
            requestBody = await reader.ReadToEndAsync();

            var bytes = Encoding.UTF8.GetBytes("""
{"succeeded":true,"result":"host ok","newSessionId":"sess-host","error":null}
""");
            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/json";
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        });

        try
        {
            Environment.SetEnvironmentVariable("OPENAI_BASE_URL", $"http://127.0.0.1:{port}/v1");
            var runtime = new OpenAiCompatibleHostRuntime(Path.GetTempPath());

            var result = await runtime.RunTurnAsync(new AgentRunRequest("main", "main@g.us", "hello", null));

            Assert.True(result.Succeeded);
            Assert.Equal("host ok", result.Result);
            Assert.Equal("sess-host", result.NewSessionId);
            Assert.NotNull(requestBody);
            Assert.Contains("\"groupFolder\":\"main\"", requestBody, StringComparison.Ordinal);
            Assert.Contains("\"prompt\":\"hello\"", requestBody, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_BASE_URL", previousBaseUrl);
            listener.Stop();
            await handler;
        }
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}