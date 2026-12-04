using System.Net;
using System.Text;
using System.Text.Json;
using Ensemble;
using Application = Ensemble.Ensemble;

internal static partial class MeterTests
{
    public static async Task InferenceConcurrencyAndTiming()
    {
        using var listener = Listen();
        using var otherListener = Listen();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        string endpoint = listener.Prefixes.Single();
        var app = new Application(TextWriter.Null, limitedInferenceEndpoint: new Uri(endpoint), inferenceConcurrency: 1);
        var toolEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { } });
        try
        {
            var first = new Agent(app, new Configuration(Vendor.OpenAI, "first", endpoint));
            var second = new Agent(app, new Configuration(Vendor.OpenAI, "second", endpoint + "v1"));
            var cancelled = new Agent(app, new Configuration(Vendor.OpenAI, "cancelled", endpoint));
            var separate = new Agent(app,
                new Configuration(Vendor.OpenAI, "separate", otherListener.Prefixes.Single()));
            _ = new Tool(first, "hold", "Wait for the fixture", schema, async (_, _, cancellation) =>
            {
                toolEntered.TrySetResult();
                await toolRelease.Task.WaitAsync(cancellation);
                return "finished tool";
            }, waitForCompletion: true);

            var firstTurn = first.SendAsync("Run the hold tool.", deadline.Token);
            var firstRequest = await listener.GetContextAsync().WaitAsync(deadline.Token);
            using (var reader = new StreamReader(firstRequest.Request.InputStream, leaveOpen: true))
                await reader.ReadToEndAsync(deadline.Token);
            firstRequest.Response.ContentType = "text/event-stream";
            firstRequest.Response.SendChunked = true;
            await firstRequest.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(
                "data: {\"choices\":[{\"delta\":{\"content\":\"I'll use the tool.\"}}]}\n\n"), deadline.Token);
            await firstRequest.Response.OutputStream.FlushAsync(deadline.Token);

            var secondTurn = second.SendAsync("Answer this separately.", deadline.Token);
            var nextRequest = listener.GetContextAsync();
            using var queuedStop = new CancellationTokenSource();
            var cancelledSend = cancelled.Engine().SendAsync("{}", queuedStop.Token);
            queuedStop.Cancel();
            try
            {
                await cancelledSend.WaitAsync(deadline.Token);
                throw new InvalidOperationException("Cancelling a queued request did not stop it.");
            }
            catch (OperationCanceledException) when (queuedStop.IsCancellationRequested && !deadline.IsCancellationRequested)
            {
            }
            var unrelatedTurn = separate.SendAsync("The other endpoint is independent.", deadline.Token);
            var unrelated = await otherListener.GetContextAsync().WaitAsync(deadline.Token);
            await Reply(unrelated, """{"choices":[{"message":{"content":"different endpoint"},"finish_reason":"stop"}]}""");
            Check(await unrelatedTurn == "different endpoint", "A different endpoint was throttled.");
            await Task.Delay(125, deadline.Token);
            Check(!nextRequest.IsCompleted, "A second model request started before the first stream finished.");

            await firstRequest.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(
                "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"hold-1\",\"function\":{\"name\":\"hold\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n"
                + "data: [DONE]\n\n"), deadline.Token);
            firstRequest.Response.Close();
            await toolEntered.Task.WaitAsync(deadline.Token);
            var secondRequest = await nextRequest.WaitAsync(deadline.Token);
            using (var reader = new StreamReader(secondRequest.Request.InputStream, leaveOpen: true))
            using (var body = JsonDocument.Parse(await reader.ReadToEndAsync(deadline.Token)))
            {
                Check(body.RootElement.GetProperty("model").GetString() == "second",
                    "A cancelled request reached the provider.");
            }
            Check(!firstTurn.IsCompleted, "The first tool did not stay active beside the second model request.");
            await Task.Delay(125, deadline.Token);
            toolRelease.TrySetResult();
            var firstContinuation = listener.GetContextAsync();
            Check(!firstContinuation.IsCompleted, "A tool continuation bypassed the occupied provider slot.");
            await Reply(secondRequest, """{"choices":[{"message":{"content":"second answer"},"finish_reason":"stop"}]}""");
            Check(await secondTurn == "second answer", "The second response did not finish.");
            await Reply(await firstContinuation.WaitAsync(deadline.Token),
                """{"choices":[{"message":{"content":"first answer"},"finish_reason":"stop"}]}""");
            Check(await firstTurn == "first answer", "The tool continuation did not finish.");
            var ended = first.History().Events().Single(fact => fact.Kind == EventKind.TurnEnded);
            Check(ended.Timing is { ModelMilliseconds: >= 100, ToolMilliseconds: >= 100, ToolCount: 1 } timing
                && timing.TotalMilliseconds >= timing.ModelMilliseconds + timing.ToolMilliseconds
                && JsonCodec.ReadEvent(JsonCodec.WriteEvent(ended)).Timing == timing,
                "The server did not durably record separate model and tool waits.");
        }
        finally
        {
            toolRelease.TrySetResult();
            listener.Stop();
            otherListener.Stop();
            app.Destroy();
        }
    }
}
