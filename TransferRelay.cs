using System.Net.Http.Headers;
using Microsoft.AspNetCore.WebUtilities;

internal sealed record RelayRequest(Uri? Source, Uri? Destination, long Size,
    string? LocalSource = null, string? LocalDestination = null, MailUpload? Mail = null, MailUpload? MailSource = null, GoogleDownload? GoogleSource = null);
internal sealed record MailUpload(string Email, string Password, string Path);
internal sealed record GoogleDownload(string FileId, string AccessToken);
internal sealed class RelayTransferException(string message) : IOException(message);
internal sealed record RelayStatus(Guid Id, string State, string? Error);

internal sealed class TransferRelay(IHttpClientFactory clients, IHostApplicationLifetime lifetime)
{
    internal const string HttpClientName = "provider-transfer";
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Job> _jobs = new();

    internal static bool IsValid(RelayRequest request)
    {
        if (request.Size < 0)
            return false;

        var remoteSources = (request.Source is null ? 0 : 1) +
            (request.MailSource is null ? 0 : 1) + (request.GoogleSource is null ? 0 : 1);
        if (request.LocalSource is not null)
            return remoteSources == 0 && request.LocalDestination is null &&
                (request.Mail is null ? IsGoogleUpload(request.Destination) || IsYandexUpload(request.Destination) || IsDropboxUpload(request.Destination)
                    : request.Destination is null && IsMailUpload(request.Mail));

        if (remoteSources != 1)
            return false;

        if (IsDropboxDownload(request.Source))
            return request.Mail is null && (request.LocalDestination is null
                ? IsGoogleUpload(request.Destination) || IsYandexUpload(request.Destination)
                : request.Destination is null);

        if (request.Source is not null)
            return IsYandexDownload(request.Source) &&
                (request.Mail is { } mail
                    ? request.LocalDestination is null && request.Destination is null && IsMailUpload(mail)
                    : request.LocalDestination is null ? IsGoogleUpload(request.Destination) || IsDropboxUpload(request.Destination) : request.Destination is null);

        if (request.MailSource is not null && !IsMailUpload(request.MailSource) ||
            request.GoogleSource is not null && !IsGoogleDownload(request.GoogleSource))
            return false;

        if (request.LocalDestination is not null)
            return request.Destination is null && request.Mail is null;

        if (request.Mail is not null)
            return request.GoogleSource is not null && request.Destination is null && IsMailUpload(request.Mail);

        return IsYandexUpload(request.Destination) ||
            (request.MailSource is not null && IsGoogleUpload(request.Destination)) ||
            (request.GoogleSource is not null && IsDropboxUpload(request.Destination));
    }

    private static bool IsGoogleDownload(GoogleDownload source) =>
        !string.IsNullOrEmpty(source.FileId) && source.FileId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') &&
        !string.IsNullOrEmpty(source.AccessToken) && source.AccessToken.All(c => c > ' ' && c < 127);

    private static bool IsYandexUpload(Uri? uri) =>
        IsHttps(uri) && uri!.Host.StartsWith("uploader", StringComparison.OrdinalIgnoreCase) &&
        (uri.Host.EndsWith(".dst.yandex.net", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".dst.yandex.ru", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".disk.yandex.net", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".disk.yandex.ru", StringComparison.OrdinalIgnoreCase)) &&
        uri.AbsolutePath.StartsWith("/upload-target/", StringComparison.Ordinal);

    private static bool IsMailUpload(MailUpload mail) =>
        !string.IsNullOrWhiteSpace(mail.Email) && !mail.Email.Contains(':') &&
        !string.IsNullOrWhiteSpace(mail.Password) && !string.IsNullOrWhiteSpace(mail.Path) &&
        mail.Path.Split('/').All(segment => segment.Length > 0 && segment is not ("." or "..") &&
            segment.IndexOfAny(['\\', '\0']) < 0);

    private static bool IsYandexDownload(Uri? source) =>
        IsHttps(source) &&
        source!.Host.StartsWith("downloader", StringComparison.OrdinalIgnoreCase) &&
        (source.Host.EndsWith(".disk.yandex.net", StringComparison.OrdinalIgnoreCase) ||
         source.Host.EndsWith(".dst.yandex.ru", StringComparison.OrdinalIgnoreCase) ||
         source.Host.EndsWith(".disk.yandex.ru", StringComparison.OrdinalIgnoreCase) ||
         source.Host.EndsWith(".disk.yandex.com", StringComparison.OrdinalIgnoreCase));

    private static bool IsDropboxDownload(Uri? uri) => IsHttps(uri) &&
        ((uri!.Host == "dl.dropboxusercontent.com" && uri.AbsolutePath.StartsWith("/apitl/1/", StringComparison.Ordinal)) ||
         (IsDropboxContentHost(uri.Host) && uri.AbsolutePath.StartsWith("/cd/", StringComparison.Ordinal)));

    private static bool IsDropboxContentHost(string host) =>
        host == "dl.dropboxusercontent.com" || host.EndsWith(".dl.dropboxusercontent.com", StringComparison.Ordinal);

    private static bool IsDropboxUpload(Uri? uri) => IsHttps(uri) &&
        uri!.Host == "content.dropboxapi.com" && uri.AbsolutePath.StartsWith("/apitul/1/", StringComparison.Ordinal);

    private static bool IsGoogleUpload(Uri? destination) =>
        IsHttps(destination) && destination!.Host == "www.googleapis.com" &&
        destination.AbsolutePath == "/upload/drive/v3/files" &&
        QueryHelpers.ParseQuery(destination.Query)
            .TryGetValue("upload_id", out var ids) && ids.Count == 1 && !string.IsNullOrWhiteSpace(ids[0]);

    private static bool IsHttps(Uri? uri) => uri is { IsAbsoluteUri: true, Port: 443, UserInfo.Length: 0, Fragment.Length: 0 } &&
        uri.Scheme == Uri.UriSchemeHttps && uri.HostNameType == UriHostNameType.Dns;

    internal Guid? Start(RelayRequest request, Func<string, FileStream> open,
        Func<string, Stream, long, CancellationToken, Task> save)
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
            _ = Task.Run(() => CopyAsync(request, job, open, save));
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

    private async Task CopyAsync(RelayRequest request, Job job, Func<string, FileStream> open,
        Func<string, Stream, long, CancellationToken, Task> save)
    {
        var state = "failed";
        string? error = null;
        var provider = request switch
        {
            { MailSource: not null } => "Облако Mail",
            { GoogleSource: not null } => "Google Drive",
            { LocalSource: not null } => "Собственное облако",
            { Source: not null } when IsDropboxDownload(request.Source) => "Dropbox",
            _ => "Яндекс Диск"
        };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            job.Cancellation.Token, lifetime.ApplicationStopping);
        cancellation.CancelAfter(TimeSpan.FromHours(2));
        var token = cancellation.Token;

        try
        {
            using var client = clients.CreateClient(HttpClientName);
            using var source = await OpenRelaySourceAsync(client, request, token);
            if (source is { IsSuccessStatusCode: false })
            {
                error = $"{provider} отклонил скачивание (HTTP {(int)source.StatusCode}).";
                return;
            }

            await using var stream = source is null
                ? open(request.LocalSource!)
                : await source.Content.ReadAsStreamAsync(token);
            var length = source is null ? stream.Length : source.Content.Headers.ContentLength;
            if (length is long knownLength && knownLength != request.Size)
                throw new RelayTransferException("Размер исходного файла изменился. Обновите список файлов.");

            if (request.LocalDestination is { } localPath)
            {
                await save(localPath, stream, request.Size, token);
                state = "completed";
                return;
            }

            var google = IsGoogleUpload(request.Destination);
            var mail = request.Mail;
            var dropbox = IsDropboxUpload(request.Destination);
            provider = dropbox ? "Dropbox" : google ? "Google Drive" : mail is null ? "Яндекс Диск" : "Облако Mail";
            var uri = mail is null ? request.Destination! : MailUri(mail);
            using var upload = new HttpRequestMessage(dropbox ? HttpMethod.Post : HttpMethod.Put, uri)
            {
                Content = new StreamContent(stream)
            };
            upload.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            upload.Content.Headers.ContentLength = request.Size;
            if (mail is not null)
            {
                upload.Headers.Authorization = MailAuthorization(mail);
                upload.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            }
            using var response = await client.SendAsync(upload, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
            {
                error = $"{provider} не завершил загрузку (HTTP {(int)response.StatusCode}).";
                return;
            }
            if (dropbox)
            {
                using var result = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonDocument>(token);
                if (result is null || result.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object ||
                    !result.RootElement.TryGetProperty("content-hash", out var hash) ||
                    hash.ValueKind != System.Text.Json.JsonValueKind.String || string.IsNullOrWhiteSpace(hash.GetString()))
                    throw new RelayTransferException("Ответ Dropbox не подтвердил создание файла.");
            }
            if (google)
            {
                var file = await response.Content.ReadFromJsonAsync<UploadedFile>(token);
                if (file is null || string.IsNullOrWhiteSpace(file.Id))
                    throw new RelayTransferException("Ответ Google Drive не подтвердил создание файла.");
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
        catch (RelayTransferException ex)
        {
            error = ex.Message;
        }
        catch (ArgumentException)
        {
            error = "Недопустимый путь в собственном облаке.";
        }
        catch (UnauthorizedAccessException)
        {
            error = "Серверу отказано в доступе к файлу.";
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

    private static Uri MailUri(MailUpload mail) => new(
        "https://webdav.cloud.mail.ru/" + string.Join("/", mail.Path.Split('/').Select(Uri.EscapeDataString)));

    private static AuthenticationHeaderValue MailAuthorization(MailUpload mail) => new("Basic",
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{mail.Email}:{mail.Password}")));

    private static async Task<HttpResponseMessage?> OpenRelaySourceAsync(
        HttpClient client, RelayRequest relay, CancellationToken token)
    {
        if (relay.Source is { } yandex)
            return await OpenSourceAsync(client, yandex, token);

        using var request = new HttpRequestMessage(HttpMethod.Get, (Uri?)null);
        if (relay.MailSource is { } mail)
        {
            request.RequestUri = MailUri(mail);
            request.Headers.Authorization = MailAuthorization(mail);
        }
        else if (relay.GoogleSource is { } google)
        {
            request.RequestUri = new Uri($"https://www.googleapis.com/drive/v3/files/{google.FileId}?alt=media");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", google.AccessToken);
        }
        else
        {
            return null;
        }

        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
    }

    private static async Task<HttpResponseMessage> OpenSourceAsync(HttpClient client, Uri uri, CancellationToken token)
    {
        var dropbox = IsDropboxDownload(uri);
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
            var trusted = dropbox ? IsDropboxDownload(uri)
                : IsYandexDownload(uri) || (IsHttps(uri) && uri.Host == "mds.storage.yandex.net");
            if (!trusted)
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
