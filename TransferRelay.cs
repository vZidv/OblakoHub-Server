using System.Net.Http.Headers;
using Microsoft.AspNetCore.WebUtilities;

internal sealed record RelayRequest(Uri? Source, Uri? Destination, long Size);
internal sealed record RelayStatus(Guid Id, string State, string? Error);

internal sealed class TransferRelay(IHttpClientFactory clients, IHostApplicationLifetime lifetime)
{
    internal const string HttpClientName = "provider-transfer";
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Job> _jobs = new();

    internal static bool IsValid(RelayRequest request) =>
        request.Size >= 0 && IsYandexDownload(request.Source) && IsGoogleUpload(request.Destination);

    private static bool IsYandexDownload(Uri? source) =>
        IsHttps(source) &&
        source!.Host.StartsWith("downloader", StringComparison.OrdinalIgnoreCase) &&
        (source.Host.EndsWith(".disk.yandex.net", StringComparison.OrdinalIgnoreCase) ||
         source.Host.EndsWith(".dst.yandex.ru", StringComparison.OrdinalIgnoreCase) ||
         source.Host.EndsWith(".disk.yandex.ru", StringComparison.OrdinalIgnoreCase) ||
         source.Host.EndsWith(".disk.yandex.com", StringComparison.OrdinalIgnoreCase));

    private static bool IsGoogleUpload(Uri? destination) =>
        IsHttps(destination) && destination!.Host == "www.googleapis.com" &&
        destination.AbsolutePath == "/upload/drive/v3/files" &&
        QueryHelpers.ParseQuery(destination.Query)
            .TryGetValue("upload_id", out var ids) && ids.Count == 1 && !string.IsNullOrWhiteSpace(ids[0]);

    private static bool IsHttps(Uri? uri) => uri is { IsAbsoluteUri: true, Port: 443, UserInfo.Length: 0, Fragment.Length: 0 } &&
        uri.Scheme == Uri.UriSchemeHttps && uri.HostNameType == UriHostNameType.Dns;

    internal Guid? Start(RelayRequest request)
    {
        lock (_gate)
        {
            foreach (var id in _jobs.Where(entry => entry.Value.FinishedAt < DateTimeOffset.UtcNow.AddMinutes(-30))
                         .Select(entry => entry.Key).ToArray())
                _jobs.Remove(id);

            if (_jobs.Values.Any(job => job.FinishedAt is null))
                return null;

            if (_jobs.Count >= 128)
                _jobs.Remove(_jobs.MinBy(entry => entry.Value.FinishedAt).Key);

            var idForJob = Guid.NewGuid();
            var job = new Job();
            _jobs.Add(idForJob, job);
            _ = Task.Run(() => CopyAsync(request, job));
            return idForJob;
        }
    }

    internal RelayStatus? GetStatus(Guid id)
    {
        lock (_gate)
            return _jobs.TryGetValue(id, out var job) ? new RelayStatus(id, job.State, job.Error) : null;
    }

    internal bool Cancel(Guid id)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id, out var job))
                return false;

            if (job.FinishedAt is null)
                job.Cancellation.Cancel();

            return true;
        }
    }

    private async Task CopyAsync(RelayRequest request, Job job)
    {
        var state = "failed";
        string? error = null;
        var provider = "Яндекс Диск";
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            job.Cancellation.Token, lifetime.ApplicationStopping);
        cancellation.CancelAfter(TimeSpan.FromHours(2));
        var token = cancellation.Token;

        try
        {
            using var client = clients.CreateClient(HttpClientName);
            using var source = await OpenSourceAsync(client, request.Source!, token);
            if (!source.IsSuccessStatusCode)
            {
                error = $"Яндекс Диск отклонил скачивание (HTTP {(int)source.StatusCode}).";
                return;
            }

            if (source.Content.Headers.ContentLength is long length && length != request.Size)
            {
                error = "Размер файла на Яндекс Диске изменился. Обновите список файлов и повторите копирование.";
                return;
            }

            await using var stream = await source.Content.ReadAsStreamAsync(token);
            using var upload = new HttpRequestMessage(HttpMethod.Put, request.Destination)
            {
                Content = new StreamContent(stream)
            };
            upload.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            upload.Content.Headers.ContentLength = request.Size;
            provider = "Google Drive";
            using var response = await client.SendAsync(upload, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
            {
                error = $"Google Drive не завершил загрузку (HTTP {(int)response.StatusCode}).";
                return;
            }
            var file = await response.Content.ReadFromJsonAsync<UploadedFile>(token);
            if (file is null || string.IsNullOrWhiteSpace(file.Id))
            {
                error = "Ответ Google Drive не подтвердил создание файла.";
                return;
            }

            state = "completed";
        }
        catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
        {
            state = "cancelled";
        }
        catch (OperationCanceledException)
        {
            error = "Передача через сервер прервана по тайм-ауту или из-за остановки сервера.";
        }
        catch (HttpRequestException)
        {
            error = $"Сервер не смог завершить HTTP-запрос к {provider}.";
        }
        catch (IOException)
        {
            error = $"Во время передачи через сервер соединение оборвалось ({provider}).";
        }
        catch (System.Text.Json.JsonException)
        {
            error = "Google Drive вернул неожиданный ответ после загрузки.";
        }
        finally
        {
            lock (_gate)
            {
                job.State = state;
                job.Error = error;
                job.FinishedAt = DateTimeOffset.UtcNow;
                job.Cancellation.Dispose();
            }
        }
    }

    private static async Task<HttpResponseMessage> OpenSourceAsync(HttpClient client, Uri uri, CancellationToken token)
    {
        for (var redirects = 0; ; redirects++)
        {
            var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
                return response;

            var location = response.Headers.Location;
            response.Dispose();
            if (redirects >= 3 || location is null)
                throw new HttpRequestException("Invalid download redirect.");
            uri = new Uri(uri, location);
            if (!IsYandexDownload(uri) && !(IsHttps(uri) && uri.Host == "mds.storage.yandex.net"))
                throw new HttpRequestException("Untrusted download redirect.");
        }
    }

    private sealed record UploadedFile(string? Id);

    private sealed class Job
    {
        internal CancellationTokenSource Cancellation { get; } = new();
        internal string State { get; set; } = "running";
        internal string? Error { get; set; }
        internal DateTimeOffset? FinishedAt { get; set; }
    }
}
