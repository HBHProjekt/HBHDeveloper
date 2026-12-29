namespace HBHDeveloper.Tests;

/// <summary>One world per test. The tests are spread over classes because xUnit runs classes side by side.</summary>
public abstract class FlowTests : IDisposable
{
    private protected readonly World _w = new();

    public void Dispose()
    {
        _w.Dispose();
        GC.SuppressFinalize(this);
    }

    private protected static Action<string> Write(string file, string text) => folder =>
    {
        var path = Path.Combine(folder, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    };
}
