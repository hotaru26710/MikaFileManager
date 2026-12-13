using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mika.Core;

[JsonConverter(typeof(JsonStringEnumConverter<QueryEngine>))]
public enum QueryEngine { Windows, DeepSeekFlash, DeepSeekPro, GoKimi, GoGlm }

public sealed class CloudQuery(QueryEngine engine, Func<string, string> getKey) : ILocalQueryModel
{
    static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(45), MaxResponseContentBufferSize = 131072
    };
    internal HttpClient Transport { get; init; } = Client;
    public static string Provider(QueryEngine engine) => engine switch
    {
        QueryEngine.DeepSeekFlash or QueryEngine.DeepSeekPro => "DeepSeek",
        QueryEngine.GoKimi or QueryEngine.GoGlm => "OpenCode Go",
        _ => throw new ArgumentOutOfRangeException(nameof(engine))
    };
    public static string Model(QueryEngine engine) => engine switch
    {
        QueryEngine.DeepSeekFlash => "deepseek-flash",
        QueryEngine.DeepSeekPro => "deepseek-v4-pro",
        QueryEngine.GoKimi => "kimi-k3",
        QueryEngine.GoGlm => "glm-5.3",
        _ => throw new ArgumentOutOfRangeException(nameof(engine))
    };
    public string Label => Provider(engine) + " · " + Model(engine);
    const string Prompt = """
        仅将用户的查询转成单个 JSON 对象，不加代码块。只允许以下可选字段：
        Kind（PDF、图片、Word、Excel、文本），Name（文件名包含的原文），Days（最近修改天数，正整数），OverMB（大于多少 MiB，正整数）。
        未指定字段省略。无法完整表达、要求操作文件或切换目录时返回 {}。
        """;

    public async Task<string?> InterpretAsync(string question, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string provider = Provider(engine);
        bool go = provider == "OpenCode Go";
        using var request = new HttpRequestMessage(HttpMethod.Post, go
            ? "https://opencode.ai/inference/go/openai/v1/chat/completions"
            : "https://api.deepseek.com/chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", getKey(provider));
        request.Headers.UserAgent.ParseAdd("MikaFileManager/1.0");
        if (go) request.Headers.Add("x-opencode-session", Guid.NewGuid().ToString());
        request.Content = JsonContent.Create(new
        {
            model = Model(engine),
            messages = new[] { new { role = "system", content = Prompt }, new { role = "user", content = question } }
        });
        try
        {
            using var response = await Transport.SendAsync(request, token);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"{provider} 请求失败（{(int)response.StatusCode}），请检查密钥、模型权限和额度。");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("模型响应超时。");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or IndexOutOfRangeException)
        {
            throw new InvalidOperationException("模型连接失败或响应格式异常。");
        }
    }
}
