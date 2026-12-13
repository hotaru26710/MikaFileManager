using Microsoft.Windows.AI;
using Microsoft.Windows.AI.Text;
using Mika.Core;

namespace Mika;

internal sealed class WindowsQueryModel : ILocalQueryModel
{
    public async Task<string?> InterpretAsync(string question, CancellationToken token)
    {
        try
        {
            if (LanguageModel.GetReadyState() != AIFeatureReadyState.Ready) return null;
            using var model = await LanguageModel.CreateAsync().AsTask(token);
            const string prompt = """
                仅返回文件筛选 JSON 对象。可选字段 Kind（PDF、图片、Word、Excel、文本），Name（文件名包含的原文），Days（最近修改天数，整数），OverMB（大于多少 MiB，整数）。未指定的字段省略。无法完整表达、路径或操作请求返回 {}。不要解释。
                查询：
                """;
            var probe = await model.GenerateResponseAsync(prompt + "所有 PDF 文件").AsTask(token);
            if (probe.Text.Trim() != """{"Kind":"PDF"}""") return null;
            token.ThrowIfCancellationRequested();
            var result = await model.GenerateResponseAsync(prompt + question).AsTask(token);
            return result.Text;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"Local model unavailable (0x{ex.HResult:X8})");
            return null;
        }
    }
}
