using System.Text.Json;
using AiHub.Modules.Runners.Gateway;

namespace AiHub.Modules.Runners.Tests;

public sealed class RunnerCpuCountTests
{
    [Theory]
    [InlineData("""{"cpu_count":8}""", 8)]
    [InlineData("{}", null)]
    [InlineData("""{"cpu_count":null}""", null)]
    [InlineData("""{"cpu_count":0}""", null)]
    [InlineData("""{"cpu_count":-1}""", null)]
    [InlineData("""{"cpu_count":1.5}""", null)]
    [InlineData("""{"cpu_count":"8"}""", null)]
    [InlineData("""{"cpu_count":2147483648}""", null)]
    public void Reads_only_positive_cpu_counts(string loadJson, int? expected)
    {
        using var load = JsonDocument.Parse(loadJson);
        Assert.Equal(expected, RunnerMessageProcessor.ReadCpuCount(load.RootElement));
    }
}
