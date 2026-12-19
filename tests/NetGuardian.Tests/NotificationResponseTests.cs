using System.Net;
using NetGuardian.Core.Notifications;
using Xunit;

namespace NetGuardian.Tests;

public sealed class NotificationResponseTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("NetGuardian-response-").FullName;

    [Theory]
    [InlineData(NotificationChannelType.WeCom, "{\"errcode\":93000}", false)]
    [InlineData(NotificationChannelType.DingTalk, "{\"errcode\":310000}", false)]
    [InlineData(NotificationChannelType.Feishu, "{\"code\":19001}", false)]
    [InlineData(NotificationChannelType.WeCom, "{}", false)]
    [InlineData(NotificationChannelType.WeCom, "", false)]
    [InlineData(NotificationChannelType.Feishu, "not-json", false)]
    [InlineData(NotificationChannelType.WeCom, "{\"errcode\":0}", true)]
    [InlineData(NotificationChannelType.DingTalk, "{\"errcode\":0}", true)]
    [InlineData(NotificationChannelType.Feishu, "{\"code\":0}", true)]
    [InlineData(NotificationChannelType.Feishu, "{\"StatusCode\":0}", true)]
    [InlineData(NotificationChannelType.Feishu, "{\"code\":0,\"StatusCode\":1}", false)]
    [InlineData(NotificationChannelType.GenericWebhook, "", true)]
    public async Task HTTP成功仍须确认渠道业务响应(NotificationChannelType channel, string body, bool expected)
    {
        var svc = new AlertNotificationService(directory, httpHandler: new ResponseHandler(() => body));
        var result = await svc.SendTestAsync(new NotificationSettings { Channel = channel, WebhookUrl = "https://example.invalid/hook" });
        Assert.Equal(expected, result.Succeeded);
    }

    [Fact]
    public async Task 业务拒绝保留离线队列直到确认成功()
    {
        var body = "{\"errcode\":93000}";
        var svc = new AlertNotificationService(directory, httpHandler: new ResponseHandler(() => body));
        var settings = new NotificationSettings { Enabled = true, Channel = NotificationChannelType.WeCom, WebhookUrl = "https://example.invalid/hook" };
        var result = await svc.NotifyAsync(settings, new AlertNotificationMessage("one", AlertEventKind.OfflineDetected, "断网", "模拟", null, DateTimeOffset.UtcNow));
        Assert.True(result.QueuedForRetry);
        Assert.Equal(0, await svc.FlushPendingAsync(settings));
        Assert.Single(svc.GetPendingSnapshot());
        body = "{\"errcode\":0}";
        Assert.Equal(1, await svc.FlushPendingAsync(settings));
        Assert.Empty(svc.GetPendingSnapshot());
    }

    [Fact]
    public async Task 已知渠道拒绝过大响应()
    {
        var body = "{\"errcode\":0,\"data\":\"" + new string('a', 70000) + "\"}";
        var svc = new AlertNotificationService(directory, httpHandler: new ResponseHandler(() => body));
        Assert.False((await svc.SendTestAsync(new NotificationSettings { Channel = NotificationChannelType.WeCom, WebhookUrl = "https://example.invalid/hook" })).Succeeded);
    }

    [Fact]
    public async Task 通用Webhook重定向不得确认送达()
    {
        var svc = new AlertNotificationService(directory, httpHandler: new MessageResponseHandler(() =>
            new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                Headers = { Location = new Uri("https://portal.invalid/") }
            }));

        var result = await svc.SendTestAsync(new NotificationSettings
        {
            Channel = NotificationChannelType.GenericWebhook,
            WebhookUrl = "https://example.invalid/hook"
        });

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task 通用Webhook返回HTML页面不得确认送达()
    {
        var svc = new AlertNotificationService(directory, httpHandler: new MessageResponseHandler(() =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html>login</html>", System.Text.Encoding.UTF8, "text/html")
            }));

        var result = await svc.SendTestAsync(new NotificationSettings
        {
            Channel = NotificationChannelType.GenericWebhook,
            WebhookUrl = "https://example.invalid/hook"
        });

        Assert.False(result.Succeeded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HTTP拒绝或取消不得确认送达(bool cancel)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var svc = new AlertNotificationService(directory, httpHandler: new AsyncResponseHandler(async token =>
        {
            if (cancel) await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        }));
        var result = await svc.SendTestAsync(new NotificationSettings { Channel = NotificationChannelType.WeCom,
            WebhookUrl = "https://example.invalid/hook?token=FAKE_SECRET" }, cancellationToken: cancellation.Token);
        Assert.False(result.Succeeded);
        Assert.DoesNotContain("FAKE_SECRET", result.ErrorMessage ?? "");
    }

    [Fact]
    public async Task 补发期间新增通知不会被旧快照覆盖()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var svc = new AlertNotificationService(directory, httpHandler: new AsyncResponseHandler(async token =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 2) { entered.SetResult(); await release.Task.WaitAsync(token); }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(call == 2 ? "{\"errcode\":0}" : "{\"errcode\":93000}") };
        }));
        var settings = new NotificationSettings { Enabled = true, Channel = NotificationChannelType.WeCom, WebhookUrl = "https://example.invalid/hook" };
        var message = new AlertNotificationMessage("one", AlertEventKind.OfflineDetected, "模拟", "测试", null, DateTimeOffset.UtcNow);
        await svc.NotifyAsync(settings, message);
        var flush = svc.FlushPendingAsync(settings);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try { await svc.NotifyAsync(settings, message with { Id = "two" }); }
        finally { release.SetResult(); }
        Assert.Equal(1, await flush);
        Assert.Equal("two", Assert.Single(svc.GetPendingSnapshot()).Id);
    }

    private sealed class AsyncResponseHandler(Func<CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(token);
    }

    private sealed class ResponseHandler(Func<string> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body()) });
    }

    private sealed class MessageResponseHandler(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(response());
    }
    public void Dispose() => Directory.Delete(directory, true);
}
