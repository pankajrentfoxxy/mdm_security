namespace Rdc.IntegrationTests;

/// <summary>
/// docs/api/openapi.yaml is generated from code and checked in. This fails when they drift.
/// Regenerate with: RDC_UPDATE_OPENAPI=1 dotnet test --filter OpenApi
/// CI additionally runs oasdiff against the base branch to fail on breaking changes.
/// </summary>
public class OpenApiTests(RdcFixture f)
{
    [Fact]
    public async Task Checked_in_spec_matches_code()
    {
        var live = (await f.Client().GetStringAsync("/openapi/v1.yaml")).ReplaceLineEndings("\n");
        var path = Path.Combine(RepoRoot(), "docs", "api", "openapi.yaml");
        if (Environment.GetEnvironmentVariable("RDC_UPDATE_OPENAPI") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, live);
        }
        Assert.True(File.Exists(path), "docs/api/openapi.yaml missing; regenerate with RDC_UPDATE_OPENAPI=1");
        Assert.Equal((await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n"), live);
        Assert.Contains("openapi: '3.1", live, StringComparison.Ordinal);
    }

    internal static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Rdc.slnx"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
