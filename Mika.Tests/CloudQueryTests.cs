using System.Net;
using System.Text.Json;
using Mika.Core;

namespace Mika.Tests;

public sealed class CloudQueryTests
{
    sealed class FakeHandler(Func<HttpRequestMessage,Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => respond(request);
    }

    [Theory]
    [InlineData(QueryEngine.DeepSeekFlash, "deepseek-flash", "DeepSeek")]
    [InlineData(QueryEngine.DeepSeekPro, "deepseek-v4-pro", "DeepSeek")]
    [InlineData(QueryEngine.GoKimi, "kimi-k3", "OpenCode Go")]
    [InlineData(QueryEngine.GoGlm, "glm-5.3", "OpenCode Go")]
    public async Task OnlyPromptAndQuestionSent(QueryEngine engine, string model, string provider)
    {
        const string question = "海岸的 PDF";
        using var http = new HttpClient(new FakeHandler(async req =>
        {
            Assert.Equal(provider == "DeepSeek" ? "https://api.deepseek.com/chat/completions" :
                "https://opencode.ai/inference/go/openai/v1/chat/completions", req.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer fake-key", req.Headers.Authorization!.ToString());
            var body = await req.Content!.ReadAsStringAsync();
            Assert.DoesNotContain("fake-key", body);
            using var json = JsonDocument.Parse(body);
            Assert.Equal(2, json.RootElement.EnumerateObject().Count());
            Assert.Equal(model, json.RootElement.GetProperty("model").GetString());
            var messages = json.RootElement.GetProperty("messages");
            Assert.Equal(2, messages.GetArrayLength());
            Assert.Equal(question, messages[1].GetProperty("content").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { content = """{"Kind":"PDF","Name":"海岸"}""" } } }
                }))
            };
        }));
        var client = new CloudQuery(engine, name => { Assert.Equal(provider, name); return "fake-key"; }) { Transport = http };
        var plan = await FileQuery.PlanAsync(question, client, default);
        Assert.Contains(model, plan.Preview);
        Assert.True(plan.Matches(new Entry("海岸.pdf", false, "")));
        Assert.False(plan.Matches(new Entry("海岸.txt", false, "")));
        Assert.DoesNotContain("fake-key", JsonSerializer.Serialize(new ManagerSettings(Engine: engine)));
    }

    [Fact]
    public async Task FailedRequestDoesNotEchoResponseOrRetry()
    {
        int calls = 0;
        using var http = new HttpClient(new FakeHandler(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
                { Content = new StringContent("sensitive") });
        }));
        var model = new CloudQuery(QueryEngine.GoKimi, _ => "test") { Transport = http };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => FileQuery.PlanAsync("PDF", model, default));
        Assert.Contains("401", ex.Message);
        Assert.DoesNotContain("sensitive", ex.Message);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void RootAllowedForReadOnlyScopeWithoutEnumeratingDrive()
    {
        string root = Path.GetPathRoot(AppContext.BaseDirectory)!;
        Assert.Equal(root, LocalFiles.Scope(root, allowRoot: true));
        Assert.Throws<IOException>(() => LocalFiles.Scope(root));
        Assert.Throws<OperationCanceledException>(() => LocalFiles.Search(root, _ => true, new(true)));
    }
}
