using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using EAP.Api.Logging;

namespace EAP.Api.LogViewer;

public sealed class LogFileReader : ILogFileReader, IDisposable
{
    private const int ReadBufferSize = 64 * 1024;
    private const int SearchBufferSize = 1024 * 1024;
    private readonly LogEntryParser _parser;
    private readonly SemaphoreSlim _queryGate;
    private readonly string _logDirectory;

    public LogFileReader(LogEntryParser parser) : this(parser, ResolveLogDirectory(LogViewerOptions.LogDirectory))
    {
    }

    internal LogFileReader(LogEntryParser parser, string logDirectory)
    {
        _parser = parser;
        _queryGate = new SemaphoreSlim(
            LogViewerOptions.MaxConcurrentQueries,
            LogViewerOptions.MaxConcurrentQueries);
        _logDirectory = Path.GetFullPath(logDirectory);
    }

    public async Task<LogQueryPage?> TryQueryAsync(LogQueryRequest request, CancellationToken cancellationToken)
    {
        if (!await _queryGate.WaitAsync(0, cancellationToken))
        {
            return null;
        }

        try
        {
            return await QueryCoreAsync(request, cancellationToken);
        }
        finally
        {
            _queryGate.Release();
        }
    }

    public void Dispose()
    {
        _queryGate.Dispose();
    }

    private async Task<LogQueryPage> QueryCoreAsync(LogQueryRequest request, CancellationToken cancellationToken)
    {
        var endDate = request.EndDate ?? request.StartDate ?? DateOnly.FromDateTime(DateTime.Today);
        var startDate = request.StartDate ?? endDate;
        var pageSize = LogViewerOptions.PageSize;
        var page = Math.Max(1, request.Page);
        var offset = (long)(page - 1) * pageSize;
        var matches = new List<LogEntryResponse>((pageSize + 1) * 2);
        var payloadMatches = new Dictionary<string, List<HttpPayloadLogRecord>>(StringComparer.OrdinalIgnoreCase);
        var keyword = request.Keyword?.Trim();
        var isExactTransactionId = Guid.TryParse(keyword, out _);
        var isTraceLookup = !string.IsNullOrWhiteSpace(request.TraceId);
        var applyOffsetAfterOrdering = isTraceLookup || isExactTransactionId;

        if (isTraceLookup)
        {
            matches.AddRange(await FindMainMatchesByTermsAsync(
                startDate,
                endDate,
                request,
                payloadMatches,
                new[] { request.TraceId!.Trim() },
                cancellationToken));
        }
        else if (string.IsNullOrWhiteSpace(keyword))
        {
            matches.AddRange(await FindMainMatchesAsync(
                startDate,
                endDate,
                request,
                payloadMatches,
                offset,
                pageSize + 1,
                cancellationToken));
        }
        else
        {
            payloadMatches = await FindMatchingPayloadsAsync(
                startDate,
                endDate,
                request,
                cancellationToken);

            if (isExactTransactionId)
            {
                var searchTerms = payloadMatches.Keys
                    .Append(keyword)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                matches.AddRange(await FindMainMatchesByTermsAsync(
                    startDate,
                    endDate,
                    request,
                    payloadMatches,
                    searchTerms,
                    cancellationToken));
            }
            else
            {
                matches.AddRange(await FindMainMatchesAsync(
                    startDate,
                    endDate,
                    request,
                    payloadMatches,
                    offset,
                    pageSize + 1,
                    cancellationToken));
            }
        }

        var ordered = matches
            .DistinctBy(BuildEntryKey)
            .OrderByDescending(entry => entry.Timestamp)
            .ToArray();
        var items = applyOffsetAfterOrdering
            ? TakePage(ordered, offset, pageSize)
            : ordered.Take(pageSize).ToArray();

        await AttachPayloadsAsync(items, payloadMatches, cancellationToken);

        return new LogQueryPage
        {
            StartDate = startDate,
            EndDate = endDate,
            Page = page,
            PageSize = pageSize,
            HasPrevious = page > 1,
            HasNext = applyOffsetAfterOrdering
                ? ordered.LongLength > offset + pageSize
                : ordered.Length > pageSize,
            Truncated = false,
            Items = items
        };
    }

    private async Task<List<LogEntryResponse>> FindMainMatchesAsync(
        DateOnly startDate,
        DateOnly endDate,
        LogQueryRequest request,
        IReadOnlyDictionary<string, List<HttpPayloadLogRecord>> payloadMatches,
        long skipMatches,
        int takeMatches,
        CancellationToken cancellationToken)
    {
        var matches = new List<LogEntryResponse>(takeMatches);
        var seenEntryKeys = new HashSet<string>(StringComparer.Ordinal);
        long matchedCount = 0;

        for (var date = endDate; date >= startDate; date = date.AddDays(-1))
        {
            foreach (var file in FindLogFiles(date, request.Category))
            {
                await foreach (var entry in ReadEntriesReverseAsync(file, cancellationToken))
                {
                    if (Matches(entry, request, payloadMatches))
                    {
                        if (!seenEntryKeys.Add(BuildEntryKey(entry)))
                        {
                            continue;
                        }

                        if (matchedCount++ < skipMatches)
                        {
                            continue;
                        }

                        matches.Add(entry);
                        if (matches.Count >= takeMatches)
                        {
                            return matches;
                        }
                    }
                }
            }
        }

        return matches;
    }

    private static LogEntryResponse[] TakePage(
        IReadOnlyList<LogEntryResponse> entries,
        long offset,
        int pageSize)
    {
        if (offset >= entries.Count)
        {
            return Array.Empty<LogEntryResponse>();
        }

        return entries.Skip((int)offset).Take(pageSize).ToArray();
    }

    private async Task<List<LogEntryResponse>> FindMainMatchesByTermsAsync(
        DateOnly startDate,
        DateOnly endDate,
        LogQueryRequest request,
        IReadOnlyDictionary<string, List<HttpPayloadLogRecord>> payloadMatches,
        IReadOnlyCollection<string> searchTerms,
        CancellationToken cancellationToken)
    {
        var matches = new List<LogEntryResponse>();
        if (searchTerms.Count == 0)
        {
            return matches;
        }

        for (var date = endDate; date >= startDate; date = date.AddDays(-1))
        {
            foreach (var file in FindLogFiles(date, request.Category))
            {
                if (!await FileContainsAnyAsync(file, searchTerms, cancellationToken))
                {
                    continue;
                }

                await foreach (var entry in ReadEntriesReverseAsync(file, cancellationToken))
                {
                    var containsSearchTerm = searchTerms.Any(term =>
                        entry.RawText.Contains(term, StringComparison.OrdinalIgnoreCase));
                    if (!containsSearchTerm || !Matches(entry, request, payloadMatches))
                    {
                        continue;
                    }

                    matches.Add(entry);
                }
            }
        }

        return matches;
    }

    private static async Task<bool> FileContainsAnyAsync(
        string filePath,
        IReadOnlyCollection<string> searchTerms,
        CancellationToken cancellationToken)
    {
        await foreach (var _ in ReadLinesContainingAnyAsync(
            filePath,
            searchTerms,
            cancellationToken))
        {
            return true;
        }

        return false;
    }

    private async Task<Dictionary<string, List<HttpPayloadLogRecord>>> FindMatchingPayloadsAsync(
            DateOnly startDate,
            DateOnly endDate,
            LogQueryRequest request,
            CancellationToken cancellationToken)
    {
        var matches = new Dictionary<string, List<HttpPayloadLogRecord>>(StringComparer.OrdinalIgnoreCase);
        var keyword = request.Keyword!.Trim();

        for (var date = endDate; date >= startDate; date = date.AddDays(-1))
        {
            foreach (var file in FindPayloadFiles(date))
            {
                await foreach (var line in ReadLinesContainingAnyAsync(
                    file,
                    new[] { keyword },
                    cancellationToken))
                {
                    var payload = ParsePayload(line);
                    if (payload is not null && PayloadMatches(payload, request))
                    {
                        if (!matches.TryGetValue(payload.TraceId, out var traceMatches))
                        {
                            traceMatches = new List<HttpPayloadLogRecord>();
                            matches[payload.TraceId] = traceMatches;
                        }

                        traceMatches.Add(payload);
                    }
                }
            }
        }

        return matches;
    }

    private static bool PayloadMatches(HttpPayloadLogRecord payload, LogQueryRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.DeviceId)
            && !string.Equals(payload.DeviceId, request.DeviceId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(request.TraceId)
            || payload.TraceId.Contains(request.TraceId.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private async Task AttachPayloadsAsync(
        IReadOnlyList<LogEntryResponse> entries,
        IReadOnlyDictionary<string, List<HttpPayloadLogRecord>> cachedPayloads,
        CancellationToken cancellationToken)
    {
        var entriesByTraceId = entries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.TraceId)
                && !string.IsNullOrWhiteSpace(entry.HttpMethod)
                && !string.IsNullOrWhiteSpace(entry.Path)
                && entry.StatusCode.HasValue)
            .GroupBy(entry => entry.TraceId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

        if (entriesByTraceId.Count == 0)
        {
            return;
        }

        var unresolvedTraceIds = new HashSet<string>(entriesByTraceId.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var (traceId, payloads) in cachedPayloads)
        {
            if (!entriesByTraceId.TryGetValue(traceId, out var traceEntries))
            {
                continue;
            }

            if (ApplyPayloads(traceEntries, payloads))
            {
                unresolvedTraceIds.Remove(traceId);
            }
        }

        if (unresolvedTraceIds.Count == 0)
        {
            return;
        }

        var dates = entries.Select(entry => DateOnly.FromDateTime(entry.Timestamp)).Distinct().OrderByDescending(date => date);

        foreach (var date in dates)
        {
            foreach (var file in FindPayloadFiles(date))
            {
                await foreach (var line in ReadLinesContainingAnyReverseAsync(
                    file,
                    unresolvedTraceIds,
                    cancellationToken))
                {
                    var payload = ParsePayload(line);
                    if (payload is not null
                        && unresolvedTraceIds.Contains(payload.TraceId)
                        && ApplyPayloads(entriesByTraceId[payload.TraceId], new[] { payload }))
                    {
                        unresolvedTraceIds.Remove(payload.TraceId);
                    }

                    if (unresolvedTraceIds.Count == 0)
                    {
                        return;
                    }
                }
            }
        }
    }

    private static bool ApplyPayloads(
        IReadOnlyList<LogEntryResponse> entries,
        IEnumerable<HttpPayloadLogRecord> payloads)
    {
        var matched = false;
        foreach (var payload in payloads)
        {
            foreach (var entry in entries.Where(entry => IsSameRequest(entry, payload)))
            {
                entry.DeviceId ??= payload.DeviceId;
                entry.QueryParameters = payload.QueryParameters;
                entry.RequestBody = payload.RequestBody;
                entry.ResponseBody = payload.ResponseBody;
                matched = true;
            }
        }

        return matched;
    }

    private static bool IsSameRequest(LogEntryResponse entry, HttpPayloadLogRecord payload)
    {
        return string.Equals(entry.TraceId, payload.TraceId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(entry.HttpMethod, payload.Method, StringComparison.OrdinalIgnoreCase)
            && string.Equals(entry.Path, payload.Path, StringComparison.OrdinalIgnoreCase)
            && entry.StatusCode == payload.StatusCode
            && Math.Abs((entry.Timestamp - payload.LoggedAt).TotalMinutes)
                <= LogViewerOptions.PayloadMatchWindowMinutes;
    }

    private IEnumerable<string> FindPayloadFiles(DateOnly date)
    {
        var payloadDirectory = Path.Combine(_logDirectory, "payload");
        if (!Directory.Exists(payloadDirectory))
        {
            return Array.Empty<string>();
        }

        return Directory.EnumerateFiles(
                payloadDirectory,
                $"eap-api-payload-{date:yyyy-MM-dd}*.log",
                SearchOption.TopDirectoryOnly)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToArray();
    }

    private static HttpPayloadLogRecord? ParsePayload(string line)
    {
        const string marker = "[HTTP_PAYLOAD] ";
        const string legacyMarker = "[HTTP_ERROR_PAYLOAD] ";
        var markerIndex = line.IndexOf(marker, StringComparison.Ordinal);
        var markerLength = marker.Length;

        if (markerIndex < 0)
        {
            markerIndex = line.IndexOf(legacyMarker, StringComparison.Ordinal);
            markerLength = legacyMarker.Length;
        }

        if (markerIndex < 0)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<HttpPayloadLogRecord>(line[(markerIndex + markerLength)..]);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private IEnumerable<string> FindLogFiles(DateOnly date, LogCategory category)
    {
        if (!Directory.Exists(_logDirectory))
        {
            return Array.Empty<string>();
        }

        var dateText = date.ToString("yyyy-MM-dd");
        var files = new List<string>();

        if (category is LogCategory.All or LogCategory.Normal)
        {
            files.AddRange(Directory.EnumerateFiles(
                _logDirectory,
                $"eap-api-{dateText}*.log",
                SearchOption.TopDirectoryOnly));
        }

        if (category is LogCategory.All or LogCategory.Error)
        {
            var errorDirectory = Path.Combine(_logDirectory, "error");
            if (Directory.Exists(errorDirectory))
            {
                files.AddRange(Directory.EnumerateFiles(
                    errorDirectory,
                    $"eap-api-error-{dateText}*.log",
                    SearchOption.TopDirectoryOnly));
            }
        }

        return files.OrderByDescending(File.GetLastWriteTimeUtc).ToArray();
    }

    private async IAsyncEnumerable<LogEntryResponse> ReadEntriesReverseAsync(
        string filePath,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var continuationLines = new List<string>();
        var continuationLength = 0;

        await foreach (var line in ReadLinesReverseAsync(filePath, cancellationToken))
        {
            if (!_parser.IsLogEntryStart(line))
            {
                if (continuationLength < LogViewerOptions.MaxRecordCharacters)
                {
                    continuationLines.Add(line);
                    continuationLength += line.Length + Environment.NewLine.Length;
                }

                continue;
            }

            var rawText = BuildRawText(line, continuationLines);
            var entry = _parser.Parse(rawText);
            continuationLines.Clear();
            continuationLength = 0;

            if (entry is not null && IsUsefulLogEntry(entry))
            {
                yield return entry;
            }
        }
    }

    private static bool IsUsefulLogEntry(LogEntryResponse entry)
    {
        if (TechnicalRequestFilter.ShouldSkipLogViewerEntry(entry.HttpMethod, entry.Path))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(entry.Path))
        {
            var isWarningOrError = entry.Level is "WARN" or "ERROR" or "FATAL";
            var isFailureEvent = entry.LogType.EndsWith("_ERROR", StringComparison.OrdinalIgnoreCase)
                || entry.LogType.EndsWith("_FAILED", StringComparison.OrdinalIgnoreCase);
            return isWarningOrError || isFailureEvent;
        }

        var hasNoControllerTiming = entry.TimingSteps.Count == 0;
        var isRedirect = entry.StatusCode is >= 300 and < 400;
        var isUnknownRoute = entry.StatusCode is 404 or 405;
        return !hasNoControllerTiming || (!isRedirect && !isUnknownRoute);
    }

    private static string BuildRawText(string header, List<string> continuationLines)
    {
        if (continuationLines.Count == 0)
        {
            return header;
        }

        continuationLines.Reverse();
        return header + Environment.NewLine + string.Join(Environment.NewLine, continuationLines);
    }

    private static async IAsyncEnumerable<string> ReadLinesReverseAsync(string filePath, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            ReadBufferSize,
            FileOptions.Asynchronous | FileOptions.RandomAccess);

        var rented = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        var remainder = Array.Empty<byte>();

        try
        {
            var position = stream.Length;
            while (position > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bytesToRead = (int)Math.Min(ReadBufferSize, position);
                position -= bytesToRead;
                stream.Position = position;

                var bytesRead = 0;
                while (bytesRead < bytesToRead)
                {
                    var read = await stream.ReadAsync(
                        rented.AsMemory(bytesRead, bytesToRead - bytesRead),
                        cancellationToken);
                    if (read == 0)
                    {
                        break;
                    }

                    bytesRead += read;
                }

                var combined = new byte[bytesRead + remainder.Length];
                Buffer.BlockCopy(rented, 0, combined, 0, bytesRead);
                Buffer.BlockCopy(remainder, 0, combined, bytesRead, remainder.Length);

                var lineEnd = combined.Length;
                for (var index = combined.Length - 1; index >= 0; index--)
                {
                    if (combined[index] != (byte)'\n')
                    {
                        continue;
                    }

                    var lineStart = index + 1;
                    if (lineEnd > lineStart)
                    {
                        yield return DecodeLine(combined, lineStart, lineEnd - lineStart);
                    }

                    lineEnd = index;
                }

                remainder = combined[..lineEnd];
            }

            if (remainder.Length > 0)
            {
                yield return DecodeLine(remainder, 0, remainder.Length);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static async IAsyncEnumerable<string> ReadLinesContainingAnyReverseAsync(
        string filePath,
        IEnumerable<string> searchTerms,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var encodedTerms = searchTerms
            .Where(term => !string.IsNullOrWhiteSpace(term))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(Encoding.UTF8.GetBytes)
            .ToArray();
        if (encodedTerms.Length == 0)
        {
            yield break;
        }

        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            ReadBufferSize,
            FileOptions.Asynchronous | FileOptions.RandomAccess);

        var rented = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        var remainder = Array.Empty<byte>();

        try
        {
            var position = stream.Length;
            while (position > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bytesToRead = (int)Math.Min(ReadBufferSize, position);
                position -= bytesToRead;
                stream.Position = position;

                var bytesRead = 0;
                while (bytesRead < bytesToRead)
                {
                    var read = await stream.ReadAsync(
                        rented.AsMemory(bytesRead, bytesToRead - bytesRead),
                        cancellationToken);
                    if (read == 0)
                    {
                        break;
                    }

                    bytesRead += read;
                }

                var combined = new byte[bytesRead + remainder.Length];
                Buffer.BlockCopy(rented, 0, combined, 0, bytesRead);
                Buffer.BlockCopy(remainder, 0, combined, bytesRead, remainder.Length);

                var lineEnd = combined.Length;
                for (var index = combined.Length - 1; index >= 0; index--)
                {
                    if (combined[index] != (byte)'\n')
                    {
                        continue;
                    }

                    var lineStart = index + 1;
                    var lineLength = lineEnd - lineStart;
                    if (lineLength > 0 && ContainsAny(combined, lineStart, lineLength, encodedTerms))
                    {
                        yield return DecodeLine(combined, lineStart, lineLength);
                    }

                    lineEnd = index;
                }

                remainder = combined[..lineEnd];
            }

            if (remainder.Length > 0 && ContainsAny(remainder, 0, remainder.Length, encodedTerms))
            {
                yield return DecodeLine(remainder, 0, remainder.Length);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static async IAsyncEnumerable<string> ReadLinesContainingAnyAsync(
        string filePath,
        IEnumerable<string> searchTerms,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var encodedTerms = searchTerms
            .Where(term => !string.IsNullOrWhiteSpace(term))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(Encoding.UTF8.GetBytes)
            .ToArray();
        if (encodedTerms.Length == 0)
        {
            yield break;
        }

        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            SearchBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var readBuffer = ArrayPool<byte>.Shared.Rent(SearchBufferSize);
        var remainder = Array.Empty<byte>();

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bytesRead = await stream.ReadAsync(
                    readBuffer.AsMemory(0, SearchBufferSize),
                    cancellationToken);
                if (bytesRead == 0)
                {
                    break;
                }

                var combinedLength = remainder.Length + bytesRead;
                var combined = ArrayPool<byte>.Shared.Rent(combinedLength);
                try
                {
                    Buffer.BlockCopy(remainder, 0, combined, 0, remainder.Length);
                    Buffer.BlockCopy(readBuffer, 0, combined, remainder.Length, bytesRead);

                    var lineStart = 0;
                    while (lineStart < combinedLength)
                    {
                        var relativeLineEnd = combined
                            .AsSpan(lineStart, combinedLength - lineStart)
                            .IndexOf((byte)'\n');
                        if (relativeLineEnd < 0)
                        {
                            break;
                        }

                        if (relativeLineEnd > 0
                            && ContainsAny(combined, lineStart, relativeLineEnd, encodedTerms))
                        {
                            yield return DecodeLine(combined, lineStart, relativeLineEnd);
                        }

                        lineStart += relativeLineEnd + 1;
                    }

                    remainder = combined.AsSpan(lineStart, combinedLength - lineStart).ToArray();
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(combined);
                }
            }

            if (remainder.Length > 0 && ContainsAny(remainder, 0, remainder.Length, encodedTerms))
            {
                yield return DecodeLine(remainder, 0, remainder.Length);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer);
        }
    }

    private static bool ContainsAny(byte[] source, int index, int count, IReadOnlyList<byte[]> searchTerms)
    {
        var sourceSpan = source.AsSpan(index, count);
        foreach (var searchTerm in searchTerms)
        {
            if (IndexOfAsciiIgnoreCase(sourceSpan, searchTerm) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    private static int IndexOfAsciiIgnoreCase(ReadOnlySpan<byte> source, ReadOnlySpan<byte> value)
    {
        if (value.Length == 0)
        {
            return 0;
        }

        var exactIndex = source.IndexOf(value);
        if (exactIndex >= 0)
        {
            return exactIndex;
        }

        var firstLower = ToLowerAscii(value[0]);
        var firstUpper = ToUpperAscii(value[0]);
        var offset = 0;
        while (offset <= source.Length - value.Length)
        {
            var remaining = source[offset..];
            var relativeIndex = firstLower == firstUpper
                ? remaining.IndexOf(firstLower)
                : remaining.IndexOfAny(firstLower, firstUpper);
            if (relativeIndex < 0)
            {
                return -1;
            }

            var sourceIndex = offset + relativeIndex;
            if (sourceIndex > source.Length - value.Length)
            {
                return -1;
            }

            var matched = true;
            for (var valueIndex = 1; valueIndex < value.Length; valueIndex++)
            {
                if (ToLowerAscii(source[sourceIndex + valueIndex]) == ToLowerAscii(value[valueIndex]))
                {
                    continue;
                }

                matched = false;
                break;
            }

            if (matched)
            {
                return sourceIndex;
            }

            offset = sourceIndex + 1;
        }

        return -1;
    }

    private static byte ToLowerAscii(byte value)
    {
        return value is >= (byte)'A' and <= (byte)'Z'
            ? (byte)(value + ('a' - 'A'))
            : value;
    }

    private static byte ToUpperAscii(byte value)
    {
        return value is >= (byte)'a' and <= (byte)'z'
            ? (byte)(value - ('a' - 'A'))
            : value;
    }

    private static string DecodeLine(byte[] bytes, int index, int count)
    {
        if (count > 0 && bytes[index + count - 1] == (byte)'\r')
        {
            count--;
        }

        return Encoding.UTF8.GetString(bytes, index, count);
    }

    private static string BuildEntryKey(LogEntryResponse entry)
    {
        return entry.RawText;
    }

    private static bool Matches(
        LogEntryResponse entry,
        LogQueryRequest request,
        IReadOnlyDictionary<string, List<HttpPayloadLogRecord>> payloadMatches)
    {
        var hasMatchingPayload = entry.TraceId is not null
            && payloadMatches.ContainsKey(entry.TraceId);

        if (!string.IsNullOrWhiteSpace(request.DeviceId)
            && !string.Equals(
                entry.DeviceId,
                request.DeviceId.Trim(),
                StringComparison.OrdinalIgnoreCase)
            && !hasMatchingPayload)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(request.Level)
            && !string.Equals(entry.Level, request.Level.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(request.TraceId)
            && (entry.TraceId is null
                || !entry.TraceId.Contains(request.TraceId.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(request.Keyword)
            || entry.RawText.Contains(request.Keyword.Trim(), StringComparison.OrdinalIgnoreCase)
            || hasMatchingPayload;
    }

    private static string ResolveLogDirectory(string configuredDirectory)
    {
        return Path.IsPathRooted(configuredDirectory)
            ? Path.GetFullPath(configuredDirectory)
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, configuredDirectory));
    }
}
