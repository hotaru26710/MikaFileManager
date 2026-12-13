using Mika.Core;

namespace Mika.Tests;

public partial class PlatformTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("MikaTest").FullName;
    PlatformStore Store => new(Path.Combine(root, "data"));
    string Sample(string name = "sample.txt", string data = "abc")
    {
        var path = Path.Combine(root, name);
        File.WriteAllText(path, data);
        return path;
    }
    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public async Task JournalAndTasks()
    {
        Store.Log("copy", "a", "b", "local", "ok");
        Assert.Equal("a", Store.List<Operation>("history").Single().Path);
        Assert.Equal(3, await Store.Run("test", _ => 3, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store.Run("test", _ => 1, new(true)));
        Assert.Equal(2, Store.List<string>("jobs").Count());
    }
}
