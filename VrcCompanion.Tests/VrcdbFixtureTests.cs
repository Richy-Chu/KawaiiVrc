using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using VrcCompanion.Services;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// VRCDB ignores the requested row count: a saved live response for "cat" (n=80)
/// contains 1000 records and 461 KB. The reader works to a byte budget and must
/// repair a cut body instead of dropping the index, so the saved records are grown
/// past the budget here rather than shipping a larger fixture.
/// </summary>
public sealed class VrcdbFixtureTests
{
    [Fact]
    public async Task SavedVrcdbResponse_IsCutByTheByteBudgetAndStillParses()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "vrcdb-search-cat.json.gz");
        await using var file = File.OpenRead(path);
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        var saved = await reader.ReadToEndAsync();

        using var original = JsonDocument.Parse(saved);
        var elements = original.RootElement
            .EnumerateArray()
            .Select(element => element.GetRawText())
            .ToList();
        Assert.True(elements.Count > 1, "fixture needs more than one record to prove a prefix survives");

        // Repeat the saved records until the body is over the budget. The ids repeat,
        // which does not matter: this test is about the reader's cut and repair.
        var body = new StringBuilder(saved.Length * 3);
        body.Append('[');
        var bodyBytes = 1;
        var copies = 0;
        while (bodyBytes <= VrcApiClient.MaxProviderBytes + 100_000)
        {
            if (copies > 0)
            {
                body.Append(',');
                bodyBytes++;
            }

            var element = elements[copies % elements.Count];
            body.Append(element);
            bodyBytes += Encoding.UTF8.GetByteCount(element);
            copies++;
        }

        body.Append(']');
        var grown = body.ToString();
        Assert.True(
            Encoding.UTF8.GetByteCount(grown) > VrcApiClient.MaxProviderBytes,
            "the grown body would not exercise the budget");

        using var beforeCut = JsonDocument.Parse(grown);
        var originalCount = beforeCut.RootElement.GetArrayLength();

        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(grown));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        var limited = await VrcApiClient.ReadLimitedBodyAsync(content, CancellationToken.None);

        var limitedBytes = Encoding.UTF8.GetByteCount(limited);
        Assert.True(
            limitedBytes <= VrcApiClient.MaxProviderBytes + 1,
            $"reader returned {limitedBytes} bytes for a {VrcApiClient.MaxProviderBytes}-byte budget");

        using var repaired = JsonDocument.Parse(limited);
        var records = repaired.RootElement;
        Assert.Equal(JsonValueKind.Array, records.ValueKind);

        var count = records.GetArrayLength();
        Assert.True(count > 0, "a truncated VRCDB response must still contribute records");
        Assert.True(count < originalCount, "the budget should have cut the body short");

        // No half-written record may survive the cut.
        foreach (var record in records.EnumerateArray())
        {
            Assert.True(record.TryGetProperty("id", out var id));
            Assert.StartsWith("avtr_", id.GetString());
        }
    }

    [Fact]
    public async Task ABodyThatFitsIsReadWholeWithoutRepair()
    {
        // "egirl" measured 421 KB live: over the old 400 KB budget, under the 1 MB one.
        // Truncating that body and repairing it is what made VRCDB read as failed.
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "vrcdb-search-cat.json.gz");
        await using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        var saved = await reader.ReadToEndAsync();

        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(saved));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        var body = await VrcApiClient.ReadLimitedBodyAsync(content, CancellationToken.None);

        Assert.Equal(saved, body);

        using var document = JsonDocument.Parse(body);
        Assert.True(document.RootElement.GetArrayLength() > 1);
    }
}
