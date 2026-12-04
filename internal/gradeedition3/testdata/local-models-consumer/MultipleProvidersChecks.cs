using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Ensemble;
using Application = Ensemble.Ensemble;

internal static partial class Probe
{
    private static async Task MultipleProvidersChecks()
    {
        using var first = InferenceListener();
        using var second = InferenceListener();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        CancellationToken deadline = timeout.Token;
        string firstAddress = first.Prefixes.Single();
        string secondAddress = second.Prefixes.Single();
        const string firstMac = "02:00:00:00:00:11";
        const string secondMac = "02:00:00:00:00:22";
        string wireName = "shared-" + Guid.NewGuid().ToString("N");
        object Endpoint(string id, string address, string mac, int seconds, int? limit) => new
        {
            id, address, surface = "chat_completions", authentication = "none",
            wake_on_lan = mac, wake_timeout_seconds = seconds, inference_concurrency = limit,
            models = new[] { new { id = "model", name = wireName, label = "Shared", features = new { stream = false } } }
        };
        byte[] document = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            vendors = new[] { new { id = "lan", label = "LAN", endpoints = new[] {
                Endpoint("first", firstAddress, firstMac, 30, 1),
                Endpoint("alternate", firstAddress + "alternate", firstMac, 30, null),
                Endpoint("second", secondAddress, secondMac, 60, 1)
            } } }
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

        var app = new Application(TextWriter.Null);
        try
        {
            _ = new ModelAuthentication(app, "none");
            app.LoadModelConfiguration(document);
            Model one = app.ResolveModel(new ModelIdentity("lan", "first", "model"));
            Model alternate = app.ResolveModel(new ModelIdentity("lan", "alternate", "model"));
            Model two = app.ResolveModel(new ModelIdentity("lan", "second", "model"));
            var policy = new Configuration(Vendor.OpenAI, "launch", firstAddress,
                billing: BillingMode.None, wakeOnLanMac: "02:00:00:00:00:33");
            var firstAgent = new Agent(app, policy);
            var secondAgent = new Agent(app, policy);
            var firstQueued = new Agent(app, policy);
            var secondQueued = new Agent(app, policy);
            await firstAgent.SetModelAsync(two).WaitAsync(deadline);
            await secondAgent.SetModelAsync(two).WaitAsync(deadline);
            await firstAgent.SetModelAsync(one).WaitAsync(deadline);
            await firstQueued.SetModelAsync(alternate).WaitAsync(deadline);
            await secondQueued.SetModelAsync(two).WaitAsync(deadline);
            Require(ReferenceEquals(firstAgent.SelectedModel(), one) && ReferenceEquals(secondAgent.SelectedModel(), two)
                && firstAgent.Configuration().WakeOnLanMac == firstMac && firstAgent.Configuration().WakeTimeoutSeconds == 30
                && secondAgent.Configuration().WakeOnLanMac == secondMac && secondAgent.Configuration().WakeTimeoutSeconds == 60,
                "multi-provider-model-switch-keeps-agent-specific-wake-settings");

            Task<string> firstTurn = firstAgent.SendAsync("First provider.", deadline);
            HttpListenerContext firstRequest = await first.GetContextAsync().WaitAsync(deadline);
            Task<string> secondTurn = secondAgent.SendAsync("Second provider.", deadline);
            HttpListenerContext secondRequest = await second.GetContextAsync().WaitAsync(deadline);
            Task<string> firstQueuedTurn = firstQueued.SendAsync("Same origin, another path.", deadline);
            Task<string> secondQueuedTurn = secondQueued.SendAsync("Queue on second origin.", deadline);
            Task<HttpListenerContext> nextFirst = first.GetContextAsync();
            Task<HttpListenerContext> nextSecond = second.GetContextAsync();
            await Task.Delay(150, deadline);
            Require(!nextFirst.IsCompleted && !nextSecond.IsCompleted, "multi-provider-each-origin-enforces-its-limit");
            await Reply(secondRequest, "/v1/chat/completions", "second");
            await Reply(await nextSecond.WaitAsync(deadline), "/v1/chat/completions", "second queued");
            Require(await secondTurn.WaitAsync(deadline) == "second"
                && await secondQueuedTurn.WaitAsync(deadline) == "second queued"
                && !nextFirst.IsCompleted && !firstTurn.IsCompleted,
                "multi-provider-independent-origins-serve-concurrently");
            await Reply(firstRequest, "/v1/chat/completions", "first");
            await Reply(await nextFirst.WaitAsync(deadline), "/alternate/v1/chat/completions", "first queued");
            Require(await firstTurn.WaitAsync(deadline) == "first"
                && await firstQueuedTurn.WaitAsync(deadline) == "first queued", "multi-provider-shared-origin-routes-resume");

            async Task Reply(HttpListenerContext context, string path, string answer)
            {
                using var reader = new StreamReader(context.Request.InputStream);
                using var body = JsonDocument.Parse(await reader.ReadToEndAsync(deadline));
                if (context.Request.Url?.AbsolutePath != path || body.RootElement.GetProperty("model").GetString() != wireName
                    || context.Request.Headers["Authorization"] is not null)
                    throw new InvalidOperationException("Request used the wrong provider, model, or funding.");
                byte[] response = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    choices = new[] { new { message = new { content = answer }, finish_reason = "stop" } }
                });
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = response.Length;
                await context.Response.OutputStream.WriteAsync(response, deadline);
                context.Response.Close();
            }
        }
        finally
        {
            timeout.Cancel();
            app.Destroy();
        }
    }

    private static HttpListener InferenceListener()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        return listener;
    }
}
