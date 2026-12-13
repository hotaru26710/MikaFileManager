using Mika.Core;

namespace Mika.Tests;

public sealed class FileQueryTests
{
    sealed class Stub(string? result) : ILocalQueryModel
    {
        public string? Received { get; private set; }
        public Task<string?> InterpretAsync(string question, CancellationToken token)
        {
            Received = question;
            return Task.FromResult(result);
        }
    }

    [Fact]
    public async Task ConfirmedRuleSearchOnlyReturnsMatchingDescendants()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var selected = root.CreateSubdirectory("selected");
            var sub = selected.CreateSubdirectory("sub");
            foreach (var dir in new[] { root, sub })
                File.WriteAllText(Path.Combine(dir.FullName, "海岸.PDF"), "sample");
            File.WriteAllText(Path.Combine(selected.FullName, "海岸.txt"), "text");
            File.WriteAllText(Path.Combine(selected.FullName, "其他.pdf"), "other");
            var plan = await FileQuery.PlanAsync("文件名包含“海岸”的 PDF", new Stub(null), default);
            Assert.Contains("非 AI", plan.Preview);
            var page = LocalFiles.Search(selected.FullName, plan.Matches, default);
            var hit = Assert.Single(page.Items);
            Assert.Equal(Path.Combine(sub.FullName, "海岸.PDF"), hit.Path);
            Assert.Equal("sample", File.ReadAllText(hit.Path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task AllFiltersApplyAndSizeIsStrict()
    {
        var plan = await FileQuery.PlanAsync("最近7天修改的大于10MB的图片", null, default);
        var file = new Entry("a.JPG", false, "", DateTime.Now, 10485761);
        Assert.True(plan.Matches(file));
        Assert.False(plan.Matches(file with { Bytes = 10485760 }));
        Assert.False(plan.Matches(file with { Modified = DateTime.Now.AddDays(-8) }));
        Assert.False(plan.Matches(file with { Folder = true }));
    }

    [Theory]
    [InlineData("删除 PDF")]
    [InlineData(@"C:\data")]
    [InlineData("../foo")]
    [InlineData("全盘搜索")]
    public async Task RejectBeforeModel(string question)
    {
        var stub = new Stub("{}");
        await Assert.ThrowsAsync<ArgumentException>(() => FileQuery.PlanAsync(question, stub, default));
        Assert.Null(stub.Received);
    }

    [Theory]
    [InlineData("""{"Kind":"PDF","Path":"outside"}""")]
    [InlineData("""{"Name":"../"}""")]
    [InlineData("""{"Days":-1}""")]
    [InlineData("""{"Kind":"Word","Kind":"PDF"}""")]
    [InlineData("""{"Kind":"other"}""")]
    [InlineData("{}")]
    [InlineData("invalid")]
    public async Task InvalidOutputCannotBroadenUnknownRequest(string json)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => FileQuery.PlanAsync("去年夏天的 PDF", new Stub(json), default));
        var plan = await FileQuery.PlanAsync("PDF", new Stub(json), default);
        Assert.Contains("非 AI", plan.Preview);
    }

    [Fact]
    public async Task TypedQuestionOnlyAndCancellation()
    {
        var stub = new Stub("""{"Kind":"Word","Name":"资料"}""");
        const string question = "资料相关的 Word 文档";
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FileQuery.PlanAsync(question, stub, new CancellationToken(true)));
        Assert.Null(stub.Received);
        var plan = await FileQuery.PlanAsync(question, stub, default);
        Assert.Equal(question, stub.Received);
        Assert.True(plan.Matches(new Entry("资料.docx", false, "")));
        Assert.False(plan.Matches(new Entry("其他.docx", false, "")));
    }
}
