// Downloads or resumes one file and verifies its checksum before renaming it.
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Daunloader.Core;

namespace Daunloader.Infrastructure;

internal sealed class HttpTransfer(RecoveryLog? log = null)
{
    internal string Stage { get; private set; } = "Preparing download";
    internal int? Status { get; private set; }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, Uri url, long offset, string? etag, bool fromPlugin, CancellationToken token)
    {
        for (var redirects = 0; redirects <= 10; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (offset > 0)
            {
                request.Headers.Range = new RangeHeaderValue(offset, null);
                request.Headers.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue(etag!));
            }
            if (HostBrowser.CookieHeader(url) is { } cookie) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            if (HostBrowser.UserAgentFor(url) is { } agent) request.Headers.TryAddWithoutValidation("User-Agent", agent);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            using (response)
            {
                if (response.Headers.Location is not { } location || !Uri.TryCreate(url, location, out var next)
                    || !DownloadScheduler.IsDirectLink(next) || fromPlugin && !next.IsDefaultPort || url.Scheme == "https" && next.Scheme != "https")
                    throw new InvalidDataException("Unsafe redirect");
                url = next;
            }
        }
        throw new InvalidDataException("Too many redirects");
    }

    public async Task<DownloadJob> ReceiveAsync(HttpClient client, DownloadJob job,
        Action<DownloadJob> report, TransferBudget budget, Func<string, long?> available, CancellationToken token,
        Func<string, Uri, CancellationToken, Task<Uri>>? resolve = null)
    {
        if (job.Source is null || !DownloadScheduler.IsDirectLink(job.Source) || !Guid.TryParseExact(job.Id, "N", out _))
        {
            throw new InvalidDataException();
        }

        Stage = "Checking destination";
        var directory = Path.GetDirectoryName(job.FilePath)!;
        Directory.CreateDirectory(directory);
        var part = new FileInfo(Path.Combine(directory, $".{job.Id}.part"));
        // A crash can land on either side of the final atomic rename. Only trust a full,
        // checkpointed file whose saved digest still matches, after an explicit resume.
        var finalExists = File.Exists(job.FilePath);
        if (job.Sha256 != null && job.BytesReceived == job.TotalBytes && part.Exists != finalExists)
        {
            var candidate = finalExists ? job : job with { FilePath = part.FullName };
            if (await DownloadFiles.MatchesAsync(candidate, token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (!finalExists)
                {
                    File.Move(part.FullName, job.FilePath, overwrite: false);
                }

                return job with { State = JobState.Completed, Source = null, EntityTag = null };
            }
        }

        if (part.LinkTarget != null) throw new IOException("Linked partial file");
        if (finalExists || Directory.Exists(job.FilePath)) throw new IOException("Destination exists");

        // Trust only the persisted prefix. A crash might have left additional uncheckpointed bytes.
        var offset = part.Exists && part.Length >= job.BytesReceived && job.BytesReceived != job.TotalBytes
            && EntityTagHeaderValue.TryParse(job.EntityTag, out var tag) && !tag.IsWeak && tag.Tag != "*"
            ? job.BytesReceived : 0;
        var url = job.Source;
        if (job.SourcePlugin is { } plugin)
        {
            Stage = "Resolving file link";
            if (resolve == null) throw new InvalidDataException("Plugin unavailable");
            url = await resolve(plugin, url, token).ConfigureAwait(false);
            if (url is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0, Host.Length: > 0 })
                throw new InvalidDataException("File link unavailable");
        }
        Stage = "Requesting file";
        using var response = await SendAsync(client, url, offset, job.EntityTag, job.SourcePlugin != null, token).ConfigureAwait(false);
        Status = (int)response.StatusCode;
        log?.RecordFileResponse(job, (int)response.StatusCode, response.Content.Headers.ContentType?.MediaType,
            response.Content.Headers.ContentLength);
        response.EnsureSuccessStatusCode();
        Stage = "Checking response";
        var headers = response.Content.Headers;
        if (job.SourcePlugin != null)
        {
            if (headers.ContentLength == 0) throw new InvalidDataException("Empty response");
            if (headers.ContentType?.MediaType?.ToLowerInvariant() is "text/html" or "application/xhtml+xml" or "application/json")
                throw new InvalidDataException("Non-file response");
        }
        var validator = response.Headers.ETag is { IsWeak: false } etag ? etag.Tag : null;
        var total = headers.ContentLength;
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = headers.ContentRange;
            if (offset == 0 || range?.Unit != "bytes" || range.From != offset || range.Length is not { } length
                || range.To != length - 1 || (job.TotalBytes.HasValue && job.TotalBytes != length)
                || (total.HasValue && total != length - offset) || validator != job.EntityTag)
            {
                throw new InvalidDataException("Invalid resume response");
            }

            total = length;
        }
        else if (response.StatusCode == HttpStatusCode.OK)
        {
            offset = 0;
        }
        else
        {
            throw new InvalidDataException("Unexpected status");
        }

        Stage = "Checking free space";
        if (total is long size && available(directory) is long free && size - offset > free)
        {
            throw new IOException("Insufficient space");
        }

        Stage = "Opening response";
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        Stage = "Opening partial file";
        await using (var output = new FileStream(part.FullName, part.Exists ? FileMode.Open : FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            output.SetLength(offset);
            output.Position = offset;
            job = job with { BytesReceived = offset, TotalBytes = total, EntityTag = validator };
            report(job);
            var buffer = new byte[65536];
            var timer = Stopwatch.StartNew();
            var received = offset;
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                while (true)
                {
                    Stage = "Receiving data";
                    idle.CancelAfter(TimeSpan.FromSeconds(45));
                    var read = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    if (received + read > total)
                    {
                        throw new InvalidDataException("Response too long");
                    }

                    idle.CancelAfter(Timeout.InfiniteTimeSpan);
                    await budget.WaitAsync(read, token).ConfigureAwait(false);
                    Stage = "Writing partial file";
                    await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    received += read;
                    if (timer.ElapsedMilliseconds >= 500)
                    {
                        var rate = (long)((received - job.BytesReceived) / timer.Elapsed.TotalSeconds);
                        job = job with { BytesReceived = received, BytesPerSecond = rate };
                        report(job);
                        timer.Restart();
                    }
                }
            }
            finally
            {
                var interruptedStage = Stage;
                Stage = "Saving partial file";
                await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                job = job with { BytesReceived = received };
                report(job);
                Stage = interruptedStage;
            }

            if (total.HasValue && total != received)
            {
                throw new InvalidDataException("Response too short");
            }
        }

        Stage = "Verifying checksum";
        token.ThrowIfCancellationRequested();
        await using (var data = File.OpenRead(part.FullName))
        {
            var digest = Convert.ToHexString(await SHA256.HashDataAsync(data, token).ConfigureAwait(false));
            if (job.Sha256 != null && !digest.Equals(job.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("SHA-256 mismatch");
            }

            job = job with { Sha256 = digest, TotalBytes = job.BytesReceived };
            report(job);
        }

        token.ThrowIfCancellationRequested();
        Stage = "Renaming completed file";
        File.Move(part.FullName, job.FilePath, overwrite: false);
        return job with { State = JobState.Completed, TotalBytes = job.BytesReceived, Source = null, EntityTag = null };
    }
}
