using System.Text.Json;

namespace router_balancing_test.Update;

/// <summary>Đọc dataset JSONL/payload và chứng minh prompt/completion tồn tại đúng một lần.</summary>
internal static class DatasetEvidenceReader
{
    public static async Task<DatasetRecordEvidence> WaitForSingleRecordAsync(string directory,
        string requestId, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        Exception? lastError = null;
        try
        {
            while (true)
            {
                try { return ReadSingleRecord(directory, requestId); }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    lastError = ex;
                    // Writer có thể đang flush/đổi file giữa hai lần đọc; chỉ retry trong deadline chung.
                    await Task.Delay(50, timeoutSource.Token);
                }
            }
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"No single dataset record for '{requestId}' appeared within {timeout}. Last error: {lastError?.Message}");
        }
    }

    public static DatasetRecordEvidence ReadSingleRecord(string directory, string requestId)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentException.ThrowIfNullOrEmpty(requestId);
        var matches = new List<JsonElement>();
        if (Directory.Exists(directory))
        {
            foreach (var file in Directory.EnumerateFiles(directory, "requests-*.jsonl", SearchOption.TopDirectoryOnly))
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    using var document = JsonDocument.Parse(line);
                    if (document.RootElement.TryGetProperty("request_id", out var id)
                        && id.GetString() == requestId)
                    {
                        matches.Add(document.RootElement.Clone());
                    }
                }
            }
        }
        if (matches.Count != 1)
            throw new InvalidDataException($"Expected exactly one dataset record for '{requestId}', found {matches.Count}.");

        var record = matches[0];
        return new DatasetRecordEvidence(requestId,
            ResolveDocument(record, "messages", "request", directory),
            ResolveDocument(record, "completion", "completion", directory));
    }

    public static int CountRecords(string directory)
    {
        var count = 0;
        if (!Directory.Exists(directory)) return count;
        foreach (var file in Directory.EnumerateFiles(directory, "requests-*.jsonl", SearchOption.TopDirectoryOnly))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line)) count++;
            }
        }
        return count;
    }

    public static void AssertPromptAndCompletion(DatasetRecordEvidence evidence,
        string expectedPrompt, string expectedCompletion)
    {
        var promptFound = evidence.Request.EnumerateArray()
            .Any(message => message.GetProperty("role").GetString() == "user"
                && message.GetProperty("content").GetString() == expectedPrompt);
        if (!promptFound) throw new InvalidDataException("Expected prompt marker was not preserved in dataset request.");

        var message = evidence.Completion.TryGetProperty("choices", out var choices)
            ? choices[0].GetProperty("message")
            : evidence.Completion;
        var completionText = message.GetProperty("content").GetString();
        if (completionText != expectedCompletion)
            throw new InvalidDataException("Expected completion marker was not preserved in dataset completion.");
    }

    private static JsonElement ResolveDocument(JsonElement record, string inlineProperty,
        string documentProperty, string directory)
    {
        if (record.TryGetProperty(inlineProperty, out var inline)) return inline.Clone();
        if (record.TryGetProperty("documents", out var documents)
            && documents.TryGetProperty(documentProperty, out var pathElement)
            && pathElement.GetString() is { Length: > 0 } relativePath)
        {
            var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var path = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                throw new InvalidDataException("Dataset document path is missing or outside the export directory.");
            return JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();
        }
        throw new InvalidDataException($"Dataset record has no inline '{inlineProperty}' or source document.");
    }
}

internal sealed record DatasetRecordEvidence(string RequestId, JsonElement Request, JsonElement Completion);
